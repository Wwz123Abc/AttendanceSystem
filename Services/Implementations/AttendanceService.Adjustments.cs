using Microsoft.EntityFrameworkCore;
using AttendanceSystem.Data;
using AttendanceSystem.Models.DTOs;
using AttendanceSystem.Models.Entities;
using AttendanceSystem.Models.Enums;
using AttendanceSystem.Services.Interfaces;
using AttendanceSystem.Models.Exceptions;
using AttendanceSystem.Helpers;

namespace AttendanceSystem.Services.Implementations;

/// <summary>审批通过后回写考勤、管理员手动补卡（<see cref="AttendanceService"/> 的一部分）。</summary>
public partial class AttendanceService
{
    /// <summary>取某员工某天的排班（含班次信息）。</summary>
    public Task<ShiftAssignment?> GetShiftAssignmentAsync(int userId, DateOnly date)
        => db.ShiftAssignments
             .Include(a => a.ShiftSchedule)
             .FirstOrDefaultAsync(a => a.UserId == userId && a.WorkDate == date);

    /// <summary>
    /// 给 ApprovalNote 追加一条新的审批说明，而不是直接覆盖——同一天可能先后批了不同类型的审批
    /// （比如先批了请假、后来又批了加班），如果直接覆盖，先写的那条说明会凭空消失，明明这天两件事
    /// 都批了，备注却只看得出后写的那一件。已有内容就用"；"隔开拼在后面，没有就直接写。
    /// ApprovalNote 数据库列是 [MaxLength(200)]（AttendanceRecord.cs），改成"追加"之后，同一天
    /// 反复手动补卡（每次备注控制在 100 字以内，见 AdminAdjustPunchAsync 的校验）叠加几次就有可能
    /// 超过 200 字上限，SaveChangesAsync 会直接报数据库层面的"数据太长"错误——这里在拼接后统一截断到
    /// 200 字以内（截断时带上省略号，不会悄无声息地丢内容却看不出来），当最后一道安全网。
    /// </summary>
    internal static void AppendApprovalNote(AttendanceRecord record, string note)
    {
        var combined = string.IsNullOrEmpty(record.ApprovalNote) ? note : $"{record.ApprovalNote}；{note}";
        record.ApprovalNote = combined.Length > 200 ? combined[..197] + "..." : combined;
    }

    /// <summary>
    /// 审批通过后回写考勤：补卡 → 补填上/下班时间；加班 → 按审批单时长累加加班工时（加班不再从
    /// 打卡时间估算，必须走这里）；请假/出差 → 把区间内每天置为对应状态。只处理状态为「已通过」的申请。
    /// </summary>
    public async Task UpdateAttendanceAfterApprovalAsync(int approvalRequestId)
    {
        var approval = await db.ApprovalRequests.FindAsync(approvalRequestId);
        if (approval is null || approval.ApprovalStatus != ApprovalStatus.Approved) return;

        // 幂等：这张单已经回写过考勤就不再回写（2026-11-09 用户指出：备注里的单号会被 200 字上限截掉，
        // 靠备注判断不可靠，改用这张单上的独立时间戳字段）。
        if (approval.WritebackAppliedAt is not null)
        {
            logger.LogWarning("审批单 {RequestNo} 之前已经回写过考勤（{AppliedAt:yyyy-MM-dd HH:mm}），本次跳过，避免重复累计",
                approval.RequestNo, approval.WritebackAppliedAt);
            return;
        }

        // 记下这次改动实际动到了哪些"年-月"，回写完之后要把这些月份的月度汇总同步刷新一下
        // （不然月初已经生成过的汇总，不会因为后补的记录自动更新，得靠人工点"重新生成"才会准）。
        var touchedMonths = new HashSet<(int Year, int Month)>();
        Dictionary<DateOnly, (string OldName, bool OldCross)>? scChanged = null;   // 转班：哪几天、原来是什么班次

        // ── 补卡 ──
        if (approval.ApprovalType == ApprovalType.PunchReplenishment && approval.PunchDate is { } punchDate
            && approval.PunchTime is { } punchTime)
            await ApplyApprovedPunchReplenishmentAsync(approval, punchDate, punchTime, touchedMonths);
        // ── 加班 ──：加班时长完全以审批单为准，不从打卡时间估算；累加到当天的加班时长上
        // （同一天可能有多张已批准的加班单，所以是加，不是覆盖）
        else if (approval.ApprovalType == ApprovalType.Overtime && approval.OvertimeStartTime is { } otStart
                 && approval.OvertimeDurationHours is { } otDuration and > 0)
            await ApplyApprovedOvertimeAsync(approval, otStart, otDuration, touchedMonths);
        // ── 请假 ──
        else if (approval.ApprovalType == ApprovalType.Leave && approval.LeaveStartTime is { } leaveStart)
            await ApplyApprovedLeaveAsync(approval, leaveStart, touchedMonths);
        // ── 出差 ──：出差期间不用打卡，逐天置为「出差」并按全勤记工时（工资按工时结算，不能漏记）
        else if (approval.ApprovalType == ApprovalType.BusinessTrip && approval.BusinessTripStartTime is { } tripStart)
            await ApplyApprovedBusinessTripAsync(approval, tripStart, touchedMonths);
        // ── 转班 ──：把申请人这几天的排班改成目标班次（没有排班的日子新建），改完下面重算这几天的正班工时和加班
        else if (approval.ApprovalType == ApprovalType.ShiftChange && approval.ShiftChangeStartDate is { } scStart
                 && approval.ShiftChangeEndDate is { } scEnd && approval.ShiftChangeTargetShiftId is { } scShiftId)
            scChanged = await ApplyApprovedShiftChangeAsync(approval, scStart, scEnd, scShiftId, touchedMonths);

        await db.SaveChangesAsync();

        // 标记"这张单已经回写过考勤"（幂等保护）：跟回写放在同一笔事务里，后面步骤失败会连它一起回滚
        approval.WritebackAppliedAt = clock.LocalNow();
        await db.SaveChangesAsync();

        // 转班之后：这几天已经有的打卡、加班单要按新班次重新算（跟排班页保存排班后做的是同一件事）
        if (approval.ApprovalType == ApprovalType.ShiftChange && approval.ShiftChangeStartDate is { } rs && approval.ShiftChangeEndDate is { } re)
        {
            var ids = new[] { approval.ApplicantUserId };
            // 先按新班次把这几天"有上下班卡"的记录重新判一遍：工时、迟到/早退分钟数和状态（按旧班次判出的"迟到 690 分钟"
            // 这类结果不能留着继续算进月度汇总，2026-10-26 审查）；请假/出差/节假日的状态不受影响（见该方法里的保护）
            var punched = await db.AttendanceRecords
                .Where(r => r.UserId == approval.ApplicantUserId && r.WorkDate >= rs && r.WorkDate <= re && r.ClockInTime != null && r.ClockOutTime != null)
                .ToListAsync();
            foreach (var rec in punched)
            {
                await RecalcWorkHoursAfterManualPunchAsync(rec, approval.ApplicantUserId);
                if (rec.ScheduledStartTime != null && (await GetShiftAssignmentAsync(approval.ApplicantUserId, rec.WorkDate))?.ShiftSchedule is { } newShift)
                {
                    rec.ScheduledStartTime = rec.WorkDate.ToDateTime(newShift.WorkStartTime);
                    rec.ScheduledEndTime   = newShift.IsCrossDay ? rec.WorkDate.ToDateTime(newShift.WorkEndTime).AddDays(1) : rec.WorkDate.ToDateTime(newShift.WorkEndTime);
                }
                var oldName = scChanged is not null && scChanged.TryGetValue(rec.WorkDate, out var oc0) ? $"原班次「{oc0.OldName}」，" : "";
                AppendApprovalNote(rec, $"转班审批通过（{approval.RequestNo}），{oldName}迟到/早退/工时已按新班次重判");
                rec.UpdatedAt = clock.LocalNow();
            }
            // 这几天如果被后台标成了旷工/未打卡、又没有任何打卡，而转班后的班次这天是休息日：不该再算旷工（2026-10-26 完善）
            var emptyAbsent = await db.AttendanceRecords
                .Where(r => r.UserId == approval.ApplicantUserId && r.WorkDate >= rs && r.WorkDate <= re
                            && r.ClockInTime == null && r.ClockOutTime == null
                            && (r.AttendanceStatus == AttendanceStatus.Absent || r.AttendanceStatus == AttendanceStatus.NotPunched))
                .ToListAsync();
            foreach (var rec in emptyAbsent)
            {
                var sh = (await GetShiftAssignmentAsync(approval.ApplicantUserId, rec.WorkDate))?.ShiftSchedule;
                if (sh is null || !IsNonCompRestDay(rec.WorkDate, sh)) continue;
                rec.AttendanceStatus = AttendanceStatus.Normal;
                AppendApprovalNote(rec, $"转班审批通过（{approval.RequestNo}），转班后这天是休息日，不再算旷工");
                rec.UpdatedAt = clock.LocalNow();
            }
            await db.SaveChangesAsync();
            await NotifyShiftChangeAttributionAsync(approval, scChanged, rs, re);
            await RecalcHoursAfterScheduleAsync(ids, rs, re);
            await ReconcileOvertimeAfterScheduleAsync(ids, rs, re);
        }

        // 同步刷新受影响月份的月度汇总，不用再等人工点"重新生成"（GenerateMonthlySummaryAsync 本身是幂等的）
        foreach (var (y, m) in touchedMonths)
            await RefreshMonthlySummarySafelyAsync(y, m, approval.ApplicantUserId);
    }

    /// <summary>
    /// 补卡审批通过后回写。规则见 <see cref="PunchReplenishmentRules"/>：
    /// ① 上班卡只有比现有上班时间更早才写入，下班卡只有比现有下班时间更晚才写入——否则这张补卡"不生效"，
    ///    已有的打卡原样保留，只在备注里记一笔（审批本身已经通过，不报错）；
    /// ② 午间卡只新增一条午间打卡记录，不动上下班时间，然后重新算午间命中和当天工时；条件不满足时报错、不能通过；
    /// ③ 写入前再校验一遍：时间还没到的（夜班下班卡顺延到第二天）不能通过，上下班卡不能越过前一天的下班/下一个上班。
    /// </summary>
    private async Task ApplyApprovedPunchReplenishmentAsync(ApprovalRequest approval, DateOnly punchDate, TimeOnly punchTime, HashSet<(int Year, int Month)> touchedMonths)
    {
        var type = approval.PunchType ?? PunchType.ClockOut;   // 提交时必填；老数据没有类型的按下班处理（原行为）
        // 每月补卡次数上限的兜底：提交时还有名额，排队期间同一个人别的补卡单先通过了，这张就不能再通过（事务整单回滚）
        if (await PunchReplenishmentRules.FindQuotaProblemAsync(db, approval.ApplicantUserId, punchDate, approval.Id) is { } quotaProblem)
            throw new BusinessException("不能通过：" + quotaProblem);
        var ctx = await PunchReplenishmentRules.LoadAsync(db, approval.ApplicantUserId, punchDate);
        var punchDt = PunchReplenishmentRules.ResolveTime(type, punchDate, punchTime, ctx.ClockIn, ctx.Shift, ctx.Hourly);
        // 提交时已经按同一套规则查过一次，这里是审批时的兜底：提交之后、审批之前现状可能变了（员工又补上了上班卡、
        // 顺延结果从"过去"变成"未来"……）。直接抛异常，让外层事务整单回滚，不会出现"改了一半"的记录。
        if (punchDt > clock.LocalNow())
            throw new BusinessException(
                $"补卡时间 {punchDt:MM-dd HH:mm} 还没到，现在不能审批通过（夜班下班卡会算到第二天），请到时间后再审批或驳回");

        var problem = PunchReplenishmentRules.FindProblem(type, punchDate, punchDt, ctx);
        var record = await db.AttendanceRecords
            .FirstOrDefaultAsync(r => r.UserId == approval.ApplicantUserId && r.WorkDate == punchDate);
        // 幂等保护（2026-11-06 审计 R3）：同一张补卡单只回写一次（备注里已有单号就跳过）
        if (record?.ApprovalNote?.Contains(approval.RequestNo) == true)
        {
            logger.LogWarning("补卡单 {RequestNo} 之前已经回写过（记录备注已有该单号），本次跳过", approval.RequestNo);
            return;
        }

        if (type == PunchType.MidCheck)
        {
            if (problem is not null || record is null) throw new BusinessException("午间补卡不能通过：" + (problem ?? "这天没有考勤记录"));
            if (!await db.AttendancePunches.AnyAsync(p => p.UserId == approval.ApplicantUserId && p.PunchType == PunchType.MidCheck && p.PunchTime == punchDt))
                db.AttendancePunches.Add(new AttendancePunch
                {
                    UserId = approval.ApplicantUserId, PunchTime = punchDt, PunchType = PunchType.MidCheck, IsValid = true,
                    DeviceInfo = $"补卡审批:{approval.RequestNo}", CreatedAt = clock.LocalNow()
                });
            AppendApprovalNote(record, $"午间补卡已审批通过（{approval.RequestNo}）{punchDt:HH:mm}");
            record.UpdatedAt = clock.LocalNow();
            // 午间命中要立刻刷新（只有上班卡、还没下班卡时下面的重算会直接返回，不会顺带更新）
            record.MidCheckResults = (await LoadMidCheckResultsAsync(approval.ApplicantUserId, punchDate, ctx.Shift))?.FormatMidCheckResults();
            await RecalcWorkHoursAfterManualPunchAsync(record, approval.ApplicantUserId);
            touchedMonths.Add((punchDate.Year, punchDate.Month));
            return;
        }

        if (problem is not null)
        {
            // 不生效：不改上下班时间，只在备注里留一笔，免得有人以为补卡生效了
            if (record is not null)
            {
                AppendApprovalNote(record, $"补{PunchReplenishmentRules.TypeText(type)}卡已审批通过（{approval.RequestNo}）但未生效：{problem}");
                record.UpdatedAt = clock.LocalNow();
            }
            return;
        }

        if (record is null)
        {
            // 当天完全没有记录也要新建一条：审批都通过了，补卡不能被静默忽略
            record = new AttendanceRecord { UserId = approval.ApplicantUserId, WorkDate = punchDate };
            db.AttendanceRecords.Add(record);
        }
        if (type == PunchType.ClockIn) record.ClockInTime  = punchDt;   // 补上班卡（已确认比现有的更早）
        else                           record.ClockOutTime = punchDt;   // 补下班卡（已确认比现有的更晚）

        // 补卡也要留一条打卡流水：后面判断"前一天是否真的已下班"需要用它匹配 ClockOutTime。
        // 只补记录、不补流水的话，补出来的下班记录会被当成"还没下班"，次日凌晨的卡又能延长工时（2026-11-25 P2）。
        if (!await db.AttendancePunches.AnyAsync(p =>
                p.UserId == approval.ApplicantUserId && p.PunchType == type && p.PunchTime == punchDt))
        {
            db.AttendancePunches.Add(new AttendancePunch
            {
                UserId = approval.ApplicantUserId, PunchTime = punchDt, PunchType = type, IsValid = true,
                DeviceInfo = $"补卡审批:{approval.RequestNo}", CreatedAt = clock.LocalNow()
            });
        }
        AppendApprovalNote(record, $"补卡已审批通过（{approval.RequestNo}）");
        record.UpdatedAt    = clock.LocalNow();

        // 补齐上下班两次卡后：重算当天实际工时（工资按工时结算，补完卡必须把工时补准），
        // 并解除“旷工/未打卡”状态（否则人有全天工时却仍被记旷工，工资和出勤对不上）。
        await RecalcWorkHoursAfterManualPunchAsync(record, approval.ApplicantUserId);
        touchedMonths.Add((punchDate.Year, punchDate.Month));
    }

    /// <summary>加班审批通过后回写：按审批单时长累加当天加班工时（加班时长只认审批单）。</summary>
    /// <summary>
    /// 加班单该记到哪个考勤日。默认是加班开始时间所在的日历日；但夜班过了零点之后接着干的加班（比如晚班 20:30–次日 05:30，
    /// 次日 06:30–09:00 的加班）是前一个考勤日那个夜班的延续，要记到前一天，不能记到"开始时间那个日历日"——
    /// 以前一律记到日历日，夜班凌晨的加班全被记到后一天，后一天出现没有打卡的空记录、前一天缺加班
    /// （2026-10-20 反馈赵子祥 10/19 夜班的加班被记到 10/20，查出 9/27 起共 482 张单受影响）。
    /// 判断：开始时间在上午；前一天排的是跨天班次，且开始时间还在它应下班时间后的续接窗口内
    /// （<see cref="NightShiftCarryOverHours"/> 小时，跟夜班下班卡归属用同一个口径）；今天自己的班次如果已经开始了
    /// （开始时间不早于今天班次的上班时间）则算今天的。
    /// </summary>
    public async Task<DateOnly> ResolveOvertimeWorkDateAsync(int userId, DateTime otStart)
    {
        var calendarDay = DateOnly.FromDateTime(otStart);
        if (otStart.Hour >= 12) return calendarDay;   // 上午才可能是夜班的延续，省掉两次查库
        var yShift = (await GetShiftAssignmentAsync(userId, calendarDay.AddDays(-1)))?.ShiftSchedule;
        var todayShift = (await GetShiftAssignmentAsync(userId, calendarDay))?.ShiftSchedule;
        return ResolveOvertimeWorkDate(otStart, yShift, todayShift);
    }

    /// <summary><see cref="ResolveOvertimeWorkDateAsync"/> 的纯计算版本（批量对账时班次已经预加载好，不用再逐张单查库）。</summary>
    internal static DateOnly ResolveOvertimeWorkDate(DateTime otStart, ShiftSchedule? yShift, ShiftSchedule? todayShift)
    {
        var calendarDay = DateOnly.FromDateTime(otStart);
        if (otStart.Hour >= 12) return calendarDay;
        var yesterday = calendarDay.AddDays(-1);
        if (yShift is not { IsCrossDay: true } || !IsWithinNightCarryOver(yesterday, yShift, otStart)) return calendarDay;
        if (todayShift is { IsCrossDay: false } && TimeOnly.FromDateTime(otStart) >= todayShift.WorkStartTime) return calendarDay;
        return yesterday;
    }

    private async Task ApplyApprovedOvertimeAsync(ApprovalRequest approval, DateTime otStart, decimal otDuration, HashSet<(int Year, int Month)> touchedMonths)
    {
        // 回写前再查一次"加班和已批准请假是否重叠"：提交时对方可能还没批，批准后才发现就会重复算钱
        // （2026-11-05 用户要求；抛出后整笔事务回滚，单子保持待审批，审批人能看到原因）
        // requireApplicantLock：审批回写在事务里，必须先锁申请人这一行，拿不到锁就整单失败，不能放行
        // （2026-11-06 用户要求）
        if (approval.OvertimeEndTime is { } otEndForOverlap)
            await LeaveOvertimeOverlapGuard.EnsureNoOverlapAsync(
                db, approval.ApplicantUserId, otStart, otEndForOverlap, ApprovalType.Overtime, approval.Id,
                requireApplicantLock: true, logger: logger);

        var workDate = await ResolveOvertimeWorkDateAsync(approval.ApplicantUserId, otStart);
        var record = await db.AttendanceRecords
            .FirstOrDefaultAsync(r => r.UserId == approval.ApplicantUserId && r.WorkDate == workDate);
        if (record is null)
        {
            record = new AttendanceRecord { UserId = approval.ApplicantUserId, WorkDate = workDate };
            db.AttendanceRecords.Add(record);
        }
        // 幂等保护（2026-11-06 审计 R3）：同一张加班单只回写一次——备注里已经记过这个单号就跳过，
        // 防止将来出现重复调用（补跑工具/重试）把加班时长加两遍
        else if (record.ApprovalNote?.Contains(approval.RequestNo) == true)
        {
            logger.LogWarning("加班单 {RequestNo} 之前已经回写过（记录备注已有该单号），本次跳过，避免加班时长重复累加", approval.RequestNo);
            return;
        }

        // 加班时长按"申请的起止时间"重新算一遍再记：超过 6 小时扣午休、超过 9 小时再扣晚餐（跟提交时同一个函数）。
        // 不直接用单子上存的时长，是因为改规则之前提交、还没批的老单子存的是不扣饭点的总长度；
        // 算完顺手把单子上的时长也改成实际记入的数，审批列表/记录里看到的和考勤上记的一致
        var otGroupId = await db.Users.Where(u => u.Id == approval.ApplicantUserId).Select(u => u.AttendanceGroupId).FirstOrDefaultAsync();
        // 工作日的加班只记班次上下班时间之外的部分（班次没排就用考勤组最常用的日班兜底），不能和正班重复计算
        decimal otHours;
        if (approval.OvertimeEndTime.HasValue)
        {
            var (otShifts, otFallbackDays) = await LoadOvertimeShiftsAsync(approval.ApplicantUserId, DateOnly.FromDateTime(otStart), otGroupId);
            otHours = ComputeOvertimeHoursOutsideShift(otStart, approval.OvertimeEndTime.Value, otShifts, otGroupId, otFallbackDays);
        }
        else otHours = otDuration;
        approval.OvertimeDurationHours = otHours;

        record.OvertimeHours += otHours;
        AppendApprovalNote(record, $"加班已审批通过（{approval.RequestNo}），{otHours:0.##} 小时");
        record.UpdatedAt      = clock.LocalNow();

        // 员工可能是先自己打卡上班、事后才补的加班申请。休息日的正班工时不管有没有批加班都是 0
        // （加班时长只认审批单，见 ComputeDailyWorkHoursAsync），这里重算一遍主要是让状态/迟到早退等跟着当前规则走；
        // 如果这天其实是工作日（加班单批在工作日），已有的打卡工时也一并刷新。
        await RecalcWorkHoursAfterManualPunchAsync(record, approval.ApplicantUserId);
        touchedMonths.Add((workDate.Year, workDate.Month));
    }

    /// <summary>请假审批通过后回写：区间内逐天置为请假，累加请假小时，必要时重算有真实打卡那天的工时。</summary>
    private async Task ApplyApprovedLeaveAsync(ApprovalRequest approval, DateTime leaveStart, HashSet<(int Year, int Month)> touchedMonths)
    {
        var sd = DateOnly.FromDateTime(leaveStart);
        var leaveEnd = approval.LeaveEndTime ?? leaveStart;
        var ed = DateOnly.FromDateTime(leaveEnd);

        // 回写前再查一次"请假和已批准加班是否重叠"：提交时对方可能还没批，批准后才发现就会重复算钱
        // （2026-11-05 用户要求；抛出后整笔事务回滚，单子保持待审批，审批人能看到原因）
        // requireApplicantLock：审批回写在事务里，必须先锁申请人这一行，拿不到锁就整单失败，不能放行
        // （2026-11-06 用户要求）
        await LeaveOvertimeOverlapGuard.EnsureNoOverlapAsync(
            db, approval.ApplicantUserId, leaveStart, leaveEnd, ApprovalType.Leave, approval.Id,
            submittingLeaveType: approval.LeaveType, requireApplicantLock: true, logger: logger);

        // 先把请假区间内已经存在的考勤记录一次性整批查出来，按"日期"放进一个字典。
        // 原来的写法是下面 for 循环里每天单独查一次数据库——请十天假就要查十次数据库，
        // 现在改成先查一次、缓存到内存里，下面循环直接从内存里找，结果完全一样，只是数据库跑得更少更快。
        var recordsInRange = await db.AttendanceRecords
            .Where(r => r.UserId == approval.ApplicantUserId && r.WorkDate >= sd && r.WorkDate <= ed)
            .ToDictionaryAsync(r => r.WorkDate);

        // 幂等保护（2026-11-06 审计 R3）：这张请假单已经回写过（区间内任何一天的备注里已有该单号）就整单跳过，
        // 避免 LeaveHours 被重复累加（现在只有一条调用路径，但补跑/重试一旦出现就会翻倍）
        if (recordsInRange.Values.Any(r => r.ApprovalNote?.Contains(approval.RequestNo) == true))
        {
            logger.LogWarning("请假单 {RequestNo} 之前已经回写过（记录备注已有该单号），本次跳过，避免请假小时数重复累加", approval.RequestNo);
            return;
        }

        // 这天排的班次的标准工时（没排班就用公司默认标准工时）给 ComputeLeaveHoursForDay 封顶用，
        // 只查一次，下面循环里每天复用。
        var leaveShiftsInRange = (await db.ShiftAssignments
                .Include(a => a.ShiftSchedule)
                .Where(a => a.UserId == approval.ApplicantUserId && a.WorkDate >= sd && a.WorkDate <= ed)
                .ToListAsync())
            .ToDictionary(a => a.WorkDate, a => a.ShiftSchedule);
        var defaultDailyHours = appOptions.Value.DefaultDailyWorkHours;
        // 事假/病假/年假/调休：休息日不算请假
        var skipNonWorkdays = !LeaveCountsNaturalDays(approval.LeaveType);

        for (var d = sd; d <= ed; d = d.AddDays(1))   // 请假区间内每一天
        {
            // 请假时长只算落在"这一天"里的那一段——跨天请假的第一天/最后一天可能不是整天
            // （比如 09-09 14:00 请假到 09-11 12:00，09-09 当天只算 14:00~24:00 这一段），
            // 用 ComputeLeaveHoursForDay 取交集再扣午休/晚餐，并封顶在这天的标准工时。
            // 要不要处理这一天，用"是否有真实交集"判断（HasLeaveOverlapForDay），不能用
            // "算出来的小时数是不是 0"判断——如果结束时间恰好卡在午夜 0 点（比如请假到
            // 9-11 00:00），区间最后一天（9-11）跟请假时段确实没有任何交集，这种天才该跳过、
            // 不新建记录、不标"请假"状态；但如果只是交集很短（比如请假 20 分钟，取整成 0 小时），
            // 这一天仍然有真实交集，应该照常标记"请假"，只是 LeaveHours 恰好是 0——不然会把
            // 短时长请假误判成没有交集直接跳过，这天没打卡的话会被后台旷工任务误标成旷工
            // （发现于 2026-09-18：这是 09-18 那次"无交集跳过"修复自身遗留的边界缺陷）。
            leaveShiftsInRange.TryGetValue(d, out var leaveShift);
            if (!HasLeaveOverlapForDay(d, leaveStart, leaveEnd, leaveShift)) continue;
            // 休息日不算请假（婚假/产假/丧假除外）：不新建记录、不标"请假"、不覆盖原来的休假状态
            if (skipNonWorkdays && IsShiftWeeklyRestDay(d, leaveShift)) continue;

            var dailyCap = leaveShift?.StandardWorkHours ?? defaultDailyHours;
            var leaveHoursToday = ComputeLeaveHoursForDay(d, leaveStart, leaveEnd, dailyCap, leaveShift);   // 考勤组自定义饭点只用于加班申请的时长核对；正班工时、请假时长一律按默认饭点算（2026-10-13 用户确认）

            // 当天完全没有记录也要新建一条（比如请的是未来的假、这天还没产生任何打卡数据）——
            // 不然等到这天真过完，后台"旷工检查"任务会因为查不到记录，把已经批准的请假误标记成旷工。
            if (!recordsInRange.TryGetValue(d, out var record))
            {
                record = new AttendanceRecord { UserId = approval.ApplicantUserId, WorkDate = d };
                db.AttendanceRecords.Add(record);
                recordsInRange[d] = record;
            }

            record.AttendanceStatus = AttendanceStatus.OnLeave;
            // 先清零打底，再看这天有没有真实打卡——没有打卡（纯请假一整天）就保持 0；
            // 有打卡（半天假场景：上午上班、下午请假之类）交给下面的 RecalcWorkHoursAfterManualPunchAsync
            // 按"标准工时 − 已批准请假小时数"重新封顶结算，不再是无条件清零（2026-09-17 支持半天请假）。
            record.ActualWorkHours   = 0;
            record.LateMinutes       = 0;
            record.EarlyLeaveMinutes = 0;
            // 累加而不是覆盖：同一天可能先后批了两张假单（比如上午一张、下午一张），
            // 覆盖会让后批的那张顶掉先批的，天数折算（GenerateMonthlySummaryAsync 里的
            // LeaveDays）就会少算（2026-09-17 支持半天请假时一并修复）
            record.LeaveHours += leaveHoursToday;

            // 这天如果已经有真实打卡（半天假），按最新的 LeaveHours 重新结算工时/迟到/早退——
            // 跟"管理员手动补卡"复用同一个函数，两条路径的"请假封顶"口径自动保持一致；
            // 状态本身不会被这个函数改回正常/迟到/早退，上面设的 OnLeave 会保留。
            await RecalcWorkHoursAfterManualPunchAsync(record, approval.ApplicantUserId);

            // 半天假最常见的场景是"上午上班、下午请假"——员工打了上班卡，但因为下午走了，
            // 通常不会再打下班卡。上面那个 RecalcWorkHoursAfterManualPunchAsync 要求同时有
            // 上下班卡才会重算，这种情况下会直接跳过不处理，ActualWorkHours 停在上面设的
            // 占位值 0，上午真实工作的工时就永久丢失了、也没有任何自愈机制能补回来。
            // 这里用"上班卡 → 这天请假开始的时间点"估算这一段真实工作时长，普通员工按
            // "标准工时 − 请假小时"封顶；计时工不封顶（跟计时工统一口径：工时就是实际在岗）。
            // 2026-11-05 用户确认：计时工也按半天算，不再排除计时工。
            if (record.ClockInTime is { } workedCi && record.ClockOutTime is null)
            {
                var dayStart      = d.ToDateTime(TimeOnly.MinValue);
                var leaveSegStart = leaveStart > dayStart ? leaveStart : dayStart;
                if (workedCi < leaveSegStart)
                {
                    var groupIdNow = await db.Users.Where(u => u.Id == approval.ApplicantUserId)
                        .Select(u => u.AttendanceGroupId).FirstOrDefaultAsync();
                    var hourlyNow = await IsHourlyOnAsync(groupIdNow, d);
                    record.ActualWorkHours = hourlyNow
                        ? ComputeHourlyWorkHours(d, workedCi, leaveSegStart, leaveShift, null)
                        : ApplyLeaveHoursCap(ComputeRegularWorkHours(workedCi, leaveSegStart), record.LeaveHours, dailyCap);
                }
            }

            // 备注带上这一天的请假时长，跟加班审批的备注格式一致（"加班已审批通过（单号），9 小时"）
            AppendApprovalNote(record, $"请假审批通过（{approval.RequestNo}），{leaveHoursToday:0.##} 小时");
            record.UpdatedAt        = clock.LocalNow();
            touchedMonths.Add((d.Year, d.Month));
        }
    }

    /// <summary>
    /// 转班审批通过后回写：把申请人 [开始日期, 结束日期] 每天的排班改成目标班次，没有排班的日子新建一条；
    /// 入职日期之前的日子不排。目标班次已经被停用/删除就什么都不改（回写时再校验一次，不留悬空排班）。
    /// 考勤记录、加班单的重算在 <see cref="UpdateAttendanceAfterApprovalAsync"/> 里统一做。
    /// </summary>
    private async Task<Dictionary<DateOnly, (string OldName, bool OldCross)>> ApplyApprovedShiftChangeAsync(ApprovalRequest approval, DateOnly start, DateOnly end, int shiftId, HashSet<(int Year, int Month)> touchedMonths)
    {
        var changed = new Dictionary<DateOnly, (string OldName, bool OldCross)>();
        var applicant = await db.Users.Where(u => u.Id == approval.ApplicantUserId).Select(u => new { u.HireDate, u.AttendanceGroupId }).FirstOrDefaultAsync();
        if (applicant is null) return changed;
        if (!await db.ShiftSchedules.AnyAsync(s => s.Id == shiftId && s.IsActive))
        {
            // 目标班次在审批期间被停用/删除：排班一天都没改，要让申请人知道，不能单子显示"已通过"却什么都没变
            logger.LogWarning("转班 {RequestNo} 审批通过，但目标班次 {ShiftId} 已停用或不存在，排班未修改", approval.RequestNo, shiftId);
            db.Notifications.Add(new Notification
            {
                UserId = approval.ApplicantUserId, Title = "转班未生效", NotificationType = NotificationTypes.ApprovalResult, RelatedId = approval.Id,
                Content = $"您的转班申请 {approval.RequestNo} 已通过，但目标班次「{approval.ShiftChangeTargetShiftName}」已被停用或删除，排班没有修改，请联系管理员处理。",
                CreatedAt = clock.LocalNow()
            });
            return changed;
        }
        // 前后各多取一天：夜班次日不得排白班的校验要看区间外的相邻日（计时工口径 2026-11-03 第 18 条）
        var existing = await db.ShiftAssignments.Include(a => a.ShiftSchedule)
            .Where(a => a.UserId == approval.ApplicantUserId && a.WorkDate >= start.AddDays(-1) && a.WorkDate <= end.AddDays(1))
            .ToDictionaryAsync(a => a.WorkDate);
        // 这几天已经有已通过的请假/出差的，不改班次：请假小时是按原班次记的，换了班次再按新班次的标准工时去减会对不上
        var startDt = start.ToDateTime(TimeOnly.MinValue); var endDt = end.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var busyRanges = (await db.ApprovalRequests
                .Where(a => a.ApplicantUserId == approval.ApplicantUserId && a.ApprovalStatus == ApprovalStatus.Approved
                            && ((a.ApprovalType == ApprovalType.Leave && a.LeaveStartTime < endDt && a.LeaveEndTime > startDt)
                                || (a.ApprovalType == ApprovalType.BusinessTrip && a.BusinessTripStartTime < endDt && a.BusinessTripEndTime > startDt)))
                .Select(a => new { S = a.LeaveStartTime ?? a.BusinessTripStartTime, E = a.LeaveEndTime ?? a.BusinessTripEndTime }).ToListAsync())
            .Where(x => x.S != null && x.E != null).Select(x => (S: DateOnly.FromDateTime(x.S!.Value), E: DateOnly.FromDateTime(x.E!.Value))).ToList();
        var skipped = new List<DateOnly>();
        var targetShiftForGuard = await db.ShiftSchedules.FirstOrDefaultAsync(s => s.Id == shiftId);   // 夜班次日白班校验用
        var hourlyStartsForGuard = await LoadHourlyGroupStartsAsync();
        var shiftLog = new ShiftAssignmentLogService(db);   // 转班回写也留痕（2026-11-11）

        // 夜班转白班：和文员批量排班同一规则，把开始日期前一天的夜班自动改为“过渡班”。
        // 过渡班不要求正常上班，但员工打卡会按真实打卡保留记录。
        bool IsNight(ShiftSchedule? s) => s is { IsCrossDay: true } && s.WorkStartTime.Hour >= 17;
        if (targetShiftForGuard is not null && !IsNight(targetShiftForGuard) && start > DateOnly.MinValue)
        {
            var transitionDate = start.AddDays(-1);
            if (existing.TryGetValue(transitionDate, out var previousNight) && IsNight(previousNight.ShiftSchedule))
            {
                shiftLog.Add(approval.ApplicantUserId, transitionDate,
                    previousNight.ShiftScheduleId, previousNight.ShiftSchedule?.ShiftName,
                    null, null, "过渡班", "转班审批（夜转白过渡）", null, "转班审批", approval.RequestNo);
                db.ShiftAssignments.Remove(previousNight);
                existing.Remove(transitionDate);
            }
        }

        // "这一天转班后最终会生效的班次"：区间内、且没被请假/出差/入职前跳过的日子 → 目标班次；
        // 被跳过的那天保持原班次（它压根不会改）；区间外就看库里现有排班。
        bool WillChangeOn(DateOnly day) => day >= start && day <= end
            && !busyRanges.Any(r => r.S <= day && day <= r.E)
            && !(applicant.HireDate is { } h && h > day);
        ShiftSchedule? EffectiveShiftOn(DateOnly day) =>
            WillChangeOn(day) ? targetShiftForGuard
                              : (existing.TryGetValue(day, out var ex) ? ex.ShiftSchedule : null);

        for (var d = start; d <= end; d = d.AddDays(1))
        {
            if (busyRanges.Any(r => r.S <= d && d <= r.E)) { skipped.Add(d); continue; }
            if (applicant.HireDate is { } hire && hire > d) continue;

            // 计时工口径（2026-11-03 第 18 条）：夜班员工次日不得排白班。转班也要拦，否则转班能把排班改成违规组合。
            // ★ 邻日必须用"最终会生效的班次"：被请假/出差跳过的那天保持原班次，不能一律当成目标班次，
            //   否则"被跳过的夜班日 + 次日改成白班"会漏判（2026-11-03 审查发现）。
            // ★ 是否计时工按"这一天"判断，不能用区间起点代表整段。
            if (IsHourlyOn(hourlyStartsForGuard, applicant.AttendanceGroupId, d))
            {
                var conflictText = FindNightThenDayConflictText(
                    d, EffectiveShiftOn(d), EffectiveShiftOn(d.AddDays(-1)), EffectiveShiftOn(d.AddDays(1)), "");
                if (conflictText is not null)
                    throw new BusinessException("转班被拒绝（计时工口径）：" + conflictText);
            }

            if (existing.TryGetValue(d, out var a))
            {
                if (a.ShiftScheduleId != shiftId)
                {
                    changed[d] = (a.ShiftSchedule.ShiftName, a.ShiftSchedule.IsCrossDay);
                    shiftLog.Add(approval.ApplicantUserId, d, a.ShiftScheduleId, a.ShiftSchedule.ShiftName,
                        shiftId, targetShiftForGuard?.ShiftName, "修改", "转班审批", null, "转班审批", approval.RequestNo);
                }
                a.ShiftScheduleId = shiftId;
            }
            else
            {
                db.ShiftAssignments.Add(new ShiftAssignment { UserId = approval.ApplicantUserId, ShiftScheduleId = shiftId, WorkDate = d, IsAutoAssigned = false, CreatedAt = clock.LocalNow() });
                shiftLog.Add(approval.ApplicantUserId, d, null, null, shiftId, targetShiftForGuard?.ShiftName,
                    "新增", "转班审批", null, "转班审批", approval.RequestNo);
            }
            if (!existing.ContainsKey(d)) changed[d] = ("没排班", false);
            touchedMonths.Add((d.Year, d.Month));
        }
        if (skipped.Count > 0)
            db.Notifications.Add(new Notification
            {
                UserId = approval.ApplicantUserId, Title = "转班部分日期未改", NotificationType = NotificationTypes.ApprovalResult, RelatedId = approval.Id,
                Content = $"您的转班申请 {approval.RequestNo} 已通过，但 {string.Join("、", skipped.Select(x => x.ToString("MM-dd")))} 这几天已有批准的请假/出差，班次没有修改。",
                CreatedAt = clock.LocalNow()
            });
        return changed;
    }

    /// <summary>
    /// 转班前后"是不是跨天班次"不一样（白班↔夜班），并且这几天已经有打卡：打卡当初是按原班次归到某一天的
    /// （夜班次日凌晨的下班卡可能已被当成次日的上班卡），转班不会重新归卡，所以提醒申请人和管理员去核对（2026-10-26 完善）。
    /// </summary>
    private async Task NotifyShiftChangeAttributionAsync(ApprovalRequest approval, Dictionary<DateOnly, (string OldName, bool OldCross)>? changed, DateOnly rs, DateOnly re)
    {
        if (changed is null || changed.Count == 0 || approval.ShiftChangeTargetShiftId is not { } sid) return;
        var target = await db.ShiftSchedules.Where(s => s.Id == sid).Select(s => new { s.ShiftName, s.IsCrossDay }).FirstOrDefaultAsync();
        if (target is null) return;
        var punchedDays = (await db.AttendanceRecords
                .Where(r => r.UserId == approval.ApplicantUserId && r.WorkDate >= rs && r.WorkDate <= re && r.ClockInTime != null)
                .Select(r => r.WorkDate).ToListAsync())
            .Where(d => changed.TryGetValue(d, out var oc) && oc.OldCross != target.IsCrossDay).OrderBy(d => d).ToList();
        if (punchedDays.Count == 0) return;
        var applicantName = await db.Users.Where(u => u.Id == approval.ApplicantUserId).Select(u => u.RealName).FirstAsync();
        var days = string.Join("、", punchedDays.Select(d => d.ToString("MM-dd")));
        var now = clock.LocalNow();
        db.Notifications.Add(new Notification
        {
            UserId = approval.ApplicantUserId, Title = "转班后请核对打卡", NotificationType = NotificationTypes.ApprovalResult, RelatedId = approval.Id, CreatedAt = now,
            Content = $"您的转班申请 {approval.RequestNo} 已通过。{days} 这几天已经有打卡，是按原班次归到各天的，转班后如果上下班卡对不上（比如夜班次日凌晨的下班卡），请联系管理员核对。"
        });
        var admins = await db.Users.Where(u => u.IsActive && u.Role == UserRole.Admin).Select(u => u.Id).ToListAsync();
        db.Notifications.AddRange(admins.Select(id => new Notification
        {
            UserId = id, Title = "转班后需核对打卡归属", NotificationType = NotificationTypes.DataAudit, RelatedId = approval.Id, CreatedAt = now,
            Content = $"{applicantName} 的转班 {approval.RequestNo}（改为「{target.ShiftName}」）已通过，{days} 已有打卡，白班/夜班类型变了，请核对打卡归属是否需要订正。"
        }));
        await db.SaveChangesAsync();
    }

    /// <summary>出差审批通过后回写：区间内逐天置为出差并按全勤记工时（休息日不算）。</summary>
    private async Task ApplyApprovedBusinessTripAsync(ApprovalRequest approval, DateTime tripStart, HashSet<(int Year, int Month)> touchedMonths)
    {
        var sd = DateOnly.FromDateTime(tripStart);
        var tripEnd = approval.BusinessTripEndTime ?? tripStart;
        var ed = DateOnly.FromDateTime(tripEnd);
        var defaultHours = appOptions.Value.DefaultDailyWorkHours;
        var tripGroupId = await db.Users.Where(u => u.Id == approval.ApplicantUserId).Select(u => u.AttendanceGroupId).FirstOrDefaultAsync();

        // 和上面请假的道理一样：把这段时间已有的考勤记录、以及已有的排班，
        // 都先各查一次整批拿出来，下面循环里直接从内存查，不用每天都各查一次数据库
        // （原来一趟出差要查 2×天数 次数据库，现在固定只查 2 次）。
        var recordsInRange = await db.AttendanceRecords
            .Where(r => r.UserId == approval.ApplicantUserId && r.WorkDate >= sd && r.WorkDate <= ed)
            .ToDictionaryAsync(r => r.WorkDate);
        // 幂等保护（2026-11-06 审计 R3）：这张出差单已经回写过就整单跳过，避免重复置状态/重复给工时
        if (recordsInRange.Values.Any(r => r.ApprovalNote?.Contains(approval.RequestNo) == true))
        {
            logger.LogWarning("出差单 {RequestNo} 之前已经回写过（记录备注已有该单号），本次跳过", approval.RequestNo);
            return;
        }
        var shiftsInRange = await db.ShiftAssignments
            .Include(a => a.ShiftSchedule)
            .Where(a => a.UserId == approval.ApplicantUserId && a.WorkDate >= sd && a.WorkDate <= ed)
            .ToDictionaryAsync(a => a.WorkDate);
        for (var d = sd; d <= ed; d = d.AddDays(1))   // 出差区间内每一天
        {
            // 休息日不算出差：不覆盖原来的休假状态，也不白给一天标准工时和出勤（2026-09-24 用户确认）
            shiftsInRange.TryGetValue(d, out var tripShiftAssign);
            // 例外（2026-10-26 用户确认"出差和加班一样，给申请的工时"）：出差申请的开始和结束在同一天、这天正好是休息日，
            // 不跳过，按申请的起止时间扣饭点算出差工时（和加班同一个算法，半小时向下取整）；跨多天的出差落在周末的那几天仍不算。
            var restDayTrip = IsShiftWeeklyRestDay(d, tripShiftAssign?.ShiftSchedule);
            var sameDayRestTrip = restDayTrip && sd == ed;
            if (restDayTrip && !sameDayRestTrip) continue;

            if (!recordsInRange.TryGetValue(d, out var record))
            {
                record = new AttendanceRecord { UserId = approval.ApplicantUserId, WorkDate = d };
                db.AttendanceRecords.Add(record);
                recordsInRange[d] = record;   // 也放进字典，避免万一日期算重了会重复新建
            }

            // 有排班就用班次自己的标准工时，没排班就用默认标准工时（不用打卡也要按全勤给工时）
            shiftsInRange.TryGetValue(d, out var shiftAssign);
            record.AttendanceStatus  = AttendanceStatus.BusinessTrip;
            record.ActualWorkHours   = sameDayRestTrip
                ? ComputeWorkHours(tripStart, tripEnd, tripGroupId, shiftAssign?.ShiftSchedule.Id)
                : shiftAssign?.ShiftSchedule.StandardWorkHours ?? defaultHours;
            // 迟到/早退分钟数清零，理由同请假分支：不然出差前如果已经有过打卡产生的分钟数，会残留在报表里
            record.LateMinutes       = 0;
            record.EarlyLeaveMinutes = 0;
            // OvertimeHours 不动：出差是否加班无法从审批单推断，不猜——但也不能不管三七二十一直接清零，
            // 万一这天之前已经有另一张加班申请审批通过、累加过加班时长，这里清零会把已批准的加班顶掉。
            // 新建的记录本来就是 0（实体默认值），不用特意再赋一次。
            AppendApprovalNote(record, $"出差审批通过（{approval.RequestNo}）"
                + (string.IsNullOrWhiteSpace(approval.BusinessTripDestination) ? "" : $"，目的地：{approval.BusinessTripDestination}")
                + (sameDayRestTrip ? $"，休息日按申请时间计 {record.ActualWorkHours:0.##} 小时" : ""));
            record.UpdatedAt        = clock.LocalNow();
            touchedMonths.Add((d.Year, d.Month));
        }
    }

    /// <summary>
    /// 管理员手动补卡：最高权限，不受员工"补卡申请"审批流程的任何限制——可以给任意员工、任意日期、
    /// 任意情况下直接补录/修改打卡时间，立即生效，不用走审批。工时重算口径和审批通过后的补卡完全一致
    /// （见 <see cref="RecalcWorkHoursAfterManualPunchAsync"/>），保证走这条路径和走审批路径算出来的工时对得上。
    /// </summary>
    public async Task AdminAdjustPunchAsync(int userId, DateOnly workDate, DateTime? clockIn, DateTime? clockOut, string? remark, string? operatorName)
    {
        // 备注长度校验：ApprovalNote 数据库列上限 200 字，现在改成"追加"而不是覆盖后，同一天反复
        // 手动补卡会不断累加，单次备注控制在 100 字以内才留得出余量给后面可能追加的其它说明
        // （AppendApprovalNote 里还有一道 200 字截断兜底，这里是提前给管理员一个看得懂的提示，
        // 而不是让内容被静默截断）
        if (!string.IsNullOrWhiteSpace(remark) && remark.Trim().Length > 100)
            throw new BusinessException("补卡备注不能超过 100 个字");

        // 打卡时间必须落在"这个考勤日当天或第二天"（跨天班次/加班过零点的下班在第二天）：
        // 选错年月的话（比如日期是 9 月、时间填成 8 月）会算出几百小时的工时，而且没有任何提示
        foreach (var t in new[] { clockIn, clockOut })
        {
            if (t is null) continue;
            var td = DateOnly.FromDateTime(t.Value);
            if (td < workDate || td > workDate.AddDays(1))
                throw new BusinessException($"打卡时间 {t.Value:yyyy-MM-dd HH:mm} 不在考勤日 {workDate:yyyy-MM-dd} 当天或第二天，请检查日期");
            // 补卡是补一次已经真实发生过的打卡，不能补"还没到"的时间点（员工自助补卡/审批回写都是这个口径）——
            // 不挡的话可以给未来任意一天写打卡、结算工时、刷新那个未来月的月度汇总
            if (t.Value > clock.LocalNow())
                throw new BusinessException($"打卡时间 {t.Value:yyyy-MM-dd HH:mm} 还没到，不能补录未来的打卡");
        }
        if (clockIn.HasValue && clockOut.HasValue && clockOut.Value <= clockIn.Value)
            throw new BusinessException("下班时间必须晚于上班时间（夜班下班在第二天，请把日期选到第二天）");

        var record = await db.AttendanceRecords.FirstOrDefaultAsync(r => r.UserId == userId && r.WorkDate == workDate);
        var adjustLog = SnapshotBeforeAdjust(record, userId, workDate,
            clockIn.HasValue && clockOut.HasValue ? "上班+下班" : clockIn.HasValue ? "上班" : "下班", operatorName, remark);
        if (record is null)
        {
            record = new AttendanceRecord { UserId = userId, WorkDate = workDate };
            db.AttendanceRecords.Add(record);
        }

        if (clockIn.HasValue)  record.ClockInTime  = clockIn.Value;
        if (clockOut.HasValue) record.ClockOutTime = clockOut.Value;

        // 高权限补卡同样要写打卡流水：Agent/维护工具也走这个入口，只改记录不写流水的话，
        // "前一天是否已下班"仍然认不出来，次日凌晨的卡还能延长工时（2026-11-25 P2）。
        // 撤回时按 DeviceInfo 的"管理员补卡"前缀删掉这次新增的流水。
        if (clockIn.HasValue && !await db.AttendancePunches.AnyAsync(p =>
                p.UserId == userId && p.PunchType == PunchType.ClockIn && p.PunchTime == clockIn.Value))
        {
            db.AttendancePunches.Add(new AttendancePunch
            {
                UserId = userId, PunchTime = clockIn.Value, PunchType = PunchType.ClockIn, IsValid = true,
                DeviceInfo = $"管理员补卡:{operatorName}", CreatedAt = clock.LocalNow()
            });
        }
        if (clockOut.HasValue && !await db.AttendancePunches.AnyAsync(p =>
                p.UserId == userId && p.PunchType == PunchType.ClockOut && p.PunchTime == clockOut.Value))
        {
            db.AttendancePunches.Add(new AttendancePunch
            {
                UserId = userId, PunchTime = clockOut.Value, PunchType = PunchType.ClockOut, IsValid = true,
                DeviceInfo = $"管理员补卡:{operatorName}", CreatedAt = clock.LocalNow()
            });
        }
        // 备注里带上操作人姓名，留下痕迹，方便"手动补卡"页面下方的操作记录列表追溯是谁改的。
        // 用 AppendApprovalNote 追加而不是直接覆盖——这天如果之前已经有请假/加班/出差审批通过的备注，
        // 手动补卡不该把那条记录抹掉，不然事后没法还原这天到底发生过什么（2026-09-17 代码审查发现）
        var opText = string.IsNullOrWhiteSpace(operatorName) ? "管理员手动补卡" : $"管理员手动补卡（操作人：{operatorName}）";
        AppendApprovalNote(record, string.IsNullOrWhiteSpace(remark) ? opText : $"{opText}：{remark.Trim()}");
        record.UpdatedAt    = clock.LocalNow();

        await RecalcWorkHoursAfterManualPunchAsync(record, userId);
        adjustLog.NewClockIn  = record.ClockInTime;
        adjustLog.NewClockOut = record.ClockOutTime;
        db.PunchAdjustLogs.Add(adjustLog);
        await db.SaveChangesAsync();

        // 同步刷新这个月的月度汇总，道理和审批回写那边一样，不用等人工点"重新生成"
        await RefreshMonthlySummarySafelyAsync(workDate.Year, workDate.Month, userId);
    }

    /// <summary>手动补卡之前，把这天考勤记录的样子存下来（撤回时恢复）。这天原来没有记录就只记"没有记录"。</summary>
    private PunchAdjustLog SnapshotBeforeAdjust(AttendanceRecord? record, int userId, DateOnly workDate, string adjustType, string? operatorName, string? remark) => new()
    {
        UserId = userId, WorkDate = workDate, OperatorName = operatorName, AdjustType = adjustType,
        Remark = string.IsNullOrWhiteSpace(remark) ? null : remark.Trim(),
        RecordExisted = record is not null,
        PrevClockIn = record?.ClockInTime, PrevClockOut = record?.ClockOutTime,
        PrevStatus = record?.AttendanceStatus ?? default,
        PrevActualWorkHours = record?.ActualWorkHours ?? 0,
        PrevLateMinutes = record?.LateMinutes ?? 0, PrevEarlyLeaveMinutes = record?.EarlyLeaveMinutes ?? 0,
        PrevMidCheckResults = record?.MidCheckResults,
        CreatedAt = clock.LocalNow()
    };

    /// <summary>
    /// 撤回一次管理员手动补卡，见 <see cref="IAttendanceService.RevertAdminPunchAdjustAsync"/>。
    /// 只恢复补卡动过的那几项（上下班时间、状态、工时、迟到早退、午间命中、补午间卡新增的那条打卡）；
    /// 加班时长、请假等其它信息不动，备注里保留原有内容并追加一句"已撤回"。
    /// </summary>
    public async Task RevertAdminPunchAdjustAsync(int logId, string? operatorName)
    {
        var log = await db.PunchAdjustLogs.FirstOrDefaultAsync(l => l.Id == logId)
                  ?? throw new BusinessException("找不到这条补卡操作记录");
        if (log.RevertedAt is not null) throw new BusinessException("这次补卡已经撤回过了");
        if (await db.PunchAdjustLogs.AnyAsync(l => l.UserId == log.UserId && l.WorkDate == log.WorkDate && l.RevertedAt == null && l.Id > log.Id))
            throw new BusinessException("这天后面还有更晚的一次补卡，请先撤回更晚的那次");

        var record = await db.AttendanceRecords.FirstOrDefaultAsync(r => r.UserId == log.UserId && r.WorkDate == log.WorkDate)
                     ?? throw new BusinessException("这天的考勤记录已经不存在，没有可撤回的内容");
        if (record.ClockInTime != log.NewClockIn || record.ClockOutTime != log.NewClockOut)
            throw new BusinessException("这天的上班/下班时间在这次补卡之后又被别的操作改过，不能直接撤回，请人工处理");

        if (log.AddedMidCheckTime is { } midTime)
        {
            var added = await db.AttendancePunches.Where(p => p.UserId == log.UserId && p.PunchType == PunchType.MidCheck
                && p.PunchTime == midTime && p.DeviceInfo != null && p.DeviceInfo.StartsWith("管理员补卡")).ToListAsync();
            db.AttendancePunches.RemoveRange(added);
        }

        // 补上班/下班卡时新增的流水也要一起撤回；只删"管理员补卡"前缀的，原来设备/手机的卡不动
        var addedClockPunches = new List<AttendancePunch>();
        if (log.AdjustType.Contains("上班") && log.NewClockIn is { } addedIn)
        {
            addedClockPunches.AddRange(await db.AttendancePunches.Where(p => p.UserId == log.UserId
                && p.PunchType == PunchType.ClockIn && p.PunchTime == addedIn
                && p.DeviceInfo != null && p.DeviceInfo.StartsWith("管理员补卡")).ToListAsync());
        }
        if (log.AdjustType.Contains("下班") && log.NewClockOut is { } addedOut)
        {
            addedClockPunches.AddRange(await db.AttendancePunches.Where(p => p.UserId == log.UserId
                && p.PunchType == PunchType.ClockOut && p.PunchTime == addedOut
                && p.DeviceInfo != null && p.DeviceInfo.StartsWith("管理员补卡")).ToListAsync());
        }
        db.AttendancePunches.RemoveRange(addedClockPunches);

        var opText = string.IsNullOrWhiteSpace(operatorName) ? "管理员" : operatorName;
        var deleteRecord = !log.RecordExisted && record.OvertimeHours == 0 && record.LeaveHours == 0;
        if (deleteRecord)
        {
            db.AttendanceRecords.Remove(record);   // 这天的记录就是这次补卡建出来的，撤回就是删掉
        }
        else
        {
            // 补卡之后这天如果才批了请假/出差/节假日，状态、工时、迟到早退是审批流程定的，不能被补卡前存的旧值换掉；
            // 但如果这类状态在补卡之前就有了（补卡前的状态已经是请假等），现在的工时是补卡算出来的，要恢复成补卡前的值
            static bool IsApprovalState(AttendanceStatus s) => s is AttendanceStatus.OnLeave or AttendanceStatus.Holiday or AttendanceStatus.BusinessTrip;
            var approvalAddedAfter = IsApprovalState(record.AttendanceStatus) && !(log.RecordExisted && IsApprovalState(log.PrevStatus));
            record.ClockInTime  = log.PrevClockIn;
            record.ClockOutTime = log.PrevClockOut;
            if (!IsApprovalState(record.AttendanceStatus))
                record.AttendanceStatus = log.RecordExisted ? log.PrevStatus : AttendanceStatus.NotPunched;
            if (!approvalAddedAfter)
            {
                record.ActualWorkHours    = log.PrevActualWorkHours;
                record.LateMinutes        = log.PrevLateMinutes;
                record.EarlyLeaveMinutes  = log.PrevEarlyLeaveMinutes;
            }
        }

        // 删掉补的午间卡、恢复上下班时间、标记"已撤回"一次落库，保证这几件事要么都做、要么都不做；
        // 下面的重算要读到删除之后的打卡，所以必须先落库
        log.RevertedAt = clock.LocalNow();
        log.RevertedBy = operatorName;
        await db.SaveChangesAsync();

        if (!deleteRecord)
        {
            // 补卡之后午间卡可能被别的途径（比如考勤机补传）改动过，这里不能把补卡前存的旧值整套写回去：
            // 午间命中按现在所有打卡重新读，上下班卡都在的话工时/状态也按现在的打卡重新算（2026-10-16 复审）
            var shift = (await GetShiftAssignmentAsync(log.UserId, log.WorkDate))?.ShiftSchedule;
            record.MidCheckResults = (await LoadMidCheckResultsAsync(log.UserId, log.WorkDate, shift))?.FormatMidCheckResults();
            await RecalcWorkHoursAfterManualPunchAsync(record, log.UserId);
            AppendApprovalNote(record, $"管理员手动补卡已撤回（{log.AdjustType}卡，原操作人：{log.OperatorName}，撤回：{opText}）");
            record.UpdatedAt = clock.LocalNow();
            await db.SaveChangesAsync();
        }
        await RefreshMonthlySummarySafelyAsync(log.WorkDate.Year, log.WorkDate.Month, log.UserId);
    }

    /// <summary>
    /// 管理员帮员工补一次卡（上班 / 下班 / 午间）：和员工自己提交"补卡申请"经审批通过后的效果一致，用同一套规则
    /// （<see cref="PunchReplenishmentRules"/>）——上班卡要比现有的更早、下班卡要比现有的更晚、午间卡只新增一条午间打卡
    /// 且必须落在还没命中的窗口里，位置上不能越过前一天的下班卡/下一个上班；区别只是不用审批、立即生效。
    /// 不满足就抛 <see cref="BusinessException"/> 写明原因。管理员确实要改掉已有的上班/下班时间时勾"强制覆盖"
    /// （<paramref name="allowOverwrite"/>）：只跳过"更早/更晚"这一条，其余检查照旧。
    /// 备注里写明操作人和补的是哪种卡，页面下方的操作记录靠它追溯。
    /// </summary>
    public async Task AdminReplenishPunchAsync(int userId, DateOnly workDate, PunchType type, DateTime punchAt, bool allowOverwrite, string? remark, string? operatorName)
    {
        if (!string.IsNullOrWhiteSpace(remark) && remark.Trim().Length > 100)
            throw new BusinessException("补卡备注不能超过 100 个字");
        var td = DateOnly.FromDateTime(punchAt);
        if (td < workDate || td > workDate.AddDays(1))
            throw new BusinessException($"打卡时间 {punchAt:yyyy-MM-dd HH:mm} 不在考勤日 {workDate:yyyy-MM-dd} 当天或第二天，请检查日期");
        if (punchAt > clock.LocalNow())
            throw new BusinessException($"打卡时间 {punchAt:yyyy-MM-dd HH:mm} 还没到，不能补录未来的打卡");

        var ctx = await PunchReplenishmentRules.LoadAsync(db, userId, workDate);
        // 管理员"强制覆盖"只对上班/下班卡有意义
        var problem = PunchReplenishmentRules.FindProblem(type, workDate, punchAt, ctx, allowOverwrite && type != PunchType.MidCheck);
        if (problem is not null) throw new BusinessException(problem);

        var record = await db.AttendanceRecords.FirstOrDefaultAsync(r => r.UserId == userId && r.WorkDate == workDate);
        var typeText = PunchReplenishmentRules.TypeText(type);
        var adjustLog = SnapshotBeforeAdjust(record, userId, workDate, typeText, operatorName, remark);
        var opText = string.IsNullOrWhiteSpace(operatorName) ? "管理员手动补卡" : $"管理员手动补卡（操作人：{operatorName}）";
        var note = $"{opText}：补{typeText}卡 {punchAt:HH:mm}" + (string.IsNullOrWhiteSpace(remark) ? "" : $"，{remark.Trim()}");

        if (type == PunchType.MidCheck)
        {
            if (record is null) throw new BusinessException("这天没有考勤记录，请先补上班卡");   // 规则已保证有上班卡，这里只是防御
            if (!await db.AttendancePunches.AnyAsync(p => p.UserId == userId && p.PunchType == PunchType.MidCheck && p.PunchTime == punchAt))
                db.AttendancePunches.Add(new AttendancePunch
                {
                    UserId = userId, PunchTime = punchAt, PunchType = PunchType.MidCheck, IsValid = true,
                    DeviceInfo = $"管理员补卡:{operatorName}", CreatedAt = clock.LocalNow()
                });
            adjustLog.AddedMidCheckTime = punchAt;
            adjustLog.NewClockIn = record.ClockInTime; adjustLog.NewClockOut = record.ClockOutTime;   // 补午间卡不动上下班时间
            db.PunchAdjustLogs.Add(adjustLog);   // 操作记录和新打卡必须一起落库，否则中途出错会留下撤回不掉的午间卡
            await db.SaveChangesAsync();   // 先落库，下面重算午间命中要读到这条新打卡
            AppendApprovalNote(record, note);
            record.UpdatedAt = clock.LocalNow();
            record.MidCheckResults = (await LoadMidCheckResultsAsync(userId, workDate, ctx.Shift))?.FormatMidCheckResults();
        }
        else
        {
            if (record is null)
            {
                record = new AttendanceRecord { UserId = userId, WorkDate = workDate };
                db.AttendanceRecords.Add(record);
            }
            if (type == PunchType.ClockIn) record.ClockInTime = punchAt;
            else                           record.ClockOutTime = punchAt;

            // 与审批补卡一样，补出来的上下班卡要留一条打卡流水；撤回时按下面的 DeviceInfo 前缀删掉。
            if (!await db.AttendancePunches.AnyAsync(p => p.UserId == userId && p.PunchType == type && p.PunchTime == punchAt))
            {
                db.AttendancePunches.Add(new AttendancePunch
                {
                    UserId = userId, PunchTime = punchAt, PunchType = type, IsValid = true,
                    DeviceInfo = $"管理员补卡:{operatorName}", CreatedAt = clock.LocalNow()
                });
            }
            AppendApprovalNote(record, note);
            record.UpdatedAt = clock.LocalNow();
        }

        await RecalcWorkHoursAfterManualPunchAsync(record, userId);
        adjustLog.NewClockIn  = record.ClockInTime;
        adjustLog.NewClockOut = record.ClockOutTime;
        if (type != PunchType.MidCheck) db.PunchAdjustLogs.Add(adjustLog);   // 午间卡的操作记录前面已经和新打卡一起存了
        await db.SaveChangesAsync();
        await RefreshMonthlySummarySafelyAsync(workDate.Year, workDate.Month, userId);
    }

    /// <summary>补卡/撤回/审批回写落库之后顺手刷新月度汇总。打卡数据这时已经提交，汇总刷新失败不能让调用方以为"补卡失败"
    /// （管理员会重复补、审批人会重复点）：只记日志，汇总是幂等的，后台任务/下次重新生成会补上（2026-10-16 复审）。</summary>
    private async Task RefreshMonthlySummarySafelyAsync(int year, int month, int userId)
    {
        try { await GenerateMonthlySummaryAsync(year, month, [userId]); }
        catch (Exception ex) { logger.LogError(ex, "考勤数据已保存，但刷新 {Year}-{Month} 月度汇总失败，UserId={UserId}", year, month, userId); }
    }

    // ── 私有计算方法（下面这些只在本服务内部使用）─────────────────────────────────

    /// <summary>
    /// 补卡后（不管是审批通过回写，还是管理员手动补卡）重算当天实际工时，并解除"旷工/未打卡"状态
    /// （否则人有全天工时却仍被记旷工，工资和出勤对不上）。上下班两次卡都有且下班晚于上班才会重算；
    /// 加班不再从打卡时间估算，只认「加班申请」审批通过后累加的时长，这里不动 OvertimeHours。
    /// </summary>
    /// <summary>上下班卡都有、但下班时间早于或等于上班时间（时间倒挂，通常是手动补卡填反了，或者
    /// 设备/客户端时钟异常）时用来提醒的说明文字——这种记录不满足"两个 null 判断"，之前会被当天
    /// 补卡后的三处工时结算逻辑直接跳过，工时永远停在占位值 0，且不出现在任何异常统计里，管理员
    /// 完全看不出这天有问题（2026-09-21 代码审查发现）。这里不猜"最终有效时间"去强行重算，只是
    /// 把异常显式记进 ApprovalNote，让管理员能看到、去人工核实；用 Contains 判重，避免同一条记录
    /// 每次触发结算都重复追加同一句话。</summary>
    internal const string ClockTimeInvertedNote = "打卡时间异常（下班时间早于或等于上班时间），工时未结算，需人工核实";

    private async Task RecalcWorkHoursAfterManualPunchAsync(AttendanceRecord record, int userId)
    {
        if (record.ClockInTime.HasValue && record.ClockOutTime is { } coRaw && coRaw <= record.ClockInTime.Value
            && (record.ApprovalNote is null || !record.ApprovalNote.Contains(ClockTimeInvertedNote)))
        {
            AppendApprovalNote(record, ClockTimeInvertedNote);
        }
        // 只补了一边卡（上班或下班）：人确实到过岗，不能继续挂"旷工"——不然月度汇总会把这天既记 1 天旷工、
        // 又记 1 天出勤（出勤只看有没有上班卡）。跟后台任务对"只有下班卡"的处理同一口径：改成"未打卡（缺卡）"。
        if (record.AttendanceStatus == AttendanceStatus.Absent
            && (record.ClockInTime.HasValue ^ record.ClockOutTime.HasValue))
            record.AttendanceStatus = AttendanceStatus.NotPunched;
        if (record.ClockInTime is not { } ci || record.ClockOutTime is not { } co || co <= ci) return;

        var applicant   = await db.Users.FindAsync(userId);
        var shiftAssign = await GetShiftAssignmentAsync(userId, record.WorkDate);
        var shift       = shiftAssign?.ShiftSchedule;

        // 出差/节假日这两个状态当天的工时/迟到/早退都已经由审批流程/定时任务定好了，不能被这次补卡
        // 顺手重算覆盖掉。请假不再整天排除在外：半天假当天如果还有真实打卡，按标准工时封顶结算，
        // 迟到/早退分钟数也照算——只有"状态本身"不能被打卡结果改回正常/迟到/早退，这天终归还是
        // "请假"（2026-09-17 支持半天请假，两道保护拆成两个变量分别控制）。
        var blocksWorkHours       = record.AttendanceStatus is AttendanceStatus.Holiday or AttendanceStatus.BusinessTrip;
        var blocksStatusOverwrite = record.AttendanceStatus is
            AttendanceStatus.OnLeave or AttendanceStatus.Holiday or AttendanceStatus.BusinessTrip;

        // ★ 顺序很重要（2026-11-16 修正）：先按补卡后的新时间重算迟到/早退和状态，再算工时。
        //   因为算工时时"迟到满 4 小时按半天旷工封顶"读的是记录上的状态/迟到分钟——
        //   若先算工时、后更新迟到分钟，补卡把上班时间改早、迟到改小之后，仍会沿用补卡前的旧迟到分钟
        //   继续封顶成半天（4 小时），"按半天旷工计"的备注也清不掉。
        //   实际案例：雷得莹/葛庆腾 11-09、张浩琳/于卓民 11-11（补卡通过后工时仍停在 4 小时）。
        var isRestDay      = IsNonCompRestDay(record.WorkDate, shift);
        var clockInStatus  = CalcClockInStatus(record.WorkDate, ci, shift, isRestDay, out var lateMin);
        var clockOutStatus = CalcClockOutStatus(record.WorkDate, co, shift, isRestDay, out var earlyMin);
        var isHourly       = IsHourlyOn(await LoadHourlyGroupStartsAsync(), applicant?.AttendanceGroupId, record.WorkDate);
        if (!blocksWorkHours)
        {
            record.LateMinutes       = lateMin;
            record.EarlyLeaveMinutes = earlyMin;
        }
        if (!blocksStatusOverwrite)
        {
            record.AttendanceStatus  = clockInStatus == AttendanceStatus.Late   ? AttendanceStatus.Late
                                      : clockOutStatus == AttendanceStatus.EarlyLeave ? AttendanceStatus.EarlyLeave
                                      : AttendanceStatus.Normal;
            // 计时工没有早退（迟到照常判）：跟远程打卡、考勤机同步一样归一化，不然补卡/请假/转班重算后会被判成早退
            if (isHourly)
                NormalizeHourlyRecord(record);
        }

        // 工时口径和本地打卡一致：早到晚走都不多算钱，班次配了午间必打卡窗口、当天又没有打卡落在窗口内，只算下午；
        // 休息日没有批准的加班申请也不算工时（跟本地打卡同一套规则，见 ComputeDailyWorkHoursAsync）
        if (!blocksWorkHours)
        {
            var computedHours = await ComputeDailyWorkHoursAsync(record, record.WorkDate, ci, co, shift, applicant?.AttendanceGroupId);
            record.ActualWorkHours = await CapWorkHoursForLeaveAsync(record, computedHours, shift, applicant?.AttendanceGroupId);
            // 新的迟到分钟已经够不上"半天旷工"时，把以前留下的半天备注清掉，避免备注与实际工时对不上
            if (!IsHalfDayAbsentByLate(record, record.WorkDate, shift, hourly: isHourly))
                RemoveHalfDayAbsentNote(record);
        }
    }

    /// <summary>清掉记录里"按半天旷工计……"这条旧备注（补卡把迟到改小、不再按半天旷工算时用）。</summary>
    private static void RemoveHalfDayAbsentNote(AttendanceRecord record)
    {
        if (record.ApprovalNote?.Contains(AttendanceService.HalfDayAbsentNoteMarker) != true) return;
        var kept = record.ApprovalNote
            .Split('；', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.Contains(AttendanceService.HalfDayAbsentNoteMarker));
        record.ApprovalNote = string.Join("；", kept);
    }
}

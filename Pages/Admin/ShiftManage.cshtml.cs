using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using AttendanceSystem.Data;
using AttendanceSystem.Helpers;
using AttendanceSystem.Middlewares;
using AttendanceSystem.Models.Entities;
using AttendanceSystem.Models.Enums;
using AttendanceSystem.Services.Implementations;
using AttendanceSystem.Services.Interfaces;

namespace AttendanceSystem.Pages.Admin;

/// <summary>
/// 班次与排班管理页：
/// ● 支持「多选考勤组」→ 合并这些组的成员；
/// ● 可在合并名单里「跨组勾选」部分人，一起排到同一个班次+日期区间（工作调动/混排）。
/// 分公司管理员只能选自己范围内的考勤组。
/// </summary>
[Authorize(Policy = "ManagePolicy")]
public class ShiftManageModel(AttendanceDbContext db, IDeptScopeService deptScopeService, IAttendanceService attendanceService, ILogger<ShiftManageModel> logger) : PageModel
{
    public List<AttendanceGroup> Groups           { get; set; } = [];   // 所有考勤组（多选用）
    public List<int>             SelectedGroupIds  { get; set; } = [];   // 当前选中的考勤组
    public List<ShiftSchedule>   Shifts            { get; set; } = [];   // 选中组的班次
    public List<MemberRow>       Members           { get; set; } = [];   // 选中组的合并成员（跨组）
    public List<AssignmentRow>   Assignments       { get; set; } = [];

    public DateOnly ViewStart { get; set; }
    public DateOnly ViewEnd   { get; set; }

    /// <summary>合并成员的一行：某人属于哪个组、哪个部门（部门用于批量排班时按部门筛选，一个考勤组可能横跨多个部门）。</summary>
    public record MemberRow(int UserId, string RealName, string EmployeeNo, int GroupId, string GroupName, string? DeptName);

    /// <summary>一行排班展示：某天某班次有哪些人。按班次编号分行（不再只按名称合并，两个考勤组各有一个叫"白班"的班次时不会被混在一起）；
    /// ShiftGroupName = 班次所属的考勤组；Foreign = 其中"自己的考勤组 ≠ 班次所属考勤组"的人（被排在别的组的班次上，页面上标红）。</summary>
    public record AssignmentRow(DateOnly WorkDate, string ShiftName, string Color, List<string> People, string ShiftGroupName, List<(string Name, string OwnGroup)> Foreign)
    {
        public bool IsForeign(string name) => Foreign.Any(f => f.Name == name);
        public string WeekText => Helpers.WeekdayText.Zh(WorkDate);
    }

    [TempData] public string? SuccessMessage { get; set; }
    [TempData] public string? ErrorMessage   { get; set; }

    // ── 班次表单字段 ──
    [BindProperty] public int     ShiftId    { get; set; }
    [BindProperty] public int     GroupId    { get; set; }   // 班次归属的考勤组
    [BindProperty] public string  ShiftName  { get; set; } = "";
    [BindProperty] public string  WorkStart  { get; set; } = "09:00";
    [BindProperty] public string  WorkEnd    { get; set; } = "18:00";
    [BindProperty] public int     LateTol    { get; set; } = 5;
    [BindProperty] public int     EarlyTol   { get; set; } = 5;
    [BindProperty] public int     EarliestIn { get; set; } = 60;
    [BindProperty] public int     OtThresh   { get; set; } = 30;
    [BindProperty] public bool    CrossDay   { get; set; }
    [BindProperty] public decimal StdHours   { get; set; } = 8;
    [BindProperty] public string  ShiftColor { get; set; } = "#1890ff";
    [BindProperty] public bool    RecalcHistory { get; set; }     // 修改班次时，同时重算该班次的历史工时
    [BindProperty] public string? RecalcFrom    { get; set; }     // 从哪天起重算
    /// <summary>每周休息日（勾选的星期几，0=周日...6=周六）</summary>
    [BindProperty] public List<int> RestDays { get; set; } = [];

    /// <summary>班中必打卡窗口表单一行输入（开始/结束时间字符串）。</summary>
    public class MidCheckWindowInput
    {
        public string? Start { get; set; }
        public string? End   { get; set; }
    }

    /// <summary>
    /// 班中必打卡窗口列表（可以配多段，比如上午茶歇 + 午休各一段；两个都留空的行会被跳过）：
    /// 不同班次时间段不一样，需要管理员按各班次的实际上下班时间自己设置
    /// （比如 8-18 点的班配 12-13 点；下午班/晚班配对应中段的时间）。
    /// </summary>
    [BindProperty] public List<MidCheckWindowInput> MidCheckWindowInputs { get; set; } = [];

    // ── 排班表单字段 ──
    [BindProperty] public int       AssignShiftId { get; set; }        // 排哪个班次
    [BindProperty] public string    AssignStart   { get; set; } = "";  // 起始日期
    [BindProperty] public string    AssignEnd     { get; set; } = "";  // 结束日期
    [BindProperty] public List<int> AssignUserIds { get; set; } = [];  // 勾选的员工（可跨组）
    [BindProperty] public bool      AssignAll     { get; set; }        // 是否所选组全部成员
    [BindProperty] public bool      AllowOverwritePast { get; set; }   // 是否允许覆盖"今天之前"已有的排班（默认不允许）
    [BindProperty] public bool      ForceSameDay { get; set; }         // 当天已有旧班次打卡时，管理员二次确认后强制覆盖
    public const int RestShiftId = -1;   // 批量排班选择"休息（取消当天排班）"

    /// <summary>对账加班的人天上限：排班保存后同步对账已批准加班单，人 × 天太多会拖慢请求，超过就不自动对账。</summary>
    private const int MaxReconcilePersonDays = 3000;

    /// <summary>
    /// 批量排班遇到"今天之前、已经排过别的班次"的日期要不要跳过：过去的排班已经被打卡/工时/加班按当时的班次算过，
    /// 悄悄改掉会让历史工时按新班次的规则重新解释（2026-10-21：夜班排给两个人时覆盖了他们 9/26–10/20 的白班，
    /// 历史工时被按夜班规则算，对不上实际打卡）。默认跳过，管理员勾选"允许覆盖过去的排班"才改。
    /// </summary>
    public static bool ShouldSkipPastOverwrite(DateOnly day, DateOnly today, int existingShiftId, int newShiftId, bool allowPast) =>
        day < today && existingShiftId != newShiftId && !allowPast;

    /// <summary>选中的考勤组上下文（随各表单回传，提交后仍保持在同一批组）。</summary>
    [BindProperty] public List<int> CtxGroupIds { get; set; } = [];

    /// <summary>打开页面：加载考勤组、选中组的班次/合并成员/排班记录。</summary>
    public async Task OnGetAsync(int[]? groupIds = null, string? viewStart = null, string? viewEnd = null)
    {
        var cu = HttpContext.GetRequiredUser();
        var visibleIds = await deptScopeService.GetVisibleDeptIdsAsync(cu);

        var allGroups = await db.AttendanceGroups.Include(g => g.Departments)
            .Where(g => g.IsActive).OrderBy(g => g.GroupName).ToListAsync();
        Groups = visibleIds is null
            ? allGroups
            : allGroups.Where(g => g.Departments.Count == 0 || g.Departments.Any(d => visibleIds.Contains(d.Id))).ToList();
        var groupIdWhitelist = Groups.Select(g => g.Id).ToHashSet();

        SelectedGroupIds = (groupIds is { Length: > 0 })
            ? groupIds.Where(id => id > 0 && groupIdWhitelist.Contains(id)).Distinct().ToList()
            : (Groups.FirstOrDefault() is { } fg ? [fg.Id] : []);

        var today = DateOnly.FromDateTime(DateTime.Today);
        ViewStart = DateOnly.TryParse(viewStart, out var vs) ? vs : today;
        ViewEnd   = DateOnly.TryParse(viewEnd,   out var ve) ? ve : today.AddDays(30);
        if (ViewEnd < ViewStart) ViewEnd = ViewStart;

        if (SelectedGroupIds.Count == 0) return;

        // 选中组的班次（带组名，供排班下拉和班次列表显示）
        Shifts = await db.ShiftSchedules
            .Include(s => s.AttendanceGroup)
            .Where(s => SelectedGroupIds.Contains(s.AttendanceGroupId) && s.IsActive)
            .OrderBy(s => s.AttendanceGroup.GroupName).ThenBy(s => s.ShiftName)
            .ToListAsync();

        // 选中组的合并成员（跨组）；带上部门名，方便批量排班时按部门筛选。
        // 上面第 99 行"能不能选中这个组"用的是 Any（组只要沾一个自己范围内的部门就算可见，因为那是
        // "共用配置可见"的口径）——但选中的组可能是跨公司共用的，这里如果不再按成员自己的部门收窄，
        // 受限管理员就能看到共用组里别的分公司员工的姓名/工号/部门/排班，是一条真实的越权读取
        // （2026-09-17 代码审查发现）
        Members = await db.Users
            .Include(u => u.AttendanceGroup)
            .Include(u => u.Department)
            .NeedingAttendance()   // 免考勤的正式工不用排班，不在排班表里显示（也就不会被算成"漏排班"）
            .Where(u => u.IsActive && u.AttendanceGroupId != null && SelectedGroupIds.Contains(u.AttendanceGroupId.Value)
                     && (visibleIds == null || (u.DepartmentId != null && visibleIds.Contains(u.DepartmentId.Value))))
            .OrderBy(u => u.AttendanceGroup!.GroupName).ThenBy(u => u.RealName)
            .Select(u => new MemberRow(u.Id, u.RealName, u.EmployeeNo, u.AttendanceGroupId!.Value, u.AttendanceGroup!.GroupName, u.Department != null ? u.Department.DeptName : null))
            .ToListAsync();

        // 展示窗口内的排班记录（选中组成员的），按「日期 + 班次」聚合——同上，跟 Members 用同一道
        // 部门范围过滤，不然共用组里别的分公司员工的排班也会被聚合进这张表里显示出来
        var rows = await db.ShiftAssignments
            .Where(a => a.WorkDate >= ViewStart && a.WorkDate <= ViewEnd
                     && a.User.IsActive && a.User.Role == AttendanceSystem.Models.Enums.UserRole.Employee && !a.User.IsAttendanceExempt
                     && a.User.AttendanceGroupId != null
                     && SelectedGroupIds.Contains(a.User.AttendanceGroupId.Value)
                     && (visibleIds == null || (a.User.DepartmentId != null && visibleIds.Contains(a.User.DepartmentId.Value))))
            .Select(a => new
            {
                a.WorkDate, a.ShiftScheduleId, a.ShiftSchedule.ShiftName, a.ShiftSchedule.Color, a.User.RealName,
                ShiftGroupId = a.ShiftSchedule.AttendanceGroupId, ShiftGroupName = a.ShiftSchedule.AttendanceGroup.GroupName,
                OwnGroupId = a.User.AttendanceGroupId, OwnGroupName = a.User.AttendanceGroup!.GroupName
            })
            .ToListAsync();

        Assignments = rows
            .GroupBy(r => new { r.WorkDate, r.ShiftScheduleId, r.ShiftName, r.Color, r.ShiftGroupName })
            .OrderBy(g => g.Key.WorkDate).ThenBy(g => g.Key.ShiftName).ThenBy(g => g.Key.ShiftGroupName)
            .Select(g => new AssignmentRow(g.Key.WorkDate, g.Key.ShiftName, g.Key.Color,
                g.Select(x => x.RealName).OrderBy(n => n).ToList(), g.Key.ShiftGroupName,
                g.Where(x => x.OwnGroupId != x.ShiftGroupId).Select(x => (x.RealName, x.OwnGroupName)).ToList()))
            .ToList();
    }

    /// <summary>
    /// 导出"排班记录"：所选组每个人在所选日期区间里，每天排的是哪个班次，没排班就留空并计入
    /// "漏排班天数"（方便一眼看出有没有人漏排）。休息日/法定节假日（非调班补班）不算漏排——
    /// 这两种"该不该算漏排"的判断口径跟 <see cref="AttendanceService.GenerateTemplateReportAsync"/>
    /// 里"没排班时按全局周末兜底"的逻辑保持一致：没有排班就不知道这个人具体哪天该休，
    /// 只能退一步按公司通用的"周六周日"来判断，不是真的按每个人的班次休息日精确算。
    /// （假期表 Holiday 目前没有任何页面在维护、里面没有数据，系统别处也不读它，所以这里不看假期：
    /// 国庆这类法定假期里没排班的格子会标成漏排，导出后请自行忽略；以后要用假期表，需要先做维护页面。）
    /// </summary>
    public async Task<IActionResult> OnGetExportAsync(int[]? groupIds, string? viewStart, string? viewEnd)
    {
        var cu = HttpContext.GetRequiredUser();
        var requested = (groupIds is { Length: > 0 }) ? groupIds.Where(id => id > 0).Distinct().ToList() : [];
        var selectedGroupIds = new List<int>();
        foreach (var gid in requested)
            if (await IsGroupInScopeAsync(cu, gid)) selectedGroupIds.Add(gid);
        if (selectedGroupIds.Count == 0) { ErrorMessage = "请先勾选至少一个考勤组"; return RedirectToSelf(viewStart, viewEnd, selectedGroupIds); }

        var today = DateOnly.FromDateTime(DateTime.Today);
        var start = DateOnly.TryParse(viewStart, out var vs) ? vs : today;
        var end   = DateOnly.TryParse(viewEnd,   out var ve) ? ve : today.AddDays(30);
        if (end < start) end = start;
        if (end.DayNumber - start.DayNumber > 366) { ErrorMessage = "导出的日期范围不能超过 366 天"; return RedirectToSelf(viewStart, viewEnd, selectedGroupIds); }

        var dates = new List<DateOnly>();
        for (var d = start; d <= end; d = d.AddDays(1)) dates.Add(d);

        // 跟 OnGetAsync 页面显示那边同一道过滤——IsGroupInScopeAsync 只是"能不能选这个组"的
        // Any 语义（组没关联部门/沾一个自己范围内的部门就算数），选中的组可能是跨分公司共用的，
        // 这里如果不按成员自己的部门再收窄，导出的 Excel 里会带上别的分公司员工的姓名/工号/排班
        // （2026-09-17 复审发现，此前只修了页面显示，漏了导出这条路径）
        var visibleIds = await deptScopeService.GetVisibleDeptIdsAsync(cu);
        var members = await db.Users
            .Include(u => u.AttendanceGroup)
            .Include(u => u.Department)
            .NeedingAttendance()   // 免考勤的正式工不进排班导出
            .Where(u => u.IsActive && u.AttendanceGroupId != null && selectedGroupIds.Contains(u.AttendanceGroupId.Value)
                     && (visibleIds == null || (u.DepartmentId != null && visibleIds.Contains(u.DepartmentId.Value))))
            .OrderBy(u => u.AttendanceGroup!.GroupName).ThenBy(u => u.RealName)
            .ToListAsync();
        if (members.Count == 0) { ErrorMessage = "所选考勤组内没有在职员工"; return RedirectToSelf(viewStart, viewEnd, selectedGroupIds); }

        var userIds = members.Select(u => u.Id).ToList();
        var assignByUser = (await db.ShiftAssignments
                .Include(a => a.ShiftSchedule)
                .Where(a => userIds.Contains(a.UserId) && a.WorkDate >= start && a.WorkDate <= end)
                .ToListAsync())
            .GroupBy(a => a.UserId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(a => a.WorkDate));

        var rows = new List<(string RealName, string EmployeeNo, string GroupName, string? DeptName, List<string?> DailyShiftName, List<bool> DailyMissing, int MissingCount)>();
        foreach (var user in members)
        {
            var assignByDate = assignByUser.GetValueOrDefault(user.Id) ?? new Dictionary<DateOnly, ShiftAssignment>();

            var dailyShiftName = new List<string?>();
            var dailyMissing   = new List<bool>();
            var missingCount = 0;
            foreach (var date in dates)
            {
                if (user.HireDate is { } hireDate && date < hireDate)
                {
                    dailyShiftName.Add(null);   // 还没入职，不算漏排
                    dailyMissing.Add(false);
                    continue;
                }
                if (assignByDate.TryGetValue(date, out var assign))
                {
                    dailyShiftName.Add(assign.ShiftSchedule.ShiftName);
                    dailyMissing.Add(false);
                    continue;
                }

                var isWeekendOff = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

                dailyShiftName.Add(null);
                if (isWeekendOff)
                {
                    dailyMissing.Add(false);   // 周末，不算漏排
                }
                else
                {
                    dailyMissing.Add(true);    // 正常工作日却没排班 → 漏排，格子会标红
                    missingCount++;
                }
            }

            rows.Add((user.RealName, user.EmployeeNo, user.AttendanceGroup!.GroupName,
                user.Department?.DeptName, dailyShiftName, dailyMissing, missingCount));
        }

        var bytes = ExcelExportHelper.ExportShiftAssignments(dates, rows);
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"排班记录_{start:yyyyMMdd}-{end:yyyyMMdd}.xlsx");
    }

    /// <summary>保存班次（新增/修改）。班次归属所选的某个考勤组。</summary>
    public async Task<IActionResult> OnPostSaveShiftAsync()
    {
        try
        {
            await EnsureShiftWritableAsync();
            int? recalcShiftId = null;
            var (ws, we, midCheckWindowsCsv) = ValidateShiftForm();

            // 把勾选的星期几（0=周日...6=周六）拼成逗号分隔的字符串存起来
            var restDaysCsv = string.Join(",", RestDays.Where(d => d is >= 0 and <= 6).Distinct().OrderBy(d => d));

            if (ShiftId == 0)   // 新增
            {
                db.ShiftSchedules.Add(new ShiftSchedule
                {
                    AttendanceGroupId          = GroupId,
                    ShiftName                  = ShiftName.Trim(),
                    WorkStartTime              = ws,
                    WorkEndTime                = we,
                    LateToleranceMinutes       = LateTol,
                    EarlyLeaveToleranceMinutes = EarlyTol,
                    EarliestClockInMinutes     = EarliestIn,
                    OvertimeThresholdMinutes   = OtThresh,
                    IsCrossDay                 = CrossDay,
                    StandardWorkHours          = StdHours,
                    Color                      = ShiftColor,
                    RestDaysOfWeek             = restDaysCsv,
                    MidCheckWindows            = midCheckWindowsCsv,
                    IsActive                   = true,
                    CreatedAt                  = DateTime.Now,
                    UpdatedAt                  = DateTime.Now
                });
                SuccessMessage = $"班次「{ShiftName}」已添加";
            }
            else   // 修改
            {
                var s = await db.ShiftSchedules.FindAsync(ShiftId);
                if (s is not null)
                {
                    s.AttendanceGroupId          = GroupId;
                    s.ShiftName                  = ShiftName.Trim();
                    s.WorkStartTime              = ws;
                    s.WorkEndTime                = we;
                    s.LateToleranceMinutes       = LateTol;
                    s.EarlyLeaveToleranceMinutes = EarlyTol;
                    s.EarliestClockInMinutes     = EarliestIn;
                    s.OvertimeThresholdMinutes   = OtThresh;
                    s.IsCrossDay                 = CrossDay;
                    s.StandardWorkHours          = StdHours;
                    s.Color                      = ShiftColor;
                    s.RestDaysOfWeek             = restDaysCsv;
                    s.MidCheckWindows            = midCheckWindowsCsv;
                    s.UpdatedAt                  = DateTime.Now;
                    SuccessMessage = $"班次「{ShiftName}」已更新";
                    recalcShiftId = s.Id;
                }
                else
                {
                    ErrorMessage = "更新失败：找不到该班次";
                }
            }
            await db.SaveChangesAsync();

            // 改班次不会回头动历史记录；管理员勾了"同时重算历史工时"才重算（班次已经保存成功，重算失败不影响保存）
            if (recalcShiftId.HasValue && RecalcHistory)
            {
                if (!DateOnly.TryParse(RecalcFrom, out var recalcFrom))
                    SuccessMessage += "；没有填重算起始日期，历史工时没有重算";
                else
                {
                    var (checkedCount, hoursChanged) = await attendanceService.RecalcShiftHistoryAsync(recalcShiftId.Value, recalcFrom);
                    SuccessMessage += $"；已重算 {recalcFrom:MM/dd} 起的历史工时：检查 {checkedCount} 条，其中 {hoursChanged} 条工时有变化";
                }
            }
        }
        // 这个方法里前面一大段校验用的都是 throw new Exception("中文提示")（不是 InvalidOperationException），
        // 所以不能像别的页面那样按异常类型拆分；这里改成只单独拦截 DbUpdateException（真正的数据库层面
        // 报错，可能带字段名/约束名等技术细节），其余（本方法自己抛出的校验提示）维持原样把 ex.Message 给用户看。
        catch (Exception ex) when (ex is DbUpdateException or MySqlConnector.MySqlException)   // ExecuteDeleteAsync 失败抛的是 MySqlException，不是 DbUpdateException
        {
            logger.LogError(ex, "保存班次失败");
            ErrorMessage = "保存失败，请稍后重试";
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }

        return RedirectToSelf();
    }

    /// <summary>保存班次前的权限检查：必须选了考勤组，且该组（以及要编辑的原班次所在的组）在当前登录者可写的范围内。</summary>
    private async Task EnsureShiftWritableAsync()
    {
        if (GroupId == 0) throw new Exception("请选择该班次所属的考勤组");
        var cu = HttpContext.GetRequiredUser();
        if (!await IsGroupWritableAsync(cu, GroupId))
            throw new Exception("无权在该考勤组下设置班次");
        if (ShiftId != 0)
        {
            var existingGroupId = await db.ShiftSchedules.Where(s => s.Id == ShiftId)
                .Select(s => (int?)s.AttendanceGroupId).FirstOrDefaultAsync();
            if (existingGroupId.HasValue && !await IsGroupWritableAsync(cu, existingGroupId.Value))
                throw new Exception("无权编辑该班次");
        }
    }

    /// <summary>
    /// 班次表单校验：名称、上下班时间、容忍分钟、标准工时、颜色、午间必打卡窗口；校验不过直接抛带中文提示的异常。
    /// 返回解析好的上班时间、下班时间和午间必打卡窗口（逗号分隔文本）。
    /// </summary>
    private (TimeOnly Start, TimeOnly End, string? MidCheckWindowsCsv) ValidateShiftForm()
    {
        // 先判断原始值是否为空，再 Trim：字段留空提交时模型绑定会把它转成 null，直接 Trim() 会抛空引用异常
        if (string.IsNullOrWhiteSpace(ShiftName)) throw new Exception("请填写班次名称");
        var name = ShiftName.Trim();
        if (name.Length > 50) throw new Exception("班次名称不能超过 50 个字");
        if (!DateTimeTextParser.TryParseTime(WorkStart, out var ws)) throw new Exception("上班时间格式不正确");
        if (!DateTimeTextParser.TryParseTime(WorkEnd, out var we)) throw new Exception("下班时间格式不正确");
        // 不是跨天班次时，下班时间必须晚于上班时间——原来只挡了"完全相同"这一种情况，
        // 没挡"下班时间比上班时间还早却没勾跨天"（比如手滑填了 09:00~08:00），这种配置会让
        // ComputeWorkHours 算出的在岗分钟数是负的，被 rawMinutes<=0 的保护直接归零，
        // 这个班次的工时会一直算成 0（迟到/早退判断同样会跟着错），且不会有任何报错提示
        if (!CrossDay && we <= ws) throw new Exception("下班时间必须晚于上班时间（如果是跨天班次，请勾选「跨天」）");
        // 反过来：勾了「跨天」但下班时间比上班时间还晚（比如 08:00~17:00 误勾跨天），会变成 33 小时的班，天天判早退、请假时长算错
        if (CrossDay && we > ws) throw new Exception("跨天班次的下班时间应该早于上班时间（如 20:00 上班、次日 08:00 下班）；白班请取消勾选「跨天」");
        if (LateTol is < 0 or > 60) throw new Exception("迟到容忍分钟数请填 0-60 之间");
        if (EarlyTol is < 0 or > 60) throw new Exception("早退容忍分钟数请填 0-60 之间");
        if (EarliestIn < 0) throw new Exception("最多提前打卡分钟数不能为负数");
        if (OtThresh is < 0 or > 120) throw new Exception("加班判定阈值请填 0-120 分钟之间");
        if (StdHours is <= 0 or > 24) throw new Exception("标准工时请填 0-24 小时之间");
        if (!System.Text.RegularExpressions.Regex.IsMatch(ShiftColor, "^#[0-9A-Fa-f]{6}$"))
            throw new Exception("班次颜色格式不正确");

        // 午间必打卡窗口：每一行两个都留空就跳过；填了就必须成对、且开始早于结束
        // （不同班次时间不一样，由管理员按这个班次自己的上下班时间去设置对应的中段窗口，
        //  比如 8-18 点的班配 12-13 点；下午班/晚班配各自班次中段的时间；可以配多段）
        // 数量给个上限：ShiftSchedule.MidCheckWindows / AttendanceRecord.MidCheckResults 都是
        // [MaxLength(500)] 的字符串列，配太多段序列化后会超长，要么被截断要么存库时直接报错
        if (MidCheckWindowInputs.Count > 10) throw new Exception("午间必打卡窗口最多只能配置 10 段");
        var midCheckWindows = new List<(TimeOnly Start, TimeOnly End)>();
        foreach (var w in MidCheckWindowInputs)
        {
            var hasStart = !string.IsNullOrWhiteSpace(w.Start);
            var hasEnd   = !string.IsNullOrWhiteSpace(w.End);
            if (!hasStart && !hasEnd) continue;
            if (!hasStart || !hasEnd) throw new Exception("午间必打卡窗口要么都填，要么都留空");
            if (!TimeOnly.TryParse(w.Start, out var ms) || !TimeOnly.TryParse(w.End, out var me))
                throw new Exception("午间必打卡窗口时间格式不正确");
            // 跨天班次（夜班）的窗口本身也可能跨过午夜（比如 23:30-00:30）——不能简单看
            // "结束时间是不是比开始时间还早的钟点"，要跟 AttendanceService.ResolveShiftTime
            // 用同一套规则：钟点比这个班次的上班时间还早，就说明已经过了午夜、算第二天。
            // 用固定的锚点日期分别换算再比较，不受真实业务日期影响，只看相对先后顺序
            // （2026-09-22 用户反馈：夜班配 23:30-00:30 会被误判成"结束时间早于开始时间"）。
            DateTime Resolve(TimeOnly t) =>
                CrossDay && t < ws ? DateOnly.MinValue.ToDateTime(t).AddDays(1) : DateOnly.MinValue.ToDateTime(t);
            if (Resolve(me) <= Resolve(ms)) throw new Exception("午间必打卡窗口的结束时间要晚于开始时间");
            // 窗口还必须落在这个班次自己的上下班时间范围内——不然对跨天（夜班）班次来说，
            // 一个比班次上班时间还早的钟点会被上面同一套 Resolve 规则当成"下一天"，
            // 直接被换算到班次区间之外，实际排班后这段窗口永远不会被真实打卡命中
            // （工时会因为"必打卡窗口没打上卡"被误判、白白扣掉）
            if (Resolve(ms) < Resolve(ws) || Resolve(me) > Resolve(we))
                throw new Exception("午间必打卡窗口必须落在班次的上下班时间范围内");
            if (midCheckWindows.Contains((ms, me))) throw new Exception("午间必打卡窗口不能配置两段完全相同的时间");
            midCheckWindows.Add((ms, me));
        }
        var midCheckWindowsCsv = midCheckWindows.FormatMidCheckWindows();
        return (ws, we, midCheckWindowsCsv);
    }

    /// <summary>删除班次（停用，保留历史）。</summary>
    public async Task<IActionResult> OnPostDeleteShiftAsync(int id)
    {
        var s = await db.ShiftSchedules.FindAsync(id);
        if (s is not null)
        {
            if (!await IsGroupWritableAsync(HttpContext.GetRequiredUser(), s.AttendanceGroupId))
            { ErrorMessage = "无权删除该班次"; return RedirectToSelf(); }
            s.IsActive = false; s.UpdatedAt = DateTime.Now; await db.SaveChangesAsync();
        }
        return RedirectToSelf();
    }

    /// <summary>某个考勤组是否在当前登录者的管理范围内（口径跟 GroupManage 页一致）。</summary>
    private async Task<bool> IsGroupInScopeAsync(CurrentUser cu, int groupId)
    {
        if (!cu.IsScoped) return true;
        var deptIds = await db.Departments.Where(d => d.AttendanceGroupId == groupId).Select(d => d.Id).ToListAsync();
        if (deptIds.Count == 0) return true;
        var visibleIds = await deptScopeService.GetVisibleDeptIdsAsync(cu);
        return deptIds.Any(id => visibleIds!.Contains(id));
    }

    /// <summary>某个考勤组是否允许当前登录者"写"（新增/修改/停用挂在这个组下的班次配置）：不受限一律
    /// 可以；受限管理员只能写"关联部门都在自己范围内"的组——完全没关联部门的全局/共享考勤组（可能有
    /// 多个分公司在用）只有总部管理员能改班次配置，避免分公司管理员动了别的分公司也在用的共用班次。
    /// 注意：这个限制只管"改配置"，不管"用这个班次给自己范围内的员工排班"（见 OnPostAssignAsync 仍然
    /// 用 IsGroupInScopeAsync）——日常排班是在用共用配置，不是在改共用配置。</summary>
    private async Task<bool> IsGroupWritableAsync(CurrentUser cu, int groupId)
    {
        if (!cu.IsScoped) return true;
        var deptIds = await db.Departments.Where(d => d.AttendanceGroupId == groupId).Select(d => d.Id).ToListAsync();
        if (deptIds.Count == 0) return false;
        var visibleIds = await deptScopeService.GetVisibleDeptIdsAsync(cu);
        // 必须是"关联部门都在自己范围内"才能写（All，不是 Any）——否则跨司共用组会变成双方受限管理员都能改
        return deptIds.All(id => visibleIds!.Contains(id));
    }

    /// <summary>批量排班：给勾选的员工（可跨多个组）在日期区间内每天排上指定班次。</summary>
    public async Task<IActionResult> OnPostAssignAsync()
    {
        DateOnly start = default, end = default;
        try
        {
            if (AssignShiftId == 0)
                throw new Exception("请先选择班次，或选择“休息（取消当天排班）”");
            if (!DateOnly.TryParse(AssignStart, out start) || !DateOnly.TryParse(AssignEnd, out end))
                throw new Exception("日期格式不正确");
            if (end < start)
                throw new Exception("结束日期不能早于开始日期");

            var cu = HttpContext.GetRequiredUser();

            // 受限管理员：只能选自己范围内的考勤组/员工来排班，绕过界面直接 POST 别的分公司的
            // 组 id/员工 id 都会在这里被过滤掉
            var visibleIds = await deptScopeService.GetVisibleDeptIdsAsync(cu);
            var ctxGroupIds = CtxGroupIds;
            if (visibleIds is not null)
            {
                var allowedGroupIds = (await db.AttendanceGroups.Include(g => g.Departments).ToListAsync())
                    .Where(g => g.Departments.Count == 0 || g.Departments.Any(d => visibleIds.Contains(d.Id)))
                    .Select(g => g.Id).ToHashSet();
                ctxGroupIds = ctxGroupIds.Where(allowedGroupIds.Contains).ToList();
            }

            // 勾了“所选组全部成员”就取选中组的全部在职员工；否则用勾选的人（可跨组混排）
            List<int> userIds = AssignAll
                ? await db.Users.NeedingAttendance().Where(u => u.IsActive && u.AttendanceGroupId != null   // 免考勤的正式工不排班
                                         && ctxGroupIds.Contains(u.AttendanceGroupId.Value))
                                .Select(u => u.Id).ToListAsync()
                : AssignUserIds.Distinct().ToList();
            if (visibleIds is not null)
            {
                var allowedUserIds = await db.Users.Where(u => u.DepartmentId != null && visibleIds.Contains(u.DepartmentId.Value))
                    .Select(u => u.Id).ToListAsync();
                userIds = userIds.Where(allowedUserIds.Contains).ToList();
            }

            if (userIds.Count == 0)
                throw new Exception("请至少勾选一名员工，或勾选「所选组全部成员」");

            // 取这些人的入职日期：还没入职的日子不排班
            var hireDates = await db.Users.Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.HireDate);

            // 批量选“休息”：删除所选日期的排班，并把没有打卡的空旷工/未打卡记录一起清掉。
            if (AssignShiftId == RestShiftId)
                return await CancelAssignmentsForRestAsync(cu, start, end, userIds);

            var shift = await db.ShiftSchedules.FindAsync(AssignShiftId) ?? throw new Exception("班次不存在");
            if (!await IsGroupInScopeAsync(cu, shift.AttendanceGroupId))
                throw new Exception("无权使用该班次排班");

            // 夜班转白班：自动把开始日期前一天的夜班改为“过渡班”。
            // 过渡班没有正常排班要求，但允许员工当天打卡并保留原始记录。
            // 白班转夜班不做任何取消，直接排班。
            var targetIsNight = IsNightShift(shift);
            var previousNightAssignments = new List<ShiftAssignment>();
            var previousNightKeys = new HashSet<(int UserId, DateOnly WorkDate)>();
            if (!targetIsNight && start > DateOnly.MinValue)
            {
                var previousDay = start.AddDays(-1);
                previousNightAssignments = (await db.ShiftAssignments.Include(a => a.ShiftSchedule)
                        .Where(a => userIds.Contains(a.UserId) && a.WorkDate == previousDay)
                        .ToListAsync())
                    .Where(a => IsNightShift(a.ShiftSchedule))
                    .ToList();
                if (start != DateOnly.FromDateTime(DateTime.Today)
                    && previousNightAssignments.Any(a => a.WorkDate < DateOnly.FromDateTime(DateTime.Today))
                    && !AllowOverwritePast)
                    throw new Exception(
                        $"{previousNightAssignments[0].WorkDate:MM-dd} 是今天之前的排班，夜转白需要把前一天改为过渡班；" +
                        "请同时勾选「允许覆盖今天之前的排班」。");
            }
            foreach (var pn in previousNightAssignments)
                previousNightKeys.Add((pn.UserId, pn.WorkDate));

            // 当天转班：白班→夜班要检查今天有没有白班打卡；夜班→白班要检查前一天夜班有没有打卡。
            // 已经打过卡时不自动改，避免把当天的打卡和班次拆开。
            var sameDayConflict = await FindSameDayShiftConflictAsync(start, shift, userIds);
            if (sameDayConflict is not null && !ForceSameDay)
                throw new Exception(sameDayConflict.Message);

            // 计时工口径（2026-11-03 第 18 条）：夜班员工次日不得排白班。
            // 先把区间前后各一天已有的排班一次性查出来，再把"本批要排的这个班次"当作这两天实际生效的班次，
            // 逐人逐天判断；有冲突就整批拒绝（不做"部分排进去"，否则管理员看不出哪些天没排上）。
            var hourlyStarts = await db.AttendanceGroups.Where(g => g.HourlyWorkStartDate != null)
                .ToDictionaryAsync(g => g.Id, g => g.HourlyWorkStartDate!.Value);
            var guardUsers = await db.Users.Where(u => userIds.Contains(u.Id))
                .Select(u => new { u.Id, u.RealName, u.EmployeeNo, u.AttendanceGroupId }).ToListAsync();
            var guardMap = (await db.ShiftAssignments.Include(a => a.ShiftSchedule)
                    .Where(a => userIds.Contains(a.UserId) && a.WorkDate >= start.AddDays(-1) && a.WorkDate <= end.AddDays(1))
                    .ToListAsync())
                .ToDictionary(a => (a.UserId, a.WorkDate), a => a.ShiftSchedule);
            // 已确认取消的前一日夜班不再参与“夜班后接白班”冲突校验，否则会误报冲突，删除逻辑执行不到。
            foreach (var key in previousNightKeys)
                guardMap.Remove(key);
            var conflicts = new List<string>();
            foreach (var gu in guardUsers)
            {
                if (gu.AttendanceGroupId is not { } guardGid) continue;
                for (var gd = start; gd <= end; gd = gd.AddDays(1))
                {
                    // 按"那一天"判断这个组是否已启用计时工：启用日可能正好落在排班区间中间，
                    // 用区间起点/终点代表整段，会把启用日之前的日期也误校验（2026-11-03 审查发现）
                    if (!AttendanceService.IsHourlyOn(hourlyStarts, guardGid, gd)) continue;
                    ShiftSchedule? EffectiveNeighbour(int offset)
                    {
                        var day = gd.AddDays(offset);
                        if (day >= start && day <= end) return shift;   // 本批统一排同一个班次
                        return guardMap.GetValueOrDefault((gu.Id, day));
                    }
                    var text = AttendanceService.FindNightThenDayConflictText(
                        gd, shift, EffectiveNeighbour(-1), EffectiveNeighbour(1), $"{gu.RealName}（{gu.EmployeeNo}）");
                    if (text is null) continue;
                    conflicts.Add(text);
                    break;
                }
                if (conflicts.Count >= 3) break;
            }
            if (conflicts.Count > 0)
                throw new Exception("排班被拒绝（计时工口径 2026-11-03）：" + string.Join("；", conflicts));

            // 下面是"每一天 × 每个员工"的双重循环，把这段时间内这些员工已有的排班记录先一次性整批查出来，
            // 按"员工+日期"存进字典。原来的写法是循环里对每个人每一天都单独查一次数据库——
            // 排一个月的班、勾 50 个人，就是 30×50=1500 次数据库查询；现在只查 1 次，结果完全一样，只是快很多。
            var existingAssignments = await db.ShiftAssignments
                .Where(a => userIds.Contains(a.UserId) && a.WorkDate >= start && a.WorkDate <= end)
                .ToDictionaryAsync(a => (a.UserId, a.WorkDate));

            // 排班修改留痕（2026-11-11 用户要求）：把班次名称一次读出来，循环里直接记"旧班次→新班次、谁改的"
            var shiftNameById = await db.ShiftSchedules.Select(s => new { s.Id, s.ShiftName })
                .ToDictionaryAsync(x => x.Id, x => x.ShiftName);
            var shiftLog = new ShiftAssignmentLogService(db);

            int count = 0, skipped = 0, skippedPast = 0;
            var todayForAssign = DateOnly.FromDateTime(DateTime.Today);
            for (var d = start; d <= end; d = d.AddDays(1))
            {
                foreach (var uid in userIds)
                {
                    if (!hireDates.TryGetValue(uid, out var hire) || hire is null || hire.Value > d)
                    {
                        skipped++;
                        continue;
                    }
                    if (existingAssignments.TryGetValue((uid, d), out var existing))
                    {
                        if (ShouldSkipPastOverwrite(d, todayForAssign, existing.ShiftScheduleId, AssignShiftId, AllowOverwritePast))
                        {
                            skippedPast++;
                            continue;
                        }
                        if (existing.ShiftScheduleId != AssignShiftId)
                            shiftLog.Add(uid, d, existing.ShiftScheduleId, shiftNameById.GetValueOrDefault(existing.ShiftScheduleId),
                                AssignShiftId, shift.ShiftName, "修改", "排班管理", cu.UserId, cu.RealName);
                        existing.ShiftScheduleId = AssignShiftId;
                    }
                    else
                    {
                        var newAssignment = new ShiftAssignment
                        {
                            UserId          = uid,
                            ShiftScheduleId = AssignShiftId,
                            WorkDate        = d,
                            IsAutoAssigned  = false,
                            CreatedAt       = DateTime.Now
                        };
                        db.ShiftAssignments.Add(newAssignment);
                        shiftLog.Add(uid, d, null, null, AssignShiftId, shift.ShiftName, "新增", "排班管理", cu.UserId, cu.RealName);
                        existingAssignments[(uid, d)] = newAssignment;   // 存进字典，避免万一循环重复处理同一天同一人时又新建一条
                    }
                    count++;
                }
            }
            if (count == 0)
                throw new Exception("所选员工均未办理入职（入职日期未设置或晚于排班日期），未生成任何排班");


            // 夜转白：自动把开始日期前一天的夜班改为过渡班，前面的校验都通过后才动数据。
            if (previousNightAssignments.Count > 0)
            {
                var prevDate = previousNightAssignments[0].WorkDate;
                var prevRecords = await db.AttendanceRecords
                    .Where(r => userIds.Contains(r.UserId) && r.WorkDate == prevDate).ToListAsync();
                var prevPunchKeys = (await db.AttendancePunches
                        .Where(p => userIds.Contains(p.UserId) && p.PunchTime >= prevDate.ToDateTime(TimeOnly.MinValue)
                                    && p.PunchTime < prevDate.AddDays(1).ToDateTime(TimeOnly.MinValue))
                        .Select(p => new { p.UserId, p.PunchTime }).ToListAsync())
                    .Select(p => (p.UserId, DateOnly.FromDateTime(p.PunchTime))).ToHashSet();
                foreach (var pn in previousNightAssignments)
                {
                    shiftLog.Add(pn.UserId, pn.WorkDate, pn.ShiftScheduleId, pn.ShiftSchedule?.ShiftName,
                        null, null, "过渡班", "排班管理（夜转白过渡）", cu.UserId, cu.RealName);
                    db.ShiftAssignments.Remove(pn);
                    var rec = prevRecords.FirstOrDefault(r => r.UserId == pn.UserId);
                    if (rec is not null && IsSafeToDeleteEmptyRecord(rec) && !prevPunchKeys.Contains((pn.UserId, pn.WorkDate)))
                        db.AttendanceRecords.Remove(rec);
                }
            }

            // 当天转班二次确认后才覆盖原班次和原始打卡；放在所有校验之后，失败时不会留下改了一半的打卡。
            if (sameDayConflict is not null)
                await ClearSameDayConflictDataAsync(start, shift, sameDayConflict.UserIds);

            await db.SaveChangesAsync();
            if (previousNightAssignments.Count > 0)
                await RefreshSummariesForAsync(previousNightAssignments.Select(a => (a.UserId, a.WorkDate)));

            // 排班补上/改了：这段日期里已经批准的加班单，按新排的班次重新对一遍（加班只记班次上下班时间之外的部分），
            // 避免"先提交加班、后补排班"造成正班和加班重复计算
            var personDays = userIds.Count * (end.DayNumber - start.DayNumber + 1);
            var recalcedHours = personDays <= MaxReconcilePersonDays
                ? await attendanceService.RecalcHoursAfterScheduleAsync(userIds.ToList(), start, end)   // 先按新班次重算正班工时
                : 0;
            var reconciled = personDays <= MaxReconcilePersonDays
                ? await attendanceService.ReconcileOvertimeAfterScheduleAsync(userIds.ToList(), start, end)
                : 0;

            SuccessMessage = $"排班成功：{count} 条记录"
                + (previousNightAssignments.Count > 0 ? $"；已把 {previousNightAssignments.Count} 人前一日夜班转为过渡班" : "")
                + (skipped > 0 ? $"；已跳过 {skipped} 条（员工未入职）" : "")
                + (recalcedHours > 0 ? $"；有 {recalcedHours} 个人天已打卡的记录，正班工时已按新班次重算" : "")
                + (reconciled > 0 ? $"；有 {reconciled} 个人天的加班时长和班次重叠，已按班次扣除重叠部分" : "")
                + (personDays > MaxReconcilePersonDays ? $"；人天较多（{personDays}），没有自动对账加班时长，请缩小范围分批排班" : "")
                + (skippedPast > 0 ? $"；已跳过 {skippedPast} 条今天之前已排过别的班次的日期（勾选「允许覆盖过去的排班」才会改，改了历史工时不会自动重算）" : "")
                + (AllowOverwritePast && start < todayForAssign ? "；注意：覆盖了过去日期的排班，这些天已经算好的工时不会自动重算，需要的话到班次管理里用「同时重算历史工时」" : "");

            // 带上刚排的日期区间，确保新排班在展示窗口内可见
            return RedirectToSelf(start.ToString("yyyy-MM-dd"), end.ToString("yyyy-MM-dd"));
        }
        catch (Exception ex) when (ex is DbUpdateException or MySqlConnector.MySqlException)
        {
            logger.LogError(ex, "批量排班失败");
            ErrorMessage = "保存失败，请稍后重试";
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }

        return RedirectToSelf();
    }

    /// <summary>
    /// 提交后重定向回本页，保持当前选中的考勤组（手动拼 ?groupIds=1&amp;groupIds=2，
    /// 避免 RedirectToPage 对集合路由值处理不一致导致多选丢失）。
    /// </summary>
    /// <summary>
    /// groupIds 不传时用 CtxGroupIds（POST 表单场景，[BindProperty] 会自动绑上）；
    /// GET 处理方法（比如 OnGetExportAsync）里 [BindProperty] 不会绑定，必须显式把当次请求
    /// 实际收到的 groupIds 传进来，不然重定向会把已选的考勤组弄丢，退回到默认只选第一个组。
    /// </summary>
    private IActionResult RedirectToSelf(string? viewStart = null, string? viewEnd = null, IEnumerable<int>? groupIds = null)
    {
        var ids   = (groupIds ?? CtxGroupIds).Where(id => id > 0);
        var parts = ids.Select(id => $"groupIds={id}").ToList();
        if (!string.IsNullOrEmpty(viewStart)) parts.Add("viewStart=" + viewStart);
        if (!string.IsNullOrEmpty(viewEnd))   parts.Add("viewEnd=" + viewEnd);
        var url = "/Admin/ShiftManage" + (parts.Count > 0 ? "?" + string.Join("&", parts) : "");
        return Redirect(url);
    }
    /// <summary>前一天的班次是不是夜班：跨天且上班时间不早于 17:00。用于"6号改白班时提示取消5号夜班"。</summary>
    public static bool IsNightShift(ShiftSchedule? shift) =>
        shift is { IsCrossDay: true } && shift.WorkStartTime.Hour >= 17;

    /// <summary>当天转班的打卡冲突：一次返回冲突人和提示文案，供页面弹二次确认。</summary>
    private sealed record SameDayConflict(List<int> UserIds, string Message);

    /// <summary>
    /// 当天转班的打卡冲突检查：
    /// 白班转夜班——今天已经打过白班卡的要二次确认；
    /// 夜班转白班——前一天夜班已经打过卡的要二次确认。
    /// 只检查开始日期就是今天的操作；提前修改未来排班不做这个拦截。
    /// </summary>
    private async Task<SameDayConflict?> FindSameDayShiftConflictAsync(DateOnly start, ShiftSchedule targetShift, List<int> userIds)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (start != today || userIds.Count == 0) return null;

        var targetIsNight = IsNightShift(targetShift);
        var conflictUserIds = new List<int>();

        if (targetIsNight)
        {
            // 白班转夜班：看今天原本的白班有没有打卡。
            var currentShifts = await db.ShiftAssignments.Include(a => a.ShiftSchedule)
                .Where(a => userIds.Contains(a.UserId) && a.WorkDate == today)
                .ToListAsync();
            foreach (var a in currentShifts)
            {
                if (a.ShiftSchedule is null || IsNightShift(a.ShiftSchedule) || a.ShiftScheduleId == targetShift.Id) continue;
                var punched = await db.AttendancePunches.AnyAsync(p =>
                    p.UserId == a.UserId && p.IsValid
                    && p.PunchTime >= today.ToDateTime(TimeOnly.MinValue)
                    && p.PunchTime < today.AddDays(1).ToDateTime(TimeOnly.MinValue));
                var hasRecord = await db.AttendanceRecords.AnyAsync(r =>
                    r.UserId == a.UserId && r.WorkDate == today && (r.ClockInTime != null || r.ClockOutTime != null));
                if (punched || hasRecord) conflictUserIds.Add(a.UserId);
            }
        }
        else
        {
            // 夜班转白班：看前一天夜班有没有已经工作的打卡/记录。
            var previousDay = today.AddDays(-1);
            var previousNights = (await db.ShiftAssignments.Include(a => a.ShiftSchedule)
                    .Where(a => userIds.Contains(a.UserId) && a.WorkDate == previousDay).ToListAsync())
                .Where(a => a.ShiftSchedule is not null && IsNightShift(a.ShiftSchedule))
                .ToList();
            foreach (var a in previousNights)
            {
                var punched = await db.AttendancePunches.AnyAsync(p =>
                    p.UserId == a.UserId && p.IsValid
                    && p.PunchTime >= previousDay.ToDateTime(new TimeOnly(12, 0))
                    && p.PunchTime < today.AddDays(1).ToDateTime(TimeOnly.MinValue));
                var hasRecord = await db.AttendanceRecords.AnyAsync(r =>
                    r.UserId == a.UserId && r.WorkDate == previousDay && (r.ClockInTime != null || r.ClockOutTime != null));
                if (punched || hasRecord) conflictUserIds.Add(a.UserId);
            }
        }

        if (conflictUserIds.Count == 0) return null;
        var names = await db.Users.Where(u => conflictUserIds.Contains(u.Id))
            .OrderBy(u => u.EmployeeNo).Select(u => u.RealName).ToListAsync();
        var display = names.Count <= 5 ? string.Join("、", names) : $"{names.Count} 人";
        var message = targetIsNight
            ? $"当天转班被阻止：{display} 今天已经有白班打卡。确认后会覆盖原来的班次和打卡记录。"
            : $"当天转班被阻止：{display} 前一天夜班已经有打卡/考勤记录。确认后会覆盖原来的夜班排班和打卡记录。";
        return new SameDayConflict(conflictUserIds.Distinct().ToList(), message);
    }

    /// <summary>
    /// 管理员二次确认后，覆盖冲突人员的原班次和原始打卡：
    /// 白转夜清掉今天原白班的打卡/工时；夜转白清掉前一天夜班的打卡/记录。
    /// 只改内存跟踪对象，最后随排班一起 SaveChanges，避免中途失败留下半截数据。
    /// </summary>
    private async Task ClearSameDayConflictDataAsync(DateOnly start, ShiftSchedule targetShift, List<int> conflictUserIds)
    {
        if (conflictUserIds.Count == 0) return;
        var targetIsNight = IsNightShift(targetShift);
        var ids = conflictUserIds.Distinct().ToList();

        if (targetIsNight)
        {
            var dayFrom = start.ToDateTime(TimeOnly.MinValue);
            var dayTo = start.AddDays(1).ToDateTime(TimeOnly.MinValue);
            var punches = await db.AttendancePunches
                .Where(p => ids.Contains(p.UserId) && p.PunchTime >= dayFrom && p.PunchTime < dayTo)
                .ToListAsync();
            if (punches.Count > 0) db.AttendancePunches.RemoveRange(punches);

            var records = await db.AttendanceRecords
                .Where(r => ids.Contains(r.UserId) && r.WorkDate == start)
                .ToListAsync();
            foreach (var rec in records)
            {
                rec.ClockInTime = null;
                rec.ClockOutTime = null;
                rec.MidCheckResults = null;
                rec.LateMinutes = 0;
                rec.EarlyLeaveMinutes = 0;
                rec.ActualWorkHours = 0;
                rec.AttendanceStatus = AttendanceStatus.Normal;
                rec.UpdatedAt = DateTime.Now;
                if (IsSafeToDeleteEmptyRecord(rec) && db.AttendanceRecords.Local.Contains(rec))
                    db.AttendanceRecords.Remove(rec);
            }
        }
        else
        {
            var previousDay = start.AddDays(-1);
            var punchFrom = previousDay.ToDateTime(new TimeOnly(12, 0));
            var punchTo = start.AddDays(1).ToDateTime(TimeOnly.MinValue);
            var punches = await db.AttendancePunches
                .Where(p => ids.Contains(p.UserId) && p.PunchTime >= punchFrom && p.PunchTime < punchTo)
                .ToListAsync();
            if (punches.Count > 0) db.AttendancePunches.RemoveRange(punches);

            var records = await db.AttendanceRecords
                .Where(r => ids.Contains(r.UserId) && r.WorkDate == previousDay)
                .ToListAsync();
            foreach (var rec in records)
            {
                rec.ClockInTime = null;
                rec.ClockOutTime = null;
                rec.MidCheckResults = null;
                rec.LateMinutes = 0;
                rec.EarlyLeaveMinutes = 0;
                rec.ActualWorkHours = 0;
                rec.AttendanceStatus = AttendanceStatus.Normal;
                rec.UpdatedAt = DateTime.Now;
                if (IsSafeToDeleteEmptyRecord(rec) && db.AttendanceRecords.Local.Contains(rec))
                    db.AttendanceRecords.Remove(rec);
            }
        }
    }

    /// <summary>排班页的当天打卡冲突预检查，供前端弹二次确认；不写库。</summary>
    public async Task<JsonResult> OnPostAssignConflictAsync(
        int assignShiftId, string? assignStart, List<int>? assignUserIds, bool assignAll, List<int>? groupIds)
    {
        if (assignShiftId <= 0 || !DateOnly.TryParse(assignStart, out var start))
            return new JsonResult(new { hasConflict = false, message = "" });
        var shift = await db.ShiftSchedules.FirstOrDefaultAsync(s => s.Id == assignShiftId);
        if (shift is null) return new JsonResult(new { hasConflict = false, message = "" });

        List<int> userIds;
        if (assignAll)
        {
            var gids = (groupIds ?? []).Where(x => x > 0).ToList();
            userIds = gids.Count == 0
                ? []
                : await db.Users.NeedingAttendance()
                    .Where(u => u.IsActive && u.AttendanceGroupId != null && gids.Contains(u.AttendanceGroupId.Value))
                    .Select(u => u.Id).ToListAsync();
        }
        else userIds = (assignUserIds ?? []).Distinct().ToList();

        var conflict = await FindSameDayShiftConflictAsync(start, shift, userIds);
        return new JsonResult(new { hasConflict = conflict is not null, message = conflict?.Message ?? "" });
    }

    /// <summary>休息/取消排班时，能不能安全删掉这天考勤记录：没有任何打卡、没有请假/加班、没有审批补卡备注。</summary>
    private static bool IsSafeToDeleteEmptyRecord(AttendanceRecord r) =>
        r.ClockInTime is null && r.ClockOutTime is null
        && r.LeaveHours == 0 && r.OvertimeHours == 0
        && (r.ApprovalNote is null
            || (!r.ApprovalNote.Contains("审批", StringComparison.Ordinal)
                && !r.ApprovalNote.Contains("补卡", StringComparison.Ordinal)));

    /// <summary>批量把所选日期改为"休息"：删除排班；没有实际打卡的空旷工/未打卡记录一并删除。</summary>
    private async Task<IActionResult> CancelAssignmentsForRestAsync(
        CurrentUser cu, DateOnly start, DateOnly end, List<int> userIds)
    {
        var assignments = await db.ShiftAssignments.Include(a => a.ShiftSchedule)
            .Where(a => userIds.Contains(a.UserId) && a.WorkDate >= start && a.WorkDate <= end)
            .ToListAsync();
        var records = await db.AttendanceRecords
            .Where(r => userIds.Contains(r.UserId) && r.WorkDate >= start && r.WorkDate <= end)
            .ToListAsync();
        var punchKeys = (await db.AttendancePunches
                .Where(p => userIds.Contains(p.UserId)
                            && p.PunchTime >= start.ToDateTime(TimeOnly.MinValue)
                            && p.PunchTime < end.AddDays(1).ToDateTime(TimeOnly.MinValue))
                .Select(p => new { p.UserId, p.PunchTime }).ToListAsync())
            .Select(p => (p.UserId, DateOnly.FromDateTime(p.PunchTime))).ToHashSet();

        var today = DateOnly.FromDateTime(DateTime.Today);
        var hireDates = await db.Users.Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.HireDate);
        var shiftLog = new ShiftAssignmentLogService(db);
        var touched = new List<(int UserId, DateOnly WorkDate)>();
        int canceled = 0, skippedPast = 0, skippedHire = 0;

        foreach (var a in assignments)
        {
            if (a.WorkDate < today && !AllowOverwritePast) { skippedPast++; continue; }
            if (!hireDates.TryGetValue(a.UserId, out var hire) || hire is null || hire.Value > a.WorkDate)
            { skippedHire++; continue; }

            shiftLog.Add(a.UserId, a.WorkDate, a.ShiftScheduleId, a.ShiftSchedule?.ShiftName,
                null, null, "取消（休息）", "排班管理", cu.UserId, cu.RealName);
            db.ShiftAssignments.Remove(a);
            canceled++;
            touched.Add((a.UserId, a.WorkDate));

            var rec = records.FirstOrDefault(r => r.UserId == a.UserId && r.WorkDate == a.WorkDate);
            if (rec is not null && IsSafeToDeleteEmptyRecord(rec) && !punchKeys.Contains((a.UserId, a.WorkDate)))
                db.AttendanceRecords.Remove(rec);
        }

        await db.SaveChangesAsync();
        await RefreshSummariesForAsync(touched);

        SuccessMessage = $"已设为休息：取消 {canceled} 条排班"
            + (skippedPast > 0 ? $"；跳过 {skippedPast} 条今天之前的排班（需勾选“允许覆盖今天之前的排班”）" : "")
            + (skippedHire > 0 ? $"；跳过 {skippedHire} 条未入职日期" : "")
            + (canceled == 0 ? "；没有找到可取消的排班" : "");
        return RedirectToSelf(start.ToString("yyyy-MM-dd"), end.ToString("yyyy-MM-dd"));
    }

    /// <summary>按人+月份刷新月度汇总；汇总失败不影响排班保存。</summary>
    private async Task RefreshSummariesForAsync(IEnumerable<(int UserId, DateOnly WorkDate)> changed)
    {
        foreach (var group in changed.GroupBy(x => (x.WorkDate.Year, x.WorkDate.Month)))
        {
            try
            {
                await attendanceService.GenerateMonthlySummaryAsync(
                    group.Key.Year, group.Key.Month, group.Select(x => x.UserId).Distinct().ToList());
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "休息/取消排班后刷新 {Year}-{Month} 月度汇总失败", group.Key.Year, group.Key.Month);
            }
        }
    }
}

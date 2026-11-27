using System.Security.Cryptography;
using System.Text;
using AttendanceSystem.Data;
using AttendanceSystem.Helpers;
using AttendanceSystem.Models.Enums;
using AttendanceSystem.Models.Options;
using AttendanceSystem.Services.Implementations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AttendanceSystem.Controllers;

/// <summary>
/// 外部系统只读集成接口。
///
/// 认证：请求头 X-Integration-Key，必须等于环境变量 ATTENDANCE_INTEGRATION_API_KEY。
/// 数据：只返回考勤记录和打卡流水，不返回照片、密码、身份证等敏感字段。
/// 实时：目标系统每 10 秒用 updatedSince 拉增量；记录变化后再按天取完整打卡明细。
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/integration/v1")]
public sealed class IntegrationController(
    AttendanceDbContext db,
    IOptions<IntegrationOptions> integrationOptions,
    ILogger<IntegrationController> logger) : ControllerBase
{
    private const string ApiKeyHeader = "X-Integration-Key";
    private const int MaxPageSize = 500;

    /// <summary>健康检查，不校验密钥，只用于监控接口是否可达。</summary>
    [HttpGet("health")]
    public IActionResult Health() => Ok(new
    {
        status = "ok",
        time = DateTime.Now,
        timeZone = "Asia/Shanghai"
    });

    /// <summary>
    /// 增量拉取考勤记录。
    /// updatedSince 为空时按 startDate/endDate 做首次全量；两者都没有则拒绝。
    /// </summary>
    [HttpGet("attendance/records")]
    public async Task<IActionResult> GetRecords(
        [FromQuery] DateTime? updatedSince,
        [FromQuery] DateOnly? startDate,
        [FromQuery] DateOnly? endDate,
        [FromQuery] string? employeeNo,
        [FromQuery] int? departmentId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 200,
        CancellationToken ct = default)
    {
        var denied = EnsureAccess();
        if (denied is not null) return denied;

        if (updatedSince is null && (startDate is null || endDate is null))
            return BadRequest(new { code = "date_range_required", message = "首次全量请传 startDate 和 endDate；实时增量请传 updatedSince。" });

        if (startDate is { } sd && endDate is { } ed)
        {
            if (sd > ed) return BadRequest(new { code = "invalid_date_range", message = "startDate 不能晚于 endDate。" });
            if (ed.DayNumber - sd.DayNumber > 366)
                return BadRequest(new { code = "date_range_too_large", message = "单次日期范围不能超过 366 天，请分段拉取。" });
        }

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        var q = from r in db.AttendanceRecords.AsNoTracking()
                join u in db.Users.AsNoTracking() on r.UserId equals u.Id
                join d in db.Departments.AsNoTracking() on u.DepartmentId equals d.Id into dj
                from d in dj.DefaultIfEmpty()
                join g in db.AttendanceGroups.AsNoTracking() on u.AttendanceGroupId equals g.Id into gj
                from g in gj.DefaultIfEmpty()
                select new { r, u, d, g };

        if (updatedSince is { } since)
            q = q.Where(x => x.r.UpdatedAt > since);
        if (startDate is { } s) q = q.Where(x => x.r.WorkDate >= s);
        if (endDate is { } e) q = q.Where(x => x.r.WorkDate <= e);
        if (!string.IsNullOrWhiteSpace(employeeNo))
        {
            var no = employeeNo.Trim();
            q = q.Where(x => x.u.EmployeeNo == no);
        }
        if (departmentId is { } deptId)
            q = q.Where(x => x.u.DepartmentId == deptId);

        var total = await q.CountAsync(ct);
        var rows = await q
            .OrderBy(x => x.r.UpdatedAt).ThenBy(x => x.r.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new
            {
                id = x.r.Id,
                employeeNo = x.u.EmployeeNo,
                employeeName = x.u.RealName,
                departmentId = x.u.DepartmentId,
                departmentName = x.d == null ? null : x.d.DeptName,
                attendanceGroupName = x.g == null ? null : x.g.GroupName,
                workDate = x.r.WorkDate,
                clockInTime = x.r.ClockInTime,
                clockOutTime = x.r.ClockOutTime,
                actualWorkHours = x.r.ActualWorkHours,
                overtimeHours = x.r.OvertimeHours,
                leaveHours = x.r.LeaveHours,
                statusCode = (int)x.r.AttendanceStatus,
                statusText = AttendanceService.StatusText(x.r.AttendanceStatus),
                lateMinutes = x.r.LateMinutes,
                earlyLeaveMinutes = x.r.EarlyLeaveMinutes,
                approvalNote = x.r.ApprovalNote,
                updatedAt = x.r.UpdatedAt
            })
            .ToListAsync(ct);

        return Ok(new
        {
            serverTime = DateTime.Now,
            timeZone = "Asia/Shanghai",
            page,
            pageSize,
            total,
            hasMore = (long)page * pageSize < total,
            data = rows
        });
    }

    /// <summary>
    /// 按人+考勤日取完整明细：考勤记录 + 当天（含跨天）所有打卡流水。
    /// 目标系统收到某条记录变化后，用这个接口重新覆盖当天数据即可处理补卡/作废。
    /// </summary>
    [HttpGet("attendance/days")]
    public async Task<IActionResult> GetDay(
        [FromQuery] string? employeeNo,
        [FromQuery] DateOnly? date,
        CancellationToken ct = default)
    {
        var denied = EnsureAccess();
        if (denied is not null) return denied;

        if (string.IsNullOrWhiteSpace(employeeNo) || date is null)
            return BadRequest(new { code = "employee_and_date_required", message = "请传 employeeNo 和 date（yyyy-MM-dd）。" });

        var user = await db.Users.AsNoTracking()
            .Where(u => u.EmployeeNo == employeeNo.Trim())
            .Select(u => new { u.Id, u.EmployeeNo, u.RealName, u.DepartmentId, u.AttendanceGroupId })
            .FirstOrDefaultAsync(ct);
        if (user is null)
            return NotFound(new { code = "employee_not_found", message = $"找不到工号 {employeeNo}。" });

        var deptName = user.DepartmentId is { } did
            ? await db.Departments.Where(d => d.Id == did).Select(d => d.DeptName).FirstOrDefaultAsync(ct)
            : null;
        var groupName = user.AttendanceGroupId is { } gid
            ? await db.AttendanceGroups.Where(g => g.Id == gid).Select(g => g.GroupName).FirstOrDefaultAsync(ct)
            : null;

        var workDate = date.Value;
        var record = await db.AttendanceRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.UserId == user.Id && r.WorkDate == workDate, ct);

        var from = workDate.ToDateTime(TimeOnly.MinValue);
        // 有考勤记录时只取到记录的下班时间，避免把次日早上的上班卡混进前一天；
        // 没有记录/没有下班时间时多取次日中午，覆盖夜班/白班干到次日凌晨的卡。
        var to = record?.ClockOutTime is { } clockOut && clockOut >= from
            ? clockOut.AddMinutes(1)
            : from.AddDays(1).AddHours(12);
        var punches = await db.AttendancePunches.AsNoTracking()
            .Where(p => p.UserId == user.Id && p.PunchTime >= from && p.PunchTime < to)
            .OrderBy(p => p.PunchTime).ThenBy(p => p.Id)
            .Select(p => new
            {
                id = p.Id,
                punchTime = p.PunchTime,
                punchTypeCode = (int)p.PunchType,
                punchTypeText = p.PunchType == PunchType.ClockIn ? "上班"
                    : p.PunchType == PunchType.ClockOut ? "下班" : "午间",
                isValid = p.IsValid,
                deviceInfo = p.DeviceInfo,
                createdAt = p.CreatedAt
            })
            .ToListAsync(ct);

        return Ok(new
        {
            serverTime = DateTime.Now,
            timeZone = "Asia/Shanghai",
            employeeNo = user.EmployeeNo,
            employeeName = user.RealName,
            departmentId = user.DepartmentId,
            departmentName = deptName,
            attendanceGroupName = groupName,
            workDate,
            record = record is null ? null : new
            {
                id = record.Id,
                clockInTime = record.ClockInTime,
                clockOutTime = record.ClockOutTime,
                actualWorkHours = record.ActualWorkHours,
                overtimeHours = record.OvertimeHours,
                leaveHours = record.LeaveHours,
                statusCode = (int)record.AttendanceStatus,
                statusText = AttendanceService.StatusText(record.AttendanceStatus),
                lateMinutes = record.LateMinutes,
                earlyLeaveMinutes = record.EarlyLeaveMinutes,
                approvalNote = record.ApprovalNote,
                updatedAt = record.UpdatedAt
            },
            punches
        });
    }

    /// <summary>校验集成密钥和简单限流；通过返回 null。</summary>
    private IActionResult? EnsureAccess()
    {
        var configuredKey = integrationOptions.Value.ApiKey;
        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            logger.LogError("集成接口未配置 API Key（环境变量 ATTENDANCE_INTEGRATION_API_KEY）");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { code = "integration_not_configured", message = "集成接口暂未启用，请联系考勤系统管理员。" });
        }

        var provided = Request.Headers[ApiKeyHeader].FirstOrDefault();
        if (string.IsNullOrEmpty(provided) || !FixedTimeEqual(configuredKey, provided))
        {
            logger.LogWarning("集成接口认证失败，来源 IP={Ip}", HttpContext.Connection.RemoteIpAddress);
            return Unauthorized(new { code = "invalid_api_key", message = "X-Integration-Key 缺失或不正确。" });
        }

        var max = integrationOptions.Value.RequestsPerMinute;
        if (max > 0)
        {
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (!RequestRateLimiter.TryAcquire($"integration:{ip}", max, TimeSpan.FromMinutes(1), DateTime.Now, out var retryAfter))
            {
                Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                return StatusCode(StatusCodes.Status429TooManyRequests,
                    new { code = "rate_limited", message = "请求过于频繁，请稍后再试。" });
            }
        }
        return null;
    }

    private static bool FixedTimeEqual(string expected, string actual)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(actual);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}

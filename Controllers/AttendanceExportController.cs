using System.Text.Json.Serialization;
using AttendanceSystem.Data;
using AttendanceSystem.Helpers;
using AttendanceSystem.Models.Enums;
using AttendanceSystem.Models.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AttendanceSystem.Controllers;

/// <summary>
/// 按公司《考勤打卡明细导出模板》提供的接口：
/// POST /api/AttendanceExport/ExportClockDetail
///
/// 请求体：startDate、endDate、deptIds、userIds、templateCode
/// 响应：IsSuccess / Code / ErrorMessage / Data { Total, ExportTime, TaskId, Rows }
/// 只读；公开接口，无需认证。
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/AttendanceExport")]
public sealed class AttendanceExportController(
    AttendanceDbContext db,
    IOptions<IntegrationOptions> integrationOptions,
    ILogger<AttendanceExportController> logger) : ControllerBase
{
    private const int MaxRows = 5000;
    private const int MaxDateSpanDays = 31;

    private sealed class ExportRow
    {
        [JsonPropertyName("employeeNo")] public string employeeNo { get; set; } = "";
        [JsonPropertyName("employeeName")] public string employeeName { get; set; } = "";
        [JsonPropertyName("deptName")] public string deptName { get; set; } = "";
        [JsonPropertyName("positionName")] public string positionName { get; set; } = "";
        [JsonPropertyName("attendanceDate")] public string attendanceDate { get; set; } = "";
        [JsonPropertyName("shiftName")] public string shiftName { get; set; } = "";
        [JsonPropertyName("clockInTime")] public string clockInTime { get; set; } = "";
        [JsonPropertyName("clockOutTime")] public string clockOutTime { get; set; } = "";
        [JsonPropertyName("actualWorkHours")] public double actualWorkHours { get; set; }
        [JsonPropertyName("overtimeHours")] public double overtimeHours { get; set; }
        [JsonPropertyName("leaveHours")] public double leaveHours { get; set; }
        [JsonPropertyName("punchLocation")] public string punchLocation { get; set; } = "";
        [JsonPropertyName("punchType")] public string punchType { get; set; } = "";
        [JsonPropertyName("lateMinutes")] public int? lateMinutes { get; set; }
        [JsonPropertyName("earlyLeaveMinutes")] public int? earlyLeaveMinutes { get; set; }
        [JsonPropertyName("isMissingPunch")] public bool isMissingPunch { get; set; }
        [JsonPropertyName("remark")] public string remark { get; set; } = "";
    }

    private sealed class ExportData
    {
        [JsonPropertyName("Total")] public int Total { get; set; }
        [JsonPropertyName("ExportTime")] public string ExportTime { get; set; } = "";
        [JsonPropertyName("TaskId")] public string TaskId { get; set; } = "";
        [JsonPropertyName("Rows")] public List<ExportRow> Rows { get; set; } = [];
    }

    private sealed class ExportResponse
    {
        [JsonPropertyName("IsSuccess")] public bool IsSuccess { get; set; }
        [JsonPropertyName("Code")] public string Code { get; set; } = "";
        [JsonPropertyName("ErrorMessage")] public string ErrorMessage { get; set; } = "";
        [JsonPropertyName("Data")] public ExportData? Data { get; set; }
    }

    private sealed class MonthlyExportRow
    {
        [JsonPropertyName("employeeNo")] public string employeeNo { get; set; } = "";
        [JsonPropertyName("employeeName")] public string employeeName { get; set; } = "";
        [JsonPropertyName("deptName")] public string deptName { get; set; } = "";
        [JsonPropertyName("positionName")] public string positionName { get; set; } = "";
        [JsonPropertyName("year")] public int year { get; set; }
        [JsonPropertyName("month")] public int month { get; set; }
        [JsonPropertyName("expectedWorkdays")] public int expectedWorkdays { get; set; }
        [JsonPropertyName("actualWorkdays")] public double actualWorkdays { get; set; }
        [JsonPropertyName("totalWorkHours")] public double totalWorkHours { get; set; }
        [JsonPropertyName("totalOvertimeHours")] public double totalOvertimeHours { get; set; }
        [JsonPropertyName("leaveDays")] public double leaveDays { get; set; }
        [JsonPropertyName("lateCount")] public int lateCount { get; set; }
        [JsonPropertyName("earlyLeaveCount")] public int earlyLeaveCount { get; set; }
        [JsonPropertyName("absentDays")] public int absentDays { get; set; }
        [JsonPropertyName("notPunchedCount")] public int notPunchedCount { get; set; }
        [JsonPropertyName("approvedCount")] public int approvedCount { get; set; }
        [JsonPropertyName("updatedAt")] public string updatedAt { get; set; } = "";
    }

    private sealed class MonthlyExportData
    {
        [JsonPropertyName("Total")] public int Total { get; set; }
        [JsonPropertyName("ExportTime")] public string ExportTime { get; set; } = "";
        [JsonPropertyName("TaskId")] public string TaskId { get; set; } = "";
        [JsonPropertyName("Rows")] public List<MonthlyExportRow> Rows { get; set; } = [];
    }

    private sealed class MonthlyExportResponse
    {
        [JsonPropertyName("IsSuccess")] public bool IsSuccess { get; set; }
        [JsonPropertyName("Code")] public string Code { get; set; } = "";
        [JsonPropertyName("ErrorMessage")] public string ErrorMessage { get; set; } = "";
        [JsonPropertyName("Data")] public MonthlyExportData? Data { get; set; }
    }

    public sealed class ExportClockDetailRequest
    {
        public string? startDate { get; set; }
        public string? endDate { get; set; }
        public List<long>? deptIds { get; set; }
        public List<string>? userIds { get; set; }
        public string? templateCode { get; set; }
    }

    public sealed class ExportMonthlySummaryRequest
    {
        public int? year { get; set; }
        public int? month { get; set; }
        public List<long>? deptIds { get; set; }
        public List<string>? userIds { get; set; }
    }

    [HttpPost("ExportClockDetail")]
    public async Task<IActionResult> ExportClockDetail([FromBody] ExportClockDetailRequest? request, CancellationToken ct = default)
    {
        var denied = EnsureAccess();
        if (denied is not null) return denied;

        if (request is null)
            return Fail("INVALID_REQUEST", "请求体不能为空。");

        if (!DateTimeTextParser.TryParseDate(request.startDate, out var startDate) ||
            !DateTimeTextParser.TryParseDate(request.endDate, out var endDate))
            return Fail("INVALID_DATE", "startDate、endDate 必须按 yyyy-MM-dd 填写。");

        if (startDate > endDate)
            return Fail("INVALID_DATE_RANGE", "startDate 不能晚于 endDate。");

        if (endDate.DayNumber - startDate.DayNumber >= MaxDateSpanDays)
            return Fail("DATE_RANGE_TOO_LARGE", $"日期跨度不能超过 {MaxDateSpanDays} 天，请缩小范围后重试。");

        if (!string.IsNullOrWhiteSpace(request.templateCode) &&
            !string.Equals(request.templateCode, "detail", StringComparison.OrdinalIgnoreCase))
            return Fail("UNSUPPORTED_TEMPLATE", "当前接口只支持 templateCode=detail（明细）。");

        var deptIds = request.deptIds?.Where(x => x > 0).Distinct().ToList() ?? [];
        var employeeNos = request.userIds?
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim()).Distinct().ToList() ?? [];

        var usersQuery = db.Users.AsNoTracking()
            .Where(u => u.Role == UserRole.Employee && !u.IsAttendanceExempt);
        if (deptIds.Count > 0)
            usersQuery = usersQuery.Where(u => u.DepartmentId != null && deptIds.Contains(u.DepartmentId.Value));
        if (employeeNos.Count > 0)
            usersQuery = usersQuery.Where(u => employeeNos.Contains(u.EmployeeNo));

        var users = await usersQuery
            .Select(u => new { u.Id, u.EmployeeNo, u.RealName, u.Position, u.DepartmentId })
            .ToListAsync(ct);
        if (users.Count == 0)
            return Ok(Success(0, [], DateTime.Now));

        var userIds = users.Select(u => u.Id).ToList();
        var records = await db.AttendanceRecords.AsNoTracking()
            .Where(r => userIds.Contains(r.UserId) && r.WorkDate >= startDate && r.WorkDate <= endDate)
            .OrderBy(r => r.WorkDate).ThenBy(r => r.UserId)
            .ToListAsync(ct);

        if (records.Count > MaxRows)
            return Fail("ROW_LIMIT_EXCEEDED", $"本次查询超过 {MaxRows} 行，请按部门或日期缩小范围后重试。");

        var deptNames = await db.Departments.AsNoTracking()
            .Select(d => new { d.Id, d.DeptName })
            .ToDictionaryAsync(x => x.Id, x => x.DeptName, ct);
        var shifts = await db.ShiftAssignments.AsNoTracking()
            .Include(a => a.ShiftSchedule)
            .Where(a => userIds.Contains(a.UserId) && a.WorkDate >= startDate && a.WorkDate <= endDate)
            .ToDictionaryAsync(a => (a.UserId, a.WorkDate), a => a.ShiftSchedule, ct);

        // 多取一天半，覆盖夜班/次日凌晨下班卡
        var punchFrom = startDate.ToDateTime(TimeOnly.MinValue);
        var punchTo = endDate.AddDays(2).ToDateTime(TimeOnly.MinValue);
        var punches = (await db.AttendancePunches.AsNoTracking()
                .Where(p => userIds.Contains(p.UserId) && p.PunchTime >= punchFrom && p.PunchTime < punchTo)
                .Select(p => new { p.UserId, p.PunchTime, p.PunchType, p.IsValid, p.DeviceInfo })
                .ToListAsync(ct))
            .GroupBy(p => p.UserId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var recordsByUser = records.GroupBy(r => r.UserId).ToDictionary(g => g.Key, g => g.ToList());
        var rows = new List<ExportRow>();
        foreach (var user in users)
        {
            if (!recordsByUser.TryGetValue(user.Id, out var userRecords)) continue;
            var deptName = user.DepartmentId is { } did && deptNames.TryGetValue(did, out var dn) ? dn : "";

            foreach (var rec in userRecords)
            {
                shifts.TryGetValue((user.Id, rec.WorkDate), out var shift);
                var dayEnd = rec.WorkDate.AddDays(2).ToDateTime(TimeOnly.MinValue);
                var dayStart = rec.WorkDate.ToDateTime(TimeOnly.MinValue);
                var dayPunches = (punches.GetValueOrDefault(user.Id) ?? [])
                    .Where(p => p.PunchTime >= dayStart && p.PunchTime < dayEnd)
                    .Where(p => p.IsValid)
                    .OrderBy(p => p.PunchTime).ToList();

                var missing = rec.ClockInTime is null || rec.ClockOutTime is null;
                var sourceTexts = dayPunches
                    .Select(p => p.DeviceInfo)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x!.Trim())
                    .Distinct()
                    .ToList();
                var punchLocation = string.Join("、", sourceTexts);
                var isManual = dayPunches.Any(p =>
                        p.DeviceInfo?.StartsWith("管理员补卡", StringComparison.Ordinal) == true ||
                        p.DeviceInfo?.StartsWith("补卡审批", StringComparison.Ordinal) == true)
                    || (rec.ApprovalNote?.Contains("补卡", StringComparison.Ordinal) == true);
                var isField = dayPunches.Any(p => p.DeviceInfo?.Contains("外勤", StringComparison.Ordinal) == true);
                var punchType = isManual ? "补卡申请" : isField ? "外勤打卡" : "正常打卡";

                rows.Add(new ExportRow
                {
                    employeeNo = user.EmployeeNo,
                    employeeName = user.RealName,
                    deptName = deptName,
                    positionName = user.Position ?? "",
                    attendanceDate = rec.WorkDate.ToString("yyyy-MM-dd"),
                    shiftName = shift?.ShiftName ?? "",
                    clockInTime = rec.ClockInTime?.ToString("yyyy-MM-dd HH:mm") ?? "",
                    clockOutTime = rec.ClockOutTime?.ToString("yyyy-MM-dd HH:mm") ?? "",
                    actualWorkHours = (double)rec.ActualWorkHours,
                    overtimeHours = (double)rec.OvertimeHours,
                    leaveHours = (double)rec.LeaveHours,
                    punchLocation = punchLocation,
                    punchType = punchType,
                    lateMinutes = missing ? (int?)null : rec.LateMinutes,
                    earlyLeaveMinutes = missing ? (int?)null : rec.EarlyLeaveMinutes,
                    isMissingPunch = missing,
                    remark = rec.ApprovalNote ?? ""
                });
            }
        }

        rows = rows.OrderBy(x => x.attendanceDate).ThenBy(x => x.employeeNo).ToList();
        return Ok(Success(rows.Count, rows, DateTime.Now));
    }

    /// <summary>月度考勤汇总报表：按年月返回每人的工时、加班、请假、迟到早退等统计。</summary>
    [HttpPost("ExportMonthlySummary")]
    public async Task<IActionResult> ExportMonthlySummary([FromBody] ExportMonthlySummaryRequest? request, CancellationToken ct = default)
    {
        var denied = EnsureAccess();
        if (denied is not null) return denied;

        if (request?.year is not { } year || request.month is not { } month)
            return MonthlyFail("INVALID_REQUEST", "year、month 必填。");
        if (year is < 2000 or > 2100 || month is < 1 or > 12)
            return MonthlyFail("INVALID_MONTH", "year 必须在 2000-2100，month 必须在 1-12。");

        var deptIds = request.deptIds?.Where(x => x > 0).Distinct().ToList() ?? [];
        var employeeNos = request.userIds?
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim()).Distinct().ToList() ?? [];

        var usersQuery = db.Users.AsNoTracking()
            .Where(u => u.Role == UserRole.Employee && !u.IsAttendanceExempt);
        if (deptIds.Count > 0)
            usersQuery = usersQuery.Where(u => u.DepartmentId != null && deptIds.Contains(u.DepartmentId.Value));
        if (employeeNos.Count > 0)
            usersQuery = usersQuery.Where(u => employeeNos.Contains(u.EmployeeNo));

        var users = await usersQuery
            .Select(u => new { u.Id, u.EmployeeNo, u.RealName, u.Position, u.DepartmentId })
            .ToListAsync(ct);
        if (users.Count == 0)
            return Ok(MonthlySuccess(0, [], DateTime.Now));

        var userIds = users.Select(u => u.Id).ToList();
        var summaries = await db.MonthlyAttendanceSummaries.AsNoTracking()
            .Where(s => s.Year == year && s.Month == month && userIds.Contains(s.UserId))
            .ToListAsync(ct);
        if (summaries.Count > MaxRows)
            return MonthlyFail("ROW_LIMIT_EXCEEDED", $"本次查询超过 {MaxRows} 行，请按部门或工号缩小范围后重试。");

        var deptNames = await db.Departments.AsNoTracking()
            .Select(d => new { d.Id, d.DeptName })
            .ToDictionaryAsync(x => x.Id, x => x.DeptName, ct);
        var userById = users.ToDictionary(u => u.Id);
        var rows = summaries
            .Where(s => userById.ContainsKey(s.UserId))
            .Select(s =>
            {
                var user = userById[s.UserId];
                var deptName = user.DepartmentId is { } did && deptNames.TryGetValue(did, out var dn) ? dn : "";
                return new MonthlyExportRow
                {
                    employeeNo = user.EmployeeNo,
                    employeeName = user.RealName,
                    deptName = deptName,
                    positionName = user.Position ?? "",
                    year = s.Year,
                    month = s.Month,
                    expectedWorkdays = s.ExpectedWorkdays,
                    actualWorkdays = (double)s.ActualWorkdays,
                    totalWorkHours = (double)s.TotalWorkHours,
                    totalOvertimeHours = (double)s.TotalOvertimeHours,
                    leaveDays = (double)s.LeaveDays,
                    lateCount = s.LateCount,
                    earlyLeaveCount = s.EarlyLeaveCount,
                    absentDays = s.AbsentDays,
                    notPunchedCount = s.NotPunchedCount,
                    approvedCount = s.ApprovedCount,
                    updatedAt = s.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss")
                };
            })
            .OrderBy(x => x.employeeNo)
            .ToList();

        return Ok(MonthlySuccess(rows.Count, rows, DateTime.Now));
    }

    private static MonthlyExportResponse MonthlySuccess(int total, List<MonthlyExportRow> rows, DateTime exportTime) => new()
    {
        IsSuccess = true,
        Code = "200",
        ErrorMessage = "",
        Data = new MonthlyExportData
        {
            Total = total,
            ExportTime = exportTime.ToString("yyyy-MM-dd HH:mm:ss"),
            TaskId = "",
            Rows = rows
        }
    };

    private IActionResult MonthlyFail(string code, string message, int httpStatus = 200) =>
        StatusCode(httpStatus, new MonthlyExportResponse { IsSuccess = false, Code = code, ErrorMessage = message, Data = null });

    private static ExportResponse Success(int total, List<ExportRow> rows, DateTime exportTime) => new()
    {
        IsSuccess = true,
        Code = "200",
        ErrorMessage = "",
        Data = new ExportData
        {
            Total = total,
            ExportTime = exportTime.ToString("yyyy-MM-dd HH:mm:ss"),
            TaskId = "",
            Rows = rows
        }
    };

    private IActionResult Fail(string code, string message, int httpStatus = 200) =>
        StatusCode(httpStatus, new ExportResponse { IsSuccess = false, Code = code, ErrorMessage = message, Data = null });

    /// <summary>公开接口只做限流，不再校验 API Key。</summary>
    private IActionResult? EnsureAccess()
    {
        var max = integrationOptions.Value.RequestsPerMinute;
        if (max > 0)
        {
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (!RequestRateLimiter.TryAcquire($"attendance-export:{ip}", max, TimeSpan.FromMinutes(1), DateTime.Now, out var retryAfter))
            {
                Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                return Fail("RATE_LIMITED", "请求过于频繁，请稍后再试。", StatusCodes.Status429TooManyRequests);
            }
        }
        return null;
    }
}

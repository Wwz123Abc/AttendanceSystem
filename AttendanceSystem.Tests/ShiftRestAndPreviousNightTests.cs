using AttendanceSystem.Data;
using AttendanceSystem.Middlewares;
using AttendanceSystem.Models.Entities;
using AttendanceSystem.Models.Enums;
using AttendanceSystem.Pages.Admin;
using AttendanceSystem.Services.Implementations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using AttendanceSystem.Models.Options;

namespace AttendanceSystem.Tests;

/// <summary>批量排班：休息（取消当天排班）和"改白班时同时取消前一天夜班"。</summary>
public class ShiftRestAndPreviousNightTests : IDisposable
{
    private static readonly IOptions<AppSettingsOptions> AppOptions = Options.Create(new AppSettingsOptions());
    private readonly SqliteConnection _connection;

    public ShiftRestAndPreviousNightTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        using var db = CreateContext();
        db.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    private AttendanceDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AttendanceDbContext>().UseSqlite(_connection).Options);

    private static ShiftManageModel PageFor(AttendanceDbContext db, CurrentUser cu)
    {
        var http = new DefaultHttpContext();
        http.Items["CurrentUser"] = cu;
        var attendance = new AttendanceService(db, AppOptions, NullLogger<AttendanceService>.Instance);
        return new ShiftManageModel(db, new DeptScopeService(db), attendance, NullLogger<ShiftManageModel>.Instance)
        {
            PageContext = new PageContext { HttpContext = http }
        };
    }

    private (int UserId, int GroupId, int DayId, int NightId) Seed()
    {
        using var db = CreateContext();
        var group = new AttendanceGroup { GroupName = "测试组", HourlyWorkStartDate = new DateOnly(2026, 1, 1) };
        db.AttendanceGroups.Add(group);
        db.SaveChanges();
        var day = new ShiftSchedule { AttendanceGroupId = group.Id, ShiftName = "白班", WorkStartTime = new TimeOnly(8, 30), WorkEndTime = new TimeOnly(17, 30), IsCrossDay = false, StandardWorkHours = 8 };
        var night = new ShiftSchedule { AttendanceGroupId = group.Id, ShiftName = "晚班", WorkStartTime = new TimeOnly(20, 30), WorkEndTime = new TimeOnly(5, 30), IsCrossDay = true, StandardWorkHours = 8 };
        db.ShiftSchedules.AddRange(day, night);
        db.SaveChanges();
        var user = new User { EmployeeNo = "T001", RealName = "测试员工", PasswordHash = "x", IsActive = true, Role = UserRole.Employee, AttendanceGroupId = group.Id, HireDate = new DateOnly(2026, 1, 1) };
        db.Users.Add(user);
        db.SaveChanges();
        return (user.Id, group.Id, day.Id, night.Id);
    }

    private static DateOnly Future(int days) => DateOnly.FromDateTime(DateTime.Today).AddDays(days);

    [Fact]
    public async Task 休息排班_删除排班和没有打卡的旷工记录()
    {
        var (uid, _, dayId, _) = Seed();
        var date = Future(10);
        using (var db = CreateContext())
        {
            db.ShiftAssignments.Add(new ShiftAssignment { UserId = uid, WorkDate = date, ShiftScheduleId = dayId, CreatedAt = DateTime.Now });
            db.AttendanceRecords.Add(new AttendanceRecord { UserId = uid, WorkDate = date, AttendanceStatus = AttendanceStatus.Absent });
            await db.SaveChangesAsync();
        }

        using (var db = CreateContext())
        {
            var page = PageFor(db, new CurrentUser { UserId = 999, Role = UserRole.Admin });
            page.AssignShiftId = ShiftManageModel.RestShiftId;
            page.AssignStart = date.ToString("yyyy-MM-dd");
            page.AssignEnd = date.ToString("yyyy-MM-dd");
            page.AssignUserIds = [uid];
            await page.OnPostAssignAsync();
            Assert.True(string.IsNullOrEmpty(page.ErrorMessage), page.ErrorMessage);
        }

        using var check = CreateContext();
        Assert.False(await check.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == date));
        Assert.False(await check.AttendanceRecords.AnyAsync(r => r.UserId == uid && r.WorkDate == date));
    }

    [Fact]
    public async Task 目标日没有人能排班时_取消前一日夜班不能先保存()
    {
        var (uid, _, dayId, nightId) = Seed();
        var day = Future(10);
        var previousNight = day.AddDays(-1);
        using (var db = CreateContext())
        {
            var user = await db.Users.SingleAsync(u => u.Id == uid);
            user.HireDate = day.AddDays(1);   // 目标日还没入职，必然 count=0
            db.ShiftAssignments.Add(new ShiftAssignment { UserId = uid, WorkDate = previousNight, ShiftScheduleId = nightId, CreatedAt = DateTime.Now });
            db.AttendanceRecords.Add(new AttendanceRecord { UserId = uid, WorkDate = previousNight, AttendanceStatus = AttendanceStatus.Absent });
            await db.SaveChangesAsync();
        }

        using (var db = CreateContext())
        {
            var page = PageFor(db, new CurrentUser { UserId = 999, Role = UserRole.Admin });
            page.AssignShiftId = dayId;
            page.AssignStart = day.ToString("yyyy-MM-dd");
            page.AssignEnd = day.ToString("yyyy-MM-dd");
            page.AssignUserIds = [uid];
            await page.OnPostAssignAsync();
            Assert.Contains("未生成任何排班", page.ErrorMessage);
        }

        using var check = CreateContext();
        Assert.True(await check.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == previousNight));
        Assert.False(await check.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == day));
        Assert.True(await check.AttendanceRecords.AnyAsync(r => r.UserId == uid && r.WorkDate == previousNight));
    }

    [Fact]
    public async Task 夜转白时_自动把前一日夜班改为过渡班()
    {
        var (uid, _, dayId, nightId) = Seed();
        var day = Future(10);
        var previousNight = day.AddDays(-1);
        using (var db = CreateContext())
        {
            db.ShiftAssignments.Add(new ShiftAssignment { UserId = uid, WorkDate = previousNight, ShiftScheduleId = nightId, CreatedAt = DateTime.Now });
            db.AttendanceRecords.Add(new AttendanceRecord { UserId = uid, WorkDate = previousNight, AttendanceStatus = AttendanceStatus.Absent });
            await db.SaveChangesAsync();
        }

        using (var db = CreateContext())
        {
            var page = PageFor(db, new CurrentUser { UserId = 999, Role = UserRole.Admin });
            page.AssignShiftId = dayId;
            page.AssignStart = day.ToString("yyyy-MM-dd");
            page.AssignEnd = day.ToString("yyyy-MM-dd");
            page.AssignUserIds = [uid];
            await page.OnPostAssignAsync();
            Assert.True(string.IsNullOrEmpty(page.ErrorMessage), page.ErrorMessage);
        }

        using var final = CreateContext();
        Assert.False(await final.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == previousNight));
        Assert.True(await final.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == day && a.ShiftScheduleId == dayId));
        Assert.False(await final.AttendanceRecords.AnyAsync(r => r.UserId == uid && r.WorkDate == previousNight));
        Assert.True(await final.ShiftAssignmentLogs.AnyAsync(l => l.UserId == uid && l.WorkDate == previousNight && l.Action == "过渡班"));
    }

    [Fact]
    public async Task 当天白班已打卡时_不能直接改成夜班()
    {
        var (uid, _, dayId, nightId) = Seed();
        var today = DateOnly.FromDateTime(DateTime.Today);
        using (var db = CreateContext())
        {
            db.ShiftAssignments.Add(new ShiftAssignment { UserId = uid, WorkDate = today, ShiftScheduleId = dayId, CreatedAt = DateTime.Now });
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                UserId = uid, WorkDate = today, ClockInTime = today.ToDateTime(new TimeOnly(8, 30)), AttendanceStatus = AttendanceStatus.Normal
            });
            await db.SaveChangesAsync();
        }

        using (var db = CreateContext())
        {
            var page = PageFor(db, new CurrentUser { UserId = 999, Role = UserRole.Admin });
            page.AssignShiftId = nightId;
            page.AssignStart = today.ToString("yyyy-MM-dd");
            page.AssignEnd = today.ToString("yyyy-MM-dd");
            page.AssignUserIds = [uid];
            await page.OnPostAssignAsync();
            Assert.Contains("当天转班被阻止", page.ErrorMessage);
        }

        using var final = CreateContext();
        Assert.True(await final.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == today && a.ShiftScheduleId == dayId));
    }

    [Fact]
    public async Task 取消前一日夜班后_员工记录里显示休息而不是未排班()
    {
        var (uid, _, _, nightId) = Seed();
        var previousNight = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
        using (var db = CreateContext())
        {
            db.ShiftAssignmentLogs.Add(new ShiftAssignmentLog
            {
                UserId = uid,
                WorkDate = previousNight,
                OldShiftScheduleId = nightId,
                OldShiftName = "晚班",
                NewShiftScheduleId = null,
                Action = "取消（休息）",
                Source = "排班管理（取消前一日夜班）",
                CreatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();
        }

        using (var db = CreateContext())
        {
            var http = new DefaultHttpContext();
            http.Items["CurrentUser"] = new CurrentUser { UserId = 999, Role = UserRole.Admin };
            var page = new EmployeeRecordModel(db, new DeptScopeService(db), TimeProvider.System)
            {
                PageContext = new PageContext { HttpContext = http }
            };
            await page.OnGetAsync(null, uid, previousNight, previousNight);

            var rest = page.Shifts.Single(s => s.Date == previousNight);
            Assert.Equal("休息", rest.ShiftName);
            Assert.False(rest.Missing);
            Assert.True(rest.IsRest);

            var unscheduled = page.Shifts.Single(s => s.Date == previousNight.AddDays(2));
            Assert.Null(unscheduled.ShiftName);
            Assert.True(unscheduled.Missing);
        }
    }

    [Fact]
    public async Task 员工记录_取消的夜班显示为过渡班()
    {
        var (uid, _, _, nightId) = Seed();
        var previousNight = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
        using (var db = CreateContext())
        {
            db.ShiftAssignmentLogs.Add(new ShiftAssignmentLog
            {
                UserId = uid,
                WorkDate = previousNight,
                OldShiftScheduleId = nightId,
                OldShiftName = "晚班",
                NewShiftScheduleId = null,
                Action = "过渡班",
                Source = "排班管理（夜转白过渡）",
                CreatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();
        }

        using var db2 = CreateContext();
        var http = new DefaultHttpContext();
        http.Items["CurrentUser"] = new CurrentUser { UserId = 999, Role = UserRole.Admin };
        var page = new EmployeeRecordModel(db2, new DeptScopeService(db2), TimeProvider.System)
        {
            PageContext = new PageContext { HttpContext = http }
        };
        await page.OnGetAsync(null, uid, previousNight, previousNight);
        var row = page.Shifts.Single(s => s.Date == previousNight);
        Assert.Equal("过渡班", row.ShiftName);
        Assert.False(row.Missing);
    }

    [Fact]
    public async Task 当天夜转白且前夜没打卡_直接改为白班()
    {
        var (uid, _, dayId, nightId) = Seed();
        var today = DateOnly.FromDateTime(DateTime.Today);
        using (var db = CreateContext())
        {
            db.ShiftAssignments.Add(new ShiftAssignment { UserId = uid, WorkDate = today.AddDays(-1), ShiftScheduleId = nightId, CreatedAt = DateTime.Now });
            await db.SaveChangesAsync();
        }
        using (var db = CreateContext())
        {
            var page = PageFor(db, new CurrentUser { UserId = 999, Role = UserRole.Admin });
            page.AssignShiftId = dayId;
            page.AssignStart = today.ToString("yyyy-MM-dd");
            page.AssignEnd = today.ToString("yyyy-MM-dd");
            page.AssignUserIds = [uid];
            await page.OnPostAssignAsync();
            Assert.True(string.IsNullOrEmpty(page.ErrorMessage), page.ErrorMessage);
        }
        using var final = CreateContext();
        Assert.False(await final.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == today.AddDays(-1)));
        Assert.True(await final.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == today && a.ShiftScheduleId == dayId));
    }

    [Fact]
    public async Task 当天白转夜且今天没打白班卡_直接改为夜班()
    {
        var (uid, _, dayId, nightId) = Seed();
        var today = DateOnly.FromDateTime(DateTime.Today);
        using (var db = CreateContext())
        {
            db.ShiftAssignments.Add(new ShiftAssignment { UserId = uid, WorkDate = today, ShiftScheduleId = dayId, CreatedAt = DateTime.Now });
            await db.SaveChangesAsync();
        }
        using (var db = CreateContext())
        {
            var page = PageFor(db, new CurrentUser { UserId = 999, Role = UserRole.Admin });
            page.AssignShiftId = nightId;
            page.AssignStart = today.ToString("yyyy-MM-dd");
            page.AssignEnd = today.ToString("yyyy-MM-dd");
            page.AssignUserIds = [uid];
            await page.OnPostAssignAsync();
            Assert.True(string.IsNullOrEmpty(page.ErrorMessage), page.ErrorMessage);
        }
        using var final = CreateContext();
        Assert.True(await final.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == today && a.ShiftScheduleId == nightId));
    }

    [Fact]
    public async Task 当天已有白班打卡_二次确认后覆盖原班次和打卡()
    {
        var (uid, _, dayId, nightId) = Seed();
        var today = DateOnly.FromDateTime(DateTime.Today);
        using (var db = CreateContext())
        {
            db.ShiftAssignments.Add(new ShiftAssignment { UserId = uid, WorkDate = today, ShiftScheduleId = dayId, CreatedAt = DateTime.Now });
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                UserId = uid, WorkDate = today, ClockInTime = today.ToDateTime(new TimeOnly(8, 30)), AttendanceStatus = AttendanceStatus.Normal
            });
            db.AttendancePunches.Add(new AttendancePunch
            {
                UserId = uid, PunchTime = today.ToDateTime(new TimeOnly(8, 30)), PunchType = PunchType.ClockIn, IsValid = true
            });
            await db.SaveChangesAsync();
        }

        using (var db = CreateContext())
        {
            var page = PageFor(db, new CurrentUser { UserId = 999, Role = UserRole.Admin });
            page.AssignShiftId = nightId;
            page.AssignStart = today.ToString("yyyy-MM-dd");
            page.AssignEnd = today.ToString("yyyy-MM-dd");
            page.AssignUserIds = [uid];
            page.ForceSameDay = true;
            await page.OnPostAssignAsync();
            Assert.True(string.IsNullOrEmpty(page.ErrorMessage), page.ErrorMessage);
        }

        using var final = CreateContext();
        Assert.True(await final.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == today && a.ShiftScheduleId == nightId));
        Assert.False(await final.AttendancePunches.AnyAsync(p => p.UserId == uid && p.PunchTime >= today.ToDateTime(TimeOnly.MinValue) && p.PunchTime < today.AddDays(1).ToDateTime(TimeOnly.MinValue)));
        Assert.False(await final.AttendanceRecords.AnyAsync(r => r.UserId == uid && r.WorkDate == today && (r.ClockInTime != null || r.ClockOutTime != null)));
    }

    [Fact]
    public async Task 当天前夜已打卡_二次确认后覆盖夜班和打卡()
    {
        var (uid, _, dayId, nightId) = Seed();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var prev = today.AddDays(-1);
        using (var db = CreateContext())
        {
            db.ShiftAssignments.Add(new ShiftAssignment { UserId = uid, WorkDate = prev, ShiftScheduleId = nightId, CreatedAt = DateTime.Now });
            db.AttendanceRecords.Add(new AttendanceRecord
            {
                UserId = uid, WorkDate = prev, ClockInTime = prev.ToDateTime(new TimeOnly(20, 30)), AttendanceStatus = AttendanceStatus.Normal
            });
            db.AttendancePunches.Add(new AttendancePunch
            {
                UserId = uid, PunchTime = prev.ToDateTime(new TimeOnly(20, 30)), PunchType = PunchType.ClockIn, IsValid = true
            });
            await db.SaveChangesAsync();
        }

        using (var db = CreateContext())
        {
            var page = PageFor(db, new CurrentUser { UserId = 999, Role = UserRole.Admin });
            page.AssignShiftId = dayId;
            page.AssignStart = today.ToString("yyyy-MM-dd");
            page.AssignEnd = today.ToString("yyyy-MM-dd");
            page.AssignUserIds = [uid];
            page.ForceSameDay = true;
            await page.OnPostAssignAsync();
            Assert.True(string.IsNullOrEmpty(page.ErrorMessage), page.ErrorMessage);
        }

        using var final = CreateContext();
        Assert.True(await final.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == today && a.ShiftScheduleId == dayId));
        Assert.False(await final.ShiftAssignments.AnyAsync(a => a.UserId == uid && a.WorkDate == prev));
        Assert.False(await final.AttendancePunches.AnyAsync(p => p.UserId == uid && p.PunchTime >= prev.ToDateTime(new TimeOnly(12, 0)) && p.PunchTime < today.ToDateTime(new TimeOnly(12, 0))));
        Assert.False(await final.AttendanceRecords.AnyAsync(r => r.UserId == uid && r.WorkDate == prev && (r.ClockInTime != null || r.ClockOutTime != null)));
        Assert.True(await final.ShiftAssignmentLogs.AnyAsync(l => l.UserId == uid && l.WorkDate == prev && l.Action == "过渡班"));
    }
}

using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Serilog;
using AttendanceSystem.Data;
using AttendanceSystem.Helpers;
using AttendanceSystem.Middlewares;
using AttendanceSystem.Models.Enums;
using AttendanceSystem.Models.Exceptions;
using AttendanceSystem.Models.Options;
using AttendanceSystem.Services.BackgroundServices;
using AttendanceSystem.Services.Implementations;
using AttendanceSystem.Services.Interfaces;

// 这是整个程序的“启动入口”：从上到下配置好各种功能，最后启动网站。
// 大致顺序：配置日志 → 注册各种服务 → 组装管线 → 运行。

// .NET Core 默认不认识 GBK 这种老编码，考勤机的 PUSH 协议用的就是 GBK，这里注册一下才能正常解析
System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

// 先配一个临时日志器（启动早期就能打日志）
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

var builder = WebApplication.CreateBuilder(args);   // 创建“程序构建器”

// 用 Serilog 接管日志，配置从 appsettings.json 读
builder.Host.UseSerilog((ctx, lc) => lc.ReadFrom.Configuration(ctx.Configuration));

// ── 数据库：MariaDB（用 EF Core + Pomelo 驱动连接）─────────────────────────────
var connStr = builder.Configuration.GetConnectionString("Default")!;   // 从配置取连接串
builder.Services.AddDbContext<AttendanceDbContext>(options =>
    options.UseMySql(connStr,
        ServerVersion.AutoDetect(connStr),   // 自动识别数据库版本
        mysql =>
        {
            mysql.CommandTimeout(60);         // 单条命令最多等 60 秒
            mysql.EnableRetryOnFailure(3);    // 失败自动重试 3 次
        }));

// ── 应用配置：把 appsettings.json 的 AppSettings 节读成强类型对象 ───────────────
builder.Services.Configure<AppSettingsOptions>(
    builder.Configuration.GetSection(AppSettingsOptions.SectionName));
var appSettings = builder.Configuration.GetSection(AppSettingsOptions.SectionName)
                      .Get<AppSettingsOptions>() ?? new AppSettingsOptions();

// 上传目录必须叫 uploads：PrivateFilesController 的路由前缀（[Route("uploads")]）和读取时补的目录层级都是写死的
// "uploads"，而上传（写入）那头读的是这个配置项。哪天有人把 UploadPath 改成别的，上传会落到新目录、读取仍找
// uploads，所有身份证照/人脸照/附件全部 404（5fb8cc4 刚修过的就是这类故障）——所以启动时直接拦下来（2026-09-24 审查修复）
if (!string.Equals(appSettings.UploadPath.Trim('/', '\\'), "uploads", StringComparison.Ordinal))
    throw new InvalidOperationException(
        $"AppSettings:UploadPath 目前只能是 \"uploads\"（当前是 \"{appSettings.UploadPath}\"）：私有文件读取接口的路由和目录是写死的，改了会导致所有照片/附件打不开。如需修改请同时改 PrivateFilesController。");

// ── 登录加密密钥：存到磁盘，重启/部署后大家不会被踢下线 ─────────────────────────
// 登录票据(Cookie)和防跨站令牌(Antiforgery)都是用 DataProtection 的密钥加解密的。不配置时密钥只在内存里，
// 每次重启都重新生成——所有人的登录票据、已打开页面里的表单令牌一起作废，日志里还会刷"key not found in key ring"。
// 这里把密钥写到 content root 下的 PrivateUploads/dp-keys：跟身份证照同一个（程序本来就要能写的）目录，
// 在 wwwroot 之外、不会被静态文件下发；部署是"解压覆盖"，不会动这个目录。密钥文件是明文 XML，
// 保护方式跟 appsettings.Production.json 里的数据库密码一样——靠服务器文件权限，所以不要把它复制到别处或提交进仓库。
// 必须固定 ApplicationName，否则密钥会跟着"程序所在路径"走，换目录部署就等于换了一套密钥。
var dataProtectionKeysDir = Path.Combine(PrivateFileStorage.GetRoot(builder.Environment), "dp-keys");
Directory.CreateDirectory(dataProtectionKeysDir);   // 建不出来/没写权限就在启动时直接报错，而不是等第一个人登录才炸
builder.Services.AddDataProtection()
    .SetApplicationName("AttendanceSystem")
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysDir));

// 高德地图 Web端(JS API) 配置：考勤组管理页"打卡地点"用来做地址搜索/地图选点
builder.Services.Configure<AMapOptions>(
    builder.Configuration.GetSection(AMapOptions.SectionName));

// ── 登录认证：用 Cookie 记住登录状态 ─────────────────────────────────────────────
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath         = "/Login";                // 没登录时跳到这
        options.LogoutPath        = "/Logout";
        options.AccessDeniedPath  = "/Login?denied=1";       // 权限不足跳到这
        options.ExpireTimeSpan    = TimeSpan.FromHours(appSettings.TokenExpireHours);  // 登录多久过期
        options.SlidingExpiration = true;                    // 有活动就自动续期

        // 登录票据 Cookie：显式声明（跟 ASP.NET Core 默认值一致，只是不留给"没配置"的模糊状态）。
        // HttpOnly=true：JS 读不到票据，挡 XSS 窃取会话；SameSite=Lax：跨站的 POST/AJAX 请求不会带上
        // 这个 Cookie，是 CSRF 的第一道防线。SecurePolicy=Always：票据只在 HTTPS 下才会被发送，防中间人
        // 窃取——整条链路（nginx 反向代理 15080/443 端口终结 HTTPS，转发时带 X-Forwarded-Proto，
        // 下面 app.UseForwardedHeaders() 会据此还原 Request.IsHttps）现在已经确认全程走 HTTPS，
        // 可以从 SameAsRequest 收紧成 Always 了。
        options.Cookie.HttpOnly     = true;
        options.Cookie.SameSite     = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;

        // 网页请求没登录/无权限 → 跳转登录页（默认行为）；
        // 但 /api 接口请求不能跳转，否则调用方拿到的是 302 重定向而不是 401/403，
        // 无法正确判断“未登录”还是“无权限”（报表导出等接口调用方都靠状态码判断）。
        var redirectToLogin = options.Events.OnRedirectToLogin;
        options.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }
            return redirectToLogin(ctx);
        };
        var redirectToAccessDenied = options.Events.OnRedirectToAccessDenied;
        options.Events.OnRedirectToAccessDenied = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            return redirectToAccessDenied(ctx);
        };

        // [Authorize(Policy = "ManagePolicy"/"ApprovePolicy")] 走的是 RequireRole，检查的是 Cookie
        // 登录时签发的角色标签——而这个校验发生在 app.UseAuthorization()，比 CurrentUserMiddleware
        // 每请求查库刷新角色还要早（见 Program.cs 管线顺序）。也就是说：总部把一个管理员/主管降职为
        // 普通员工，只要没有同时停用账号，此人在 Cookie 有效期内（SlidingExpiration 会一直续期）对
        // 所有靠这两个策略把关的功能一直有权限，要等他自己退出登录才失效——这跟 CurrentUserMiddleware
        // 注释里"改了立刻生效，不用等重新登录"的设计初衷矛盾。这里在鉴权环节之前先把角色核对一遍：
        // 账号停用/查不到直接判失效；角色变了就用最新角色重建身份，同一个请求里马上生效
        // （发现于 2026-09-18 数据核查）。
        options.Events.OnValidatePrincipal = async ctx =>
        {
            var userIdStr = ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userIdStr is null || !int.TryParse(userIdStr, out var userId))
            {
                ctx.RejectPrincipal();
                return;
            }

            var db   = ctx.HttpContext.RequestServices.GetRequiredService<AttendanceDbContext>();
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);

            if (user is null || !user.IsActive)
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }

            // 角色变了就用数据库最新数据重建身份标签，同一个请求里马上生效，不用等重新登录——
            // 跟登录时用同一个 AuthClaimsFactory，避免两处各写一份建 Claims 的逻辑。
            if (ctx.Principal?.FindFirstValue(ClaimTypes.Role) != user.Role.ToString())
            {
                var identity = new ClaimsIdentity(AuthClaimsFactory.BuildUserClaims(user), CookieAuthenticationDefaults.AuthenticationScheme);
                ctx.ReplacePrincipal(new ClaimsPrincipal(identity));
                ctx.ShouldRenew = true;
            }
        };
    });

// ── 授权策略：定义两种“权限门槛” ─────────────────────────────────────────────────
builder.Services.AddAuthorization(options =>
{
    // 管理类：管理员、文员
    options.AddPolicy("ManagePolicy", p =>
        p.RequireRole(nameof(UserRole.Admin), nameof(UserRole.Clerk)));
    // 审批类：管理员、文员、主管、班组长
    options.AddPolicy("ApprovePolicy", p =>
        p.RequireRole(nameof(UserRole.Admin), nameof(UserRole.Clerk),
                      nameof(UserRole.Supervisor), nameof(UserRole.TeamLeader)));
});

// ── 注册业务服务：注册后，控制器/页面就能“拿来即用”（依赖注入）────────────────────
builder.Services.AddSingleton(TimeProvider.System);   // 业务代码取时间都走它（clock.LocalNow()），测试里可换成假时钟
builder.Services.AddScoped<IUserService,           UserService>();
builder.Services.AddScoped<IAttendanceService,     AttendanceService>();
builder.Services.AddScoped<IApprovalService,       ApprovalService>();
builder.Services.AddScoped<IAttendanceGroupService, AttendanceGroupService>();
builder.Services.AddScoped<IEmployeeRegistrationService, EmployeeRegistrationService>();
builder.Services.AddScoped<IAnnouncementService,   AnnouncementService>();
builder.Services.AddScoped<IDeptScopeService,      DeptScopeService>();
builder.Services.AddScoped<IAttendanceDisputeService, AttendanceDisputeService>();

// ── 阿里云人脸识别（打卡用：活体检测 + 1:1 人脸比对）────────────────────────────────
builder.Services.Configure<AliyunFaceOptions>(
    builder.Configuration.GetSection(AliyunFaceOptions.SectionName));
builder.Services.AddScoped<IAliyunFaceClient, AliyunFaceClient>();

// ── 熵基（ZKTeco）考勤机 PUSH 协议对接 ─────────────────────────────────────────────
builder.Services.Configure<ZKDeviceOptions>(
    builder.Configuration.GetSection(ZKDeviceOptions.SectionName));
builder.Services.AddScoped<IZKDeviceSyncService, ZKDeviceSyncService>();

// ── 外部系统只读集成接口：密钥只从环境变量 ATTENDANCE_INTEGRATION_API_KEY 读取 ─────────
builder.Services.Configure<IntegrationOptions>(
    builder.Configuration.GetSection(IntegrationOptions.SectionName));
builder.Services.AddOptions<IntegrationOptions>()
    .PostConfigure<IConfiguration>((o, config) =>
    {
        if (string.IsNullOrWhiteSpace(o.ApiKey))
            o.ApiKey = config["ATTENDANCE_INTEGRATION_API_KEY"];
    });

// ── 智能助手（AGENT）：DeepSeek 对话引擎 + 会话编排 + 动作审核 ────────────────────
// 密钥约定：ApiKey 不写进 appsettings，从环境变量 AGENT_API_KEY 读取。
builder.Services.Configure<AgentOptions>(
    builder.Configuration.GetSection(AgentOptions.SectionName));
builder.Services.AddOptions<AgentOptions>()
    .PostConfigure<IConfiguration>((o, config) =>
    {
        if (string.IsNullOrWhiteSpace(o.ApiKey))
            o.ApiKey = config["AGENT_API_KEY"];
    });
builder.Services.AddHttpClient("agent", c =>
{
    c.Timeout = TimeSpan.FromSeconds(100);
});
builder.Services.AddScoped<IAgentEngine, DeepSeekAgentEngine>();
builder.Services.AddScoped<IAgentService,  AgentService>();
builder.Services.AddScoped<IAgentToolExecutor, AgentToolExecutor>();
builder.Services.AddScoped<IAgentActionService, AgentActionService>();

// ── 网页(Razor Pages) + 接口(Web API)──────────────────────────────────────────
builder.Services.AddRazorPages(options =>
{
    // 全局兜底：默认要求登录才能访问任何页面，而不是"没标注就是能匿名访问"——现在每个页面
    // 都已经手动加了正确的 [Authorize]/[AllowAnonymous] 标注，这里只是加一道安全网，防止以后
    // 新增页面时漏加标注，从"忘写即裸奔"变成"忘写也仍然要求登录"。
    options.Conventions.AuthorizeFolder("/");
    options.Conventions.AllowAnonymousToPage("/Login");
    options.Conventions.AllowAnonymousToPage("/Logout");
    options.Conventions.AllowAnonymousToPage("/Employee/SelfRegister");
})
.AddMvcOptions(options =>
{
    // 2026-11-23：日期/时间统一用手输容错绑定，不依赖浏览器原生控件提交的固定格式
    options.ModelBinderProviders.Insert(0, new AttendanceSystem.ModelBinding.FlexibleDateTimeModelBinderProvider());
});
builder.Services.AddControllers()
    .AddJsonOptions(o =>
    {
        // 接口返回的 JSON：字段名用小驼峰(camelCase)，并忽略值为 null 的字段
        o.JsonSerializerOptions.PropertyNamingPolicy =
            System.Text.Json.JsonNamingPolicy.CamelCase;
        o.JsonSerializerOptions.DefaultIgnoreCondition =
            System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    });

builder.Services.AddHttpContextAccessor();

// 后台定时任务（旷工标记 + 月度汇总）
builder.Services.AddHostedService<AttendanceBackgroundService>();

// 文件上传限制：整个上传请求体上限 50MB（约相当于 5 个 10MB 附件）
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = 50 * 1024 * 1024;
});
// Kestrel 自己的请求体上限默认约 28.6MB，比上面 FormOptions 的 50MB 更低——不放开的话，
// 28.6MB~50MB 之间的请求还没轮到 FormOptions 校验，就已经被 Kestrel 直接拒绝了
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 50 * 1024 * 1024);

// ── 按 IP 的请求限流：登录、匿名自助登记这两个入口没有账号锁定之外的保护，
// 一个 IP 可以对着大量不同工号做密码喷洒、或者匿名反复刷传登记照片占存储——这里按来源 IP 兜底限速
// （跟按工号锁定是两道独立的防线，互不影响，也不影响正常用户偶尔手滑多点几次）────────────────────
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = (ctx, _) =>
    {
        ctx.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
        return new ValueTask(ctx.HttpContext.Response.WriteAsync("请求过于频繁，请稍后再试"));
    };

    // 只给提交登录（POST）限流：打开登录页的 GET 不计数，否则分公司同一出口 IP 早高峰大家同时打开登录页就可能打不开
    options.AddPolicy("LoginPolicy", httpContext => HttpMethods.IsPost(httpContext.Request.Method)
        ? RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
        : RateLimitPartition.GetNoLimiter("login-get"));

    // 同登录页：只限制提交（POST），打开页面不计数——新员工集中入职时大家连同一个 Wi-Fi、出口 IP 相同，
    // 打开页面也算的话每分钟只够 5 个人
    options.AddPolicy("SelfRegisterPolicy", httpContext => HttpMethods.IsPost(httpContext.Request.Method)
        ? RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
        : RateLimitPartition.GetNoLimiter("self-register-get"));

    // 提交审批申请：登录用户账号已经保证了身份，这里限流只是为了挡脚本刷单——每次提交都会触发一条
    // 给审批人的通知，30/分钟对正常手动操作足够宽松，只拦真正的批量脚本
    options.AddPolicy("ApprovalSubmitPolicy", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

// ── 以上是“注册阶段”，下面 Build 之后进入“运行阶段”────────────────────────────────
var app = builder.Build();

// 时区自检（2026-11-06 审计 R4）：业务日期、跨天归属、零点边界全部按"服务器本地时区"算
// （TimeProvider.System.GetLocalNow()）。服务器时区如果不是 +08:00，所有考勤日会整体错位，
// 而错位是静默的（数据看起来"正常"但都早/晚了几个小时）——所以启动时明确打一条错误日志。
// 故意不抛异常让服务起不来：时区配错时继续跑只是数据错，直接不启动会让员工打不了卡。
var sysTz = TimeZoneInfo.Local;
if (sysTz.BaseUtcOffset == TimeSpan.FromHours(8))
    app.Logger.LogInformation("时区自检通过：{TimeZone}", sysTz.Id);
else
    app.Logger.LogError("时区自检失败：服务器时区是 {TimeZone}（UTC{Offset}），不是 +08:00；考勤日期/跨天归属/零点边界都会整体错位，请把服务器时区改成 Asia/Shanghai",
        sysTz.Id, sysTz.BaseUtcOffset);

// 开发环境：启动时自动建表/更新表结构（迁移）；生产环境的建表走部署时手动执行的 migrate.sql
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    var dbCtx = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
    try
    {
        await dbCtx.Database.MigrateAsync();   // 自动迁移
        Log.Information("数据库迁移完成");
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "数据库迁移失败，请检查连接字符串（appsettings.json）和 MariaDB 服务");
    }
}

// 播种默认管理员：不论什么环境，只要表已建好且库里还没有用户，就创建 admin / Admin@123
{
    using var scope = app.Services.CreateScope();
    var dbCtx = scope.ServiceProvider.GetRequiredService<AttendanceDbContext>();
    try
    {
        await SeedAdminAsync(dbCtx);
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "播种默认管理员账号失败，请检查数据库表是否已建好");
    }
}

// 读出管理员在"饭点设置"页保存的饭点时段（没保存过、或表还没建好，就用默认值）
{
    using var scope = app.Services.CreateScope();
    try
    {
        await AttendanceSystem.Helpers.UnpaidBreakSettings.LoadAsync(scope.ServiceProvider.GetRequiredService<AttendanceDbContext>());
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "读取饭点时段设置失败，先使用默认值（如果还没跑迁移，请先执行 migrate.sql）");
    }
}

// 播种：如果库里一个用户都没有，就创建默认部门/考勤组和管理员账号 admin / Admin@123
static async Task SeedAdminAsync(AttendanceDbContext db)
{
    if (await db.Users.AnyAsync()) return;   // 已有用户就不播种

    var dept = await db.Departments.FirstOrDefaultAsync()
               ?? new AttendanceSystem.Models.Entities.Department
                  { DeptName = "总公司", DeptCode = "HQ", IsActive = true, CreatedAt = DateTime.Now };
    if (dept.Id == 0) { db.Departments.Add(dept); await db.SaveChangesAsync(); }

    var group = await db.AttendanceGroups.FirstOrDefaultAsync()
                ?? new AttendanceSystem.Models.Entities.AttendanceGroup
                   { GroupName = "总公司考勤组", IsActive = true, CreatedAt = DateTime.Now };
    if (group.Id == 0) { db.AttendanceGroups.Add(group); await db.SaveChangesAsync(); }

    db.Users.Add(new AttendanceSystem.Models.Entities.User
    {
        EmployeeNo        = "admin",
        RealName          = "系统管理员",
        PasswordHash      = AttendanceSystem.Services.Implementations.UserService.HashPassword("Admin@123"),
        Role              = AttendanceSystem.Models.Enums.UserRole.Admin,
        DepartmentId      = dept.Id,
        AttendanceGroupId = group.Id,
        IsActive          = true,
        CreatedAt         = DateTime.Now,
        UpdatedAt         = DateTime.Now
    });
    await db.SaveChangesAsync();
    Log.Information("已创建默认管理员账号：admin / Admin@123");
}

// 生产环境前面挂了 nginx 反向代理终结 HTTPS，nginx 转发给本程序的是 http://127.0.0.1:5080，
// 不加这个的话 Request.Scheme 永远只会看到 nginx 转发用的 "http"，不知道用户实际访问的是 https——
// 扫码登记二维码等地方拼的 URL 会一直生成 http:// 开头的链接，跟现在网站已经是 HTTPS-only 对不上。
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    // nginx 和本程序在同一台机器上，转发来源固定是回环地址——这两行只是把 ASP.NET Core
    // 默认就信任回环地址的隐式规则显式写出来，不是新增信任范围
    KnownProxies = { IPAddress.Loopback, IPAddress.IPv6Loopback }
});

app.UseSerilogRequestLogging();   // 记录每个请求的日志

// 全局异常兜底（开发/生产环境都注册，之前只在生产环境注册，导致开发环境未捕获异常时是一片空白，不好排查）：
// ① 已知的“业务校验”异常（InvalidOperationException/KeyNotFoundException，服务层专门用来抛用户能看懂的提示语，
//    例如“工号已存在”“账号已停用”）→ 翻译成对应的 400/404 状态码 + 原始提示语，而不是笼统的 500；
//    这类异常此前只有 Razor 页面自己 try/catch 了，Web API 控制器（登录、建员工等）没接住，会直接变成 500。
// ② 其余未预期的异常 → 生产环境回统一友好文案，开发环境回异常详情方便排查。
// 接口请求(/api)回 JSON，网页请求回 HTML。
app.UseExceptionHandler(errApp => errApp.Run(async context =>
{
    var error = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    var isDev = app.Environment.IsDevelopment();

    var (status, message) = error switch
    {
        // 只有"本程序自己的代码"抛出的 InvalidOperationException 才是给用户看的业务提示；EF Core/框架内部也会抛这个类型
        // （跟踪冲突、查询翻译失败……），原文可能带出内部细节，按未预期异常走下面的 500 + 通用文案（2026-09-24 第 11 轮审查）
        BusinessException => (StatusCodes.Status400BadRequest, error.Message),   // 明确标记的业务提示，原文展示
        InvalidOperationException when error.TargetSite?.DeclaringType?.Assembly == typeof(Program).Assembly
            => (StatusCodes.Status400BadRequest, error.Message),
        KeyNotFoundException      => (StatusCodes.Status404NotFound, error.Message),
        _ => (StatusCodes.Status500InternalServerError,
              isDev && error is not null ? error.ToString()
              : error is not null ? AttendanceSystem.Helpers.ErrorReport.Describe(error, "服务器内部错误，请稍后重试或联系管理员", context)
              : "服务器内部错误，请稍后重试或联系管理员")
    };

    context.Response.StatusCode = status;
    if (context.Request.Path.StartsWithSegments("/api"))   // 接口请求
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(new { success = false, message });
    }
    else   // 网页请求
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(
            "<meta charset=\"utf-8\"><div style=\"text-align:center;margin-top:80px;font-family:'微软雅黑'\">" +
            $"<h2>系统出错了</h2><p style=\"color:#888;white-space:pre-wrap;text-align:left;max-width:900px;margin:0 auto\">{System.Net.WebUtility.HtmlEncode(message)}</p>" +
            "<p><a href=\"/\">返回首页</a></p></div>");
    }
}));

// ── 请求处理管线：每个请求按下面顺序依次经过这些“关卡”────────────────────────────

// 考勤机上传数据的接口要在控制器方法里自己手动读原始请求体（ZKDeviceController.ReadBodyBytesAsync）。
// 如果设备这次请求恰好带了 Content-Type: application/x-www-form-urlencoded 之类的表单类型，
// ASP.NET Core 的模型绑定管线会在路由匹配之后、控制器方法真正执行之前，自己先把请求体当表单读一遍
// （哪怕控制器的参数根本不需要表单数据），等控制器方法自己再读 Request.Body 时就已经读到空的了——
// 这里在最前面就把请求体设成"可重复读"，这样不管中间谁读过一次，后面还能从头再读一遍，不会丢数据。
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/iclock"))
        context.Request.EnableBuffering();
    await next();
});

app.UseStaticFiles();                          // 静态文件(css/js/图片)
app.UseRouting();                              // 路由（决定请求交给谁处理）
app.UseRateLimiter();                          // 按 IP 限流（必须在 UseRouting 之后，这样才能按匹配到的 endpoint 找到对应策略）
app.UseAuthentication();                       // 认证（你是谁）
app.UseAuthorization();                        // 授权（你有没有权限）
app.UseMiddleware<CurrentUserMiddleware>();    // 自定义关卡：停用账号踢下线 + 记录当前用户

app.MapRazorPages();      // 网页
app.MapControllers();     // 接口

// 访问根路径 "/"：已登录就按角色直接跳目标首页，没登录才跳登录页
// （以前不管有没有登录都先跳 /Login，登录页自己再判断一次已登录就跳首页，多绕一次）
app.MapGet("/", ctx =>
{
    if (ctx.User.Identity?.IsAuthenticated == true)
    {
        var roleStr = ctx.User.FindFirst(ClaimTypes.Role)?.Value;
        Enum.TryParse<UserRole>(roleStr, out var role);
        ctx.Response.Redirect(AttendanceSystem.Pages.LoginModel.HomeUrl(role));
    }
    else
    {
        ctx.Response.Redirect("/Login");
    }
    return Task.CompletedTask;
});

await app.RunAsync();   // 启动网站，开始接收请求

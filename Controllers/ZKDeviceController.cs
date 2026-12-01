using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using AttendanceSystem.Data;
using AttendanceSystem.Helpers;
using AttendanceSystem.Models.Options;
using AttendanceSystem.Services.Interfaces;

namespace AttendanceSystem.Controllers;

/// <summary>
/// 熵基（ZKTeco）考勤机 PUSH 通讯协议对接：这几个路径是写死在设备固件里的，不能改名字。
/// 整体流程：设备开机联网 → GET /iclock/cdata 初始化握手 → 定期 GET /iclock/getrequest 心跳
/// （服务器可以顺便夹带要下发给设备的命令）→ 有打卡数据时 POST /iclock/cdata 主动推上来。
/// 这几个接口设备直接匿名调用，没有登录 Cookie，靠设备序列号（SN）白名单做来源校验，不走 [Authorize]。
/// </summary>
[ApiController]
public class ZKDeviceController(
    AttendanceDbContext db,
    IZKDeviceSyncService syncService,
    IOptions<ZKDeviceOptions> options,
    IOptions<AppSettingsOptions> appOptions,
    IWebHostEnvironment env,
    ILogger<ZKDeviceController> logger) : ControllerBase
{
    private static readonly Encoding Gbk = Encoding.GetEncoding("GBK");
    private readonly ZKDeviceOptions _opt = options.Value;

    /// <summary>设备序列号是否在数据库白名单里、且是启用状态（"考勤机管理"页面维护这张表）。</summary>
    private async Task<bool> IsKnownDeviceAsync(string? sn, CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(sn) &&
        await db.ZKDevices.AnyAsync(d => d.SN == sn && d.IsActive, ct);

    // 考勤机这几个接口是纯匿名的（靠 SN 白名单校验来源，见类注释），门槛只有"知道/猜到一个白名单里的
    // SN"——这本身就是 H2 的已知风险；这里加的不是拦截（拦截需要签名机制，设备固件支不支持还没确认），
    // 是"看得见"：同一个不认识的 SN 在一段时间内反复来敲这几个接口，大概率不是设备正常行为（正常设备
    // 一开机注册成功后 SN 就一直是同一个认识的），更像是在扫描/枚举 SN——用一个内存计数器跟踪，
    // 跨过阈值报一条 Error 级别的日志，运维接了日志告警的话能第一时间看到。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Count, DateTime WindowStart)>
        UnknownSnAttempts = new();
    private const int UnknownSnAlertThreshold = 20;
    private static readonly TimeSpan UnknownSnAlertWindow = TimeSpan.FromMinutes(10);

    private void LogUnknownDeviceAttempt(string? sn, string endpoint)
    {
        // 计数器的 key 就是调用方传来的 SN：随机 SN 灌注会让字典无限变大（内存线性增长）。所以 key 限长（超长的
        // 统一记成一个），并且字典条目太多时整体清空——只是"看得见异常"的辅助计数，清了最多晚一点报警
        var key = string.IsNullOrWhiteSpace(sn) ? "(空)" : sn.Length > 50 ? "(超长SN)" : sn;
        if (UnknownSnAttempts.Count > 2000) UnknownSnAttempts.Clear();
        var now   = DateTime.Now;
        var entry = UnknownSnAttempts.AddOrUpdate(key,
            _ => (1, now),
            (_, old) => now - old.WindowStart > UnknownSnAlertWindow ? (1, now) : (old.Count + 1, old.WindowStart));

        // 这几个接口是匿名的，被刷（随便换 SN 狂敲）时每个请求一条 Warning 会写满日志盘：同一个 SN 每个窗口里
        // 只完整记前 5 次、之后每 100 次记一条，次数照样累计，阈值那条 Error 报警不受影响（2026-10-06 复核）
        if (entry.Count <= 5 || entry.Count % 100 == 0)
            logger.LogWarning("未知/未启用设备序列号尝试访问考勤机接口 {Endpoint}：SN={SN}，来源IP={RemoteIp}（本窗口第 {Count} 次）",
                endpoint, key, HttpContext.Connection.RemoteIpAddress, entry.Count);

        if (entry.Count == UnknownSnAlertThreshold)   // 只在刚跨过阈值那一次报警，不用每次都刷屏
            logger.LogError(
                "告警：序列号 {SN} 在最近 {Minutes} 分钟内已有 {Count} 次未通过白名单校验的访问尝试，" +
                "疑似在扫描/枚举设备序列号，建议核查来源 IP", key, UnknownSnAlertWindow.TotalMinutes, entry.Count);
    }

    /// <summary>记录这台设备最近一次成功通信的时间，供后台页面显示在线/离线。</summary>
    private Task TouchLastSeenAsync(string sn, CancellationToken ct = default) =>
        db.ZKDevices.Where(d => d.SN == sn)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, DateTime.Now), ct);

    /// <summary>初始化握手：设备开机/联网后第一个请求，服务器返回配置块，设备收到后开始定期心跳。</summary>
    [HttpGet("/iclock/cdata")]
    public async Task<IActionResult> Init([FromQuery] string? SN, [FromQuery] string? options, [FromQuery] string? language,
        [FromQuery] string? pushver, [FromQuery] string? PushOptionsFlag, CancellationToken ct)
    {
        logger.LogInformation("考勤机初始化请求：SN={SN}, options={Options}, pushver={PushVer}", SN, options, pushver);
        if (!await IsKnownDeviceAsync(SN, ct))
        {
            LogUnknownDeviceAttempt(SN, nameof(Init));
            return Content("UNKNOWN DEVICE", "text/plain", Gbk);
        }
        await TouchLastSeenAsync(SN!, ct);

        var sb = new StringBuilder();
        sb.Append("GET OPTION FROM: ").Append(SN);
        sb.Append("\nATTLOGStamp=None");
        sb.Append("\nOPERLOGStamp=None");
        sb.Append("\nATTPHOTOStamp=None");
        sb.Append("\nErrorDelay=30");
        sb.Append("\nDelay=").Append(_opt.HeartbeatIntervalSeconds);
        sb.Append("\nTimeZone=8");
        sb.Append("\nRealtime=1");           // 有打卡就立即推，不等心跳周期
        sb.Append("\nEncrypt=None");
        sb.Append('\n');
        return Content(sb.ToString(), "text/plain", Gbk);
    }

    /// <summary>
    /// 设备照片/文件上传。当前系统不保存考勤抓拍照片，但必须返回 OK：
    /// 部分 xFace 固件打开照片上传后会一直 POST /iclock/fdata，若 404 会卡在重试里，
    /// 导致后面的打卡记录（ATTLOG）一直不推。这里确认设备合法后接收并丢弃，让设备继续上传打卡数据。
    /// </summary>
    [HttpPost("/iclock/fdata")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<IActionResult> UploadFile([FromQuery] string? SN, [FromQuery] string? table, CancellationToken ct)
    {
        if (!await IsKnownDeviceAsync(SN, ct))
        {
            LogUnknownDeviceAttempt(SN, nameof(UploadFile));
            return Content("UNKNOWN DEVICE", "text/plain", Gbk);
        }
        await TouchLastSeenAsync(SN!, ct);

        // 照片内容不落库、不落盘；读取掉请求体，避免设备认为连接没被消费而重试。
        var bodyBytes = await ReadBodyBytesAsync();
        logger.LogDebug("考勤机 {SN} 上传文件数据 table={Table} 长度={Length}，已接收并忽略", SN, table, bodyBytes.Length);
        return Content("OK", "text/plain", Gbk);
    }

    /// <summary>数据上传：设备真正推数据的地方，用 table 区分数据类型。</summary>
    [HttpPost("/iclock/cdata")]
    [RequestSizeLimit(10 * 1024 * 1024)]   // 匿名接口：单次上传最多 10MB（打卡记录/抓拍照远小于这个数），不再只靠全局 50MB
    public async Task<IActionResult> Upload([FromQuery] string? SN, [FromQuery] string? table, CancellationToken ct)
    {
        if (!await IsKnownDeviceAsync(SN, ct))
        {
            LogUnknownDeviceAttempt(SN, nameof(Upload));
            return Content("UNKNOWN DEVICE", "text/plain", Gbk);
        }
        await TouchLastSeenAsync(SN!, ct);

        var bodyBytes = await ReadBodyBytesAsync();

        try
        {
            if (string.Equals(table, "ATTLOG", StringComparison.OrdinalIgnoreCase))
            {
                var text = Gbk.GetString(bodyBytes);
                var rows = ParseAttLog(text, SN!);
                await syncService.ProcessAttLogAsync(SN!, rows, ct);
                logger.LogInformation("考勤机 {SN} 推送打卡记录 {Count} 条", SN, rows.Count);
            }
            else if (string.Equals(table, "ATTPHOTO", StringComparison.OrdinalIgnoreCase))
            {
                await SaveAttPhotoAsync(SN!, bodyBytes);
            }
            else
            {
                // 不认识的 table 类型，只记长度和前 200 个字符方便排查是什么数据——不要把整个请求体
                // （GBK 解码出来的二进制内容，可能很大、也可能全是乱码）整段打进日志，避免日志文件被灌爆，
                // 也避免设备传来的内容原样落进日志给了可乘之机（日志注入）
                var preview = Gbk.GetString(bodyBytes);
                if (preview.Length > 200) preview = preview[..200] + "...(截断)";
                logger.LogInformation("考勤机 {SN} 推送了暂不处理的数据类型：table={Table}，长度={Length}，内容预览={Body}",
                    SN, table, bodyBytes.Length, preview);
            }
        }
        catch (DbUpdateException ex)
        {
            // 落库重试了几次还是冲突（多半是打卡高峰期撞车撞得太狠），这批数据没能保存成功。
            // 故意不回 "OK"——让设备以为这次没传成功，它自己的重传机制会在下次上传时把这批数据再推一遍，
            // 不用另外建一张"待重试"表。返回 "OK" 反而会让这批数据永久静默丢失（设备以为传成功了就不会再传）。
            logger.LogError(ex, "处理考勤机 {SN} 推送的数据失败（table={Table}），已重试仍冲突，让设备下次重传", SN, table);
            return Content("ERROR", "text/plain", Gbk);
        }
        catch (Exception ex)
        {
            // 之前这里回的是 "OK"（理由是"数据格式解析失败之类的错误，重传也没用"）——但这个 catch
            // 不止兜得住格式解析失败，还兜住了预加载阶段的数据库故障、请求被取消/超时等一切没被
            // DbUpdateException 单独捕获的异常。这些情况重传往往是有意义的（下次数据库恢复了、
            // 网络恢复了就能成功），回 "OK" 会让设备以为传成功了、不再重传，这批打卡数据就永久丢失了，
            // 只在服务器日志里留一条记录、没人主动去翻的话完全发现不了。改成和 DbUpdateException 一样
            // 回 "ERROR"：真正的格式解析失败重传也只是徒增几条重复的失败日志，成本远低于静默丢数据。
            logger.LogError(ex, "处理考勤机 {SN} 推送的数据失败（table={Table}），已回 ERROR 让设备下次重传", SN, table);
            return Content("ERROR", "text/plain", Gbk);
        }

        return Content("OK", "text/plain", Gbk);
    }

    /// <summary>心跳：设备定期来问"有没有要我做的事"，顺便把排队的命令带给它。
    /// 命令序号直接用数据库主键 Id（不是"这次心跳里的第几条"），这样设备在 /iclock/devicecmd 回执里
    /// 带回来的 ID 才能直接对应回具体是哪条命令。没确认过、且超过 CommandConfirmTimeoutMinutes 还没确认的
    /// 命令会被当成"上次没送达"重新下发，但重发次数用完了（见 MaxSendAttempts）就不会再选中；
    /// 单次心跳最多带 MaxCommandsPerHeartbeat 条——挑选时优先给"从来没发过"的命令，其次才轮到"超时没确认、
    /// 要重试"的命令，不然一堆发不出去还在反复重试的老命令会一直占满名额，新员工的命令永远排不上号。</summary>
    [HttpGet("/iclock/getrequest")]
    public async Task<IActionResult> Heartbeat([FromQuery] string? SN, CancellationToken ct)
    {
        if (!await IsKnownDeviceAsync(SN, ct))
        {
            LogUnknownDeviceAttempt(SN, nameof(Heartbeat));
            return Content("UNKNOWN DEVICE", "text/plain", Gbk);
        }
        await TouchLastSeenAsync(SN!, ct);

        var retryBefore = DateTime.Now.AddMinutes(-_opt.CommandConfirmTimeoutMinutes);
        var claimedAt   = DateTime.Now;   // 这次心跳"认领"命令用的时间戳，下面拿它当认领成功的凭证

        var candidateIds = await db.ZKDeviceCommands
            .Where(c => c.SN == SN && !c.Confirmed && !c.Failed && (c.SentAt == null || c.SentAt < retryBefore))
            .OrderByDescending(c => c.SentAt == null)   // 没发过的排最前面
            .ThenBy(c => c.CreatedAt)                   // 同一批里再按建立时间，先来后到
            .Take(_opt.MaxCommandsPerHeartbeat)
            .Select(c => c.Id)
            .ToListAsync(ct);

        if (candidateIds.Count == 0)
            return Content("OK", "text/plain", Gbk);

        // 原子"认领"：同一批候选命令，条件跟上面选出来时完全一致，在数据库层面一次性改 SentAt——
        // 设备网络抖动同时开出两条心跳连接（或者上一条心跳超时后设备又重连了一次）时，两边几乎同时跑到
        // 这里，后到的那次会发现这些命令的 SentAt 已经不满足条件了，抢不到，不会把同一条命令发给设备两次。
        // 顺带把这次算作一次"尝试下发"：SentCount+1，如果这已经是第 MaxSendAttempts 次，直接标 Failed，
        // 这次还是照常发出去（给它最后一次机会），但之后不会再被选中重试了。
        await db.ZKDeviceCommands
            .Where(c => candidateIds.Contains(c.Id) && c.SN == SN && !c.Confirmed && !c.Failed && (c.SentAt == null || c.SentAt < retryBefore))
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.SentAt, claimedAt)
                .SetProperty(c => c.SentCount, c => c.SentCount + 1)
                .SetProperty(c => c.Failed, c => c.SentCount + 1 >= _opt.MaxSendAttempts), ct);

        // 只取真被这次心跳认领到的那些（SentAt 精确等于这次的时间戳）——认领没抢到的那些不会出现在这里
        var pending = await db.ZKDeviceCommands
            .Where(c => candidateIds.Contains(c.Id) && c.SN == SN && c.SentAt == claimedAt)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync(ct);

        if (pending.Count == 0)
            return Content("OK", "text/plain", Gbk);

        var sb = new StringBuilder();
        foreach (var cmd in pending)
            sb.Append("C:").Append(cmd.Id).Append(':').Append(cmd.CommandText).Append("\r\n\r\n");

        // 命令里可能带中文姓名（DATA UPDATE USERINFO 的 Name 字段），必须用设备协议实际用的 GBK 编码返回，
        // 用 ASCII 的话中文字节会被替换成 '?'，设备上显示的姓名就会变成一串问号
        return Content(sb.ToString(), "text/plain", Gbk);
    }

    /// <summary>备用心跳：设备上传大量数据时改发这个，服务器只能回 OK，不能夹带命令。</summary>
    [HttpGet("/iclock/ping")]
    public IActionResult Ping() => Content("OK", "text/plain", Gbk);

    /// <summary>
    /// 部分新固件（走 iClock Proxy 云端中转）在初始化握手阶段会先调用这个接口"注册"，
    /// 按官方 PUSH SDK 参考实现，这一步必须回 "RegistryCode=xxx" 这个格式，设备才认为注册成功、
    /// 才会往下走正常心跳/上传流程——之前只回 "OK"，格式不对，设备一直卡在反复重试注册这一步。
    /// </summary>
    [HttpPost("/iclock/registry")]
    public async Task<IActionResult> Registry([FromQuery] string? SN, CancellationToken ct)
    {
        if (!await IsKnownDeviceAsync(SN, ct))
        {
            LogUnknownDeviceAttempt(SN, nameof(Registry));
            return Content("UNKNOWN DEVICE", "text/plain", Gbk);
        }
        await TouchLastSeenAsync(SN!, ct);
        return Content("RegistryCode=" + SN, "text/plain", Gbk);
    }

    /// <summary>
    /// 注册成功后，这类新固件接着会调用这个接口要一份"推送配置"（按官方 PUSH SDK 参考实现的字段），
    /// 里面的 SessionID 之类的字段设备认为拿到了才会继续走正常的上传/心跳流程。
    /// </summary>
    [HttpPost("/iclock/push")]
    public async Task<IActionResult> Push([FromQuery] string? SN, CancellationToken ct)
    {
        if (!await IsKnownDeviceAsync(SN, ct))
        {
            LogUnknownDeviceAttempt(SN, nameof(Push));
            return Content("UNKNOWN DEVICE", "text/plain", Gbk);
        }
        await TouchLastSeenAsync(SN!, ct);

        var sb = new StringBuilder();
        sb.Append("ServerVersion=3.0.1\n");
        sb.Append("ServerName=ADMS\n");
        sb.Append("PushVersion=3.0.1\n");
        sb.Append("ErrorDelay=30\n");
        sb.Append("RequestDelay=").Append(_opt.HeartbeatIntervalSeconds).Append('\n');
        sb.Append("TransTimes=00:00;14:00\n");
        sb.Append("TransInterval=1\n");
        sb.Append("TransTables=User Transaction\n");
        sb.Append("Realtime=1\n");
        sb.Append("SessionID=").Append(SN).Append('\n');
        sb.Append("TimeoutSec=10\n");
        return Content(sb.ToString(), "text/plain", Gbk);
    }

    /// <summary>
    /// 设备执行完命令后，回报执行结果——按 ID（心跳下发时用的就是 ZKDeviceCommand.Id）把命令标记为已确认，
    /// 只有 Return=0 才算真正执行成功。回执 body 具体格式目前没有官方文档确认，这里按通用参考实现处理
    /// （每行一条 "ID=x&Return=y&..." 这样用 & 连接的 key=value），部署后需要拿真实设备的日志核对格式
    /// 是否对得上——如果对不上，只用改 <see cref="ParseDeviceCmdResult"/> 这一个方法，不影响其它部分。
    /// </summary>
    [HttpPost("/iclock/devicecmd")]
    public async Task<IActionResult> DeviceCmd([FromQuery] string? SN, CancellationToken ct)
    {
        if (!await IsKnownDeviceAsync(SN, ct))
        {
            LogUnknownDeviceAttempt(SN, nameof(DeviceCmd));
            return Content("UNKNOWN DEVICE", "text/plain", Gbk);
        }
        await TouchLastSeenAsync(SN!, ct);

        var bodyBytes = await ReadBodyBytesAsync();
        var text = Gbk.GetString(bodyBytes);
        // 设备回执内容不可控、也没有长度上限，整段打进日志有把日志文件灌爆、或者靠内嵌换行做
        // 日志注入的风险——跟上面 Upload() 里"不认识的 table 类型"那处一样，只留前 200 字符方便排查
        var preview = text.Length > 200 ? text[..200] + "...(截断)" : text;
        logger.LogInformation("考勤机 {SN} 命令执行结果：{Result}", SN, preview);

        try
        {
            var confirmedIds = ParseDeviceCmdResult(text);
            if (confirmedIds.Count > 0)
            {
                // 一定要带上 SN 过滤：命令 Id 是全表自增、跨设备不隔离的，不加这个条件的话，
                // 设备 A 的回执里随便报一个别的设备的命令 Id，也能把那条命令标记成"已确认"，
                // 导致真正的目标设备（比如新员工要下发的用户信息）永远收不到这条指令、也不会重发。
                await db.ZKDeviceCommands
                    .Where(c => c.SN == SN && confirmedIds.Contains(c.Id))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.Confirmed, true)
                        .SetProperty(c => c.ConfirmedAt, DateTime.Now), ct);
            }
        }
        catch (Exception ex)
        {
            // 解析不出来就按"没确认"处理，命令会在超时后自动重新下发，不会因为解析失败而卡住整个流程
            logger.LogWarning(ex, "解析考勤机 {SN} 的命令执行回执失败", SN);
        }

        return Content("OK", "text/plain", Gbk);
    }

    /// <summary>从回执文本里挑出 Return=0（执行成功）的那些行，取出对应的命令 ID。</summary>
    private static List<int> ParseDeviceCmdResult(string text)
    {
        var ids = new List<int>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // 同一行里出现重复的键时后面的覆盖前面的；不能用 ToDictionary（重复键会抛异常，同一批里已经解析出的其它命令 ID 全部作废）
            var fields = new Dictionary<string, string>();
            foreach (var kv in line.TrimEnd('\r').Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2))
                fields[kv[0].Trim()] = kv[1].Trim();

            if (fields.TryGetValue("ID", out var idStr) && int.TryParse(idStr, out var id) &&
                fields.TryGetValue("Return", out var ret) && ret == "0")
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>
    /// 读原始请求体字节。这里特意先 EnableBuffering 再从头读，不能直接读 Request.Body——
    /// 如果设备这次请求带的 Content-Type 恰好是 application/x-www-form-urlencoded 之类的表单类型，
    /// ASP.NET Core 框架自己会在进到这个方法之前就把请求体当表单读掉一次，直接读 Request.Body
    /// 会读到空的，导致这次上传的数据被无声丢掉（只记"0 条"，不会报错，很难发现）。
    /// </summary>
    private async Task<byte[]> ReadBodyBytesAsync()
    {
        Request.EnableBuffering();
        Request.Body.Position = 0;
        using var ms = new MemoryStream();
        await Request.Body.CopyToAsync(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// 解析 ATTLOG 文本：每行一条记录，制表符分隔，字段顺序 PIN、Time、Status、Verify（按标准
    /// PUSH/ADMS 协议的通用格式）。如果拿到完整版协议文档后发现字段顺序不一样，改这里就行，
    /// 不影响其它部分。
    /// </summary>
    private List<ZKAttLogRow> ParseAttLog(string text, string sn)
    {
        var rows    = new List<ZKAttLogRow>();
        var skipped = 0;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length < 2) { skipped++; continue; }
            var pin = fields[0].Trim();
            if (string.IsNullOrEmpty(pin)) { skipped++; continue; }
            // 用固定的区域格式解析（不依赖服务器操作系统当前设的语言/区域），否则同一份设备数据，
            // 换一台区域设置不同的服务器部署就可能突然解析失败——设备发来的时间格式跟我们服务器
            // 系统语言无关，不应该受它影响
            if (!DateTime.TryParse(fields[1].Trim(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var time)) { skipped++; continue; }
            // 考勤机断电后时钟常被重置（比如回到 2000 年，或者跑快了一天），这种明显不合理的时间以前照单全收，
            // 会把整批打卡写到错误的日期上，导致"今天"没有记录、晚上被批量标旷工（2026-09-30 复核发现）。
            // 跳过并单独记一条 Error 日志方便发现设备时钟异常，不影响这批里其它时间正常的行。
            if (time > DateTime.Now.AddDays(1) || time < DateTime.Now.AddDays(-45))
            {
                logger.LogError("考勤机 {SN} 上工号 {Pin} 推送的打卡时间明显不合理（{Time}），疑似设备时钟异常，已跳过", sn, pin, time);
                skipped++;
                continue;
            }
            var status = fields.Length > 2 && int.TryParse(fields[2].Trim(), out var s) ? s : 0;
            var verify = fields.Length > 3 && int.TryParse(fields[3].Trim(), out var v) ? v : 0;
            rows.Add(new ZKAttLogRow(pin, time, status, verify));
        }
        // 畸形行以前是直接静默丢弃，排查"设备说传了但打卡没进系统"时无从下手；这里只加可见性
        // （记一条日志），不改变原有的"跳过继续处理其它行"这个容错行为
        if (skipped > 0)
            logger.LogWarning("ATTLOG 解析：{Skipped} 行格式不符或时间不合理被跳过（共 {Total} 行）", skipped, rows.Count + skipped);
        return rows;
    }

    /// <summary>
    /// 保存考勤照片：ATTPHOTO 请求体前半段是 "key=value" 的说明头（用 \n 分隔，直到 "CMD=uploadphoto"
    /// 这个标记），说明头之后紧跟的是照片本身的原始二进制字节，长度由头里的 size 字段给出。
    /// </summary>
    private async Task SaveAttPhotoAsync(string sn, byte[] bodyBytes)
    {
        var headEnd = IndexOfMarker(bodyBytes, "CMD=uploadphoto"u8.ToArray());
        if (headEnd < 0) { logger.LogWarning("考勤机 {SN} 上传的考勤照片格式不识别，未找到 CMD=uploadphoto 标记", sn); return; }

        var headText = Gbk.GetString(bodyBytes, 0, headEnd);
        var head = headText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('=', 2))
            .Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim());

        if (!head.TryGetValue("Size", out var sizeStr) && !head.TryGetValue("size", out sizeStr))
        {
            logger.LogWarning("考勤机 {SN} 上传的考勤照片缺少 size 字段", sn);
            return;
        }
        if (!int.TryParse(sizeStr, out var photoSize) || photoSize <= 0 || photoSize > bodyBytes.Length)
        {
            logger.LogWarning("考勤机 {SN} 上传的考勤照片 size 字段不合法：{Size}", sn, sizeStr);
            return;
        }

        var photoBytes = bodyBytes[^photoSize..];   // 照片是整个请求体末尾的 size 个字节

        // 存之前校验一下真的是 JPEG（看文件头魔数 FF D8 FF），不要求上层"size 字段"和"末尾截取"这套
        // 边界计算每次都精确无误——万一算错了、截到的其实不是完整图片数据，这里能兜底发现并跳过，
        // 而不是静默把不是图片的字节存成 .jpg 文件（固定后缀名不代表内容真的是那个格式）
        if (photoBytes.Length < 3 || photoBytes[0] != 0xFF || photoBytes[1] != 0xD8 || photoBytes[2] != 0xFF)
        {
            logger.LogWarning("考勤机 {SN} 上传的考勤照片数据不是有效的 JPEG（文件头不匹配），已丢弃", sn);
            return;
        }

        var uploadPath = appOptions.Value.UploadPath.Trim('/', '\\');
        var dir        = Path.Combine(PrivateFileStorage.GetRoot(env), uploadPath, "zkdevice", DateTime.Today.ToString("yyyyMMdd"));
        Directory.CreateDirectory(dir);
        var fileName = $"{sn}_{DateTime.Now:HHmmss}_{Guid.NewGuid():N}.jpg";
        await System.IO.File.WriteAllBytesAsync(Path.Combine(dir, fileName), photoBytes);
    }

    private static int IndexOfMarker(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }
}

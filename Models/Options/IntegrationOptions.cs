namespace AttendanceSystem.Models.Options;

/// <summary>
/// 外部系统集成接口配置。密钥只从环境变量 ATTENDANCE_INTEGRATION_API_KEY 读取，
/// 不写入 appsettings、不提交到 Git。
/// </summary>
public sealed class IntegrationOptions
{
    public const string SectionName = "Integration";

    /// <summary>外部系统调用时放在请求头 X-Integration-Key 里的密钥。</summary>
    public string? ApiKey { get; set; }

    /// <summary>可选的每分钟请求上限（按调用方 IP）。0 表示不限制。</summary>
    public int RequestsPerMinute { get; set; } = 120;
}

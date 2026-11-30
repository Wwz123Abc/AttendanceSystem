namespace AttendanceSystem.Models.Options;

/// <summary>外部系统集成接口配置。接口为公开只读，不再使用 API Key。</summary>
public sealed class IntegrationOptions
{
    public const string SectionName = "Integration";

    /// <summary>可选的每分钟请求上限（按调用方 IP）。0 表示不限制。</summary>
    public int RequestsPerMinute { get; set; } = 120;
}

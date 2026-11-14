using System.Text.Json.Serialization;

namespace SmlApp.Models;

public enum FilterMode
{
    /// <summary>不限制。</summary>
    Off = 0,

    /// <summary>黑名单：命中列表即拦截，其余放行。</summary>
    Blacklist = 1,

    /// <summary>白名单：只有命中列表才放行，其余全部拦截。</summary>
    Whitelist = 2,
}

/// <summary>应用程序管控策略。</summary>
public sealed class AppPolicy
{
    [JsonPropertyName("mode")]
    public FilterMode Mode { get; set; } = FilterMode.Off;

    /// <summary>进程名或可执行文件名，支持 * 通配，例如 "game*.exe"、"steam.exe"。</summary>
    [JsonPropertyName("blacklist")]
    public List<string> Blacklist { get; set; } = new();

    /// <summary>白名单模式下允许运行的进程。</summary>
    [JsonPropertyName("whitelist")]
    public List<string> Whitelist { get; set; } = new();

    [JsonPropertyName("scanIntervalSeconds")]
    public int ScanIntervalSeconds { get; set; } = 2;

    /// <summary>白名单模式下是否连同系统进程一并放行（几乎总是应该为 true）。</summary>
    [JsonPropertyName("allowSystemProcesses")]
    public bool AllowSystemProcesses { get; set; } = true;

    public AppPolicy Clone() => new()
    {
        Mode = Mode,
        Blacklist = new List<string>(Blacklist),
        Whitelist = new List<string>(Whitelist),
        ScanIntervalSeconds = ScanIntervalSeconds,
        AllowSystemProcesses = AllowSystemProcesses,
    };

    public AppPolicy Normalize()
    {
        ScanIntervalSeconds = Math.Clamp(ScanIntervalSeconds, 1, 60);
        Blacklist = Clean(Blacklist);
        Whitelist = Clean(Whitelist);
        return this;
    }

    private static List<string> Clean(List<string> source)
    {
        return source
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

/// <summary>网页访问管控策略。</summary>
public sealed class WebPolicy
{
    [JsonPropertyName("mode")]
    public FilterMode Mode { get; set; } = FilterMode.Off;

    /// <summary>域名规则，支持 *.example.com 与 * 通配，不含协议与路径。</summary>
    [JsonPropertyName("blacklist")]
    public List<string> Blacklist { get; set; } = new();

    [JsonPropertyName("whitelist")]
    public List<string> Whitelist { get; set; } = new();

    /// <summary>拦截 HTTP 请求时返回拦截页；HTTPS 只能断开连接。</summary>
    [JsonPropertyName("showBlockPage")]
    public bool ShowBlockPage { get; set; } = true;

    public WebPolicy Clone() => new()
    {
        Mode = Mode,
        Blacklist = new List<string>(Blacklist),
        Whitelist = new List<string>(Whitelist),
        ShowBlockPage = ShowBlockPage,
    };

    public WebPolicy Normalize()
    {
        Blacklist = Clean(Blacklist);
        Whitelist = Clean(Whitelist);
        return this;
    }

    private static List<string> Clean(List<string> source)
    {
        return source
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(NormalizeRule)
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>把用户输入的 "https://www.qq.com/a" 之类整理成 "www.qq.com"。</summary>
    public static string NormalizeRule(string raw)
    {
        var s = raw.Trim().ToLowerInvariant();
        if (s.Length == 0) return s;

        var schemeIndex = s.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0) s = s[(schemeIndex + 3)..];

        var slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];

        var colon = s.IndexOf(':');
        if (colon > 0) s = s[..colon];

        return s.Trim();
    }
}

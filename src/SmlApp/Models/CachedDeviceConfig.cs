using System.Text.Json.Serialization;

namespace SmlApp.Models;

/// <summary>
/// 从服务器下发的设备配置包（config.push）。
///
/// 设计原则：**服务器是唯一权威来源，本地只是缓存**。
/// - 缓存有效期由服务器给的 ttlSeconds 决定（默认 600 秒 = 10 分钟）；
/// - 过期后设备会重新拉取；
/// - 但拉取失败（断网/服务器故障）时**继续使用过期缓存**，绝不能让教室电脑罢工。
/// </summary>
public sealed class CachedDeviceConfig
{
    /// <summary>服务器下发的配置键值（只含白名单键）。</summary>
    [JsonPropertyName("config")]
    public Dictionary<string, object?> Config { get; set; } = new();

    /// <summary>本次配置实际叠加了哪些作用域（global / org:x / cls:x / dev:x）。</summary>
    [JsonPropertyName("scopes")]
    public List<string> Scopes { get; set; } = new();

    /// <summary>缓存有效期（秒）。服务器可调整，客户端不写死。</summary>
    [JsonPropertyName("ttlSeconds")]
    public int TtlSeconds { get; set; } = 600;

    /// <summary>配置版本号，由服务器维护，便于排查“为什么没生效”。</summary>
    [JsonPropertyName("version")]
    public int Version { get; set; }

    /// <summary>服务器下发时间（服务器时钟，毫秒）。</summary>
    [JsonPropertyName("issuedAt")]
    public long IssuedAt { get; set; }

    /// <summary>本机收到该配置的时间（本机时钟，毫秒）。用于计算缓存是否过期。</summary>
    [JsonPropertyName("fetchedAt")]
    public long FetchedAt { get; set; }

    [JsonIgnore]
    public DateTimeOffset FetchedAtLocal => DateTimeOffset.FromUnixTimeMilliseconds(FetchedAt > 0 ? FetchedAt : 0);

    /// <summary>缓存是否仍在有效期内。</summary>
    [JsonIgnore]
    public bool IsFresh => FetchedAt > 0 &&
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < FetchedAt + Math.Max(1, TtlSeconds) * 1000L;

    /// <summary>剩余有效期（秒），已过期返回 0。</summary>
    [JsonIgnore]
    public int RemainingSeconds
    {
        get
        {
            if (FetchedAt <= 0) return 0;
            var deadline = FetchedAt + Math.Max(1, TtlSeconds) * 1000L;
            var left = (deadline - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000;
            return left > 0 ? (int)left : 0;
        }
    }

    public string DescribeAge()
    {
        if (FetchedAt <= 0) return "尚未获取";
        var age = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - FetchedAt) / 1000;
        var text = age < 60 ? $"{age} 秒前" : age < 3600 ? $"{age / 60} 分钟前" : $"{age / 3600} 小时前";
        return IsFresh ? $"{text}（有效，剩余 {RemainingSeconds} 秒）" : $"{text}（已过期，沿用缓存）";
    }
}

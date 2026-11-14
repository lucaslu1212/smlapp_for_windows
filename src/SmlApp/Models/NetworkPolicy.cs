using System.Text.Json.Serialization;

namespace SmlApp.Models;

/// <summary>
/// 域名 + IP 的双层网络管控策略。
/// 由教师在小程序、安卓端或服务器网页上配置，经服务器下发到本机执行。
/// </summary>
public sealed class NetworkPolicy
{
    [JsonPropertyName("mode")]
    public FilterMode Mode { get; set; } = FilterMode.Off;

    /// <summary>域名黑名单，支持 *.example.com。</summary>
    [JsonPropertyName("domainBlacklist")]
    public List<string> DomainBlacklist { get; set; } = new()
    {
        "*.4399.com",
        "*.7k7k.com",
        "*.taobao.com",
    };

    [JsonPropertyName("domainWhitelist")]
    public List<string> DomainWhitelist { get; set; } = new()
    {
        "*.edu.cn",
        "*.gov.cn",
    };

    /// <summary>IP 或 CIDR 黑名单，例如 203.0.113.7、198.51.100.0/24。</summary>
    [JsonPropertyName("ipBlacklist")]
    public List<string> IpBlacklist { get; set; } = new();

    [JsonPropertyName("ipWhitelist")]
    public List<string> IpWhitelist { get; set; } = new();

    /// <summary>HTTP 代理拦截时返回说明页；HTTPS 只能断开连接。</summary>
    [JsonPropertyName("showBlockPage")]
    public bool ShowBlockPage { get; set; } = true;

    public NetworkPolicy Clone() => new()
    {
        Mode = Mode,
        DomainBlacklist = new List<string>(DomainBlacklist),
        DomainWhitelist = new List<string>(DomainWhitelist),
        IpBlacklist = new List<string>(IpBlacklist),
        IpWhitelist = new List<string>(IpWhitelist),
        ShowBlockPage = ShowBlockPage,
    };

    public NetworkPolicy Normalize()
    {
        DomainBlacklist = CleanDomains(DomainBlacklist);
        DomainWhitelist = CleanDomains(DomainWhitelist);
        IpBlacklist = CleanIps(IpBlacklist);
        IpWhitelist = CleanIps(IpWhitelist);
        return this;
    }

    public bool HasAnyRule =>
        DomainBlacklist.Count > 0 || DomainWhitelist.Count > 0 ||
        IpBlacklist.Count > 0 || IpWhitelist.Count > 0;

    private static List<string> CleanDomains(List<string> source) => source
        .Where(s => !string.IsNullOrWhiteSpace(s))
        .Select(WebPolicy.NormalizeRule)
        .Where(s => s.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static List<string> CleanIps(List<string> source) => source
        .Where(s => !string.IsNullOrWhiteSpace(s))
        .Select(NormalizeCidr)
        .Where(s => s.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    internal static string NormalizeCidr(string raw)
    {
        var s = raw.Trim().ToLowerInvariant();
        if (s.Length == 0) return s;

        // 去掉误粘贴的协议头与路径
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        var slashBeyondPrefix = s.IndexOf('/');
        if (slashBeyondPrefix > 0 && !byte.TryParse(s[(slashBeyondPrefix + 1)..], out var prefix))
            s = s[..slashBeyondPrefix];

        if (System.Net.IPAddress.TryParse(s, out _)) return s;
        if (s.Contains('/') && System.Net.IPNetwork.TryParse(s, out var network))
            return network.ToString().ToLowerInvariant();

        return s;
    }
}

/// <summary>本地 AI 判定配置（NVIDIA Build / NIM，兼容 OpenAI Chat Completions）。</summary>
public sealed class AiOptions
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = false;

    [JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = AiDefaults.BaseUrl;

    /// <summary>NVIDIA API Key（nvapi-...）。只保存在本机配置文件，不上传服务器。</summary>
    [JsonPropertyName("apiKey")]
    public string ApiKey { get; set; } = AiDefaults.ApiKey;

    [JsonPropertyName("model")]
    public string Model { get; set; } = AiDefaults.Model;

    /// <summary>AI 判定为"应拦截"时是否真的拦截。默认关闭，只做标记，避免误伤影响上课。</summary>
    [JsonPropertyName("enforce")]
    public bool Enforce { get; set; } = false;

    /// <summary>命中这些类别时视为应拦截。</summary>
    [JsonPropertyName("blockedCategories")]
    public List<string> BlockedCategories { get; set; } = new()
    {
        "game",
        "adult",
        "gambling",
        "streaming",
    };

    [JsonPropertyName("timeoutSeconds")]
    public int TimeoutSeconds { get; set; } = 8;

    /// <summary>分类时读取公开网页标题与可见正文；内容会发送给已配置的 AI 服务。</summary>
    [JsonPropertyName("readPageContent")]
    public bool ReadPageContent { get; set; } = true;

    public AiOptions Clone() => new()
    {
        Enabled = Enabled,
        BaseUrl = BaseUrl,
        ApiKey = ApiKey,
        Model = Model,
        Enforce = Enforce,
        BlockedCategories = new List<string>(BlockedCategories),
        TimeoutSeconds = TimeoutSeconds,
        ReadPageContent = ReadPageContent,
    };

    public void Normalize()
    {
        BaseUrl = string.IsNullOrWhiteSpace(BaseUrl)
            ? AiDefaults.BaseUrl
            : BaseUrl.Trim().TrimEnd('/');
        Model = string.IsNullOrWhiteSpace(Model) ? AiDefaults.Model : Model.Trim();
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 3, 60);
        BlockedCategories = BlockedCategories
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [JsonIgnore]
    public bool IsUsable => Enabled && !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Model);

    /// <summary>日志中不得出现完整密钥。</summary>
    public string MaskedKey => string.IsNullOrWhiteSpace(ApiKey)
        ? "(未配置)"
        : ApiKey.Length <= 12
            ? "****"
            : $"{ApiKey[..8]}…{ApiKey[^4..]}";
}

/// <summary>mihomo / Clash.Meta TUN 内核配置。</summary>
public sealed class ClashOptions
{
    /// <summary>TUN 代理总开关。默认关闭，必须由管理员显式启动。</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = false;

    /// <summary>内核可执行文件路径，相对程序目录。</summary>
    [JsonPropertyName("corePath")]
    public string CorePath { get; set; } = "core/mihomo.exe";

    [JsonPropertyName("tunName")]
    public string TunName { get; set; } = "SmlTun";

    /// <summary>TUN 网卡地址段，不要与校园网网段冲突。</summary>
    [JsonPropertyName("tunAddress")]
    public string TunAddress { get; set; } = "198.18.0.1/16";

    /// <summary>mihomo 的 mixed-port：本机 HTTP/SOCKS 代理端口。</summary>
    [JsonPropertyName("mixedPort")]
    public int MixedPort { get; set; } = 7890;

    /// <summary>RESTful 控制端口，只绑定 127.0.0.1。</summary>
    [JsonPropertyName("controllerPort")]
    public int ControllerPort { get; set; } = 9090;

    /// <summary>控制接口密钥，自动生成。</summary>
    [JsonPropertyName("controllerSecret")]
    public string ControllerSecret { get; set; } = string.Empty;

    /// <summary>gvisor | system | mixed，TUN 网络栈实现。</summary>
    [JsonPropertyName("stack")]
    public string Stack { get; set; } = "gvisor";

    [JsonPropertyName("autoRoute")]
    public bool AutoRoute { get; set; } = true;

    [JsonPropertyName("dnsHijack")]
    public bool DnsHijack { get; set; } = true;

    [JsonPropertyName("upstreamDns")]
    public List<string> UpstreamDns { get; set; } = new() { "223.5.5.5", "119.29.29.29" };

    public ClashOptions Clone() => new()
    {
        Enabled = Enabled,
        CorePath = CorePath,
        TunName = TunName,
        TunAddress = TunAddress,
        MixedPort = MixedPort,
        ControllerPort = ControllerPort,
        ControllerSecret = ControllerSecret,
        Stack = Stack,
        AutoRoute = AutoRoute,
        DnsHijack = DnsHijack,
        UpstreamDns = new List<string>(UpstreamDns),
    };

    public void Normalize()
    {
        CorePath = string.IsNullOrWhiteSpace(CorePath) ? "core/mihomo.exe" : CorePath.Trim();
        TunName = string.IsNullOrWhiteSpace(TunName) ? "SmlTun" : TunName.Trim();
        TunAddress = string.IsNullOrWhiteSpace(TunAddress) ? "198.18.0.1/16" : TunAddress.Trim();

        MixedPort = MixedPort is >= 1024 and <= 65535 ? MixedPort : 7890;
        ControllerPort = ControllerPort is >= 1024 and <= 65535 ? ControllerPort : 9090;
        if (MixedPort == ControllerPort) ControllerPort = MixedPort + 1 <= 65535 ? MixedPort + 1 : MixedPort - 1;

        Stack = Stack is "system" or "mixed" or "gvisor" ? Stack : "gvisor";

        if (string.IsNullOrWhiteSpace(ControllerSecret))
            ControllerSecret = Convert.ToHexString(Guid.NewGuid().ToByteArray())[..24].ToLowerInvariant();

        UpstreamDns = (UpstreamDns ?? new List<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

        if (UpstreamDns.Count == 0) UpstreamDns.Add("223.5.5.5");
    }
}

using System.Text.Json.Serialization;

namespace SmlApp.Models;

/// <summary>本地持久化的全部配置。位置：%ProgramData%\SmlApp\config.json</summary>
public sealed class ClientSettings
{
    // ---- 设备 ----
    [JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("deviceName")]
    public string DeviceName { get; set; } = Environment.MachineName;

    [JsonPropertyName("classroom")]
    public string Classroom { get; set; } = string.Empty;

    // ---- 服务器 ----
    /// <summary>
    /// 服务器地址：**只在代码里内置，不写入配置文件**。
    ///
    /// WebSocket 与 HTTP 已合并到同一端口、同一前缀下：
    /// 设备连 wss://www.jusgame.top/smlapp/ws，教师端走 https://www.jusgame.top/smlapp。
    /// 这样 nginx 只需要一条 location /smlapp/ 就能同时服务网页与设备长连接，
    /// 少一条规则、少一个被校园网关拦截的入口。
    /// </summary>
    public const string DefaultServerUrl = "wss://www.jusgame.top/smlapp/ws";

    /// <summary>服务器地址（固定取内置值，不再从配置文件读写）。</summary>
    [JsonIgnore]
    public string ServerUrl
    {
        get => DefaultServerUrl;
        set { /* 忽略外部赋值：地址由代码固定 */ }
    }

    /// <summary>接入令牌（设备码），由服务器分配。为空时不会建立连接。</summary>
    [JsonPropertyName("token")]
    public string Token { get; set; } = string.Empty;

    [JsonPropertyName("autoConnect")]
    public bool AutoConnect { get; set; } = true;

    [JsonPropertyName("heartbeatSeconds")]
    public int HeartbeatSeconds { get; set; } = 20;

    // ---- 网页管控 ----
    [JsonPropertyName("proxyPort")]
    public int ProxyPort { get; set; } = 8878;

    /// <summary>是否把系统代理指向本机代理端口。</summary>
    [JsonPropertyName("takeOverSystemProxy")]
    public bool TakeOverSystemProxy { get; set; } = false;

    /// <summary>虚拟网卡 DNS 网页过滤。默认关闭；启用后必须显式启动并确认。</summary>
    [JsonPropertyName("virtualAdapter")]
    public VirtualAdapterOptions VirtualAdapter { get; set; } = new();

    // ---- 网络代理（Clash TUN） ----
    /// <summary>域名 + IP 双层管控，由服务器下发。</summary>
    [JsonPropertyName("networkPolicy")]
    public NetworkPolicy NetworkPolicy { get; set; } = new();

    /// <summary>本机 AI 域名判定配置（不随策略上报服务器）。</summary>
    [JsonPropertyName("localAi")]
    public AiOptions LocalAi { get; set; } = new();

    [JsonPropertyName("clash")]
    public ClashOptions Clash { get; set; } = new();

    /// <summary>AI 判定为应拦截的域名缓存，会写进 TUN 规则。</summary>
    [JsonPropertyName("aiBlockedDomains")]
    public List<string> AiBlockedDomains { get; set; } = new();

    // ---- 系统 ----
    [JsonPropertyName("startWithWindows")]
    public bool StartWithWindows { get; set; } = false;

    [JsonPropertyName("minimizeToTray")]
    public bool MinimizeToTray { get; set; } = false;

    /// <summary>
    /// 设备是否已在服务器完成绑定（首次 WebSocket 鉴权成功即视为绑定）。
    /// 未绑定的设备退出不受限制：令牌填错、服务器不可达时仍能正常关掉程序。
    /// </summary>
    [JsonPropertyName("bound")]
    public bool Bound { get; set; } = false;

    /// <summary>
    /// 退出程序需要教师授权（一次性密码或在线批准），防止学生用关掉程序的方式绕开管控。
    /// 默认开启；仅对「已绑定」的设备生效：只填了地址/令牌但从未连接成功时，退出不拦截。
    /// 关闭此开关需一次性密码（防学生在设置页自行关掉）。
    /// </summary>
    [JsonPropertyName("requireOtpOnExit")]
    public bool RequireOtpOnExit { get; set; } = true;

    // ---- 策略 ----
    [JsonPropertyName("appPolicy")]
    public AppPolicy AppPolicy { get; set; } = new()
    {
        Mode = FilterMode.Off,
        Blacklist = { "steam.exe", "wegame.exe", "leagueoflegends.exe" },
        Whitelist = { "explorer.exe", "notepad.exe" },
    };

    [JsonPropertyName("webPolicy")]
    public WebPolicy WebPolicy { get; set; } = new()
    {
        Mode = FilterMode.Off,
        Blacklist = { "*.4399.com", "*.7k7k.com" },
        Whitelist = { "*.edu.cn" },
    };

    [JsonIgnore]
    public bool HasServerConfig =>
        !string.IsNullOrWhiteSpace(ServerUrl) && !string.IsNullOrWhiteSpace(Token);

    /// <summary>退出保护当前是否实际生效：开关打开、已配置服务器，且设备已完成首次绑定。</summary>
    [JsonIgnore]
    public bool ExitProtectionEnabled => RequireOtpOnExit && HasServerConfig && Bound;

    public void EnsureDefaults()
    {
        if (string.IsNullOrWhiteSpace(DeviceId))
            DeviceId = Guid.NewGuid().ToString("N");

        if (string.IsNullOrWhiteSpace(DeviceName))
            DeviceName = Environment.MachineName;

        ProxyPort = ProxyPort is >= 1024 and <= 65535 ? ProxyPort : 8878;
        HeartbeatSeconds = Math.Clamp(HeartbeatSeconds, 5, 300);
        AppPolicy ??= new AppPolicy();
        WebPolicy ??= new WebPolicy();
        VirtualAdapter ??= new VirtualAdapterOptions();
        NetworkPolicy ??= new NetworkPolicy();
        LocalAi ??= new AiOptions();
        Clash ??= new ClashOptions();
        AiBlockedDomains ??= new List<string>();

        VirtualAdapter.AdapterName = string.IsNullOrWhiteSpace(VirtualAdapter.AdapterName)
            ? "SmlApp-TUN"
            : VirtualAdapter.AdapterName.Trim();
        VirtualAdapter.AdapterAddress = string.IsNullOrWhiteSpace(VirtualAdapter.AdapterAddress)
            ? "10.66.0.1"
            : VirtualAdapter.AdapterAddress.Trim();
        VirtualAdapter.UpstreamDns = string.IsNullOrWhiteSpace(VirtualAdapter.UpstreamDns)
            ? "223.5.5.5"
            : VirtualAdapter.UpstreamDns.Trim();

        AppPolicy.Normalize();
        WebPolicy.Normalize();
        NetworkPolicy.Normalize();
        LocalAi.Normalize();
        Clash.Normalize();

        AiBlockedDomains = AiBlockedDomains
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5000)
            .ToList();
    }
}

/// <summary>一条拦截记录（内存中展示 + 落盘留档）。</summary>
public sealed class BlockRecord
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "app"; // app | web

    [JsonPropertyName("target")]
    public string Target { get; set; } = string.Empty;

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;

    [JsonPropertyName("at")]
    public DateTime At { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string KindText => Kind == "web" ? "网页" : "程序";

    [JsonIgnore]
    public string TimeText => At.ToString("MM-dd HH:mm:ss");
}

/// <summary>config.json 的磁盘包装，便于后续加版本迁移。</summary>
public sealed class ConfigFile
{
    // v2：新增 bound（设备是否已绑定）字段
    [JsonPropertyName("schema")]
    public int Schema { get; set; } = 2;

    [JsonPropertyName("settings")]
    public ClientSettings Settings { get; set; } = new();
}

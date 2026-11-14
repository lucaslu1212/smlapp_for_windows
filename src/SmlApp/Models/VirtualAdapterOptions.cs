using System.Text.Json.Serialization;

namespace SmlApp.Models;

/// <summary>
/// 虚拟网卡（Wintun）透明管控配置。
/// 所有开关默认关闭，程序启动时不会自动创建网卡、不会改动任何接口的 DNS 或路由。
/// </summary>
public sealed class VirtualAdapterOptions
{
    /// <summary>功能总开关。关闭时不加载 wintun.dll。</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = false;

    /// <summary>是否随程序启动。默认关闭，必须由管理员在界面上显式开启一次。</summary>
    [JsonPropertyName("startOnLaunch")]
    public bool StartOnLaunch { get; set; } = false;

    [JsonPropertyName("adapterName")]
    public string AdapterName { get; set; } = "SmlApp-TUN";

    /// <summary>虚拟网卡自身地址，同时作为本机 DNS 服务地址。</summary>
    [JsonPropertyName("adapterAddress")]
    public string AdapterAddress { get; set; } = "10.66.0.1";

    /// <summary>放行流量使用的上游 DNS。</summary>
    [JsonPropertyName("upstreamDns")]
    public string UpstreamDns { get; set; } = "223.5.5.5";

    /// <summary>
    /// 是否把物理网卡的 DNS 指向虚拟网卡。
    /// 开启后本机所有 DNS 查询都会经过策略判定；停止或异常退出时会自动还原。
    /// </summary>
    [JsonPropertyName("takeOverSystemDns")]
    public bool TakeOverSystemDns { get; set; } = false;

    /// <summary>被接管的物理网卡名；为空时自动选择有默认网关的以太网/WLAN 接口。</summary>
    [JsonPropertyName("targetInterface")]
    public string? TargetInterface { get; set; }

    public VirtualAdapterOptions Clone() => new()
    {
        Enabled = Enabled,
        StartOnLaunch = StartOnLaunch,
        AdapterName = AdapterName,
        AdapterAddress = AdapterAddress,
        UpstreamDns = UpstreamDns,
        TakeOverSystemDns = TakeOverSystemDns,
        TargetInterface = TargetInterface,
    };
}

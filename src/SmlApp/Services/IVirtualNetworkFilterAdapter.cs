using SmlApp.Models;
using SmlApp.Services.VirtualAdapter;

namespace SmlApp.Services;

/// <summary>
/// 虚拟网卡透明过滤适配器边界。
/// 适配器在首次调用 StartAsync 时才会探测 Wintun，并按设置显式启动 DNS 过滤。
/// 创建对象、应用启动或编译本身均不会创建网卡、改写系统 DNS 或添加路由。
/// </summary>
public interface IVirtualNetworkFilterAdapter : IAsyncDisposable
{
    bool IsAvailable { get; }
    bool IsRunning { get; }
    string Status { get; }

    Task StartAsync(int localProxyPort, CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>支持 Wintun 的真实实现；启动有副作用且被设置默认关闭。</summary>
public sealed class VirtualNetworkFilterAdapter : IVirtualNetworkFilterAdapter
{
    private readonly WintunDnsAdapterService _inner;

    public bool IsAvailable => _inner.IsAvailable;
    public bool IsRunning => _inner.IsRunning;
    public string Status => _inner.Status;

    public event EventHandler<BlockRecord>? Blocked
    {
        add => _inner.Blocked += value;
        remove => _inner.Blocked -= value;
    }

    public event EventHandler<string>? StatusChanged
    {
        add => _inner.StatusChanged += value;
        remove => _inner.StatusChanged -= value;
    }

    public VirtualNetworkFilterAdapter(SettingsStore settings, RecordStore records)
    {
        _inner = new WintunDnsAdapterService(settings, records);
    }

    public Task StartAsync(int localProxyPort, CancellationToken cancellationToken = default)
        => _inner.StartAsync(localProxyPort, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken = default)
        => _inner.StopAsync(cancellationToken);

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

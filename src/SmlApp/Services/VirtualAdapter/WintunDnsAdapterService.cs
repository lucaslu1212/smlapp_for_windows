using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SmlApp.Models;

namespace SmlApp.Services.VirtualAdapter;

/// <summary>
/// Wintun 虚拟网卡 + 本地 DNS 过滤器。
/// 本实现只使用虚拟网卡承载本机 DNS 端点：把虚拟 IPv4 地址配到 Wintun，
/// 在该地址的 UDP/53 上监听，并可选地把选中物理网卡的 DNS 指向它。
/// 不添加默认路由、不做全流量转发、不抓取数据包、不解密 HTTPS。
///
/// 创建服务实例不会加载 DLL 或触碰网络；只有管理员明确调用 StartAsync 才执行系统变更。
/// </summary>
public sealed class WintunDnsAdapterService : IVirtualNetworkFilterAdapter
{
    private const string TunnelType = "SmlApp Classroom DNS Filter";

    private readonly SettingsStore _settings;
    private readonly SystemDnsLease _dnsLease;
    private readonly LogService _log = LogService.Default;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    private IntPtr _adapter;
    private DnsResponder? _dnsResponder;
    private string? _adapterName;

    public bool IsAvailable { get; private set; }
    public bool IsRunning => _dnsResponder?.IsRunning == true;
    public string Status { get; private set; } = "未启动；虚拟网卡功能默认关闭";

    public event EventHandler<BlockRecord>? Blocked;
    public event EventHandler<string>? StatusChanged;

    public WintunDnsAdapterService(SettingsStore settings, RecordStore records, SystemDnsLease? dnsLease = null)
    {
        _settings = settings;
        _dnsLease = dnsLease ?? new SystemDnsLease();
        // records 由 DNS 事件订阅者在运行时添加，构造时不执行系统操作。
        _ = records;
    }

    /// <summary>
    /// 显式启动虚拟网卡 DNS 管控。此方法会创建 Wintun、绑定本地 DNS 端口，
    /// 若配置允许则改写指定物理网卡的 DNS。调用方须先向用户展示影响并取得确认。
    /// </summary>
    public async Task StartAsync(int localProxyPort, CancellationToken cancellationToken = default)
    {
        _ = localProxyPort; // DNS 过滤使用标准 UDP/53，不走 HTTP 代理端口
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (IsRunning) return;

            var options = _settings.Settings.VirtualAdapter.Clone();
            if (!options.Enabled)
                throw new InvalidOperationException("虚拟网卡网页过滤未启用。请先在设置中启用并明确确认网络影响。");

            if (!IPAddress.TryParse(options.AdapterAddress, out var address) ||
                address.AddressFamily != AddressFamily.InterNetwork ||
                IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any))
                throw new InvalidOperationException("虚拟网卡地址必须是有效的非回环 IPv4 地址。");

            if (!IPAddress.TryParse(options.UpstreamDns, out var upstream) ||
                upstream.AddressFamily != AddressFamily.InterNetwork ||
                IPAddress.IsLoopback(upstream) || upstream.Equals(address))
                throw new InvalidOperationException("上游 DNS 必须是与虚拟网卡地址不同的 IPv4 地址。");

            var probe = WintunNative.Probe();
            IsAvailable = probe.available;
            if (!probe.available)
                throw new InvalidOperationException(probe.detail + "。请把经验证的 Wintun 官方 DLL 放在程序目录后重试。");

            SetStatus("正在准备虚拟网卡");
            _adapterName = ValidateAdapterName(options.AdapterName);
            _adapter = WintunNative.WintunOpenAdapter(_adapterName);
            if (_adapter == IntPtr.Zero)
            {
                _adapter = WintunNative.WintunCreateAdapter(_adapterName, TunnelType, IntPtr.Zero);
                if (_adapter == IntPtr.Zero)
                    throw new InvalidOperationException("创建 Wintun 网卡失败，可能需要以管理员身份运行。");
            }

            if (!ConfigureAddress(_adapterName, address.ToString()))
                throw new InvalidOperationException("配置虚拟网卡地址失败。");

            _dnsResponder = new DnsResponder(() => _settings.Settings.NetworkPolicy, upstream.ToString());
            _dnsResponder.Blocked += (_, record) =>
            {
                try { Blocked?.Invoke(this, record); } catch { }
            };

            // 先在虚拟地址上监听，再把物理 DNS 指向它；绑定失败时绝不改系统 DNS。
            await _dnsResponder.StartAsync(address.ToString(), 53, cancellationToken);

            if (options.TakeOverSystemDns)
            {
                var targetInterface = string.IsNullOrWhiteSpace(options.TargetInterface)
                    ? SystemDnsLease.PickPrimaryInterface()
                    : options.TargetInterface;

                if (string.IsNullOrWhiteSpace(targetInterface))
                    throw new InvalidOperationException("未找到可接管的物理网络接口。");

                if (!_dnsLease.Apply(targetInterface, address.ToString()))
                    throw new InvalidOperationException("系统 DNS 接管失败；程序将回滚本次变更。");
            }

            SetStatus($"DNS 过滤已启用：{_adapterName} {address}，上游 {upstream}");
            _log.Warn("tun", $"虚拟网卡 DNS 过滤已启动：{_adapterName} {address}:53 → {upstream}；无默认路由、未接管全网流量");
        }
        catch (Exception ex)
        {
            _log.Error("tun", "虚拟网卡启动失败，正在回滚", ex);
            await StopInternalAsync();
            throw;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        // DNS 先还原，再关本地服务，防止 Windows 继续向一个已经停止的本地监听器查询。
        if (_dnsLease.IsLeased)
            _dnsLease.Restore();

        if (_dnsResponder is not null)
        {
            await _dnsResponder.StopAsync();
            _dnsResponder = null;
        }

        if (_adapter != IntPtr.Zero)
        {
            WintunNative.WintunCloseAdapter(_adapter);
            _adapter = IntPtr.Zero;
        }

        SetStatus("已停止；物理 DNS 已还原；未添加路由");
    }

    /// <summary>
    /// 恢复上次异常退出残留的 DNS 接管。必须在后台线程调用（内部会执行 netsh，最坏数秒）。
    /// </summary>
    public void RecoverPending() => _dnsLease.RecoverIfPending();

    private static bool ConfigureAddress(string adapterName, string address)
    {
        // 只为虚拟适配器设置一个本机 IPv4 /32 地址，不更改物理网卡或默认网关。
        var args = $"interface ipv4 set address name=\"{adapterName}\" static {address} 255.255.255.255 store=active";
        return RunCommand("netsh.exe", args);
    }

    private static bool RunCommand(string executable, string arguments)
    {
        try
        {
            var start = new ProcessStartInfo(executable, arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var process = Process.Start(start);
            if (process is null) return false;

            // 并发读管道 + 限时等待（同 GuardTaskService）：只重定向不读，
            // 子进程写满管道缓冲区后会永久阻塞，WaitForExit 永远返回 false。
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(10000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            Task.WaitAll(new Task[] { stdout, stderr }, 2000);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string ValidateAdapterName(string raw)
    {
        var name = raw.Trim();
        if (name.Length is < 1 or > WintunNative.AdapterNameMax)
            throw new InvalidOperationException("虚拟网卡名称长度无效。");
        if (name.Any(c => c is '"' or '\r' or '\n'))
            throw new InvalidOperationException("虚拟网卡名称包含无效字符。");
        return name;
    }

    private void SetStatus(string status)
    {
        Status = status;
        try { StatusChanged?.Invoke(this, status); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifecycle.Dispose();
    }
}

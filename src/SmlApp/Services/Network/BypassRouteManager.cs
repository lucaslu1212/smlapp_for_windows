using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SmlApp.Services.Network;

/// <summary>
/// 为必须绕开 TUN 的目标添加 /32 静态路由，指向物理网卡网关。
/// 这是"目标地址级"旁路：路由表中最长前缀匹配会优先命中 /32，而不是 TUN 的默认路由。
///
/// 使用约束：
/// - 只对公网 IPv4 生效；内网目标本来就不经默认网关
/// - 只在 TUN 运行期间存在，停止时删除
/// - 远端 IP 可能变化（CDN、多云），因此每次启动 TUN 前重新解析
/// - 断网/换网后网关失效，需重启 TUN 重新计算
/// </summary>
public sealed class BypassRouteManager
{
    private readonly LogService _log = LogService.Default;
    private readonly List<(string Target, string Gateway, int InterfaceIndex)> _routes = new();
    private readonly string _backupFile = Path.Combine(AppPaths.DataRoot, "bypass-routes.json");

    public IReadOnlyList<string> ActiveTargets => _routes.Select(r => r.Target).ToArray();
    public bool HasRoutes => _routes.Count > 0;

    public BypassRouteManager()
    {
        // 上次异常退出（进程被杀/断电）会留下路由，需要清理。
        // 但清理要调用 route.exe（每条最多 8 秒），而本类在 AppRuntime 构造期间建立，
        // 那一步发生在窗口显示之前 —— 若在此同步执行，开机后可能长时间白屏/卡死。
        // 因此只记录待清理，由启动后台阶段显式调用 RecoverIfPending()。
        _pendingRecovery = File.Exists(_backupFile);
    }

    private readonly bool _pendingRecovery;

    /// <summary>在后台线程清理上次残留的旁路路由。启动流程在窗口显示后调用。</summary>
    public void RecoverIfPending()
    {
        if (!_pendingRecovery) return;
        if (!File.Exists(_backupFile)) return;

        _log.Warn("bypass", "发现上次未清理的旁路路由，正在删除");
        RestoreFromFile();
    }

    /// <summary>为指定主机名/IP 添加旁路路由。返回成功添加的目标。</summary>
    public IReadOnlyList<string> Apply(IEnumerable<string> endpoints)
    {
        RemoveAll();

        if (!TryGetPhysicalGateway(out var gateway, out var interfaceIndex))
        {
            _log.Warn("bypass", "未找到可用的物理网关，跳过旁路路由");
            return Array.Empty<string>();
        }

        var added = new List<string>();

        foreach (var endpoint in endpoints)
        {
            foreach (var address in ResolvePublicIpv4(endpoint))
            {
                if (_routes.Any(r => r.Target == address)) continue;

                var ok = RunRoute($"add {address} mask 255.255.255.255 {gateway} metric 1 if {interfaceIndex}");
                if (!ok)
                {
                    _log.Warn("bypass", $"添加旁路路由失败：{address}");
                    continue;
                }

                _routes.Add((address, gateway, interfaceIndex));
                added.Add(address);
            }
        }

        SaveBackup();

        if (added.Count > 0)
            _log.Info("bypass", $"已添加 {added.Count} 条旁路路由，经 {gateway}（接口 {interfaceIndex}）");

        return added;
    }

    public void RemoveAll()
    {
        foreach (var route in _routes.ToArray())
        {
            RunRoute($"delete {route.Target} mask 255.255.255.255");
        }

        _routes.Clear();
        TryDelete(_backupFile);
    }

    private IEnumerable<string> ResolvePublicIpv4(string host)
    {
        if (IPAddress.TryParse(host, out var literal))
        {
            return literal.AddressFamily == AddressFamily.InterNetwork && IsPublic(literal)
                ? new[] { literal.ToString() }
                : Array.Empty<string>();
        }

        try
        {
            return Dns.GetHostAddresses(host)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && IsPublic(a))
                .Select(a => a.ToString())
                .Distinct()
                .ToArray();
        }
        catch (Exception ex)
        {
            _log.Warn("bypass", $"解析 {host} 失败：{ex.GetType().Name}");
            return Array.Empty<string>();
        }
    }

    private static bool TryGetPhysicalGateway(out string gateway, out int interfaceIndex)
    {
        gateway = string.Empty;
        interfaceIndex = 0;

        try
        {
            var candidate = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                    or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)
                .Select(n => new
                {
                    Nic = n,
                    Gateway = n.GetIPProperties().GatewayAddresses
                        .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork),
                    Index = n.GetIPProperties().GetIPv4Properties()?.Index ?? 0,
                })
                .Where(x => x.Gateway is not null && x.Index > 0)
                .OrderByDescending(x => x.Nic.Speed)
                .FirstOrDefault();

            if (candidate is null) return false;

            gateway = candidate.Gateway!.Address.ToString();
            interfaceIndex = candidate.Index;
            return gateway.Length > 0 && interfaceIndex > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPublic(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return false;

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;

        var a = bytes[0];
        var b = bytes[1];

        if (a is 0 or 10 or 127 || a >= 224) return false;
        if (a == 100 && b is >= 64 and <= 127) return false;
        if (a == 169 && b == 254) return false;
        if (a == 172 && b is >= 16 and <= 31) return false;
        if (a == 192 && b == 168) return false;
        if (a == 255) return false;

        return true;
    }

    private static bool RunRoute(string arguments)
    {
        try
        {
            var info = new ProcessStartInfo("route.exe", arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var process = Process.Start(info);
            if (process is null) return false;

            // 必须并发读管道：route.exe 输出虽小，但若只重定向不读取，
            // 一旦子进程写满管道缓冲区就会永久阻塞在写操作上，WaitForExit 也就永远等不到。
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(8000))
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

    private void SaveBackup()
    {
        try
        {
            var payload = _routes.Select(r => new { target = r.Target, gateway = r.Gateway }).ToArray();
            File.WriteAllText(_backupFile, System.Text.Json.JsonSerializer.Serialize(payload));
        }
        catch (Exception ex)
        {
            _log.Warn("bypass", "保存旁路路由记录失败：" + ex.Message);
        }
    }

    private void RestoreFromFile()
    {
        try
        {
            var payload = System.Text.Json.JsonSerializer.Deserialize<List<RouteEntry>>(File.ReadAllText(_backupFile));
            if (payload is not null)
            {
                foreach (var entry in payload)
                {
                    if (string.IsNullOrWhiteSpace(entry.Target)) continue;
                    RunRoute($"delete {entry.Target} mask 255.255.255.255");
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn("bypass", "清理残留旁路路由失败：" + ex.Message);
        }
        finally
        {
            TryDelete(_backupFile);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private sealed class RouteEntry
    {
        public string Target { get; set; } = string.Empty;
        public string Gateway { get; set; } = string.Empty;
    }
}

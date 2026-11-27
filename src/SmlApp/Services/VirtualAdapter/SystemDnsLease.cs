using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using SmlApp.Models;

namespace SmlApp.Services.VirtualAdapter;

/// <summary>
/// 物理网卡 DNS 的接管与还原。
/// 接管前把原始状态写入数据目录；即使进程崩溃，下次启动也会先还原，避免整机 DNS 失效。
/// </summary>
public sealed class SystemDnsLease
{
    private readonly LogService _log = LogService.Default;
    private readonly string _backupFile = Path.Combine(AppPaths.DataRoot, "dns-lease-backup.json");

    public sealed class LeaseBackup
    {
        [JsonPropertyName("interfaceName")] public string InterfaceName { get; set; } = string.Empty;
        [JsonPropertyName("wasDhcp")] public bool WasDhcp { get; set; }
        [JsonPropertyName("servers")] public List<string> Servers { get; set; } = new();
        [JsonPropertyName("appliedAt")] public DateTimeOffset AppliedAt { get; set; }
    }

    public bool IsLeased { get; private set; }
    public string? LeasedInterface { get; private set; }

    public SystemDnsLease()
    {
        // 崩溃残留的还原**不在构造函数里做**：Restore() 会调用 netsh（每次最多 8 秒），
        // 而本类是在 AppRuntime 构造期间建立的 —— 那一步发生在窗口显示之前，
        // 一旦 netsh 卡住，程序就会一启动就"卡死"、窗口永不出现。
        // 改为由启动后台阶段显式调用 RecoverIfPending()。
        _pendingRecovery = File.Exists(_backupFile);
        if (_pendingRecovery)
            _log.Warn("dns-lease", "检测到上次未还原的 DNS 接管记录，将在后台恢复");
    }

    private readonly bool _pendingRecovery;

    /// <summary>
    /// 在后台线程执行崩溃残留的 DNS 还原。启动流程在窗口显示后调用。
    /// 返回是否执行了还原动作。
    /// </summary>
    public bool RecoverIfPending()
    {
        if (!_pendingRecovery && !IsLeased) return false;
        if (!File.Exists(_backupFile))
        {
            IsLeased = false;
            return false;
        }

        _log.Warn("dns-lease", "正在恢复上次未还原的 DNS 接管");
        return Restore();
    }

    /// <summary>自动挑选带默认网关的物理网卡。</summary>
    public static string? PickPrimaryInterface()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                            or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)
                .Where(n => n.GetIPProperties().GatewayAddresses
                    .Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                .OrderByDescending(n => n.Speed)
                .Select(n => n.Name)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    public bool Apply(string interfaceName, string dnsAddress)
    {
        if (IsLeased) return true;

        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => n.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase));

            var backup = new LeaseBackup
            {
                InterfaceName = interfaceName,
                WasDhcp = nic?.GetIPProperties().GetIPv4Properties()?.IsDhcpEnabled ?? false,
                Servers = nic?.GetIPProperties().DnsAddresses
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.ToString())
                    .ToList() ?? new List<string>(),
                AppliedAt = DateTimeOffset.Now,
            };

            File.WriteAllText(_backupFile, Json.Serialize(backup));

            if (!RunNetsh($"interface ipv4 set dnsservers name=\"{interfaceName}\" static {dnsAddress} primary validate=no"))
            {
                _log.Error("dns-lease", "设置 DNS 失败，撤销接管记录");
                TryDelete(_backupFile);
                return false;
            }

            IsLeased = true;
            LeasedInterface = interfaceName;
            _log.Info("dns-lease", $"已将 {interfaceName} 的 DNS 指向 {dnsAddress}");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error("dns-lease", "接管 DNS 失败", ex);
            return false;
        }
    }

    public bool Restore()
    {
        try
        {
            if (!File.Exists(_backupFile))
            {
                IsLeased = false;
                return true;
            }

            var backup = Json.Deserialize<LeaseBackup>(File.ReadAllText(_backupFile));
            if (backup is null || string.IsNullOrWhiteSpace(backup.InterfaceName))
            {
                TryDelete(_backupFile);
                IsLeased = false;
                return true;
            }

            var name = backup.InterfaceName;

            if (backup.WasDhcp || backup.Servers.Count == 0)
            {
                RunNetsh($"interface ipv4 set dnsservers name=\"{name}\" source=dhcp");
            }
            else
            {
                RunNetsh($"interface ipv4 set dnsservers name=\"{name}\" static {backup.Servers[0]} primary validate=no");
                for (var i = 1; i < backup.Servers.Count; i++)
                {
                    RunNetsh($"interface ipv4 add dnsservers name=\"{name}\" {backup.Servers[i]} index={i + 1} validate=no");
                }
            }

            FlushDns();

            TryDelete(_backupFile);
            IsLeased = false;
            LeasedInterface = null;
            _log.Info("dns-lease", $"已还原 {name} 的 DNS 设置");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error("dns-lease", "还原 DNS 设置失败", ex);
            return false;
        }
    }

    private static void FlushDns()
    {
        try
        {
            var info = new ProcessStartInfo("ipconfig.exe", "/flushdns")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using var process = Process.Start(info);
            process?.WaitForExit(5000);
        }
        catch
        {
            // 刷新失败不影响 DNS 设置本身
        }
    }

    private static bool RunNetsh(string arguments, bool tolerateFailure = false)
    {
        try
        {
            var info = new ProcessStartInfo("netsh", arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var process = Process.Start(info);
            if (process is null) return tolerateFailure;

            // 并发读管道 + 限时等待（原因同 GuardTaskService）：
            // 只重定向不读，子进程写满缓冲区后会永久阻塞；而且旧写法忽略了 WaitForExit 的返回值，
            // 超时后仍去读 ExitCode，会在未退出的进程上抛异常，把 DNS 还原流程带偏。
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(8000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return tolerateFailure;
            }

            Task.WaitAll(new Task[] { stdout, stderr }, 2000);
            return tolerateFailure || process.ExitCode == 0;
        }
        catch
        {
            return tolerateFailure;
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
}

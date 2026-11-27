using System.Diagnostics;
using System.Text.RegularExpressions;
using SmlApp.Models;

namespace SmlApp.Services;

/// <summary>
/// 进程策略执行器。以轮询方式检查当前交互用户会话的进程，命中策略后终止并记录。
/// 这不是内核级启动拦截；若需启动前阻止，应由管理员配置 Windows AppLocker / WDAC。
/// </summary>
public sealed class AppGuardService : IAsyncDisposable
{
    private readonly SettingsStore _settings;
    private readonly RecordStore _records;
    private readonly LogService _log = LogService.Default;
    private readonly HashSet<int> _handled = new();
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;

    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "system idle process", "registry", "smss", "csrss", "wininit", "services",
        "lsass", "winlogon", "svchost", "fontdrvhost", "dwm", "sihost", "taskhostw",
        "explorer", "smlapp"
    };

    public bool IsRunning => _worker is { IsCompleted: false };

    public event EventHandler<BlockRecord>? Blocked;

    public AppGuardService(SettingsStore settings, RecordStore records)
    {
        _settings = settings;
        _records = records;
    }

    public void Start()
    {
        if (IsRunning) return;
        _cts = new CancellationTokenSource();
        _worker = Task.Run(() => RunAsync(_cts.Token));
        _log.Info("app-guard", "进程管控已启动");
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync();
        try
        {
            if (_worker is not null) await _worker;
        }
        catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _worker = null;
        _log.Info("app-guard", "进程管控已停止");
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var policy = _settings.Settings.AppPolicy.Clone().Normalize();
            var delay = Math.Clamp(policy.ScanIntervalSeconds, 1, 60);

            if (policy.Mode != FilterMode.Off)
            {
                try
                {
                    Scan(policy);
                }
                catch (Exception ex)
                {
                    _log.Error("app-guard", "进程扫描失败", ex);
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(delay), token);
        }
    }

    private void Scan(AppPolicy policy)
    {
        var current = new HashSet<int>();
        var sessionId = Process.GetCurrentProcess().SessionId;

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var pid = process.Id;
                current.Add(pid);
                if (pid == Environment.ProcessId) continue;

                // SessionId 也属于进程查询；对已退出的进程会抛 InvalidOperationException，
                // 统一由下面的 catch 过滤。这里先取 SessionId 能挡掉绝大多数系统进程，
                // 避免对每个进程都去读 MainModule（那是跨进程读取，慢且可能被驱动阻塞）。
                if (process.SessionId != sessionId) continue;

                var name = process.ProcessName;
                if (ProtectedProcesses.Contains(name)) continue;

                var shouldBlock = policy.Mode switch
                {
                    FilterMode.Blacklist => Matches(name, policy.Blacklist),
                    // 白名单模式下才需要读 MainModule 判断是否为系统程序；
                    // MainModule 读取可能因进程保护/驱动阻塞很久，因此只在必要时才调用。
                    FilterMode.Whitelist =>
                        !Matches(name, policy.Whitelist) &&
                        !(policy.AllowSystemProcesses && IsWindowsSystemProcess(process)),
                    _ => false,
                };

                if (shouldBlock) TryTerminate(process, name, pid);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.SecurityException or NotSupportedException)
            {
                // 进程在枚举期间退出、无权限或受保护时忽略
            }
            finally
            {
                process.Dispose();
            }
        }

        lock (_gate)
        {
            _handled.RemoveWhere(pid => !current.Contains(pid));
        }
    }

    private static bool IsWindowsSystemProcess(Process process)
    {
        try
        {
            var path = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(path)) return true;
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return path.StartsWith(windows, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // 无法判断其路径时不杀，避免误伤系统进程。
            return true;
        }
    }

    private void TryTerminate(Process process, string name, int pid)
    {
        lock (_gate)
        {
            if (!_handled.Add(pid)) return;
        }

        try
        {
            process.Kill(entireProcessTree: true);
            var record = new BlockRecord
            {
                Kind = "app",
                Target = name + ".exe",
                Reason = "进程策略命中",
            };
            _records.Add(record);
            _log.Warn("app-guard", $"已终止受限程序 {name}.exe (PID {pid})");
            Blocked?.Invoke(this, record);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            _log.Warn("app-guard", $"无法终止 {name}.exe (PID {pid}): {ex.Message}");
        }
    }

    private static bool Matches(string processName, IEnumerable<string> rules)
    {
        var name = Path.GetFileNameWithoutExtension(processName).ToLowerInvariant();
        foreach (var raw in rules)
        {
            var rule = Path.GetFileNameWithoutExtension(raw.Trim()).ToLowerInvariant();
            if (rule.Length == 0) continue;
            var pattern = "^" + Regex.Escape(rule).Replace("\\*", ".*") + "$";
            if (Regex.IsMatch(name, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return true;
        }
        return false;
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}

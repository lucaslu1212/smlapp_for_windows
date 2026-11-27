using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmlApp.Models;

namespace SmlApp.Services.Network;

public enum KernelState
{
    NotInstalled,
    Stopped,
    Starting,
    Running,
    Failed,
}

/// <summary>
/// mihomo（Clash.Meta）TUN 内核的生命周期管理。
/// 内核负责创建虚拟网卡、运行用户态 TCP/IP 栈、劫持 DNS —— 这部分无法用纯 C# 实现，
/// 因此本类只做「生成配置 → 拉起进程 → 通过 RESTful 接口热更新规则」。
///
/// 构造与属性访问不会启动任何进程；只有显式调用 StartAsync 才会创建网卡与路由。
/// </summary>
public sealed class ClashKernelService : IAsyncDisposable
{
    private readonly SettingsStore _settings;
    private readonly LogService _log = LogService.Default;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Process? _process;
    private CancellationTokenSource? _logCts;
    private readonly BypassRouteManager _bypass = new();

    public IReadOnlyList<string> BypassTargets => _bypass.ActiveTargets;

    public KernelState State { get; private set; } = KernelState.Stopped;
    public string StatusText { get; private set; } = "未启动";
    public string? LastError { get; private set; }

    public string CoreFullPath { get; private set; } = string.Empty;
    public string WorkDirectory { get; } = Path.Combine(AppPaths.DataRoot, "clash");
    public string ConfigPath => Path.Combine(WorkDirectory, "config.yaml");
    public string LogPath => Path.Combine(WorkDirectory, "mihomo.log");

    public bool IsCorePresent => File.Exists(CoreFullPath);
    public bool IsRunning => _process is { HasExited: false };

    public event EventHandler? StateChanged;

    public ClashKernelService(SettingsStore settings)
    {
        _settings = settings;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        ResolveCorePath();
    }

    /// <summary>在后台清理上次残留的旁路路由（内部会调用 route.exe，必须离开 UI 线程）。</summary>
    public void BypassRecoverPending() => _bypass.RecoverIfPending();

    /// <summary>重新定位内核文件（用户可能刚把 mihomo.exe 放进 core 目录）。</summary>
    public void ResolveCorePath()
    {
        var configured = _settings.Settings.Clash.CorePath;
        var candidate = Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(AppContext.BaseDirectory, configured);

        CoreFullPath = Path.GetFullPath(candidate);

        if (State != KernelState.Running)
        {
            State = IsCorePresent ? KernelState.Stopped : KernelState.NotInstalled;
            StatusText = IsCorePresent
                ? $"内核已就绪：{Path.GetFileName(CoreFullPath)}"
                : "未找到 mihomo 内核，请将 mihomo.exe 与 wintun.dll 放入 core/ 目录";
        }
    }

    /// <summary>
    /// 显式启动 TUN 代理。会调用 mihomo 创建虚拟网卡并接管路由。
    /// 调用方必须先向用户展示网络影响并取得确认。
    /// </summary>
    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (IsRunning) return true;

            ResolveCorePath();
            if (!IsCorePresent)
            {
                Fail("未找到内核文件：" + CoreFullPath);
                return false;
            }

            var options = _settings.Settings.Clash.Clone();
            options.Normalize();

            if (!IsPortFree(options.MixedPort))
            {
                Fail($"端口 {options.MixedPort} 已被占用，无法启动内核");
                return false;
            }
            if (!IsPortFree(options.ControllerPort))
            {
                Fail($"控制端口 {options.ControllerPort} 已被占用，无法启动内核");
                return false;
            }

            SetState(KernelState.Starting, "正在生成配置");

            Directory.CreateDirectory(WorkDirectory);
            var policy = _settings.Settings.NetworkPolicy.Clone().Normalize();
            var aiBlocked = _settings.Settings.AiBlockedDomains;
            var selfEndpoints = GetSelfServiceEndpoints(options);
            var yaml = ClashConfigBuilder.Build(options, policy, aiBlocked, selfEndpoints);
            await File.WriteAllTextAsync(ConfigPath, yaml, new UTF8Encoding(false), cancellationToken);

            SetState(KernelState.Starting, "正在启动内核");

            var startInfo = new ProcessStartInfo
            {
                FileName = CoreFullPath,
                Arguments = $"-d \"{WorkDirectory}\" -f \"{ConfigPath}\"",
                WorkingDirectory = WorkDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            _process.Exited += Process_Exited;
            _process.OutputDataReceived += (_, e) => AppendKernelLog(e.Data);
            _process.ErrorDataReceived += (_, e) => AppendKernelLog(e.Data);

            if (!_process.Start())
            {
                Fail("内核进程启动失败");
                return false;
            }

            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            // 等控制接口就绪，而不是盲目等待固定时长
            var ready = await WaitForControllerAsync(options, TimeSpan.FromSeconds(15), cancellationToken);
            if (!ready)
            {
                Fail("内核未在 15 秒内响应控制接口，已停止进程。请查看 clash/mihomo.log");
                await StopInternalAsync();
                return false;
            }

            // 先解析并写入旁路路由：保证本程序的 WebSocket / AI 请求不进 TUN
            var bypassTargets = new[]
            {
                _settings.Settings.ServerUrl,
                _settings.Settings.LocalAi.BaseUrl,
            }.SelectMany(EndpointResolver.Resolve).ToArray();

            var added = _bypass.Apply(bypassTargets);
            if (added.Count == 0)
                _log.Warn("clash", "未添加任何旁路路由；若服务器地址为域名，可能解析失败");

            LastError = null;
            SetState(KernelState.Running, $"TUN 运行中 · 代理端口 {options.MixedPort} · 旁路 {_bypass.ActiveTargets.Count} 条");
            _log.Warn("clash", $"TUN 内核已启动：stack={options.Stack} mixed={options.MixedPort} ctrl={options.ControllerPort}");
            return true;
        }
        catch (OperationCanceledException)
        {
            await StopInternalAsync();
            throw;
        }
        catch (Exception ex)
        {
            _log.Error("clash", "启动 TUN 内核失败", ex);
            Fail(ex.Message);
            await StopInternalAsync();
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopInternalAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        // 先撤路由，再关内核；即使内核崩溃也要把旁路清掉
        try { _bypass.RemoveAll(); } catch (Exception ex) { _log.Warn("clash", "清理旁路路由失败：" + ex.Message); }

        if (_logCts is not null)
        {
            await _logCts.CancelAsync().ConfigureAwait(false);
            _logCts.Dispose();
            _logCts = null;
        }

        var process = _process;
        _process = null;

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await process.WaitForExitAsync(timeout.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.Warn("clash", "停止内核进程时出错: " + ex.Message);
            }
            finally
            {
                process.Exited -= Process_Exited;
                process.Dispose();
            }
        }

        SetState(KernelState.Stopped, "已停止；虚拟网卡与路由由内核退出时回收");
    }

    /// <summary>把最新策略写入配置并让内核热重载，不中断现有连接以外的流量。</summary>
    public async Task<bool> ReloadAsync(CancellationToken cancellationToken = default)
    {
        if (!IsRunning)
        {
            // 未运行时只更新磁盘配置，下次启动生效
            await WriteConfigAsync(cancellationToken);
            return true;
        }

        await WriteConfigAsync(cancellationToken);

        var options = _settings.Settings.Clash;
        try
        {
            using var request = BuildRequest(HttpMethod.Put,
                $"http://127.0.0.1:{options.ControllerPort}/configs?force=true",
                JsonSerializer.Serialize(new { path = ConfigPath }));

            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.OK)
            {
                _log.Info("clash", "策略已热重载到内核");
                return true;
            }

            _log.Warn("clash", $"热重载失败，HTTP {(int)response.StatusCode}");
            return false;
        }
        catch (Exception ex)
        {
            _log.Warn("clash", "热重载请求失败: " + ex.Message);
            return false;
        }
    }

    private async Task WriteConfigAsync(CancellationToken token)
    {
        Directory.CreateDirectory(WorkDirectory);
        var options = _settings.Settings.Clash.Clone();
        options.Normalize();
        var yaml = ClashConfigBuilder.Build(
            options,
            _settings.Settings.NetworkPolicy,
            _settings.Settings.AiBlockedDomains,
            GetSelfServiceEndpoints(options));
        await File.WriteAllTextAsync(ConfigPath, yaml, new UTF8Encoding(false), token);
    }

    /// <summary>读取当前活跃连接的域名，供 AI 分类器发现"新域名"。</summary>
    public async Task<IReadOnlyList<string>> GetActiveDomainsAsync(CancellationToken cancellationToken = default)
    {
        if (!IsRunning) return Array.Empty<string>();

        var options = _settings.Settings.Clash;
        try
        {
            using var request = BuildRequest(HttpMethod.Get,
                $"http://127.0.0.1:{options.ControllerPort}/connections", null);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return Array.Empty<string>();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (!document.RootElement.TryGetProperty("connections", out var connections) ||
                connections.ValueKind != JsonValueKind.Array)
                return Array.Empty<string>();

            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var connection in connections.EnumerateArray())
            {
                if (!connection.TryGetProperty("metadata", out var metadata)) continue;
                if (!metadata.TryGetProperty("host", out var host)) continue;

                var value = host.GetString();
                if (string.IsNullOrWhiteSpace(value)) continue;
                if (IPAddress.TryParse(value, out _)) continue; // 只看域名
                result.Add(value.Trim().ToLowerInvariant());
            }

            return result.ToArray();
        }
        catch (Exception ex)
        {
            _log.Warn("clash", "读取活动连接失败: " + ex.Message);
            return Array.Empty<string>();
        }
    }

    /// <summary>读取内核版本，用于界面显示与排障。</summary>
    public async Task<string?> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        if (!IsRunning) return null;
        var options = _settings.Settings.Clash;
        try
        {
            using var request = BuildRequest(HttpMethod.Get,
                $"http://127.0.0.1:{options.ControllerPort}/version", null);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("version", out var version) ? version.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private IEnumerable<string> GetSelfServiceEndpoints(ClashOptions options)
    {
        var endpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "127.0.0.1",
            "::1",
        };

        foreach (var value in EndpointResolver.Resolve($"http://127.0.0.1:{options.ControllerPort}"))
            endpoints.Add(value);
        foreach (var value in EndpointResolver.Resolve(_settings.Settings.ServerUrl))
            endpoints.Add(value);
        foreach (var value in EndpointResolver.Resolve(_settings.Settings.LocalAi.BaseUrl))
            endpoints.Add(value);

        return endpoints;
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, string url, string? jsonBody)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.Settings.Clash.ControllerSecret);

        if (jsonBody is not null)
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        return request;
    }

    private async Task<bool> WaitForControllerAsync(ClashOptions options, TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();

            if (_process is { HasExited: true })
                return false;

            try
            {
                using var request = BuildRequest(HttpMethod.Get,
                    $"http://127.0.0.1:{options.ControllerPort}/version", null);
                using var response = await _http.SendAsync(request, token);
                if (response.IsSuccessStatusCode) return true;
            }
            catch
            {
                // 尚未监听，继续等
            }

            await Task.Delay(400, token);
        }
        return false;
    }

    private void Process_Exited(object? sender, EventArgs e)
    {
        var exitCode = -1;
        try { exitCode = _process?.ExitCode ?? -1; } catch { }

        _log.Warn("clash", $"内核进程已退出，code={exitCode}");
        SetState(KernelState.Failed, $"内核意外退出（code {exitCode}），请查看 clash/mihomo.log");
    }

    private void AppendKernelLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        try
        {
            Directory.CreateDirectory(WorkDirectory);
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响内核
        }
    }

    private static bool IsPortFree(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void Fail(string message)
    {
        LastError = message;
        _log.Error("clash", message);
        SetState(KernelState.Failed, message);
    }

    private void SetState(KernelState state, string status)
    {
        State = state;
        StatusText = status;
        try { StateChanged?.Invoke(this, EventArgs.Empty); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _http.Dispose();
        _gate.Dispose();
    }
}

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security;
using System.Text;
using System.Text.Json;
using SmlApp.Models;

namespace SmlApp.Services;

public sealed class ConnectionStateChangedEventArgs : EventArgs
{
    public string State { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
}

/// <summary>
/// WebSocket 长连接服务：自动重连、带令牌握手、心跳和消息派发。
/// 生产环境必须使用 wss://，ws:// 仅用于隔离的开发联调。
/// </summary>
public sealed class WebSocketClientService : IAsyncDisposable
{
    private const int MaxMessageBytes = 4 * 1024 * 1024;

    /// <summary>单条消息的发送上限（取发送锁 + 写 socket 合计）。防止死连接上无限挂起。</summary>
    private const int SendTimeoutSeconds = 15;
    private readonly SettingsStore _settings;
    private readonly LogService _log = LogService.Default;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private ClientWebSocket? _socket;
    private DateTimeOffset _startedAt;
    private int _connected;

    public bool IsConnected => Volatile.Read(ref _connected) == 1;

    public event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;
    public event EventHandler<Envelope>? MessageReceived;

    /// <summary>运行时注入服务状态，供心跳上报。</summary>
    public Func<HeartbeatStatus>? StatusProvider { get; set; }

    /// <summary>
    /// 连接建立并发送 hello 之后调用（每次重连成功都会调用一次）。
    /// 用于同步一次性密码等收尾动作；异常只记录日志，不影响消息循环。
    /// </summary>
    public Func<CancellationToken, Task>? AfterHelloHook { get; set; }

    public WebSocketClientService(SettingsStore settings) => _settings = settings;

    public void Start()
    {
        if (_runTask is { IsCompleted: false }) return;

        if (!_settings.Settings.HasServerConfig)
        {
            SetState("未配置", "填入设备码后即可连接服务器与教师端。");
            return;
        }

        _cts = new CancellationTokenSource();
        _startedAt = DateTimeOffset.UtcNow;
        _runTask = Task.Run(() => RunAsync(_cts.Token));
    }

    public async Task StopAsync(string reason = "手动断开")
    {
        if (_cts is null) return;
        await _cts.CancelAsync();

        var socket = _socket;
        if (socket is { State: WebSocketState.Open or WebSocketState.CloseReceived })
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason, timeout.Token);
            }
            catch { }
        }

        try
        {
            if (_runTask is not null) await _runTask;
        }
        catch (OperationCanceledException) { }

        _socket?.Dispose();
        _socket = null;
        _cts.Dispose();
        _cts = null;
        Volatile.Write(ref _connected, 0);
        SetState("已断开", reason);
    }

    public async Task SendAsync(Envelope message, CancellationToken cancellationToken = default)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
            throw new InvalidOperationException("服务器连接尚未建立");

        var bytes = Encoding.UTF8.GetBytes(Json.Serialize(message));
        if (bytes.Length > MaxMessageBytes)
            throw new InvalidOperationException("消息超过 4 MiB 限制，请通过后端附件传输通道发送大文件");

        // 取锁与写入都必须有上限。旧实现只等调用方的 token（多数调用点传的是 default），
        // 一旦网络半断（TCP 零窗口、运营商劫持、Wi-Fi 掉线后内核仍认为 socket 可用），
        // SendAsync 会无限期挂起并一直持有 _sendLock：
        //   - 心跳再也发不出去 → 服务端判超时踢线；
        //   - 所有回执、截屏结果、OTP 上报全部排队 → 队列无限堆积、内存上涨；
        //   - 界面侧的「发送」按钮一直转圈，看起来就是程序卡死。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SendTimeoutSeconds * 1000);

        try
        {
            await _sendLock.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"等待发送队列超时（{SendTimeoutSeconds} 秒），连接可能已失效");
        }

        try
        {
            if (socket.State != WebSocketState.Open)
                throw new InvalidOperationException("服务器连接已断开");

            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 发送超时说明这条连接已经不可用：主动关闭，让 RunAsync 走重连逻辑，
            // 否则会一直挂在一条死连接上，直到下次心跳才发现。
            try { socket.Abort(); } catch { }
            throw new TimeoutException($"发送消息超时（{SendTimeoutSeconds} 秒），将重新连接");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        var attempt = 0;
        while (!token.IsCancellationRequested)
        {
            ClientWebSocket? socket = null;
            try
            {
                var settings = _settings.Settings;
                var uri = new Uri(settings.ServerUrl, UriKind.Absolute);
                if (uri.Scheme is not "ws" and not "wss")
                    throw new UriFormatException("服务器地址必须以 ws:// 或 wss:// 开头");
                if (uri.Scheme == "ws" && !IsLoopbackHost(uri.Host))
                    _log.Warn("connection", "当前服务器地址使用未加密 ws://；生产环境请使用 wss://，避免令牌和控制指令在网络中明文传输");

                socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(Math.Clamp(settings.HeartbeatSeconds, 5, 300));
                socket.Options.SetRequestHeader("Authorization", "Bearer " + settings.Token);
                socket.Options.SetRequestHeader("X-Device-Id", settings.DeviceId);
                socket.Options.SetRequestHeader("X-Client-Version", GetVersion());

                _socket = socket;
                SetState("连接中", "");

                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                await socket.ConnectAsync(uri, connectTimeout.Token);

                Volatile.Write(ref _connected, 1);
                attempt = 0;
                SetState("已连接", "");
                // 不写完整地址：日志会落盘、也会显示在界面的日志面板里，
                // 记录服务器域名等于把服务器名称暴露给使用者。只记方案与端口即可定位问题。
                _log.Info("connection", $"WebSocket 已连接（{uri.Scheme}，端口 {uri.Port}）");

                // 鉴权通过即表示服务端已完成绑定（未绑定设备不接受连接）。
                // 绑定标记落盘后，退出保护才生效；在此之前允许免授权退出。
                if (!settings.Bound)
                {
                    settings.Bound = true;
                    _settings.Save(silent: true);
                    _log.Info("connection", "设备已绑定，退出保护开始生效");
                }

                await SendHelloAsync(token);

                if (AfterHelloHook is not null)
                {
                    try
                    {
                        await AfterHelloHook(token);
                    }
                    catch (Exception ex)
                    {
                        _log.Warn("connection", "连接后同步动作失败: " + ex.Message);
                    }
                }

                await ReceiveLoopAsync(socket, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 异常消息里常带完整 URI（如 wss://host/path），脱敏后再写日志，
                // 避免把服务器名称留在本地日志与界面日志面板里。
                _log.Warn("connection", "连接中断: " + Redact(ex.Message));
            }
            finally
            {
                Volatile.Write(ref _connected, 0);
                if (socket is not null)
                {
                    try
                    {
                        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "reconnect", CancellationToken.None);
                    }
                    catch { }
                    socket.Dispose();
                }
                if (ReferenceEquals(_socket, socket)) _socket = null;
            }

            if (token.IsCancellationRequested) break;

            attempt++;
            var delay = TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(attempt, 6))));
            SetState("重连等待", $"{(int)delay.TotalSeconds} 秒后重试（第 {attempt} 次）");
            try
            {
                await Task.Delay(delay, token);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        var nextHeartbeat = DateTimeOffset.UtcNow.AddSeconds(_settings.Settings.HeartbeatSeconds);

        while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            using var receiveTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            var untilHeartbeat = nextHeartbeat - DateTimeOffset.UtcNow;
            receiveTimeout.CancelAfter(untilHeartbeat > TimeSpan.Zero ? untilHeartbeat : TimeSpan.FromMilliseconds(1));

            WebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(buffer, receiveTimeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                await SendHeartbeatAsync(token);
                nextHeartbeat = DateTimeOffset.UtcNow.AddSeconds(_settings.Settings.HeartbeatSeconds);
                continue;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                _log.Warn("connection", $"服务器关闭连接: {socket.CloseStatus} {socket.CloseStatusDescription}");
                break;
            }

            if (result.MessageType != WebSocketMessageType.Text)
                throw new InvalidDataException("只支持文本 JSON 消息");

            if (message.Length + result.Count > MaxMessageBytes)
                throw new InvalidDataException("服务器消息超过 4 MiB 上限");

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);

            try
            {
                var envelope = Envelope.Parse(json);
                MessageReceived?.Invoke(this, envelope);
            }
            catch (JsonException ex)
            {
                _log.Warn("connection", "忽略格式错误的服务器消息: " + ex.Message);
            }

            nextHeartbeat = DateTimeOffset.UtcNow.AddSeconds(_settings.Settings.HeartbeatSeconds);
        }
    }

    private Task SendHelloAsync(CancellationToken token)
    {
        var hello = new HelloPayload
        {
            DeviceId = _settings.Settings.DeviceId,
            DeviceName = _settings.Settings.DeviceName,
            Classroom = _settings.Settings.Classroom,
            AppVersion = GetVersion(),
            OsVersion = Environment.OSVersion.VersionString,
            UserName = Environment.UserName,
            Ip = GetLocalAddress(),
            Mac = GetMacAddress(),
        };
        return SendAsync(Envelope.Create(UpstreamTypes.Hello, hello), token);
    }

    private Task SendHeartbeatAsync(CancellationToken token)
    {
        var status = StatusProvider?.Invoke();
        var payload = new HeartbeatPayload
        {
            UptimeSeconds = status?.UptimeSeconds ?? (int)Math.Max(0, (DateTimeOffset.UtcNow - _startedAt).TotalSeconds),
            ProxyRunning = status?.ProxyRunning ?? false,
            AppGuardRunning = status?.AppGuardRunning ?? false,
            TunRunning = status?.TunRunning ?? false,
            ActiveWindow = null,
        };
        return SendAsync(Envelope.Create(UpstreamTypes.Heartbeat, payload), token);
    }

    private static string GetVersion() =>
        typeof(WebSocketClientService).Assembly.GetName().Version?.ToString() ?? "1.0.0";

    /// <summary>
    /// 把文本里的 ws/wss 地址脱敏成方案名，避免服务器名称出现在日志与界面里。
    /// 例：wss://www.example.com/smlapp/ws → wss://
    /// </summary>
    internal static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        // hxxp 写法避免正则自身被误伤；只匹配 ws / wss / http / https 四种方案。
        return System.Text.RegularExpressions.Regex.Replace(
            text,
            @"(?<scheme>wss|ws|https|http)://[^\s""'<>]*",
            "${scheme}://",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private static bool IsLoopbackHost(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);

    private static string GetLocalAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))?.ToString() ?? string.Empty;
        }
        catch { return string.Empty; }
    }

    private static string GetMacAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.GetPhysicalAddress().ToString())
                .FirstOrDefault(s => s.Length > 0) ?? string.Empty;
        }
        catch { return string.Empty; }
    }

    private void SetState(string state, string detail)
    {
        try { StateChanged?.Invoke(this, new ConnectionStateChangedEventArgs { State = state, Detail = detail }); }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync("程序退出");
        _sendLock.Dispose();
    }
}

/// <summary>简易窗口信息辅助，不调用也不记录按键内容。</summary>
internal static class ProcessInfo
{
    public static string? TryGetActiveWindow() => null; // 后续可选实现：只返回窗口标题，不采集键盘/屏幕内容。
}

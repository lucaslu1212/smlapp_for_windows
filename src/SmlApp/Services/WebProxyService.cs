using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SmlApp.Models;
using SmlApp.Services.Network;

namespace SmlApp.Services;

/// <summary>
/// 本机 HTTP 代理。浏览器把流量交给它，它按域名黑白名单决定放行或拦截。
/// HTTPS 通过 CONNECT 隧道转发，只解析目标域名（不做中间人解密），因此只需要按域名管控，
/// 不需要在设备上安装根证书。
/// </summary>
public sealed class WebProxyService
{
    private readonly SettingsStore _settings;
    private readonly RecordStore _records;
    private readonly AiClassifier? _ai;
    private readonly LogService _log = LogService.Default;
    private readonly ConcurrentDictionary<string, long> _recentBlocks = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    private long _allowed;
    private long _blocked;

    public int Port { get; private set; }
    public bool IsRunning => _acceptLoop is { IsCompleted: false };
    public long AllowedCount => Interlocked.Read(ref _allowed);
    public long BlockedCount => Interlocked.Read(ref _blocked);

    public event EventHandler<BlockRecord>? Blocked;

    public WebProxyService(SettingsStore settings, RecordStore records, AiClassifier? ai = null)
    {
        _settings = settings;
        _records = records;
        _ai = ai;
    }

    public Task<bool> StartAsync(int port)
    {
        if (IsRunning) return Task.FromResult(true);

        try
        {
            Port = port;
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start(256);
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_listener, _cts.Token));
            _log.Info("proxy", $"网页管控代理已监听 127.0.0.1:{port}");
            return Task.FromResult(true);
        }
        catch (SocketException ex)
        {
            _log.Error("proxy", $"代理端口 {port} 启动失败", ex);
            _listener = null;
            _cts?.Dispose();
            _cts = null;
            return Task.FromResult(false);
        }
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync();
        try
        {
            _listener?.Stop();
            if (_acceptLoop is not null) await _acceptLoop;
        }
        catch { }

        _cts.Dispose();
        _cts = null;
        _listener = null;
        _acceptLoop = null;
        _log.Info("proxy", "网页管控代理已停止");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            _ = Task.Run(() => HandleClientAsync(client, token), token);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            client.NoDelay = true;
            using (client)
            await using (var stream = client.GetStream())
            {
                var request = await ReadHeaderAsync(stream, token);
                if (request is null) return;

                var (head, leftover) = request.Value;
                var parsed = ProxyRequest.Parse(head);
                if (parsed is null) return;

                if (parsed.Method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                    await HandleConnectAsync(stream, parsed, token);
                else
                    await HandlePlainAsync(stream, parsed, leftover, token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // 客户端提前断开属于正常现象
        }
        catch (Exception ex)
        {
            _log.Error("proxy", "处理代理连接时出错", ex);
        }
    }

    // ---------------- CONNECT (HTTPS) ----------------

    private async Task HandleConnectAsync(Stream client, ProxyRequest request, CancellationToken token)
    {
        var host = request.ResolveDomain();
        var port = request.TargetPort;

        if (!IsAllowed(host, out var reason))
        {
            Interlocked.Increment(ref _blocked);
            ReportBlock(host, reason);
            await WriteAsciiAsync(client,
                "HTTP/1.1 403 Forbidden\r\n" +
                "Content-Type: text/plain; charset=utf-8\r\n" +
                "Content-Length: 0\r\n" +
                "Connection: close\r\n\r\n", token);
            return;
        }

        if (port is <= 0 or > 65535) port = 443;

        using var upstream = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await upstream.ConnectAsync(host, port, timeout.Token);
        }
        catch (Exception ex)
        {
            _log.Warn("proxy", $"连接 {host}:{port} 失败: {ex.Message}");
            await WriteAsciiAsync(client, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", token);
            return;
        }

        Interlocked.Increment(ref _allowed);
        await WriteAsciiAsync(client, "HTTP/1.1 200 Connection Established\r\n\r\n", token);

        await using var remote = upstream.GetStream();
        await RelayAsync(client, remote, token);
    }

    // ---------------- 明文 HTTP ----------------

    private async Task HandlePlainAsync(Stream client, ProxyRequest request, byte[] leftover, CancellationToken token)
    {
        var host = request.ResolveDomain();
        var port = request.TargetPort <= 0 ? 80 : request.TargetPort;

        if (!IsAllowed(host, out var reason))
        {
            Interlocked.Increment(ref _blocked);
            ReportBlock(host, reason);
            await WriteBlockPageAsync(client, host, reason, token);
            return;
        }

        using var upstream = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await upstream.ConnectAsync(host, port, timeout.Token);
        }
        catch (Exception ex)
        {
            _log.Warn("proxy", $"连接 {host}:{port} 失败: {ex.Message}");
            await WriteAsciiAsync(client, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", token);
            return;
        }

        Interlocked.Increment(ref _allowed);

        await using var remote = upstream.GetStream();
        var rewritten = request.BuildUpstreamRequest(leftover.Length);
        await remote.WriteAsync(rewritten, token);
        if (leftover.Length > 0)
            await remote.WriteAsync(leftover, token);
        await remote.FlushAsync(token);

        await RelayAsync(client, remote, token);
    }

    /// <summary>双向转发，任一端结束后关闭连接。</summary>
    private static async Task RelayAsync(Stream a, Stream b, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var upstream = PumpAsync(a, b, linked.Token);
        var downstream = PumpAsync(b, a, linked.Token);

        await Task.WhenAny(upstream, downstream);
        await linked.CancelAsync();

        try { await Task.WhenAll(upstream, downstream); } catch { }
    }

    private static async Task PumpAsync(Stream from, Stream to, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (!token.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await from.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
                }
                catch
                {
                    break;
                }

                if (read <= 0) break;

                try
                {
                    await to.WriteAsync(buffer.AsMemory(0, read), token);
                    await to.FlushAsync(token);
                }
                catch
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ---------------- 判定 ----------------

    public bool IsAllowed(string host, out string reason)
    {
        reason = string.Empty;
        var policy = _settings.Settings.NetworkPolicy;

        if (policy.Mode == FilterMode.Off)
            return true;

        if (string.IsNullOrWhiteSpace(host))
            return true;

        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();

        // 内网与回环地址始终直连，避免误伤校园网资源
        if (IsAlwaysAllowed(normalized)) return true;

        var isIp = IPAddress.TryParse(normalized, out _);
        var blacklisted = isIp
            ? NetworkRuleMatcher.MatchesIp(normalized, policy.IpBlacklist)
            : DomainMatcher.MatchesAny(normalized, policy.DomainBlacklist);

        if (policy.Mode == FilterMode.Blacklist)
        {
            if (blacklisted)
            {
                reason = isIp
                    ? "该 IP / 网段已被教师列入禁止名单"
                    : "该网站已被教师列入禁止访问名单";
                return false;
            }

            return isIp || CheckAiVerdict(normalized, policy, out reason);
        }

        var whitelisted = isIp
            ? NetworkRuleMatcher.MatchesIp(normalized, policy.IpWhitelist)
            : DomainMatcher.MatchesAny(normalized, policy.DomainWhitelist);
        if (whitelisted) return true;

        reason = "当前为白名单模式，仅允许教师指定的域名或 IP";
        return false;
    }

    /// <summary>
    /// 黑名单模式下的 AI 增强：命中缓存则按判定处理，未命中则放行并后台预热。
    /// 首次访问不会因等待模型响应而卡住页面。
    /// </summary>
    private bool CheckAiVerdict(string host, NetworkPolicy policy, out string reason)
    {
        reason = string.Empty;

        if (_ai is null || !_settings.Settings.LocalAi.IsUsable) return true;

        if (_ai.TryGetCached(host, out var verdict))
        {
            var enforcedBlock = _settings.Settings.LocalAi.Enforce &&
                                _settings.Settings.LocalAi.BlockedCategories.Contains(verdict.Category);
            if (!enforcedBlock) return true;

            reason = $"AI 判定为{verdict.CategoryText}";
            return false;
        }

        _ai.QueueClassify(host);
        return true;
    }

    private static bool IsAlwaysAllowed(string host)
    {
        if (host is "localhost" or "127.0.0.1" or "::1" or "[::1]") return true;
        if (host.StartsWith("127.") || host.StartsWith("10.") || host.StartsWith("192.168.")) return true;
        if (host.StartsWith("169.254.")) return true;

        if (host.StartsWith("172."))
        {
            var parts = host.Split('.');
            if (parts.Length > 1 && int.TryParse(parts[1], out var second) && second is >= 16 and <= 31)
                return true;
        }

        return false;
    }

    private void ReportBlock(string host, string reason)
    {
        // 同一域名 5 秒内只记一条，避免页面资源刷屏
        var now = Stopwatch.GetTimestamp();
        var key = host;
        if (_recentBlocks.TryGetValue(key, out var last))
        {
            var elapsed = (now - last) / (double)Stopwatch.Frequency;
            if (elapsed < 5) return;
        }
        _recentBlocks[key] = now;

        var record = new BlockRecord { Kind = "web", Target = host, Reason = reason };
        _records.Add(record);
        _log.Warn("proxy", $"已拦截访问 {host}");
        try
        {
            Blocked?.Invoke(this, record);
        }
        catch { }
    }

    // ---------------- HTTP 报文 ----------------

    private static async Task<(byte[] head, byte[] leftover)?> ReadHeaderAsync(Stream stream, CancellationToken token)
    {
        const int maxHeader = 64 * 1024;
        using var buffer = new MemoryStream(4096);
        var chunk = ArrayPool<byte>.Shared.Rent(4096);

        try
        {
            while (buffer.Length < maxHeader)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), token);
                if (read <= 0) return null;

                var start = (int)buffer.Length;
                buffer.Write(chunk, 0, read);
                var data = buffer.GetBuffer();

                var end = IndexOfHeaderEnd(data, start, (int)buffer.Length);
                if (end < 0) continue;

                var head = new byte[end + 4];
                Array.Copy(data, 0, head, 0, head.Length);

                var extra = (int)buffer.Length - head.Length;
                var leftover = new byte[Math.Max(extra, 0)];
                if (extra > 0) Array.Copy(data, head.Length, leftover, 0, extra);

                return (head, leftover);
            }

            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static int IndexOfHeaderEnd(byte[] data, int from, int count)
    {
        var start = Math.Max(0, from - 3);
        for (var i = start; i + 3 < count; i++)
        {
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
                return i;
        }
        return -1;
    }

    private async Task WriteBlockPageAsync(Stream client, string host, string reason, CancellationToken token)
    {
        if (!_settings.Settings.NetworkPolicy.ShowBlockPage)
        {
            await WriteAsciiAsync(client,
                "HTTP/1.1 403 Forbidden\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                token);
            return;
        }

        var html = BuildBlockPage(host, reason);
        var body = Encoding.UTF8.GetBytes(html);
        var header = $"HTTP/1.1 403 Forbidden\r\n" +
                     "Content-Type: text/html; charset=utf-8\r\n" +
                     $"Content-Length: {body.Length}\r\n" +
                     "Cache-Control: no-store\r\n" +
                     "Connection: close\r\n\r\n";

        await WriteAsciiAsync(client, header, token);
        await client.WriteAsync(body, token);
        await client.FlushAsync(token);
    }

    private static string BuildBlockPage(string host, string reason)
    {
        var safeHost = WebUtility.HtmlEncode(host);
        var safeReason = WebUtility.HtmlEncode(reason);

        const string template = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>该网站已被限制访问</title>
<style>
  html, body { height: 100%; margin: 0; }
  body {
    display: flex; align-items: center; justify-content: center;
    background: #f7f7f7; color: #1a1a1a;
    font-family: "Microsoft YaHei UI", "Microsoft YaHei", system-ui, sans-serif;
  }
  .card {
    background: #fff; border: 1px solid #e7e7e7; border-radius: 14px;
    padding: 48px 56px; max-width: 520px; text-align: center;
    box-shadow: 0 6px 24px rgba(0,0,0,.06);
  }
  .icon {
    width: 64px; height: 64px; border-radius: 50%; background: #e8f8ee;
    color: #07c160; display: flex; align-items: center; justify-content: center;
    margin: 0 auto 22px; font-size: 32px; font-weight: 600;
  }
  h1 { font-size: 20px; margin: 0 0 12px; font-weight: 600; }
  p { font-size: 14px; line-height: 1.8; color: #7a7a7a; margin: 0; }
  .host {
    display: inline-block; margin-top: 18px; padding: 6px 12px;
    background: #f5f5f5; border-radius: 6px; font-size: 13px;
    color: #5f5f5f; word-break: break-all;
  }
</style>
</head>
<body>
  <div class="card">
    <div class="icon">!</div>
    <h1>该网站已被限制访问</h1>
    <p>__REASON__</p>
    <p>如需访问，请联系任课教师调整网页管控策略。</p>
    <span class="host">__HOST__</span>
  </div>
</body>
</html>
""";

        return template
            .Replace("__REASON__", safeReason)
            .Replace("__HOST__", safeHost);
    }

    private static async Task WriteAsciiAsync(Stream stream, string text, CancellationToken token)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        await stream.WriteAsync(bytes, token);
        await stream.FlushAsync(token);
    }
}

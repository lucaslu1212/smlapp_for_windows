using System.Net;
using System.Net.Sockets;
using SmlApp.Models;

namespace SmlApp.Services.VirtualAdapter;

/// <summary>
/// 绑定在虚拟网卡地址上的 UDP DNS 服务。
/// 收到查询后按网页策略判定：命中拦截的域名返回 0.0.0.0，其余转发给上游 DNS。
/// 只处理 IPv4/UDP/53；不处理 DoH/DoT，也不解密 HTTPS。
/// </summary>
public sealed class DnsResponder : IAsyncDisposable
{
    private const int MaxDnsMessage = 4096;
    private readonly Func<NetworkPolicy> _policyProvider;
    private readonly LogService _log = LogService.Default;
    private readonly Dictionary<string, DateTimeOffset> _recentBlocks = new(StringComparer.OrdinalIgnoreCase);

    private UdpClient? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public string UpstreamDns { get; }
    public int Port { get; private set; }
    public bool IsRunning => _loop is { IsCompleted: false };
    public IPAddress? BoundAddress { get; private set; }

    public event EventHandler<BlockRecord>? Blocked;

    public DnsResponder(Func<NetworkPolicy> policyProvider, string upstreamDns)
    {
        _policyProvider = policyProvider;
        UpstreamDns = upstreamDns;
    }

    public Task StartAsync(string bindAddress, int port = 53, CancellationToken token = default)
    {
        if (IsRunning) return Task.CompletedTask;

        if (!IPAddress.TryParse(bindAddress, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new InvalidOperationException("DNS 绑定地址必须是有效的 IPv4 地址");

        if (!IPAddress.TryParse(UpstreamDns, out var upstream) || upstream.AddressFamily != AddressFamily.InterNetwork)
            throw new InvalidOperationException("上游 DNS 必须是有效的 IPv4 地址");

        if (upstream.Equals(address))
            throw new InvalidOperationException("上游 DNS 不能与虚拟网卡地址相同，否则会形成解析死循环");

        _listener = new UdpClient(new IPEndPoint(address, port));
        BoundAddress = address;
        Port = port;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _loop = Task.Run(() => LoopAsync(_listener, _cts.Token));
        _log.Info("tun-dns", $"虚拟网卡 DNS 服务已监听 {address}:{port}，上游 {UpstreamDns}");
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;

        await _cts.CancelAsync();
        try
        {
            _listener?.Dispose();
            if (_loop is not null) await _loop;
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }

        _cts.Dispose();
        _cts = null;
        _listener = null;
        _loop = null;
        BoundAddress = null;
    }

    private async Task LoopAsync(UdpClient listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            UdpReceiveResult request;
            try
            {
                request = await listener.ReceiveAsync(token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                _log.Warn("tun-dns", "接收 DNS 查询失败: " + ex.Message);
                continue;
            }

            // 每个查询独立处理，单个上游超时不阻塞其他请求
            _ = Task.Run(() => HandleAsync(listener, request, token), token);
        }
    }

    private async Task HandleAsync(UdpClient listener, UdpReceiveResult request, CancellationToken token)
    {
        try
        {
            var query = request.Buffer;
            if (query.Length is < DnsPacket.HeaderLength or > MaxDnsMessage) return;
            if (!DnsPacket.TryParseQuery(query, out var parsed)) return;

            byte[] response;

            if (!IsAllowed(parsed.Name, out var reason))
            {
                ReportBlock(parsed.Name, reason);
                response = DnsPacket.BuildBlockResponse(query, parsed);
            }
            else
            {
                var forwarded = await ForwardAsync(query, token);
                if (forwarded is null) return;
                response = forwarded;
            }

            await listener.SendAsync(response, request.RemoteEndPoint, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log.Warn("tun-dns", "处理 DNS 查询失败: " + ex.Message);
        }
    }

    private bool IsAllowed(string host, out string reason)
    {
        reason = string.Empty;
        var policy = _policyProvider();
        if (policy.Mode == FilterMode.Off) return true;

        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (IsLocalName(normalized)) return true;

        var matched = DomainMatcher.MatchesAny(normalized, policy.DomainBlacklist);

        if (policy.Mode == FilterMode.Blacklist)
        {
            if (!matched) return true;
            reason = "命中教师设置的网页黑名单";
            return false;
        }

        if (DomainMatcher.MatchesAny(normalized, policy.DomainWhitelist)) return true;
        reason = "当前为白名单模式，该域名未被允许";
        return false;
    }

    private static bool IsLocalName(string host)
        => host is "localhost" or "local" or "in-addr.arpa" or "ip6.arpa"
           || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".arpa", StringComparison.OrdinalIgnoreCase);

    private async Task<byte[]?> ForwardAsync(byte[] query, CancellationToken token)
    {
        try
        {
            using var client = new UdpClient(AddressFamily.InterNetwork);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));

            var upstream = new IPEndPoint(IPAddress.Parse(UpstreamDns), 53);
            await client.SendAsync(query, upstream, timeout.Token);
            var result = await client.ReceiveAsync(timeout.Token);

            if (result.Buffer.Length is < DnsPacket.HeaderLength or > MaxDnsMessage)
                return null;

            return result.Buffer;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            _log.Warn("tun-dns", $"上游 DNS {UpstreamDns} 响应超时");
            return null;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                _log.Warn("tun-dns", "DNS 转发失败: " + ex.Message);
            return null;
        }
    }

    private void ReportBlock(string host, string reason)
    {
        var now = DateTimeOffset.UtcNow;
        if (_recentBlocks.TryGetValue(host, out var previous) && now - previous < TimeSpan.FromSeconds(5))
            return;

        _recentBlocks[host] = now;
        if (_recentBlocks.Count > 256)
        {
            foreach (var stale in _recentBlocks.Where(p => now - p.Value > TimeSpan.FromMinutes(1))
                         .Select(p => p.Key).ToArray())
                _recentBlocks.Remove(stale);
        }

        var record = new BlockRecord { Kind = "web", Target = host, Reason = reason };
        _log.Warn("tun-dns", $"虚拟网卡 DNS 拦截：{host}");
        try { Blocked?.Invoke(this, record); } catch { }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

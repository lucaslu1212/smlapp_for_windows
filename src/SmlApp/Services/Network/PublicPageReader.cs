using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace SmlApp.Services.Network;

public sealed class PageContent
{
    public string Url { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public string ContentType { get; init; } = string.Empty;
}

/// <summary>
/// 抓取公开网页的标题与可见文本。安全约束：
/// - 只访问 HTTP/HTTPS 的 80/443 端口；不带 Cookie、认证头、表单或 JS
/// - 拒绝内网、环回、链路本地、组播、保留地址以及解析结果混有私网地址的主机
/// - 手动跟随最多 3 次重定向，每次重新验证目标
/// - 响应正文最多读取 1 MiB；只解析 HTML/XHTML/纯文本
/// - 有 TUN 时仅连接 127.0.0.1 的 mihomo mixed-port，外站连接由内核直连
/// </summary>
public sealed class PublicPageReader
{
    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxTextCharacters = 8000;
    private const int MaxRedirects = 3;
    private const int RequestTimeoutSeconds = 10;

    private static readonly Regex RemoveExecutableContent = new(
        "<(script|style|noscript|svg|canvas|template|iframe|object|embed|head)\\b[^>]*>[\\s\\S]*?</\\1\\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RemoveComments = new(
        "<!--([\\s\\S]*?)-->", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RemoveTags = new(
        "<[^>]+>", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CollapseWhitespace = new(
        "\\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TitleRegex = new(
        "<title\\b[^>]*>([\\s\\S]*?)</title\\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly Func<Uri?> _localProxyUriProvider;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? _resolver;
    private readonly LogService _log = LogService.Default;

    public PublicPageReader(
        Func<Uri?>? localProxyUriProvider = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null)
    {
        _localProxyUriProvider = localProxyUriProvider ?? (() => null);
        _resolver = resolver;
    }

    public async Task<PageContent?> ReadAsync(string hostOrUrl, CancellationToken token = default)
    {
        if (!TryMakePublicUri(hostOrUrl, out var current))
        {
            _log.Warn("ai-page", "跳过不安全或无效的网页地址");
            return null;
        }

        for (var redirect = 0; redirect <= MaxRedirects; redirect++)
        {
            token.ThrowIfCancellationRequested();

            var resolved = _resolver is null
                ? await ResolveAndValidateAsync(current.DnsSafeHost, token)
                : await ResolveAndValidateAsync(current.DnsSafeHost, token, _resolver);
            if (!resolved)
            {
                _log.Warn("ai-page", $"拒绝访问非公网或无法验证的地址：{current.DnsSafeHost}");
                return null;
            }

            var proxyUri = _localProxyUriProvider();
            using var handler = CreateHandler(proxyUri);
            using var client = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = MaxResponseBytes,
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("ClassroomNetworkPolicy/1.0 (public-page-classifier)");
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,text/plain;q=0.9,*/*;q=0.1");
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.ConnectionClose = true;

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                _log.Warn("ai-page", $"读取 {current.DnsSafeHost} 超时");
                return null;
            }
            catch (Exception ex)
            {
                _log.Warn("ai-page", $"读取网页失败（{ex.GetType().Name}）");
                return null;
            }

            using (response)
            {
                if (IsRedirect(response.StatusCode))
                {
                    if (redirect == MaxRedirects || response.Headers.Location is null) return null;

                    var next = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(current, response.Headers.Location);

                    if (!TryMakePublicUri(next.ToString(), out current))
                    {
                        _log.Warn("ai-page", "重定向目标不是允许的公开网页地址");
                        return null;
                    }

                    continue;
                }

                if (!response.IsSuccessStatusCode) return null;
                if (!IsTextContentType(response.Content.Headers.ContentType?.MediaType)) return null;
                if (response.Content.Headers.ContentLength is > MaxResponseBytes) return null;

                var bytes = await ReadLimitedAsync(response.Content, MaxResponseBytes, timeout.Token);
                if (bytes is null) return null;

                var charset = response.Content.Headers.ContentType?.CharSet;
                var html = DecodeText(bytes, charset);
                var title = ExtractTitle(html);
                var text = ExtractVisibleText(html);

                return new PageContent
                {
                    Url = current.ToString(),
                    Title = title,
                    Text = text.Length > MaxTextCharacters ? text[..MaxTextCharacters] : text,
                    ContentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty,
                };
            }
        }

        return null;
    }

    private static SocketsHttpHandler CreateHandler(Uri? proxyUri)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = proxyUri is not null,
            Proxy = proxyUri is null ? null : new WebProxy(proxyUri),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.Zero,
            MaxConnectionsPerServer = 1,
        };

        if (proxyUri is null)
        {
            // 不使用系统 HTTP 代理；直连时在实际 socket 连接环节再次校验解析出的 IP。
            handler.ConnectCallback = ConnectToPublicAddressAsync;
        }
        else
        {
            // 本地代理必须严格限制为 loopback，防止错误配置把网页内容转发给外部代理。
            if (!IPAddress.TryParse(proxyUri.Host, out var proxyIp) || !IPAddress.IsLoopback(proxyIp))
                throw new InvalidOperationException("网页读取只允许使用回环地址上的本地代理。");
        }

        return handler;
    }

    private static async ValueTask<Stream> ConnectToPublicAddressAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        if (port is not 80 and not 443)
            throw new HttpRequestException("网页读取只允许连接 80/443 端口。");

        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
            throw new HttpRequestException("目标主机解析到非公网地址，已拒绝连接。");

        Exception? lastException = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastException = ex;
            }
        }

        throw new HttpRequestException("无法连接网页服务器。", lastException);
    }

    private async Task<bool> ResolveAndValidateAsync(string host, CancellationToken token)
    {
        return await ResolveAndValidateAsync(host, token,
            static async (name, cancellation) => await Dns.GetHostAddressesAsync(name, cancellation));
    }

    private static async Task<bool> ResolveAndValidateAsync(
        string host,
        CancellationToken token,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver)
    {
        if (IPAddress.TryParse(host, out var literal)) return IsPublicAddress(literal);

        try
        {
            var addresses = await resolver(host, token);
            return addresses.Length > 0 && addresses.All(IsPublicAddress);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryMakePublicUri(string input, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var value = input.Trim();
        if (!value.Contains("://", StringComparison.Ordinal))
            value = "https://" + value + "/";

        if (!Uri.TryCreate(value, UriKind.Absolute, out var candidate)) return false;
        if (candidate.Scheme is not "http" and not "https") return false;
        if (!string.IsNullOrEmpty(candidate.UserInfo)) return false;
        if (candidate.Port is not 80 and not 443) return false;
        if (IPAddress.TryParse(candidate.Host, out var ip) && !IsPublicAddress(ip)) return false;

        uri = candidate;
        return true;
    }

    /// <summary>判断是否为可访问的公网地址（供 DNS 解析与路由旁路复用）。</summary>
    public static bool IsPublicAddressPublic(IPAddress address) => IsPublicAddress(address);

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address)) return false;

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var a = bytes[0];
            var b = bytes[1];

            if (a == 0 || a == 10 || a == 127 || a >= 224) return false;
            if (a == 100 && b is >= 64 and <= 127) return false;
            if (a == 169 && b == 254) return false;
            if (a == 172 && b is >= 16 and <= 31) return false;
            if (a == 192 && b == 168) return false;
            if (a == 192 && b == 0) return false;
            if (a == 198 && b is 18 or 19) return false;
            if (a == 198 && b is 51 && bytes[2] == 100) return false;
            if (a == 203 && b == 0 && bytes[2] == 113) return false;
            if (a == 255) return false;

            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal) return false;
            if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6None)) return false;
            if ((bytes[0] & 0xFE) == 0xFC) return false; // ULA fc00::/7
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8) return false; // documentation
            return true;
        }

        return false;
    }

    private static bool IsRedirect(HttpStatusCode status)
        => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool IsTextContentType(string? value)
        => value is not null &&
           (value.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("application/xhtml+xml", StringComparison.OrdinalIgnoreCase));

    private static async Task<byte[]?> ReadLimitedAsync(HttpContent content, int maxBytes, CancellationToken token)
    {
        await using var stream = await content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
            if (read == 0) break;
            if (output.Length + read > maxBytes) return null;
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static string DecodeText(byte[] bytes, string? charset)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(charset))
            {
                var name = charset.Trim().Trim('"', '\'');
                return Encoding.GetEncoding(name, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback)
                    .GetString(bytes);
            }
        }
        catch
        {
            // 使用 UTF-8 作为回退
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static string ExtractTitle(string html)
    {
        var match = TitleRegex.Match(html);
        return match.Success ? CleanText(RemoveTags.Replace(match.Groups[1].Value, ""), 300) : string.Empty;
    }

    private static string ExtractVisibleText(string html)
    {
        var withoutComments = RemoveComments.Replace(html, " ");
        var withoutExecutable = RemoveExecutableContent.Replace(withoutComments, " ");
        var withoutTags = RemoveTags.Replace(withoutExecutable, " ");
        return CleanText(WebUtility.HtmlDecode(withoutTags), MaxTextCharacters);
    }

    private static string CleanText(string input, int maxLength)
    {
        var value = CollapseWhitespace.Replace(input, " ").Trim();
        return value.Length > maxLength ? value[..maxLength] : value;
    }
}

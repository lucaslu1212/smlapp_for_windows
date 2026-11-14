using System.Net;

namespace SmlApp.Services.Network;

/// <summary>安全解析本机服务端点，供 TUN DIRECT 规则和域名白名单使用。</summary>
public static class EndpointResolver
{
    public static IReadOnlyList<string> Resolve(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return Array.Empty<string>();
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)) return Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(uri.Host)) return Array.Empty<string>();

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var host = uri.Host.Trim().Trim('[', ']').ToLowerInvariant();

        if (IPAddress.TryParse(host, out var literal))
        {
            result.Add(literal.ToString());
            return result.ToArray();
        }

        result.Add(host);

        try
        {
            foreach (var address in Dns.GetHostAddresses(host))
                result.Add(address.ToString());
        }
        catch
        {
            // 保留 host 域名规则；DNS 解析失败时不忽略 endpoint。
        }

        return result.ToArray();
    }
}

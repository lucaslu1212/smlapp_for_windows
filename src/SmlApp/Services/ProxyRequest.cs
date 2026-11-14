using System.Text;

namespace SmlApp.Services;

/// <summary>解析后的代理请求头。用于判定域名并把请求转发给源站。</summary>
public sealed class ProxyRequest
{
    public string Method { get; private init; } = string.Empty;
    public string Target { get; private init; } = string.Empty;
    public string Version { get; private init; } = "HTTP/1.1";
    public List<KeyValuePair<string, string>> Headers { get; private init; } = new();

    public static ProxyRequest? Parse(byte[] head)
    {
        var text = Encoding.Latin1.GetString(head);
        var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var first = lines[0].Split(' ', 3);
        if (first.Length < 3) return null;

        var headers = new List<KeyValuePair<string, string>>(lines.Length - 1);
        for (var i = 1; i < lines.Length; i++)
        {
            var idx = lines[i].IndexOf(':');
            if (idx <= 0) continue;
            headers.Add(new KeyValuePair<string, string>(
                lines[i][..idx].Trim(),
                lines[i][(idx + 1)..].Trim()));
        }

        return new ProxyRequest
        {
            Method = first[0],
            Target = first[1],
            Version = first[2],
            Headers = headers,
        };
    }

    public bool IsConnect => Method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase);

    /// <summary>提取要判定与连接的目标域名。</summary>
    public string ResolveDomain()
    {
        if (IsConnect)
            return StripPort(Target);

        if (Uri.TryCreate(Target, UriKind.Absolute, out var absolute) && !string.IsNullOrEmpty(absolute.Host))
            return absolute.Host;

        var host = Headers
            .FirstOrDefault(h => h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
            .Value;

        return string.IsNullOrEmpty(host) ? string.Empty : StripPort(host);
    }

    public int TargetPort
    {
        get
        {
            var fallback = IsConnect ? 443 : 80;

            if (IsConnect)
                return ExtractPort(Target, fallback);

            if (Uri.TryCreate(Target, UriKind.Absolute, out var absolute))
                return absolute.Port > 0 ? absolute.Port : fallback;

            var host = Headers
                .FirstOrDefault(h => h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                .Value;

            return string.IsNullOrEmpty(host) ? fallback : ExtractPort(host, fallback);
        }
    }

    /// <summary>把代理格式的请求改写成源站可接受的 origin-form 请求。</summary>
    public byte[] BuildUpstreamRequest(int leftoverLength)
    {
        var builder = new StringBuilder(1024);
        builder.Append(Method).Append(' ').Append(ExtractPath()).Append(' ').Append(Version).Append("\r\n");

        var hasHost = false;
        foreach (var header in Headers)
        {
            if (header.Key.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) continue;
            if (header.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)) continue;
            if (header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
            if (header.Key.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)) continue;

            if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) hasHost = true;

            builder.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }

        if (!hasHost)
        {
            builder.Append("Host: ").Append(ResolveDomain());
            var port = TargetPort;
            if (port is not 80 and not 443) builder.Append(':').Append(port);
            builder.Append("\r\n");
        }

        // 统一用短连接，转发逻辑更简单可靠
        builder.Append("Connection: close\r\n\r\n");

        _ = leftoverLength;
        return Encoding.Latin1.GetBytes(builder.ToString());
    }

    private string ExtractPath()
    {
        if (Target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            Target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(Target, UriKind.Absolute, out var uri))
                return string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
        }

        return string.IsNullOrEmpty(Target) ? "/" : Target;
    }

    private static string StripPort(string hostPort)
    {
        var value = hostPort.Trim();
        if (value.Length == 0) return value;

        if (value[0] == '[')
        {
            var end = value.IndexOf(']');
            return end > 0 ? value[1..end] : value;
        }

        var colon = value.LastIndexOf(':');
        if (colon > 0 && value.IndexOf(':') == colon)
            return value[..colon];

        return value;
    }

    private static int ExtractPort(string hostPort, int fallback)
    {
        var value = hostPort.Trim();
        if (value.Length == 0) return fallback;

        if (value[0] == '[')
        {
            var end = value.IndexOf(']');
            if (end > 0 && end + 2 < value.Length && value[end + 1] == ':')
                return int.TryParse(value[(end + 2)..], out var v6Port) ? v6Port : fallback;
            return fallback;
        }

        var colon = value.LastIndexOf(':');
        if (colon > 0 && value.IndexOf(':') == colon &&
            int.TryParse(value[(colon + 1)..], out var port) && port is > 0 and <= 65535)
            return port;

        return fallback;
    }
}

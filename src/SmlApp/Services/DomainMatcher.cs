using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace SmlApp.Services;

/// <summary>域名规则匹配。支持精确域名、"*.example.com" 子域通配、以及 "?" 通配符。</summary>
public static class DomainMatcher
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static bool MatchesAny(string host, IEnumerable<string> patterns)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;

        foreach (var pattern in patterns)
        {
            if (Matches(host, pattern)) return true;
        }
        return false;
    }

    public static bool Matches(string host, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return false;

        var p = pattern.Trim().ToLowerInvariant();
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();

        if (p is "*" or "") return p == "*";

        // *.example.com 同时覆盖 example.com 本身，符合教师"屏蔽这个站"的直觉
        if (p.StartsWith("*."))
        {
            var baseDomain = p[2..];
            if (baseDomain.Length == 0) return false;
            if (h.Equals(baseDomain, StringComparison.OrdinalIgnoreCase)) return true;
            return h.EndsWith("." + baseDomain, StringComparison.OrdinalIgnoreCase);
        }

        if (p.Contains('*') || p.Contains('?'))
        {
            var regex = Cache.GetOrAdd(p, static key =>
            {
                var body = "^" + Regex.Escape(key).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                return new Regex(body, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            });
            return regex.IsMatch(h);
        }

        if (h.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;

        // 省略 www 的常见写法："qq.com" 也能命中 "www.qq.com"
        if (!p.StartsWith("www.") && h.Equals("www." + p, StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }
}

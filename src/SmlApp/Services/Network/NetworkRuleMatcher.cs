using System.Net;

namespace SmlApp.Services.Network;

/// <summary>IP 与 CIDR 前缀匹配工具（支持 IPv4 / IPv6）。</summary>
public static class NetworkRuleMatcher
{
    public static bool MatchesIp(string address, IEnumerable<string> rules)
    {
        if (!IPAddress.TryParse(address, out var ip)) return false;
        foreach (var rule in rules)
        {
            if (Matches(ip, rule)) return true;
        }
        return false;
    }

    public static bool Matches(IPAddress address, string rule)
    {
        if (string.IsNullOrWhiteSpace(rule)) return false;
        var value = rule.Trim();

        if (!value.Contains('/', StringComparison.Ordinal))
            return IPAddress.TryParse(value, out var exact) &&
                   NormalizeMapped(address).Equals(NormalizeMapped(exact));

        if (!IPNetwork.TryParse(value, out var network)) return false;

        var normalizedAddress = NormalizeMapped(address);
        var normalizedNetwork = NormalizeMapped(network.BaseAddress);

        if (normalizedAddress.AddressFamily != normalizedNetwork.AddressFamily)
            return false;

        var addressBytes = normalizedAddress.GetAddressBytes();
        var networkBytes = normalizedNetwork.GetAddressBytes();
        var prefix = network.PrefixLength;
        var wholeBytes = prefix / 8;
        var remainingBits = prefix % 8;

        for (var i = 0; i < wholeBytes; i++)
        {
            if (addressBytes[i] != networkBytes[i]) return false;
        }

        if (remainingBits == 0) return true;

        var mask = (byte)(0xFF << (8 - remainingBits));
        return (addressBytes[wholeBytes] & mask) == (networkBytes[wholeBytes] & mask);
    }

    private static IPAddress NormalizeMapped(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}

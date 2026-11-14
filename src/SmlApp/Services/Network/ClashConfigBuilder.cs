using System.Net;
using System.Text;
using SmlApp.Models;

namespace SmlApp.Services.Network;

/// <summary>
/// 生成 mihomo（Clash.Meta）的 config.yaml。
/// 只生成 TUN + DNS + 规则三部分，不做外部节点，所有流量按规则直连或被拒绝。
/// </summary>
public static class ClashConfigBuilder
{
    /// <summary>
    /// 构建配置。aiBlockedDomains 是 AI 判定为应拦截的域名，会追加为 REJECT 规则。
    /// selfEndpoints 是本机服务自身需 DIRECT 访问的目标域名/IP；它们不走 Mihomo 的外部代理。
    /// </summary>
    public static string Build(
        ClashOptions clash,
        NetworkPolicy policy,
        IEnumerable<string> aiBlockedDomains,
        IEnumerable<string>? selfEndpoints = null)
    {
        var sb = new StringBuilder(4096);

        sb.AppendLine("# 由 教室一体机管家 生成，请勿手工修改（重启后会被覆盖）");
        sb.AppendLine($"mixed-port: {clash.MixedPort}");
        sb.AppendLine("allow-lan: false");
        sb.AppendLine("bind-address: 127.0.0.1");
        sb.AppendLine("mode: rule");
        sb.AppendLine("log-level: warning");
        sb.AppendLine("ipv6: false");
        sb.AppendLine("unified-delay: true");
        sb.AppendLine("tcp-concurrent: true");
        sb.AppendLine($"external-controller: 127.0.0.1:{clash.ControllerPort}");
        sb.AppendLine($"secret: \"{Escape(clash.ControllerSecret)}\"");
        sb.AppendLine();

        sb.AppendLine("profile:");
        sb.AppendLine("  store-selected: false");
        sb.AppendLine("  store-fake-ip: true");
        sb.AppendLine();

        // DNS：fake-ip 用于域名级分流的准确识别
        sb.AppendLine("dns:");
        sb.AppendLine("  enable: true");
        sb.AppendLine("  listen: 127.0.0.1:53");
        sb.AppendLine("  ipv6: false");
        sb.AppendLine("  enhanced-mode: fake-ip");
        sb.AppendLine($"  fake-ip-range: {Escape(clash.TunAddress)}");
        sb.AppendLine("  fake-ip-filter:");
        sb.AppendLine("    - \"*.lan\"");
        sb.AppendLine("    - \"*.local\"");
        sb.AppendLine("    - \"*.localdomain\"");
        sb.AppendLine("    - \"*.msftconnecttest.com\"");
        sb.AppendLine("    - \"*.msftncsi.com\"");
        sb.AppendLine("  default-nameserver:");
        foreach (var dns in clash.UpstreamDns.Take(2))
            sb.AppendLine($"    - {Escape(dns)}");
        sb.AppendLine("  nameserver:");
        foreach (var dns in clash.UpstreamDns)
            sb.AppendLine($"    - {Escape(dns)}");
        sb.AppendLine();

        // TUN：由 mihomo 内置网络栈（gvisor）处理 TCP/IP，这是纯 C# 无法替代的部分。
        // 不指定 device：内核会自动分配网卡名，避免与已有虚拟网卡重名冲突。
        sb.AppendLine("tun:");
        sb.AppendLine("  enable: true");
        sb.AppendLine($"  stack: {Escape(clash.Stack)}");
        sb.AppendLine($"  auto-route: {Bool(clash.AutoRoute)}");
        sb.AppendLine("  auto-detect-interface: true");
        sb.AppendLine("  strict-route: false");
        if (clash.DnsHijack)
        {
            sb.AppendLine("  dns-hijack:");
            sb.AppendLine("    - any:53");
        }
        sb.AppendLine();

        // 不配置任何外部代理节点：命中允许的流量直连，命中拒绝的流量在本机丢弃
        sb.AppendLine("proxies: []");
        sb.AppendLine();
        sb.AppendLine("proxy-groups:");
        sb.AppendLine("  - name: \"MAIN\"");
        sb.AppendLine("    type: select");
        sb.AppendLine("    proxies:");
        sb.AppendLine("      - \"DIRECT\"");
        sb.AppendLine();

        sb.AppendLine("rules:");
        AppendLanBypass(sb);
        AppendSelfServiceRules(sb, selfEndpoints ?? Array.Empty<string>());
        // 内核进程规则设置 DIRECT，但路由/拦截仍发生在 TUN 层；它不是完整的 TUN 进程绕行。
        sb.AppendLine("  - PROCESS-NAME,mihomo.exe,DIRECT");
        sb.AppendLine("  - PROCESS-NAME,smlapp.exe,DIRECT");
        AppendPolicyRules(sb, policy, aiBlockedDomains);

        return sb.ToString();
    }

    private static void AppendSelfServiceRules(StringBuilder sb, IEnumerable<string> endpoints)
    {
        foreach (var endpoint in endpoints.Where(e => !string.IsNullOrWhiteSpace(e))
                     .Select(e => e.Trim().Trim('[', ']').ToLowerInvariant())
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IPAddress.TryParse(endpoint, out var address))
            {
                var prefix = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
                sb.AppendLine($"  - IP-CIDR,{Escape(endpoint)}/{prefix},DIRECT,no-resolve");
            }
            else
            {
                AppendDomainRule(sb, endpoint, "DIRECT");
            }
        }
    }

    private static void AppendLanBypass(StringBuilder sb)
    {
        // 内网与本机必须直连，否则会切断校园网资源、打印和共享
        sb.AppendLine("  - IP-CIDR,127.0.0.0/8,DIRECT,no-resolve");
        sb.AppendLine("  - IP-CIDR,10.0.0.0/8,DIRECT,no-resolve");
        sb.AppendLine("  - IP-CIDR,172.16.0.0/12,DIRECT,no-resolve");
        sb.AppendLine("  - IP-CIDR,192.168.0.0/16,DIRECT,no-resolve");
        sb.AppendLine("  - IP-CIDR,169.254.0.0/16,DIRECT,no-resolve");
        sb.AppendLine("  - DOMAIN-SUFFIX,lan,DIRECT");
        sb.AppendLine("  - DOMAIN-SUFFIX,local,DIRECT");
        sb.AppendLine("  - DOMAIN-SUFFIX,localhost,DIRECT");
    }

    private static void AppendPolicyRules(StringBuilder sb, NetworkPolicy policy, IEnumerable<string> aiBlockedDomains)
    {
        var aiSet = new HashSet<string>(
            aiBlockedDomains.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim().ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        if (policy.Mode == FilterMode.Off)
        {
            foreach (var domain in aiSet)
                AppendDomainRule(sb, domain, "REJECT");

            sb.AppendLine("  - MATCH,DIRECT");
            return;
        }

        if (policy.Mode == FilterMode.Blacklist)
        {
            // 用户显式允许优先级高于 AI 自动拦截
            foreach (var domain in policy.DomainWhitelist)
                AppendDomainRule(sb, domain, "DIRECT");
            foreach (var ip in policy.IpWhitelist)
                sb.AppendLine($"  - IP-CIDR,{Escape(ip)},DIRECT");

            // 显式黑名单随后执行
            foreach (var domain in policy.DomainBlacklist)
                AppendDomainRule(sb, domain, "REJECT");
            foreach (var ip in policy.IpBlacklist)
                sb.AppendLine($"  - IP-CIDR,{Escape(ip)},REJECT");

            // AI 规则放在显式名单之后；教师允许名单已在上方命中
            foreach (var domain in aiSet)
            {
                if (!DomainMatcher.MatchesAny(domain, policy.DomainWhitelist))
                    AppendDomainRule(sb, domain, "REJECT");
            }

            sb.AppendLine("  - MATCH,DIRECT");
            return;
        }

        // 白名单模式：名单项先放行，其余全部拒绝
        foreach (var domain in policy.DomainWhitelist)
            AppendDomainRule(sb, domain, "DIRECT");

        foreach (var ip in policy.IpWhitelist)
            sb.AppendLine($"  - IP-CIDR,{Escape(ip)},DIRECT");

        sb.AppendLine("  - MATCH,REJECT");
    }

    /// <summary>
    /// Clash 的 DOMAIN-SUFFIX 本身就会匹配所有子域，不能带 "*."。
    /// 这里把用户写的通配规则翻译成 Clash 能理解的形式。
    /// </summary>
    private static void AppendDomainRule(StringBuilder sb, string rule, string action)
    {
        var value = (rule ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length == 0) return;

        if (value.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = value[2..].Trim('.');
            if (suffix.Length > 0)
                sb.AppendLine($"  - DOMAIN-SUFFIX,{Escape(suffix)},{action}");
            return;
        }

        if (value.StartsWith('.'))
        {
            var suffix = value[1..].Trim('.');
            if (suffix.Length > 0)
                sb.AppendLine($"  - DOMAIN-SUFFIX,{Escape(suffix)},{action}");
            return;
        }

        if (value.Contains('*') || value.Contains('?'))
        {
            var keyword = value.Replace("*.", string.Empty).Replace("*", string.Empty).Replace("?", string.Empty).Trim('.');
            if (keyword.Length > 0)
                sb.AppendLine($"  - DOMAIN-KEYWORD,{Escape(keyword)},{action}");
            return;
        }

        sb.AppendLine($"  - DOMAIN-SUFFIX,{Escape(value)},{action}");
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}

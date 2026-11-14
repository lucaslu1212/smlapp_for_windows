using SmlApp.Models;

namespace SmlApp.Services.Network;

/// <summary>
/// 网络管控编排层：把 TUN 内核、AI 分类器、策略存储串起来。
/// 定时读取内核的活跃连接，把新域名交给本地 AI 判定，命中拦截类别后热更新内核规则。
/// </summary>
public sealed class NetworkSupervisor : IAsyncDisposable
{
    private readonly SettingsStore _settings;
    private readonly RecordStore _records;
    private readonly LogService _log = LogService.Default;

    private CancellationTokenSource? _cts;
    private Task? _loop;

    public ClashKernelService Kernel { get; }
    public AiClassifier Ai { get; }

    public bool IsTunRunning => Kernel.IsRunning;
    public int AiBlockedCount => _settings.Settings.AiBlockedDomains.Count;

    public event EventHandler? PolicyApplied;
    public event EventHandler<BlockRecord>? Blocked;

    public NetworkSupervisor(SettingsStore settings, RecordStore records)
    {
        _settings = settings;
        _records = records;
        Kernel = new ClashKernelService(settings);

        // TUN 运行时，AI 的网页抓取走本机 mixed-port（回环连接），
        // 由内核从物理网卡出站，不再经由本机 TUN 接口。
        Ai = new AiClassifier(settings, () => Kernel.IsRunning
            ? new Uri($"http://127.0.0.1:{settings.Settings.Clash.MixedPort}")
            : null);

        Kernel.StateChanged += (_, _) => RaisePolicyApplied();
    }

    public void Initialize()
    {
        Ai.LoadCache();
        Kernel.ResolveCorePath();
    }

    /// <summary>显式启动 TUN 代理（会创建虚拟网卡与路由）。</summary>
    public async Task<(bool ok, string message)> StartTunAsync(CancellationToken token = default)
    {
        var options = _settings.Settings.Clash;
        if (!options.Enabled)
            return (false, "TUN 代理未启用。请先在管控页启用并确认网络影响。");

        var ok = await Kernel.StartAsync(token);
        if (!ok)
            return (false, Kernel.LastError ?? Kernel.StatusText);

        StartWatchLoop(token);
        var version = await Kernel.GetVersionAsync(token);
        return (true, string.IsNullOrWhiteSpace(version)
            ? "TUN 代理已启动"
            : $"TUN 代理已启动（mihomo {version}）");
    }

    public async Task StopTunAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
            _cts = null;
        }
        _loop = null;

        await Kernel.StopAsync();
    }

    /// <summary>策略变更后调用：重写规则并让内核热重载。</summary>
    public async Task<bool> ApplyPolicyAsync(CancellationToken token = default)
    {
        var ok = await Kernel.ReloadAsync(token);
        _settings.Save(silent: true);
        RaisePolicyApplied();
        return ok;
    }

    /// <summary>手工触发一次 AI 分析（界面按钮用）。</summary>
    public async Task<(int analyzed, int blocked)> AnalyzeActiveAsync(CancellationToken token = default)
    {
        if (!Kernel.IsRunning) return (0, 0);

        var aiOptions = _settings.Settings.LocalAi;
        if (!aiOptions.IsUsable) return (0, 0);

        var domains = await Kernel.GetActiveDomainsAsync(token);
        if (domains.Count == 0) return (0, 0);

        var explicitRules = BuildExplicitRuleSet();
        var analyzed = 0;
        var newlyBlocked = 0;
        var changed = false;

        foreach (var domain in domains)
        {
            token.ThrowIfCancellationRequested();

            if (explicitRules.Contains(domain)) continue;
            if (DomainMatcher.MatchesAny(domain, _settings.Settings.NetworkPolicy.DomainWhitelist)) continue;

            var verdict = await Ai.ClassifyWithPageAsync(domain, token);
            if (verdict is null) continue;

            analyzed++;
            var hitCategory = aiOptions.BlockedCategories.Contains(verdict.Category);
            var shouldBlock = hitCategory || verdict.Block;

            if (!shouldBlock) continue;

            // 只有开启强制模式才真正写入规则；否则只记录，供教师在小程序查看
            if (!aiOptions.Enforce) continue;

            var list = _settings.Settings.AiBlockedDomains;
            if (list.Any(d => d.Equals(domain, StringComparison.OrdinalIgnoreCase))) continue;

            list.Add(domain);
            newlyBlocked++;
            changed = true;

            var record = new BlockRecord
            {
                Kind = "web",
                Target = domain,
                Reason = $"AI 判定为{verdict.CategoryText}",
            };
            _records.Add(record);
            try { Blocked?.Invoke(this, record); } catch { }
        }

        if (changed)
        {
            await ApplyPolicyAsync(token);
            _log.Info("network", $"AI 新增 {newlyBlocked} 条拦截规则");
        }

        return (analyzed, newlyBlocked);
    }

    private HashSet<string> BuildExplicitRuleSet()
    {
        var policy = _settings.Settings.NetworkPolicy;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in policy.DomainBlacklist) set.Add(item);
        foreach (var item in policy.DomainWhitelist) set.Add(item);
        foreach (var item in _settings.Settings.AiBlockedDomains) set.Add(item);
        return set;
    }

    private void StartWatchLoop(CancellationToken token)
    {
        if (_loop is { IsCompleted: false }) return;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _loop = Task.Run(() => WatchLoopAsync(_cts.Token), CancellationToken.None);
    }

    private async Task WatchLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!Kernel.IsRunning) break;
                if (!_settings.Settings.LocalAi.IsUsable) continue;

                try
                {
                    await AnalyzeActiveAsync(token);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _log.Warn("network", "AI 巡检失败: " + ex.Message);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void RaisePolicyApplied()
    {
        try { PolicyApplied?.Invoke(this, EventArgs.Empty); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopTunAsync();
        await Ai.SaveCacheAsync();
        await Kernel.DisposeAsync();
    }
}

using SmlApp.Models;
using SmlApp.Services;
using SmlApp.Services.Network;
using SmlApp.Services.VirtualAdapter;

namespace SmlApp;

/// <summary>把各服务装配在一起，作为界面层的唯一入口。所有启动动作都在 StartAsync 内显式完成。</summary>
public sealed class AppRuntime : IAsyncDisposable
{
    public SettingsStore Settings { get; }
    public RecordStore Records { get; }
    public AppGuardService AppGuard { get; }
    public WebProxyService Proxy { get; }
    public SystemProxyManager SystemProxy { get; }
    public WintunDnsAdapterService VirtualAdapter { get; }
    public NetworkSupervisor Network { get; }
    public WebSocketClientService Client { get; }
    public CommandHandler Commands { get; }
    public OtpGuard Otp { get; }

    /// <summary>设备配置：服务器为权威来源，本地只缓存（默认 10 分钟）。</summary>
    public DeviceConfigService DeviceConfig { get; }

    public DateTimeOffset StartedAt { get; private set; }

    private bool _localStateLoaded;

    /// <summary>配置缓存刷新循环。</summary>
    private Task? _configRefreshTask;
    private readonly CancellationTokenSource _configCts = new();

    /// <summary>串行化下行指令处理（策略/审批依赖顺序），同时把耗时动作移出 WS 收包线程。</summary>
    private readonly SemaphoreSlim _commandGate = new(1, 1);

    public AppRuntime()
    {
        AppPaths.EnsureAll();

        Settings = new SettingsStore();
        Records = new RecordStore();
        AppGuard = new AppGuardService(Settings, Records);
        Network = new NetworkSupervisor(Settings, Records);
        Proxy = new WebProxyService(Settings, Records, Network.Ai);
        SystemProxy = new SystemProxyManager();
        VirtualAdapter = new WintunDnsAdapterService(Settings, Records);
        Client = new WebSocketClientService(Settings);
        Otp = new OtpGuard(Settings);
        DeviceConfig = new DeviceConfigService(Settings);
        Commands = new CommandHandler(Settings, Records, Otp, DeviceConfig);

        // 每次连接成功（含重连）后：先补报离线期间的一次性密码使用，再拉取最新可用码
        Client.AfterHelloHook = OnAfterHelloAsync;

        // 在线状态下每发生一次使用（含失败尝试）立即上报，服务器据此核销并审计
        Otp.UsageRecorded += async (_, _) =>
        {
            if (Client.IsConnected)
                await ReportPendingOtpAsync();
        };

        // 指令必须是串行的（策略、审批等依赖先后顺序），但**不能占用 WebSocket 收包线程**：
        // HandleAsync 内部有同步耗时动作（截屏 + JPEG 编码 + Base64、语音提示、落盘），
        // 若直接在收包线程上执行，心跳就发不出去、连接会被服务端判超时断开，
        // 期间界面状态也不会更新（用户感知为「卡住没反应」）。
        // 因此用一把串行锁把处理挪到独立任务上，收包线程只负责入队。
        Client.MessageReceived += (_, message) =>
        {
            _ = Task.Run(async () =>
            {
                await _commandGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await Commands.HandleAsync(message, async reply =>
                    {
                        try
                        {
                            await Client.SendAsync(reply).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            LogService.Default.Warn("connection", "回执发送失败: " + ex.Message);
                        }
                    }).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogService.Default.Error("command", "指令处理异常: " + message.Type, ex);
                }
                finally
                {
                    _commandGate.Release();
                }
            });
        };

        // 服务器下发新策略后，立即让 TUN 内核热重载规则
        Commands.PolicyUpdated += async (_, _) =>
        {
            if (Network.IsTunRunning)
                await Network.ApplyPolicyAsync();
        };

        Network.Ai.VerdictProduced += async (_, verdict) =>
        {
            if (!Client.IsConnected) return;

            try
            {
                await Client.SendAsync(Envelope.Create(UpstreamTypes.AiVerdict, new AiVerdictPayload
                {
                    DeviceId = Settings.Settings.DeviceId,
                    Domain = verdict.Domain,
                    Category = verdict.Category,
                    Block = verdict.Block,
                    Confidence = verdict.Confidence,
                    Reason = verdict.Reason,
                    Enforced = Settings.Settings.LocalAi.Enforce && verdict.Block,
                    At = verdict.At.ToUnixTimeMilliseconds(),
                }));
            }
            catch (Exception ex)
            {
                LogService.Default.Warn("ai", "AI 结果上报失败: " + ex.Message);
            }
        };

        Client.StatusProvider = () => new HeartbeatStatus
        {
            ProxyRunning = Proxy.IsRunning,
            AppGuardRunning = AppGuard.IsRunning,
            TunRunning = Network.IsTunRunning,
            UptimeSeconds = (int)Math.Max(0, (DateTimeOffset.UtcNow - StartedAt).TotalSeconds),
        };
    }

    /// <summary>
    /// 第一阶段：只做本地、快速的状态加载（读 config/records/otp 三个小 JSON）。
    /// 界面需要这些数据才能正确显示，所以必须在建窗口之前完成；耗时都在毫秒级。
    /// </summary>
    public void LoadLocalState()
    {
        if (_localStateLoaded) return;

        StartedAt = DateTimeOffset.UtcNow;
        Settings.Load();
        Records.Load();
        Otp.Load();
        // 先加载上次的配置缓存并应用，保证断网冷启动时也有可用配置（服务器拉取随后进行）。
        DeviceConfig.Load();
        Network.Initialize();
        _localStateLoaded = true;

        LogService.Default.Info("app", $"数据目录: {AppPaths.DataRoot}");
        LogService.Default.Info("config-cache", DeviceConfig.StatusText);
    }

    /// <summary>
    /// 第二阶段：启动较重的后台服务（ACL 加固整树遍历、计划任务 schtasks、代理监听、系统代理接管、WS 连接）。
    ///
    /// 这些操作可能各自耗时数十秒（首次 ACL 加固、schtasks 被任务计划服务拖慢、端口被占用重试等），
    /// 因此**必须在窗口显示之后、在线程池上**执行。旧实现在 UI 线程里串行 await，
    /// 一旦某一项卡住，窗口就永远不出现，用户看到的就是"程序卡死"。
    /// </summary>
    public async Task StartBackgroundAsync(CancellationToken token = default)
    {
        // ACL 加固：安装版才执行；已加固时只做一次轻量检查。
        await Task.Run(() =>
        {
            try { AclGuard.EnsureProtected(); }
            catch (Exception ex) { LogService.Default.Error("acl", "ACL 加固失败（继续运行）", ex); }
        }, token).ConfigureAwait(false);

        // 崩溃残留清理：上次被强杀/断电可能留下 DNS 接管与旁路路由。
        // 必须在窗口显示后执行 —— 它们内部调用 netsh/route.exe，单条最坏 8 秒。
        await Task.Run(() =>
        {
            try { VirtualAdapter.RecoverPending(); }
            catch (Exception ex) { LogService.Default.Error("app", "恢复残留 DNS 接管失败（继续运行）", ex); }
        }, token).ConfigureAwait(false);

        await Task.Run(() =>
        {
            try { Network.Kernel.BypassRecoverPending(); }
            catch (Exception ex) { LogService.Default.Error("app", "清理残留旁路路由失败（继续运行）", ex); }
        }, token).ConfigureAwait(false);

        // 进程守护：安装版确保计划任务存在并启用（被杀后 ≤60 秒自动拉起）。
        await Task.Run(() =>
        {
            try { GuardTaskService.EnsureInstalled(); }
            catch (Exception ex) { LogService.Default.Error("guard", "守护任务初始化失败（继续运行）", ex); }
        }, token).ConfigureAwait(false);

        var current = Settings.Settings;

        AppGuard.Start();
        await Proxy.StartAsync(current.ProxyPort).ConfigureAwait(false);

        // 只有用户明确开启时才接管系统代理；默认值是关闭的。
        if (current.TakeOverSystemProxy)
        {
            // 改写注册表里的系统代理属于可能阻塞的 IO，放到线程池执行。
            await Task.Run(() => SystemProxy.Apply(current.ProxyPort), token).ConfigureAwait(false);
        }

        if (current.AutoConnect)
            Client.Start();

        // 配置缓存刷新：过期后重新拉取；拉不到就继续用过期缓存（不影响教室使用）。
        StartConfigRefreshLoop(_configCts.Token);
    }

    /// <summary>把待上报的一次性密码使用记录发给服务器。发送成功才从队列移除；失败留待下次连接。</summary>
    public async Task ReportPendingOtpAsync()
    {
        var pending = Otp.SnapshotPendingUsages();
        if (pending.Count == 0) return;

        try
        {
            await Client.SendAsync(Envelope.Create(UpstreamTypes.OtpReport,
                new OtpReportPayload { Usages = pending.ToList() }));
            Otp.MarkReported(pending);
            LogService.Default.Info("otp", $"已上报 {pending.Count} 条一次性密码使用记录");
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("otp", "使用记录上报失败，将在下次连接重试: " + ex.Message);
        }
    }

    /// <summary>主动向服务器请求最新一次性密码集（设备已连接时立即生效）。</summary>
    public Task RequestOtpSyncAsync()
    {
        if (!Client.IsConnected) return Task.CompletedTask;
        return Client.SendAsync(Envelope.Create(UpstreamTypes.OtpPull, (object?)null));
    }

    /// <summary>主动向服务器请求最新设备配置（服务器是权威来源）。</summary>
    public Task RequestDeviceConfigAsync()
    {
        if (!Client.IsConnected) return Task.CompletedTask;
        return Client.SendAsync(Envelope.Create(UpstreamTypes.ConfigPull, (object?)null));
    }

    private async Task OnAfterHelloAsync(CancellationToken token)
    {
        try
        {
            await ReportPendingOtpAsync();
            await Client.SendAsync(Envelope.Create(UpstreamTypes.OtpPull, (object?)null));
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("otp", "连接后一次性密码同步失败: " + ex.Message);
        }

        // 配置以服务器为准：每次连上（含重连）立即拉一次，不等缓存过期。
        // 拉取失败不影响运行，继续用已有缓存（可能是过期的）。
        try
        {
            await Client.SendAsync(Envelope.Create(UpstreamTypes.ConfigPull, (object?)null));
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("config-cache", "连接后拉取设备配置失败，沿用本地缓存: " + ex.Message);
        }
    }

    /// <summary>
    /// 定时检查配置缓存：过期就重新拉取。
    ///
    /// 关键约定：**拉取失败时继续使用过期缓存**，绝不清空配置。
    /// 教室电脑断网或服务器故障时必须照常运行，管控不能因此失效。
    /// </summary>
    private void StartConfigRefreshLoop(CancellationToken token)
    {
        _configRefreshTask = Task.Run(async () =>
        {
            // 每 30 秒检查一次是否过期（缓存 TTL 由服务器给，默认 600 秒）。
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (DeviceConfig.IsFresh) continue;

                    if (!Client.IsConnected)
                    {
                        // 断网：不动缓存，等重连后由 AfterHelloHook 拉取。
                        LogService.Default.Warn("config-cache",
                            $"设备配置缓存已过期，但当前离线，继续使用缓存（{DeviceConfig.Cache?.DescribeAge() ?? "无"}）");
                        continue;
                    }

                    try
                    {
                        await RequestDeviceConfigAsync();
                    }
                    catch (Exception ex)
                    {
                        LogService.Default.Warn("config-cache", "刷新设备配置失败，继续使用缓存: " + ex.Message);
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
    }

    /// <summary>
    /// 依次停止各服务。每一步都单独限时并吞掉异常：
    /// 退出路径上任何一步卡住（内核进程不响应、DNS 还原时 netsh 挂起等）都会让
    /// “退出程序”永久转圈；限时后至少能走到进程结束。
    /// </summary>
    public async Task StopAsync()
    {
        // 先停配置刷新循环，避免退出过程中还在发 config.pull。
        try { _configCts.Cancel(); } catch { }
        if (_configRefreshTask is not null)
        {
            try { await Task.WhenAny(_configRefreshTask, Task.Delay(2000)).ConfigureAwait(false); } catch { }
        }

        await RunStepAsync("停止连接", () => Client.StopAsync("客户端退出"), 5).ConfigureAwait(false);
        await RunStepAsync("停止 TUN", () => Network.StopTunAsync(), 8).ConfigureAwait(false);
        await RunStepAsync("保存 AI 缓存", () => Network.Ai.SaveCacheAsync(), 5).ConfigureAwait(false);
        await RunStepAsync("停止虚拟网卡", () => VirtualAdapter.StopAsync(), 8).ConfigureAwait(false);

        try { SystemProxy.Revert(); }
        catch (Exception ex) { LogService.Default.Warn("app", "还原系统代理失败: " + ex.Message); }

        await RunStepAsync("停止代理", () => Proxy.StopAsync(), 5).ConfigureAwait(false);
        await RunStepAsync("停止进程管控", () => AppGuard.StopAsync(), 5).ConfigureAwait(false);

        try { Settings.Save(silent: true); }
        catch (Exception ex) { LogService.Default.Warn("app", "退出时保存配置失败: " + ex.Message); }
    }

    /// <summary>执行一个清理步骤，超时或异常都只记录，不阻塞退出流程。</summary>
    private static async Task RunStepAsync(string name, Func<Task> step, int timeoutSeconds)
    {
        try
        {
            var task = step();
            if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds))).ConfigureAwait(false) != task)
            {
                LogService.Default.Warn("app", $"清理步骤「{name}」超过 {timeoutSeconds} 秒，已跳过");
                _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return;
            }

            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("app", $"清理步骤「{name}」失败: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await Client.DisposeAsync();
        await Network.DisposeAsync();
        await VirtualAdapter.DisposeAsync();
        await Proxy.StopAsync();
        await AppGuard.DisposeAsync();
    }
}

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

    public DateTimeOffset StartedAt { get; private set; }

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
        Commands = new CommandHandler(Settings, Records, Otp);

        // 每次连接成功（含重连）后：先补报离线期间的一次性密码使用，再拉取最新可用码
        Client.AfterHelloHook = OnAfterHelloAsync;

        // 在线状态下每发生一次使用（含失败尝试）立即上报，服务器据此核销并审计
        Otp.UsageRecorded += async (_, _) =>
        {
            if (Client.IsConnected)
                await ReportPendingOtpAsync();
        };

        Client.MessageReceived += async (_, message) =>
        {
            await Commands.HandleAsync(message, async reply =>
            {
                try
                {
                    await Client.SendAsync(reply);
                }
                catch (Exception ex)
                {
                    LogService.Default.Warn("connection", "回执发送失败: " + ex.Message);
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

    public async Task StartAsync()
    {
        // 先收紧安装/数据目录的 NTFS 权限，再加载配置、启动服务。
        // 安装版才执行；已加固时只做一次轻量检查（毫秒级）。
        AclGuard.EnsureProtected();

        // 进程守护：安装版确保计划任务存在并启用（被杀后 ≤60 秒自动拉起）。
        GuardTaskService.EnsureInstalled();

        StartedAt = DateTimeOffset.UtcNow;
        Settings.Load();
        Records.Load();
        Otp.Load();
        Network.Initialize();

        var current = Settings.Settings;
        LogService.Default.Info("app", $"数据目录: {AppPaths.DataRoot}");

        AppGuard.Start();
        await Proxy.StartAsync(current.ProxyPort);

        // 只有用户明确开启时才接管系统代理；默认值是关闭的。
        if (current.TakeOverSystemProxy)
            SystemProxy.Apply(current.ProxyPort);

        if (current.AutoConnect)
            Client.Start();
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
    }

    public async Task StopAsync()
    {
        await Client.StopAsync("客户端退出");
        await Network.StopTunAsync();
        await Network.Ai.SaveCacheAsync();
        await VirtualAdapter.StopAsync();
        SystemProxy.Revert();
        await Proxy.StopAsync();
        await AppGuard.StopAsync();
        Settings.Save(silent: true);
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

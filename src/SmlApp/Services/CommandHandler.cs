using SmlApp.Models;

namespace SmlApp.Services;

public sealed class CallRequest : EventArgs
{
    public string Text { get; init; } = "老师找你";
    public string? TeacherName { get; init; }
    public int DurationSeconds { get; init; } = 30;
    public bool Speak { get; init; } = true;
}

public sealed class NoticeRequest : EventArgs
{
    public string Title { get; init; } = "通知";
    public string Text { get; init; } = string.Empty;
    public string Level { get; init; } = "info";
    public int DurationSeconds { get; init; }
}

/// <summary>退出程序的在线审批结果（exit.grant / exit.deny）。requestId 匹配由等待方负责。</summary>
public sealed class ExitApproval : EventArgs
{
    public string RequestId { get; init; } = string.Empty;
    public bool Approved { get; init; }
    public string? TeacherName { get; init; }
    public long ExpiresAt { get; init; }
    public string? Reason { get; init; }
}

/// <summary>把下行指令翻译成具体动作，并回执给服务器。</summary>
public sealed class CommandHandler
{
    private readonly SettingsStore _settings;
    private readonly RecordStore _records;
    private readonly OtpGuard _otp;
    private readonly DeviceConfigService _deviceConfig;
    private readonly LogService _log = LogService.Default;

    public event EventHandler<CallRequest>? CallRequested;
    public event EventHandler<NoticeRequest>? NoticeRequested;
    public event EventHandler? PolicyUpdated;
    public event EventHandler<ExitApproval>? ExitApprovalReceived;

    /// <summary>供界面在本地修改策略后触发统一刷新。</summary>
    public void RaisePolicyUpdated() => PolicyUpdated?.Invoke(this, EventArgs.Empty);

    public event EventHandler<string>? Kicked;
    public event EventHandler<string>? ActivityLogged;

    public CommandHandler(SettingsStore settings, RecordStore records, OtpGuard otp,
                          DeviceConfigService deviceConfig)
    {
        _settings = settings;
        _records = records;
        _otp = otp;
        _deviceConfig = deviceConfig;
    }

    public async Task HandleAsync(Envelope message, Func<Envelope, Task> sendAsync)
    {
        try
        {
            switch (message.Type)
            {
                case DownstreamTypes.CallStudent:
                    await HandleCallAsync(message, sendAsync);
                    break;

                case DownstreamTypes.ShowMessage:
                    await HandleNoticeAsync(message, sendAsync);
                    break;

                case DownstreamTypes.PowerLock:
                    await HandlePowerAsync(message, sendAsync, "锁屏");
                    break;

                case DownstreamTypes.PowerShutdown:
                    await HandlePowerAsync(message, sendAsync, "关机");
                    break;

                case DownstreamTypes.PowerRestart:
                    await HandlePowerAsync(message, sendAsync, "重启");
                    break;

                case DownstreamTypes.Volume:
                    await HandleVolumeAsync(message, sendAsync);
                    break;

                case DownstreamTypes.Screen:
                    await HandleScreenAsync(message, sendAsync);
                    break;

                case DownstreamTypes.PolicyUpdate:
                    await HandlePolicyAsync(message, sendAsync);
                    break;

                case DownstreamTypes.Kick:
                    var kick = message.Read<KickPayload>();
                    _log.Warn("command", "收到服务器下线指令: " + (kick?.Reason ?? "未说明原因"));
                    Kicked?.Invoke(this, kick?.Reason ?? "已被服务器断开");
                    await ReplyAsync(sendAsync, message, true, "已断开");
                    break;

                case DownstreamTypes.Ping:
                    await sendAsync(Envelope.Create(UpstreamTypes.Heartbeat, new HeartbeatPayload(), replyTo: message.Id));
                    break;

                case DownstreamTypes.OtpSync:
                    await HandleOtpSyncAsync(message, sendAsync);
                    break;

                case DownstreamTypes.ConfigPush:
                    HandleConfigPush(message, sendAsync);
                    break;

                case DownstreamTypes.ConfigDeny:
                    _log.Warn("command", "服务器拒绝下发配置（设备记录可能不存在）");
                    break;

                case DownstreamTypes.ExitGrant:
                case DownstreamTypes.ExitDeny:
                    await HandleExitApprovalAsync(message, sendAsync);
                    break;

                default:
                    await ReplyAsync(sendAsync, message, false, $"未知指令类型: {message.Type}");
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Error("command", $"处理指令 {message.Type} 失败", ex);
            await ReplyAsync(sendAsync, message, false, ex.Message);
        }
    }

    private async Task HandleCallAsync(Envelope message, Func<Envelope, Task> sendAsync)
    {
        var payload = message.Read<CallStudentPayload>() ?? new CallStudentPayload();
        var teacher = string.IsNullOrWhiteSpace(payload.TeacherName) ? "老师" : payload.TeacherName;

        _log.Info("command", $"{teacher} 呼叫学生: {payload.Text}");

        CallRequested?.Invoke(this, new CallRequest
        {
            Text = payload.Text,
            TeacherName = payload.TeacherName,
            DurationSeconds = payload.DurationSeconds <= 0 ? 30 : Math.Min(payload.DurationSeconds, 600),
            Speak = payload.Speak,
        });

        ActivityLogged?.Invoke(this, $"{teacher}：{payload.Text}");

        if (payload.PlaySound) SpeechService.PlayAlarm(2);
        if (payload.Speak) _ = SpeechService.SpeakAsync($"{teacher}找你，{payload.Text}");

        await ReplyAsync(sendAsync, message, true, "已提醒学生");
    }

    private async Task HandleNoticeAsync(Envelope message, Func<Envelope, Task> sendAsync)
    {
        var payload = message.Read<ShowMessagePayload>() ?? new ShowMessagePayload();
        if (string.IsNullOrWhiteSpace(payload.Text))
        {
            await ReplyAsync(sendAsync, message, false, "消息内容为空");
            return;
        }

        NoticeRequested?.Invoke(this, new NoticeRequest
        {
            Title = string.IsNullOrWhiteSpace(payload.Title) ? "教师通知" : payload.Title,
            Text = payload.Text,
            Level = payload.Level,
            DurationSeconds = Math.Clamp(payload.DurationSeconds, 0, 300),
        });

        ActivityLogged?.Invoke(this, payload.Text);
        await ReplyAsync(sendAsync, message, true, "已展示");
    }

    private async Task HandlePowerAsync(Envelope message, Func<Envelope, Task> sendAsync, string action)
    {
        var payload = message.Read<PowerPayload>() ?? new PowerPayload();
        _log.Warn("command", $"收到远程{action}指令，延迟 {payload.DelaySeconds} 秒");

        ActivityLogged?.Invoke(this, $"远程{action}指令");

        bool ok;
        if (action == "锁屏")
        {
            ok = PowerControl.Lock();
        }
        else
        {
            ok = action == "关机"
                ? PowerControl.Shutdown(payload.DelaySeconds)
                : PowerControl.Restart(payload.DelaySeconds);
        }

        await ReplyAsync(sendAsync, message, ok, ok ? $"已执行{action}" : $"{action}执行失败");
    }

    private async Task HandleVolumeAsync(Envelope message, Func<Envelope, Task> sendAsync)
    {
        var payload = message.Read<VolumePayload>() ?? new VolumePayload();
        var ok = AudioControl.SetVolume(payload.Percent);
        await ReplyAsync(sendAsync, message, ok, ok ? $"音量已设为 {payload.Percent}" : "音量调整失败");
    }

    private async Task HandleScreenAsync(Envelope message, Func<Envelope, Task> sendAsync)
    {
        var request = message.Read<ScreenRequestPayload>() ?? new ScreenRequestPayload();
        var result = new ScreenResultPayload { RequestId = request.RequestId };

        try
        {
            var (data, width, height) = ScreenCapture.CapturePrimary(request.MaxWidth, request.Quality);
            result.Width = width;
            result.Height = height;
            result.ImageBase64 = Convert.ToBase64String(data);
            result.CapturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _log.Info("command", $"已截屏并回传 {width}x{height}");
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            _log.Error("command", "截屏失败", ex);
        }

        await sendAsync(Envelope.Create(UpstreamTypes.ScreenResult, result, replyTo: message.Id));
        await ReplyAsync(sendAsync, message, result.Error is null, result.Error);
    }

    private async Task HandlePolicyAsync(Envelope message, Func<Envelope, Task> sendAsync)
    {
        var payload = message.Read<PolicyUpdatePayload>();
        if (payload is null)
        {
            await ReplyAsync(sendAsync, message, false, "策略内容无效");
            return;
        }

        if (payload.App is not null)
            _settings.Settings.AppPolicy = payload.App.Normalize();

        if (payload.Network is not null)
        {
            // AI API 配置独立存于 LocalAi，服务器策略不会包含也不会覆盖它。
            _settings.Settings.NetworkPolicy = payload.Network.Normalize();
        }
        else if (payload.Web is not null)
        {
            // 兼容旧协议：把域名规则并入 network
            var web = payload.Web.Normalize();
            var policy = _settings.Settings.NetworkPolicy;
            policy.Mode = web.Mode;
            policy.DomainBlacklist = web.Blacklist;
            policy.DomainWhitelist = web.Whitelist;
            policy.ShowBlockPage = web.ShowBlockPage;
        }

        _settings.Save();
        _log.Info("command", "已应用服务器下发的新策略");
        ActivityLogged?.Invoke(this, "策略已更新");
        PolicyUpdated?.Invoke(this, EventArgs.Empty);

        await ReplyAsync(sendAsync, message, true, "策略已生效");
    }

    private async Task HandleOtpSyncAsync(Envelope message, Func<Envelope, Task> sendAsync)
    {
        var payload = message.Read<OtpSyncPayload>();
        if (payload is null)
        {
            await ReplyAsync(sendAsync, message, false, "otp.sync 内容无效");
            return;
        }

        var available = _otp.ApplySync(payload);
        _log.Info("command", $"一次性密码集已同步，当前可用 {available} 个");
        await ReplyAsync(sendAsync, message, true, $"已同步，可用 {available} 个");
    }

    /// <summary>
    /// 收到服务器下发的设备配置。服务器是权威来源，这里只做「应用 + 写缓存」，
    /// 然后通知界面刷新（策略/端口等可能已变化）。
    /// </summary>
    private void HandleConfigPush(Envelope message, Func<Envelope, Task> sendAsync)
    {
        var payload = message.Read<CachedDeviceConfig>();
        if (payload is null)
        {
            _log.Warn("command", "config.push 内容无效，忽略");
            return;
        }

        if (!_deviceConfig.Apply(payload))
        {
            _log.Warn("command", "config.push 应用失败，沿用原有配置");
            return;
        }

        ActivityLogged?.Invoke(this, "设备配置已从服务器更新");
        // 配置可能包含策略/端口变化，复用既有刷新通道通知界面与内核。
        PolicyUpdated?.Invoke(this, EventArgs.Empty);
    }

    private async Task HandleExitApprovalAsync(Envelope message, Func<Envelope, Task> sendAsync)
    {
        if (message.Type == DownstreamTypes.ExitGrant)
        {
            var grant = message.Read<ExitGrantPayload>();
            if (grant is null || string.IsNullOrWhiteSpace(grant.RequestId))
            {
                await ReplyAsync(sendAsync, message, false, "授权内容无效");
                return;
            }

            _log.Warn("command", $"教师批准退出程序（requestId={grant.RequestId}）");
            ExitApprovalReceived?.Invoke(this, new ExitApproval
            {
                RequestId = grant.RequestId,
                Approved = true,
                TeacherName = grant.TeacherName,
                ExpiresAt = grant.ExpiresAt,
            });
        }
        else
        {
            var deny = message.Read<ExitDenyPayload>();
            _log.Warn("command", "教师拒绝退出程序: " + (deny?.Reason ?? "未说明原因"));
            ExitApprovalReceived?.Invoke(this, new ExitApproval
            {
                RequestId = deny?.RequestId ?? string.Empty,
                Approved = false,
                Reason = deny?.Reason,
            });
        }

        await ReplyAsync(sendAsync, message, true, "已处理");
    }

    private static async Task ReplyAsync(Func<Envelope, Task> sendAsync, Envelope request, bool ok, string? note)
    {
        await sendAsync(Envelope.Create(
            UpstreamTypes.Ack,
            new AckPayload { Ok = ok, Error = ok ? null : note, Note = ok ? note : null },
            replyTo: request.Id));
    }
}

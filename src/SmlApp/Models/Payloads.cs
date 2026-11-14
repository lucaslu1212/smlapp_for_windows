using System.Text.Json.Serialization;

namespace SmlApp.Models;

// ============ 客户端 → 服务器 ============

public sealed class HelloPayload
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = string.Empty;
    [JsonPropertyName("classroom")] public string Classroom { get; set; } = string.Empty;
    [JsonPropertyName("appVersion")] public string AppVersion { get; set; } = string.Empty;
    [JsonPropertyName("osVersion")] public string OsVersion { get; set; } = string.Empty;
    [JsonPropertyName("userName")] public string UserName { get; set; } = string.Empty;
    [JsonPropertyName("ip")] public string Ip { get; set; } = string.Empty;
    [JsonPropertyName("mac")] public string Mac { get; set; } = string.Empty;
}

public sealed class HeartbeatPayload
{
    [JsonPropertyName("uptimeSeconds")] public int UptimeSeconds { get; set; }
    [JsonPropertyName("proxyRunning")] public bool ProxyRunning { get; set; }
    [JsonPropertyName("appGuardRunning")] public bool AppGuardRunning { get; set; }
    [JsonPropertyName("tunRunning")] public bool TunRunning { get; set; }
    [JsonPropertyName("activeWindow")] public string? ActiveWindow { get; set; }
}

/// <summary>服务运行时心跳状态。</summary>
public sealed class HeartbeatStatus
{
    public int UptimeSeconds { get; set; }
    public bool ProxyRunning { get; set; }
    public bool AppGuardRunning { get; set; }
    public bool TunRunning { get; set; }
}

/// <summary>AI 判定结果上报，供教师在小程序查看判定依据。</summary>
public sealed class AiVerdictPayload
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("domain")] public string Domain { get; set; } = string.Empty;
    [JsonPropertyName("category")] public string Category { get; set; } = "other";
    [JsonPropertyName("block")] public bool Block { get; set; }
    [JsonPropertyName("confidence")] public double Confidence { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
    [JsonPropertyName("enforced")] public bool Enforced { get; set; }
    [JsonPropertyName("at")] public long At { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public sealed class AckPayload
{
    [JsonPropertyName("ok")] public bool Ok { get; set; } = true;
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }
}

public sealed class EventPayload
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
    [JsonPropertyName("target")] public string? Target { get; set; }
    [JsonPropertyName("detail")] public string? Detail { get; set; }
    [JsonPropertyName("at")] public long At { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public sealed class ScreenResultPayload
{
    [JsonPropertyName("requestId")] public string? RequestId { get; set; }
    [JsonPropertyName("format")] public string Format { get; set; } = "jpeg";
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("imageBase64")] public string ImageBase64 { get; set; } = string.Empty;
    [JsonPropertyName("capturedAt")] public long CapturedAt { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

public sealed class PolicyStatePayload
{
    [JsonPropertyName("app")] public AppPolicy App { get; set; } = new();
    [JsonPropertyName("network")] public NetworkPolicy Network { get; set; } = new();
}

/// <summary>学生在一体机上给老师留言。</summary>
public sealed class StudentMessagePayload
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = string.Empty;
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
}

/// <summary>学生在一体机上呼叫教师。</summary>
public sealed class CallTeacherPayload
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = string.Empty;
    [JsonPropertyName("classroom")] public string Classroom { get; set; } = string.Empty;
}

/// <summary>本机主动发起的设备操作申请。</summary>
public sealed class ControlRequestPayload
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = string.Empty;
    /// <summary>lock | screen</summary>
    [JsonPropertyName("action")] public string Action { get; set; } = string.Empty;
    [JsonPropertyName("source")] public string Source { get; set; } = "local-ui-confirmation";
}

/// <summary>一次性密码使用记录。成功与失败尝试都会进入待上报队列。</summary>
public sealed class OtpUsagePayload
{
    [JsonPropertyName("usageId")] public string UsageId { get; set; } = string.Empty;
    [JsonPropertyName("otpId")] public string OtpId { get; set; } = string.Empty;
    [JsonPropertyName("usedAt")] public long UsedAt { get; set; }
    /// <summary>policy.save | policy.reset | tun.start | tun.stop</summary>
    [JsonPropertyName("action")] public string Action { get; set; } = string.Empty;
    /// <summary>success | failed</summary>
    [JsonPropertyName("result")] public string Result { get; set; } = "success";
    /// <summary>失败尝试时记录输入的哈希，供教师端比对（是否用了过期/已用过的码）。</summary>
    [JsonPropertyName("attemptHash")] public string? AttemptHash { get; set; }
}

/// <summary>一次性密码使用上报（otp.report）。服务器按 usageId 幂等去重。</summary>
public sealed class OtpReportPayload
{
    [JsonPropertyName("usages")] public List<OtpUsagePayload> Usages { get; set; } = new();
}

/// <summary>受控卸载申请。</summary>
public sealed class UninstallRequestPayload
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = string.Empty;
    [JsonPropertyName("appVersion")] public string AppVersion { get; set; } = string.Empty;
    [JsonPropertyName("reason")] public string Reason { get; set; } = "本机发起卸载申请";
}

/// <summary>退出程序申请（exit.request）。教师批准后服务器回发 exit.grant。</summary>
public sealed class ExitRequestPayload
{
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = string.Empty;
    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = string.Empty;
    [JsonPropertyName("appVersion")] public string AppVersion { get; set; } = string.Empty;
    [JsonPropertyName("reason")] public string Reason { get; set; } = "设备端发起退出申请";
}

// ============ 服务器 → 客户端 ============

public sealed class CallStudentPayload
{
    [JsonPropertyName("text")] public string Text { get; set; } = "老师叫你";
    [JsonPropertyName("teacherName")] public string? TeacherName { get; set; }
    [JsonPropertyName("teacherId")] public string? TeacherId { get; set; }
    [JsonPropertyName("durationSeconds")] public int DurationSeconds { get; set; } = 30;
    [JsonPropertyName("playSound")] public bool PlaySound { get; set; } = true;
    [JsonPropertyName("speak")] public bool Speak { get; set; } = true;
}

public sealed class ShowMessagePayload
{
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
    [JsonPropertyName("level")] public string Level { get; set; } = "info"; // info | warning | urgent
    [JsonPropertyName("durationSeconds")] public int DurationSeconds { get; set; } = 0;
}

public sealed class PowerPayload
{
    [JsonPropertyName("delaySeconds")] public int DelaySeconds { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

public sealed class VolumePayload
{
    /// <summary>0-100；传 -1 表示静音。</summary>
    [JsonPropertyName("percent")] public int Percent { get; set; }
}

public sealed class ScreenRequestPayload
{
    [JsonPropertyName("requestId")] public string? RequestId { get; set; }
    [JsonPropertyName("maxWidth")] public int MaxWidth { get; set; } = 1600;
    [JsonPropertyName("quality")] public int Quality { get; set; } = 70;
}

public sealed class PolicyUpdatePayload
{
    [JsonPropertyName("app")] public AppPolicy? App { get; set; }

    /// <summary>旧版域名规则，服务端可继续下发，会合并进 network。</summary>
    [JsonPropertyName("web")] public WebPolicy? Web { get; set; }

    /// <summary>域名 + IP 完整策略，优先级高于 web。</summary>
    [JsonPropertyName("network")] public NetworkPolicy? Network { get; set; }
}

public sealed class KickPayload
{
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

/// <summary>服务器下发的一次性密码条目。注意：只含 SHA-256 哈希，明文永不下发到设备。</summary>
public sealed class OtpCodePayload
{
    [JsonPropertyName("otpId")] public string OtpId { get; set; } = string.Empty;

    /// <summary>归一化明文的 SHA-256 小写十六进制哈希，归一化规则见 API.md。</summary>
    [JsonPropertyName("hash")] public string Hash { get; set; } = string.Empty;

    /// <summary>Unix 毫秒；0 或过期时间视为永久有效（不建议）。</summary>
    [JsonPropertyName("expiresAt")] public long ExpiresAt { get; set; }

    [JsonPropertyName("issuedBy")] public string IssuedBy { get; set; } = string.Empty;
    [JsonPropertyName("note")] public string? Note { get; set; }

    /// <summary>可用次数，默认 1；用完即烧毁。</summary>
    [JsonPropertyName("maxUses")] public int MaxUses { get; set; } = 1;
}

/// <summary>一次性密码集下发（otp.sync）。replace=true 时设备丢弃本地全部旧码，以本次为准。</summary>
public sealed class OtpSyncPayload
{
    [JsonPropertyName("replace")] public bool Replace { get; set; }
    [JsonPropertyName("codes")] public List<OtpCodePayload> Codes { get; set; } = new();
}

/// <summary>教师批准卸载。requestId 必须等于 uninstall.request 的消息 id。</summary>
public sealed class UninstallGrantPayload
{
    [JsonPropertyName("requestId")] public string RequestId { get; set; } = string.Empty;
    [JsonPropertyName("teacherId")] public string? TeacherId { get; set; }
    [JsonPropertyName("teacherName")] public string? TeacherName { get; set; }

    /// <summary>Unix 毫秒；过了这个时间授权失效。</summary>
    [JsonPropertyName("expiresAt")] public long ExpiresAt { get; set; }
}

/// <summary>教师拒绝卸载。</summary>
public sealed class UninstallDenyPayload
{
    [JsonPropertyName("requestId")] public string? RequestId { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

/// <summary>教师批准退出程序；requestId 必须与 exit.request 的消息 ID 逐字一致。</summary>
public sealed class ExitGrantPayload
{
    [JsonPropertyName("requestId")] public string RequestId { get; set; } = string.Empty;
    [JsonPropertyName("teacherId")] public string? TeacherId { get; set; }
    [JsonPropertyName("teacherName")] public string? TeacherName { get; set; }

    /// <summary>Unix 毫秒；过了这个时间授权失效。</summary>
    [JsonPropertyName("expiresAt")] public long ExpiresAt { get; set; }
}

/// <summary>教师拒绝退出程序。</summary>
public sealed class ExitDenyPayload
{
    [JsonPropertyName("requestId")] public string? RequestId { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

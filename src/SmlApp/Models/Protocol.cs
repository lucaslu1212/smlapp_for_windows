using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmlApp.Models;

/// <summary>全局 JSON 配置。服务端与小程序端请保持同一套字段命名（camelCase）。</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static readonly JsonSerializerOptions Pretty = new(Options) { WriteIndented = true };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}

/// <summary>
/// 所有消息共用的信封结构。type 决定 data 的具体形状，详见 docs/API.md。
/// </summary>
public sealed class Envelope
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>消息 ID，请求/响应配对用。</summary>
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    /// <summary>响应消息中指出来源请求的 ID。</summary>
    [JsonPropertyName("replyTo")]
    public string? ReplyTo { get; set; }

    /// <summary>Unix 毫秒时间戳。</summary>
    [JsonPropertyName("ts")]
    public long Ts { get; set; }

    [JsonPropertyName("data")]
    public JsonElement? Data { get; set; }

    public T? Read<T>() where T : class
    {
        if (Data is not { } el) return null;
        if (el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        try
        {
            return el.Deserialize<T>(Json.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static Envelope Create(string type, object? data = null, string? id = null, string? replyTo = null)
    {
        return new Envelope
        {
            Type = type,
            Id = id ?? Guid.NewGuid().ToString("N")[..12],
            ReplyTo = replyTo,
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Data = data is null ? null : JsonSerializer.SerializeToElement(data, Json.Options),
        };
    }

    public static Envelope Parse(string json)
    {
        return JsonSerializer.Deserialize<Envelope>(json, Json.Options)
               ?? throw new JsonException("消息不是合法的信封结构");
    }
}

/// <summary>消息类型常量：客户端 → 服务器。</summary>
public static class UpstreamTypes
{
    public const string Hello = "hello";
    public const string Heartbeat = "heartbeat";
    public const string Ack = "ack";
    public const string Event = "event";
    public const string ScreenResult = "screen.result";
    public const string PolicyState = "policy.state";
    public const string StudentMessage = "message.student";

    /// <summary>AI 域名判定结果，供教师端查看判定依据。</summary>
    public const string AiVerdict = "ai.verdict";

    /// <summary>学生在一体机上呼叫教师（需服务器鉴权与转发）。</summary>
    public const string CallTeacher = "student.call.teacher";

    /// <summary>本机主动发起的设备操作申请（锁屏、截屏等），需教师端确认后由服务器下发执行。</summary>
    public const string ControlRequest = "device.control.request";

    /// <summary>拉取当前有效的一次性密码（连接建立后自动发送）。</summary>
    public const string OtpPull = "otp.pull";

    /// <summary>上报一次性密码使用记录（含离线期间的使用与失败尝试）。</summary>
    public const string OtpReport = "otp.report";

    /// <summary>申请受控卸载：请求教师在教师端确认（--uninstall 模式下由本机发起）。</summary>
    public const string UninstallRequest = "uninstall.request";

    /// <summary>申请退出程序：主实例运行中发起，请教师在教师端在线批准（走主连接）。</summary>
    public const string ExitRequest = "exit.request";

    /// <summary>拉取设备配置：服务器是权威来源，本地只缓存（默认 10 分钟）。</summary>
    public const string ConfigPull = "config.pull";
}

/// <summary>消息类型常量：服务器 → 客户端。</summary>
public static class DownstreamTypes
{
    public const string CallStudent = "call.student";
    public const string ShowMessage = "message.show";
    public const string PowerLock = "pc.lock";
    public const string PowerShutdown = "pc.shutdown";
    public const string PowerRestart = "pc.restart";
    public const string Volume = "pc.volume";
    public const string Screen = "pc.screen";
    public const string PolicyUpdate = "policy.update";
    public const string Kick = "client.kick";
    public const string Ping = "ping";

    /// <summary>下发一次性密码集（哈希形式）；既是主动推送，也是 otp.pull 的应答。</summary>
    public const string OtpSync = "otp.sync";

    /// <summary>教师批准卸载；requestId 必须与 uninstall.request 的消息 ID 一致，且未过期。</summary>
    public const string UninstallGrant = "uninstall.grant";

    /// <summary>教师拒绝卸载。</summary>
    public const string UninstallDeny = "uninstall.deny";

    /// <summary>教师批准退出程序；requestId 必须与 exit.request 的消息 ID 一致，且未过期。</summary>
    public const string ExitGrant = "exit.grant";

    /// <summary>教师拒绝退出程序。</summary>
    public const string ExitDeny = "exit.deny";

    /// <summary>下发设备配置（既是主动推送，也是 config.pull 的应答）。</summary>
    public const string ConfigPush = "config.push";

    /// <summary>服务器拒绝下发配置（设备记录不存在等）。</summary>
    public const string ConfigDeny = "config.deny";
}

/// <summary>事件种类，用于 event 消息的 kind 字段。</summary>
public static class EventKinds
{
    public const string AppBlocked = "app.blocked";
    public const string WebBlocked = "web.blocked";
    public const string PolicyApplied = "policy.applied";
    public const string ClientError = "client.error";
    public const string ClientOnline = "client.online";
    public const string ClientOffline = "client.offline";
    public const string PowerAction = "power.action";
    public const string CallAcknowledged = "call.acknowledged";
}

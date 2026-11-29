using System.IO;
using System.Text.Json;
using SmlApp.Models;

namespace SmlApp.Services;

/// <summary>
/// 设备配置管理：**服务器是权威来源，本地只做缓存**。
///
/// 工作方式：
/// 1. 设备连接成功后主动发 config.pull，服务器回 config.push；
/// 2. 收到后写入本地缓存文件（含 fetchedAt），并按配置项应用到 ClientSettings；
/// 3. 缓存有效期由服务器给的 ttlSeconds 决定（默认 10 分钟）；
/// 4. 定时检查：过期就重新拉取；
/// 5. **拉取失败时继续用过期缓存**——教室电脑不能因为断网/服务器故障停摆。
///
/// 为什么不在本地设置页改配置：服务器是唯一权威，本地改了也会被下次拉取覆盖，
/// 徒增困惑。设置页只做只读展示。
/// </summary>
public sealed class DeviceConfigService
{
    private readonly SettingsStore _settings;
    private readonly LogService _log = LogService.Default;
    private readonly object _gate = new();

    private CachedDeviceConfig? _cache;

    public DeviceConfigService(SettingsStore settings) => _settings = settings;

    /// <summary>缓存文件路径（与 config.json 同目录，便于一起排查）。</summary>
    public static string CachePath => Path.Combine(AppPaths.DataRoot, "device-config-cache.json");

    /// <summary>当前生效的缓存（可能已过期）。从未拉取过时为 null。</summary>
    public CachedDeviceConfig? Cache
    {
        get { lock (_gate) return _cache; }
    }

    /// <summary>配置状态描述，供界面显示。</summary>
    public string StatusText
    {
        get
        {
            var cache = Cache;
            if (cache is null) return "设备配置：尚未从服务器获取";
            var layers = cache.Scopes.Count > 0 ? string.Join(" → ", cache.Scopes) : "默认";
            return $"设备配置：{cache.DescribeAge()} · 来源 {layers}";
        }
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(CachePath)) return;
            var json = File.ReadAllText(CachePath);
            var cache = Json.Deserialize<CachedDeviceConfig>(json);
            if (cache is null) return;

            lock (_gate) _cache = cache;
            _log.Info("config-cache", $"已加载本地配置缓存（{cache.DescribeAge()}）");
        }
        catch (Exception ex)
        {
            _log.Warn("config-cache", "读取配置缓存失败: " + ex.Message);
        }
    }

    /// <summary>缓存是否仍在有效期内；从未拉取过视为过期（需要拉取）。</summary>
    public bool IsFresh => Cache?.IsFresh == true;

    /// <summary>
    /// 应用服务器下发的配置包。返回是否成功写入缓存。
    /// 即使个别键无法解析也不整体失败：能应用的先应用，避免一处脏数据导致全部配置失效。
    /// </summary>
    public bool Apply(CachedDeviceConfig incoming)
    {
        if (incoming is null) return false;

        incoming.FetchedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (incoming.TtlSeconds <= 0) incoming.TtlSeconds = 600;

        lock (_gate) _cache = incoming;

        var applied = ApplyToSettings(incoming);
        Persist(incoming);

        _log.Info("config-cache",
            $"已应用服务器配置（版本 {incoming.Version}，{applied} 项生效，有效期 {incoming.TtlSeconds} 秒）");
        return true;
    }

    /// <summary>把配置键应用到 ClientSettings。只处理白名单内的键。</summary>
    private int ApplyToSettings(CachedDeviceConfig cache)
    {
        var settings = _settings.Settings;
        var count = 0;
        var changed = false;

        foreach (var (key, raw) in cache.Config)
        {
            try
            {
                switch (key)
                {
                    case "deviceName":
                        var name = AsString(raw);
                        if (!string.IsNullOrWhiteSpace(name) && settings.DeviceName != name)
                        {
                            settings.DeviceName = name;
                            changed = true;
                        }
                        count++;
                        break;

                    case "classroom":
                        var room = AsString(raw);
                        if (settings.Classroom != room) { settings.Classroom = room; changed = true; }
                        count++;
                        break;

                    case "autoConnect":
                        var auto = AsBool(raw, settings.AutoConnect);
                        if (settings.AutoConnect != auto) { settings.AutoConnect = auto; changed = true; }
                        count++;
                        break;

                    case "heartbeatSeconds":
                        var hb = Math.Clamp(AsInt(raw, settings.HeartbeatSeconds), 5, 300);
                        if (settings.HeartbeatSeconds != hb) { settings.HeartbeatSeconds = hb; changed = true; }
                        count++;
                        break;

                    case "proxyPort":
                        var port = AsInt(raw, settings.ProxyPort);
                        if (port is >= 1024 and <= 65535 && settings.ProxyPort != port)
                        {
                            settings.ProxyPort = port;
                            changed = true;
                        }
                        count++;
                        break;

                    case "takeOverSystemProxy":
                        var take = AsBool(raw, settings.TakeOverSystemProxy);
                        if (settings.TakeOverSystemProxy != take) { settings.TakeOverSystemProxy = take; changed = true; }
                        count++;
                        break;

                    case "requireOtpOnExit":
                        var otp = AsBool(raw, settings.RequireOtpOnExit);
                        if (settings.RequireOtpOnExit != otp) { settings.RequireOtpOnExit = otp; changed = true; }
                        count++;
                        break;

                    case "minimizeToTray":
                        var tray = AsBool(raw, settings.MinimizeToTray);
                        if (settings.MinimizeToTray != tray) { settings.MinimizeToTray = tray; changed = true; }
                        count++;
                        break;

                    case "startWithWindows":
                        var startup = AsBool(raw, settings.StartWithWindows);
                        if (settings.StartWithWindows != startup) { settings.StartWithWindows = startup; changed = true; }
                        count++;
                        break;

                    case "appPolicy":
                        var app = ParsePolicy<AppPolicy>(raw);
                        if (app is not null) { settings.AppPolicy = app.Normalize(); changed = true; count++; }
                        break;

                    case "networkPolicy":
                        var net = ParsePolicy<NetworkPolicy>(raw);
                        if (net is not null) { settings.NetworkPolicy = net.Normalize(); changed = true; count++; }
                        break;

                    case "clash":
                        var clash = ParsePolicy<ClashOptions>(raw);
                        if (clash is not null) { settings.Clash = clash; changed = true; count++; }
                        break;
                }
            }
            catch (Exception ex)
            {
                // 单个键解析失败不影响其他键，避免一处脏数据让整份配置失效。
                _log.Warn("config-cache", $"配置项 {key} 应用失败: {ex.Message}");
            }
        }

        if (changed)
        {
            // 静默保存：配置来自服务器，不需要每次刷新都写一条“配置已保存”日志。
            _settings.Save(silent: true);
        }

        return count;
    }

    // ---- 取值辅助 ----
    //
    // 关键：配置值反序列化后是 JsonElement，不是原始 CLR 类型。
    // 如果这里只判 int/bool/string，所有服务器下发的配置都会读成默认值 ——
    // 表面"拉取成功"，实际一项都没生效。必须显式处理 JsonElement。

    private static string AsString(object? value)
    {
        if (value is string s) return s.Trim();
        if (value is JsonElement el)
        {
            return el.ValueKind switch
            {
                JsonValueKind.String => (el.GetString() ?? string.Empty).Trim(),
                JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                _ => el.ToString().Trim(),
            };
        }
        return value?.ToString()?.Trim() ?? string.Empty;
    }

    private static bool AsBool(object? value, bool fallback)
    {
        if (value is bool b) return b;
        if (value is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.String &&
                bool.TryParse(el.GetString(), out var parsed)) return parsed;
            return fallback;
        }
        return bool.TryParse(value?.ToString(), out var result) ? result : fallback;
    }

    private static int AsInt(object? value, int fallback)
    {
        if (value is int i) return i;
        if (value is long l) return (int)l;
        if (value is double d) return (int)d;
        if (value is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var number)) return (int)number;
            if (el.ValueKind == JsonValueKind.String &&
                int.TryParse(el.GetString(), out var parsed)) return parsed;
            return fallback;
        }
        return int.TryParse(value?.ToString(), out var result) ? result : fallback;
    }

    private T? ParsePolicy<T>(object? raw) where T : class
    {
        try
        {
            // JsonElement 来自反序列化；转成 JSON 文本再用强类型解析，保持与文件读取一致。
            var text = raw is JsonElement element
                ? element.GetRawText()
                : Json.Serialize(raw);
            return Json.Deserialize<T>(text);
        }
        catch (Exception ex)
        {
            _log.Warn("config-cache", $"{typeof(T).Name} 解析失败: {ex.Message}");
            return null;
        }
    }

    private void Persist(CachedDeviceConfig cache)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            var temp = CachePath + ".tmp";
            File.WriteAllText(temp, Json.Serialize(cache));
            if (File.Exists(CachePath)) File.Replace(temp, CachePath, null);
            else File.Move(temp, CachePath);
        }
        catch (Exception ex)
        {
            // 写不进缓存不影响本次运行：内存里已经应用了。
            _log.Warn("config-cache", "写入配置缓存失败: " + ex.Message);
        }
    }

    /// <summary>生成用于界面显示的配置摘要（只读）。</summary>
    public IReadOnlyList<(string Label, string Value)> Summary()
    {
        var settings = _settings.Settings;
        return new List<(string, string)>
        {
            ("设备名称", settings.DeviceName),
            ("教室", string.IsNullOrWhiteSpace(settings.Classroom) ? "未分配" : settings.Classroom),
            ("退出保护", settings.RequireOtpOnExit ? "开启（需教师授权）" : "关闭"),
            ("代理端口", settings.ProxyPort.ToString()),
            ("心跳间隔", $"{settings.HeartbeatSeconds} 秒"),
            ("程序管控", settings.AppPolicy.Mode == FilterMode.Off ? "关闭" : settings.AppPolicy.Mode == FilterMode.Blacklist ? "黑名单" : "白名单"),
            ("网页管控", settings.NetworkPolicy.Mode == FilterMode.Off ? "关闭" : settings.NetworkPolicy.Mode == FilterMode.Blacklist ? "黑名单" : "白名单"),
        };
    }
}

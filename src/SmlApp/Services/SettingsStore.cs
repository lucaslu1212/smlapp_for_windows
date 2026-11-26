using System.IO;
using SmlApp.Models;

namespace SmlApp.Services;

/// <summary>config.json 的读写。写入采用临时文件替换，避免断电写坏配置。</summary>
public sealed class SettingsStore
{
    private readonly LogService _log = LogService.Default;

    public ClientSettings Settings { get; private set; } = new();

    public event EventHandler? Changed;

    public void Load()
    {
        try
        {
            if (File.Exists(AppPaths.ConfigFile))
            {
                var json = File.ReadAllText(AppPaths.ConfigFile);
                var file = Json.Deserialize<ConfigFile>(json);
                Settings = file?.Settings ?? new ClientSettings();

                // v1 → v2：老配置没有 bound 字段。已填服务器与令牌的设备按“已绑定”处理，
                // 避免升级后退出保护凭空失效；全新设备仍从“未绑定”开始，退出免授权。
                if (file is null || file.Schema < 2)
                    Settings.Bound = Settings.HasServerConfig;
            }
        }
        catch (Exception ex)
        {
            _log.Error("config", "读取配置失败，改用默认配置", ex);
            Settings = new ClientSettings();
        }

        Settings.EnsureDefaults();
        Save(silent: true);
    }

    public void Save(bool silent = false)
    {
        try
        {
            Settings.EnsureDefaults();

            var payload = Json.Serialize(new ConfigFile { Settings = Settings });
            var temp = AppPaths.ConfigFile + ".tmp";
            File.WriteAllText(temp, payload);

            if (File.Exists(AppPaths.ConfigFile))
                File.Replace(temp, AppPaths.ConfigFile, null);
            else
                File.Move(temp, AppPaths.ConfigFile);

            if (!silent) _log.Info("config", "配置已保存");
        }
        catch (Exception ex)
        {
            _log.Error("config", "保存配置失败", ex);
        }

        if (!silent)
        {
            try
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
            catch
            {
                // 忽略订阅者异常
            }
        }
    }

    /// <summary>用新值整体替换配置对象并保存。</summary>
    public void Replace(ClientSettings settings)
    {
        Settings = settings;
        Save();
    }
}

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

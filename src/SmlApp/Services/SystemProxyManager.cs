using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using SmlApp.Models;

namespace SmlApp.Services;

/// <summary>
/// 接管/还原 Windows 系统代理（WinINET，Chrome、Edge、IE 及大多数桌面程序跟随此项）。
/// 接管前会把原设置备份到数据目录；即使程序异常退出，下次启动也会先把备份还原，不会造成设备断网。
/// </summary>
public sealed class SystemProxyManager
{
    private const string RegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionRefresh = 37;
    private const int InternetOptionSettingsChanged = 39;

    private readonly LogService _log = LogService.Default;
    private readonly string _backupFile = Path.Combine(AppPaths.DataRoot, "system-proxy-backup.json");

    public bool IsApplied { get; private set; }

    public SystemProxyManager()
    {
        // 上次异常退出留下的接管记录：先还原，避免带着我们的代理重启
        if (File.Exists(_backupFile))
        {
            _log.Warn("sysproxy", "发现上次未还原的系统代理设置，正在恢复");
            RestoreFromFile();
        }
    }

    /// <summary>把系统代理指向 127.0.0.1:port。</summary>
    public bool Apply(int port)
    {
        try
        {
            if (!IsApplied) SaveSnapshot();

            using var key = Registry.CurrentUser.OpenSubKey(RegPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RegPath, writable: true);
            if (key is null) return false;

            key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
            key.SetValue("ProxyServer", $"127.0.0.1:{port}", RegistryValueKind.String);
            key.SetValue("ProxyOverride",
                "<local>;localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;192.168.*",
                RegistryValueKind.String);

            // PAC 会覆盖手动代理，接管期间必须移除
            if (key.GetValue("AutoConfigURL") is not null)
                key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);

            IsApplied = true;
            Notify();
            _log.Info("sysproxy", $"系统代理已指向 127.0.0.1:{port}");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error("sysproxy", "接管系统代理失败", ex);
            return false;
        }
    }

    /// <summary>还原为接管前的设置。</summary>
    public bool Revert()
    {
        if (!IsApplied) return true;
        return RestoreFromFile();
    }

    private void SaveSnapshot()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegPath, writable: false);
            var snapshot = new ProxySnapshot
            {
                ProxyEnable = key?.GetValue("ProxyEnable") is int v ? v : 0,
                ProxyServer = key?.GetValue("ProxyServer") as string,
                ProxyOverride = key?.GetValue("ProxyOverride") as string,
                AutoConfigUrl = key?.GetValue("AutoConfigURL") as string,
            };

            File.WriteAllText(_backupFile, Json.Serialize(snapshot));
        }
        catch (Exception ex)
        {
            _log.Warn("sysproxy", "备份系统代理设置失败: " + ex.Message);
        }
    }

    private bool RestoreFromFile()
    {
        try
        {
            if (!File.Exists(_backupFile))
            {
                IsApplied = false;
                return true;
            }

            var snapshot = Json.Deserialize<ProxySnapshot>(File.ReadAllText(_backupFile));
            using var key = Registry.CurrentUser.OpenSubKey(RegPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RegPath, writable: true);

            if (key is not null && snapshot is not null)
            {
                key.SetValue("ProxyEnable", snapshot.ProxyEnable, RegistryValueKind.DWord);

                if (string.IsNullOrEmpty(snapshot.ProxyServer))
                    key.DeleteValue("ProxyServer", throwOnMissingValue: false);
                else
                    key.SetValue("ProxyServer", snapshot.ProxyServer, RegistryValueKind.String);

                if (string.IsNullOrEmpty(snapshot.ProxyOverride))
                    key.DeleteValue("ProxyOverride", throwOnMissingValue: false);
                else
                    key.SetValue("ProxyOverride", snapshot.ProxyOverride, RegistryValueKind.String);

                if (string.IsNullOrEmpty(snapshot.AutoConfigUrl))
                    key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
                else
                    key.SetValue("AutoConfigURL", snapshot.AutoConfigUrl, RegistryValueKind.String);
            }

            File.Delete(_backupFile);
            IsApplied = false;
            Notify();
            _log.Info("sysproxy", "系统代理已还原");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error("sysproxy", "还原系统代理失败", ex);
            return false;
        }
    }

    private static void Notify()
    {
        try
        {
            InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
        }
        catch
        {
            // 通知失败不影响注册表已生效的设置
        }
    }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    private sealed class ProxySnapshot
    {
        [JsonPropertyName("proxyEnable")] public int ProxyEnable { get; set; }
        [JsonPropertyName("proxyServer")] public string? ProxyServer { get; set; }
        [JsonPropertyName("proxyOverride")] public string? ProxyOverride { get; set; }
        [JsonPropertyName("autoConfigUrl")] public string? AutoConfigUrl { get; set; }
    }
}

using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace SmlApp.Services;

/// <summary>
/// 开机自启动。写入 HKLM 的 Run 键（所有用户生效，适合教室一体机），
/// 程序以 --startup 参数启动，用于最小化到托盘。
/// 兼容旧版本写在 HKCU 的残留值：读取时两边都看，关闭时两边都清。
/// </summary>
public static class StartupService
{
    private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "SmlApp";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var machine = Registry.LocalMachine.OpenSubKey(RunKeyPath, writable: false);
                if (!string.IsNullOrEmpty(machine?.GetValue(ValueName) as string)) return true;

                using var user = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
                return !string.IsNullOrEmpty(user?.GetValue(ValueName) as string);
            }
            catch
            {
                return false;
            }
        }
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using var machine = Registry.LocalMachine.CreateSubKey(RunKeyPath, writable: true);
            using var user = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);

            if (enabled)
            {
                var exe = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(exe)) return false;
                if (machine is null) return false;

                machine.SetValue(ValueName, $"\"{exe}\" --startup", RegistryValueKind.String);

                // 迁移旧版本的 HKCU 值，避免重复启动
                user?.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            else
            {
                machine?.DeleteValue(ValueName, throwOnMissingValue: false);
                user?.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}

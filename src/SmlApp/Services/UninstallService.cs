using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;
using SmlApp.Services.VirtualAdapter;

namespace SmlApp.Services;

/// <summary>
/// 安装与卸载相关的注册表约定、网络状态恢复和清理脚本。
/// 安装器 SmlInstaller 使用同一套键名，改动时两边要同步。
/// </summary>
public static class UninstallService
{
    /// <summary>HKLM 下的安装标记：普通学生账户无法删除，用于判断"这台机器是否由安装包装过"。</summary>
    public const string ProductKeyPath = @"SOFTWARE\SML\SmlApp";

    /// <summary>控制面板「应用和功能」中的卸载入口（HKLM，所有用户可见，仅管理员可移除）。</summary>
    public const string UninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SmlApp";

    public const string ShortcutName = "教室一体机管家";

    public static bool IsProvisioned
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(ProductKeyPath);
                return key is not null;
            }
            catch
            {
                return false;
            }
        }
    }

    public static string? ReadInstalledDir()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ProductKeyPath);
            return key?.GetValue("InstallDir") as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 卸载前恢复可能残留的网络接管状态。
    /// 两个管理器的构造函数都会检测备份文件并自动还原，避免强杀进程后设备断网。
    /// </summary>
    public static void RecoverNetworkState()
    {
        try
        {
            var proxy = new SystemProxyManager();
            _ = proxy;
        }
        catch (Exception ex) { LogService.Default.Warn("uninstall", "恢复系统代理失败: " + ex.Message); }

        try
        {
            // 构造函数只做检测；必须显式调用 RecoverIfPending 才会真正执行 netsh/netsh 还原。
            var lease = new SystemDnsLease();
            lease.RecoverIfPending();
        }
        catch (Exception ex) { LogService.Default.Warn("uninstall", "恢复 DNS 接管失败: " + ex.Message); }
    }

    /// <summary>结束正在运行的主程序实例（不含当前卸载进程）。返回结束的数量。</summary>
    public static int KillRunningInstances()
    {
        var killed = 0;
        foreach (var process in Process.GetProcessesByName("SmlApp"))
        {
            if (process.Id == Environment.ProcessId) continue;
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
                killed++;
            }
            catch (Exception ex)
            {
                LogService.Default.Warn("uninstall", $"结束进程 {process.Id} 失败: {ex.Message}");
            }
            finally
            {
                process.Dispose();
            }
        }
        return killed;
    }

    /// <summary>
    /// 生成延迟清理脚本：等本进程退出后再删除安装目录、注册表与快捷方式。
    /// 数据目录位于安装目录内（data 子目录），随目录一并删除。
    /// 编码为 UTF-8 BOM + chcp 65001，保证中文路径可用。
    /// </summary>
    public static string CreateCleanupScript(string installDir)
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), "smlapp-uninstall-" + Guid.NewGuid().ToString("N")[..8] + ".cmd");

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001>nul");
        sb.AppendLine("ping 127.0.0.1 -n 3 >nul");
        sb.AppendLine("taskkill /im SmlApp.exe /f >nul 2>&1");
        sb.AppendLine("ping 127.0.0.1 -n 2 >nul");
        sb.AppendLine($"rmdir /s /q \"{installDir}\" >nul 2>&1");
        sb.AppendLine($"reg delete \"HKLM\\{ProductKeyPath}\" /f >nul 2>&1");
        sb.AppendLine($"reg delete \"HKLM\\{UninstallKeyPath}\" /f >nul 2>&1");
        sb.AppendLine("reg delete \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run\" /v SmlApp /f >nul 2>&1");
        sb.AppendLine("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v SmlApp /f >nul 2>&1");
        sb.AppendLine("schtasks /delete /tn \"\\Microsoft\\Windows\\SmlAppGuard\" /f >nul 2>&1");
        sb.AppendLine($"del /q \"%PUBLIC%\\Desktop\\{ShortcutName}.lnk\" >nul 2>&1");
        sb.AppendLine($"rmdir /s /q \"%ProgramData%\\Microsoft\\Windows\\Start Menu\\Programs\\{ShortcutName}\" >nul 2>&1");
        sb.AppendLine("del /q \"%~f0\"");

        File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(true));
        return scriptPath;
    }

    /// <summary>隐藏窗口启动清理脚本，然后由调用方退出进程。</summary>
    public static void RunCleanup(string scriptPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c \"" + scriptPath + "\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        Process.Start(psi);
    }
}

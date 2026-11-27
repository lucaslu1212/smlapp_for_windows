using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace SmlApp.Services;

/// <summary>
/// 进程守护（计划任务自愈）。
///
/// 定位：用户态没有"杀不掉"的方案（那需要签名内核驱动做 ObRegisterCallbacks），
/// 本服务解决的是"被杀之后自动回来"：
///
/// - 在 \Microsoft\Windows\SmlAppGuard 建一个计划任务，登录后每分钟触发一次
///   `SmlApp.exe --startup --guard-task`；
/// - 进程还活着时，任务实例本身就是那个进程，`IgnoreNew` 策略让重复触发被忽略；
///   若触发的是另一个实例，会先被退出标记拦住、再被单实例互斥量挡掉，静默退出不弹窗；
/// - 进程被杀后，下一次触发（≤60 秒）自动拉起，管控、代理、连接随后恢复；
/// - 教师授权正常退出时先写退出标记再禁用任务，避免"刚退出又被拉起来"；
///   下次手动启动/开机自启（没有 --guard-task 参数）会清掉标记并重新启用任务；
/// - 卸载脚本删除任务。
///
/// 边界：任务位于 \Microsoft\Windows 下，标准用户无权修改/删除；管理员可删除任务或停止
/// Task Scheduler 服务——与 ACL 方案一样，属于 Windows 权限模型决定、用户态无法封堵的边界。
/// </summary>
public static class GuardTaskService
{
    private const string TaskName = @"\Microsoft\Windows\SmlAppGuard";
    private const string TaskVersion = "1";
    private const string TaskOwnerValue = "GuardTaskUser";
    private const string TaskVersionValue = "GuardTaskVersion";
    private const int CommandTimeoutMs = 15000;

    /// <summary>教师授权退出时写入的标记。存在期间 --guard-task 启动会被拒绝，防止退出竞态复活。</summary>
    private static string ExitFlagPath => Path.Combine(AppPaths.DataRoot, "exit.flag");

    /// <summary>启动时调用：安装版确保守护任务存在、属于当前用户且为启用状态。</summary>
    public static void EnsureInstalled()
    {
        if (!UninstallService.IsProvisioned)
        {
            LogService.Default.Info("guard", "未检测到安装标记，跳过进程守护（开发版/绿色版）");
            return;
        }

        try
        {
            var user = WindowsIdentity.GetCurrent().Name;
            var exists = TaskExists();
            var ownerMatches = string.Equals(ReadRegistry(TaskOwnerValue), user, StringComparison.OrdinalIgnoreCase);
            var versionMatches = string.Equals(ReadRegistry(TaskVersionValue), TaskVersion, StringComparison.Ordinal);

            // 换了登录账户（旧任务的 Principal 不再匹配）或任务版本变化时重建。
            if (!exists || !ownerMatches || !versionMatches)
            {
                if (CreateTask(user))
                {
                    WriteRegistry(TaskOwnerValue, user);
                    WriteRegistry(TaskVersionValue, TaskVersion);
                    LogService.Default.Info("guard", $"已创建进程守护任务（登录后每分钟检查，账户 {user}）");
                }
                return;
            }

            // 上次可能是教师授权退出（任务被禁用），本次启动重新启用。
            var (code, _, err) = RunSchTasks($"/change /tn \"{TaskName}\" /enable");
            if (code != 0)
                LogService.Default.Warn("guard", $"启用守护任务失败（退出码 {code}）: {err}");
        }
        catch (Exception ex)
        {
            // 守护失败不影响主程序运行。
            LogService.Default.Error("guard", "初始化进程守护失败（继续运行）", ex);
        }
    }

    /// <summary>
    /// 教师授权退出前调用：先写退出标记（挡住正在触发的任务实例），再禁用任务。
    /// 不写标记的话，禁用瞬间已在启动的实例会在主进程释放互斥量后接管，表现为"退出后自己又回来了"。
    /// </summary>
    public static void DisableForExit()
    {
        if (!UninstallService.IsProvisioned) return;

        MarkExitFlag();

        try
        {
            var (code, _, err) = RunSchTasks($"/change /tn \"{TaskName}\" /disable");
            if (code == 0)
                LogService.Default.Info("guard", "已停用守护任务（正常退出）");
            else
                LogService.Default.Warn("guard", $"停用守护任务失败（退出码 {code}）: {err}");
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("guard", "停用守护任务失败: " + ex.Message);
        }
    }

    /// <summary>--guard-task 启动时检查：存在退出标记说明是教师授权的退出收尾期，不应复活。</summary>
    public static bool IsExitFlagPresent()
    {
        try { return File.Exists(ExitFlagPath); }
        catch { return false; }
    }

    /// <summary>手动启动或开机自启（无 --guard-task）时调用：清掉上次退出留下的标记。</summary>
    public static void ClearExitFlag()
    {
        try
        {
            if (File.Exists(ExitFlagPath)) File.Delete(ExitFlagPath);
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("guard", "清除退出标记失败: " + ex.Message);
        }
    }

    private static void MarkExitFlag()
    {
        try
        {
            File.WriteAllText(ExitFlagPath, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("guard", "写入退出标记失败: " + ex.Message);
        }
    }

    private static bool TaskExists()
    {
        var (code, _, _) = RunSchTasks($"/query /tn \"{TaskName}\"");
        return code == 0;
    }

    private static bool CreateTask(string user)
    {
        var exe = Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(exe))
        {
            LogService.Default.Warn("guard", "无法获取当前程序路径，跳过守护任务创建");
            return false;
        }

        var xml = BuildXml(
            SecurityElement.Escape(exe),
            SecurityElement.Escape(Path.GetDirectoryName(exe) ?? string.Empty),
            SecurityElement.Escape(user));

        // Task Scheduler 要求 XML 为 UTF-16（带 BOM）。
        var temp = Path.Combine(Path.GetTempPath(), "smlapp-guard-" + Guid.NewGuid().ToString("N")[..8] + ".xml");
        File.WriteAllText(temp, xml, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

        try
        {
            var (code, _, err) = RunSchTasks($"/create /tn \"{TaskName}\" /xml \"{temp}\" /f");
            if (code != 0)
            {
                LogService.Default.Warn("guard", $"创建守护任务失败（退出码 {code}）: {err}");
                return false;
            }
            return true;
        }
        finally
        {
            try { File.Delete(temp); } catch { /* 临时文件清理失败无影响 */ }
        }
    }

    private static string BuildXml(string exePath, string workingDir, string userId) => $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>教室一体机管家运行守护：登录后每分钟检查一次，进程不在则拉起（--startup 与单实例机制保证不会重复开窗口）</Description>
    <URI>{TaskName}</URI>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Repetition>
        <Interval>PT1M</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{userId}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{exePath}</Command>
      <Arguments>--startup --guard-task</Arguments>
      <WorkingDirectory>{workingDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";

    private static string? ReadRegistry(string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(UninstallService.ProductKeyPath);
            return key?.GetValue(name) as string;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteRegistry(string name, string value)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(UninstallService.ProductKeyPath, writable: true);
            key?.SetValue(name, value, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("guard", $"写入注册表 {name} 失败: {ex.Message}");
        }
    }

    private static (int Code, string StdOut, string StdErr) RunSchTasks(string arguments)
    {
        var psi = new ProcessStartInfo("schtasks.exe", arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 schtasks.exe");

        // 必须并发读管道 + 限时等待：
        // 旧写法先同步 ReadToEnd() 再 WaitForExit，一旦 schtasks 卡住（任务计划服务繁忙、
        // 提示交互权限等），ReadToEnd 会无限期阻塞 —— CommandTimeoutMs 根本不会生效，
        // 表现为启动时程序直接卡死、窗口永不出现。
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(CommandTimeoutMs))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { process.WaitForExit(2000); } catch { }
            throw new TimeoutException("schtasks 执行超时");
        }

        // 进程已退出，管道读端会在极短时间内结束；这里再设上限，避免异常句柄导致无限等待。
        Task.WaitAll(new Task[] { stdoutTask, stderrTask }, 2000);
        var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
        var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;

        return (process.ExitCode, stdout.Trim(), stderr.Trim());
    }
}

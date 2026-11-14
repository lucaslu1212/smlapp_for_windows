using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SmlApp.Services;

/// <summary>
/// 电源与锁屏操作。属于高危指令，调用方必须先确认消息来源可信（服务器令牌校验）。
/// </summary>
public static class PowerControl
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    public static bool Lock()
    {
        try
        {
            return LockWorkStation();
        }
        catch
        {
            return false;
        }
    }

    public static bool Shutdown(int delaySeconds = 0) => RunShutdown("/s", delaySeconds);
    public static bool Restart(int delaySeconds = 0) => RunShutdown("/r", delaySeconds);
    public static bool Abort() => RunShutdown("/a", 0, withDelay: false);

    private static bool RunShutdown(string action, int delaySeconds, bool withDelay = true)
    {
        try
        {
            var args = withDelay ? $"{action} /f /t {Math.Clamp(delaySeconds, 0, 600)}" : action;
            var info = new ProcessStartInfo("shutdown.exe", args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using var process = Process.Start(info);
            return process is not null;
        }
        catch
        {
            return false;
        }
    }
}

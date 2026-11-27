using System.IO;

namespace SmlApp.Services;

/// <summary>按天滚动的简易日志，保留最近 7 天。全部写在数据目录内，不碰系统盘。</summary>
public sealed class LogService
{
    private static readonly object Gate = new();
    private static LogService? _default;

    public static LogService Default => _default ??= new LogService();

    /// <summary>新日志行，供界面实时展示。</summary>
    public event EventHandler<string>? LineAppended;

    public void Info(string tag, string message) => Write("INFO", tag, message);
    public void Warn(string tag, string message) => Write("WARN", tag, message);

    public void Error(string tag, string message, Exception? ex = null)
        => Write("ERROR", tag, ex is null ? message : $"{message} :: {ex.GetType().Name}: {ex.Message}");

    private void Write(string level, string tag, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{level,-5}] [{tag}] {message}";
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogDirectory);
                var path = Path.Combine(AppPaths.LogDirectory, $"app-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch
            {
                // 日志失败不能影响主流程
            }
        }

        // 订阅方（界面日志面板）必须异步投递：
        // 旧实现若订阅方切到 UI 线程同步等待，而 UI 线程正在调用会写日志的方法（例如保存配置、
        // 打开对话框），就会立刻自锁 —— 日志量一大就表现为整窗卡死。
        try
        {
            var handler = LineAppended;
            if (handler is null) return;

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                handler.Invoke(this, line);
                return;
            }

            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

            dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                (Action)(() =>
                {
                    try { handler.Invoke(this, line); }
                    catch { /* 订阅者异常忽略 */ }
                }));
        }
        catch
        {
            // 订阅者异常忽略
        }
    }

    private static void Trim()
    {
        try
        {
            var files = new DirectoryInfo(AppPaths.LogDirectory)
                .GetFiles("app-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(7);

            foreach (var f in files)
            {
                f.Delete();
            }
        }
        catch
        {
            // 忽略
        }
    }

    static LogService()
    {
        // 每天第一次写日志时顺手清理过期文件
        Trim();
    }
}

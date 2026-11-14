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

        try
        {
            LineAppended?.Invoke(this, line);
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

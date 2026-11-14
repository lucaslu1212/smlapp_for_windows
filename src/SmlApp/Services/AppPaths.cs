using System.IO;

namespace SmlApp.Services;

/// <summary>
/// 运行时数据目录。
/// 优先级：SMLAPP_DATA 环境变量 → 开发机既有工作区目录（存在 config.json 时）→ 程序目录旁 data。
/// 安装版的数据随安装目录走（自包含，卸载即清理），不写系统盘用户目录。
/// </summary>
public static class AppPaths
{
    private const string OverrideEnv = "SMLAPP_DATA";

    public static string DataRoot { get; } = ResolveDataRoot();

    public static string ConfigFile => Path.Combine(DataRoot, "config.json");
    public static string RecordsFile => Path.Combine(DataRoot, "records.json");
    public static string OtpCodesFile => Path.Combine(DataRoot, "otp-codes.json");
    public static string OtpUsageFile => Path.Combine(DataRoot, "otp-usage.json");
    public static string LogDirectory => Path.Combine(DataRoot, "logs");

    private static string ResolveDataRoot()
    {
        var custom = Environment.GetEnvironmentVariable(OverrideEnv);
        if (!string.IsNullOrWhiteSpace(custom))
        {
            var full = Path.GetFullPath(custom);
            if (TryEnsure(full)) return full;
        }

        // 开发机：工作区数据目录已有配置时继续沿用，保持历史数据、日志与授权码连续。
        const string devRoot = @"D:\smlapp\windows\data";
        if (File.Exists(Path.Combine(devRoot, "config.json")) && TryEnsure(devRoot))
            return devRoot;

        // 安装版：数据放在程序目录的 data 子目录，整个安装文件夹自包含，卸载即清理。
        var beside = Path.Combine(AppContext.BaseDirectory, "data");
        if (TryEnsure(beside)) return beside;

        TryEnsure(devRoot);
        return devRoot;
    }

    private static bool TryEnsure(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void EnsureAll()
    {
        try
        {
            Directory.CreateDirectory(DataRoot);
            Directory.CreateDirectory(LogDirectory);
        }
        catch
        {
            // 目录不可用时只能放弃，后续写文件处均有兜底
        }
    }
}

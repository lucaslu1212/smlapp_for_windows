using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SmlInstaller;

/// <summary>
/// 教室一体机管家安装程序。
/// 把嵌入的 payload.zip（主程序 + mihomo 内核）解压到用户选择的目录，
/// 创建快捷方式并写入卸载注册表项。卸载入口指向 SmlApp.exe --uninstall（需教师授权）。
/// </summary>
internal sealed class InstallerForm : Form
{
    private const string AppDisplayName = "教室一体机管家";
    private const string PayloadResource = "payload.zip";
    private const string ProductKeyPath = @"SOFTWARE\SML\SmlApp";
    private const string UninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\SmlApp";

    private readonly TextBox _pathBox;
    private readonly Button _browseButton;
    private readonly Button _installButton;
    private readonly Button _cancelButton;
    private readonly CheckBox _desktopShortcut;
    private readonly CheckBox _launchAfter;
    private readonly CheckBox _autoStart;
    private readonly ProgressBar _progress;
    private readonly Label _status;
    private readonly Label _warning;

    private CancellationTokenSource? _cts;
    private bool _installing;

    public InstallerForm()
    {
        Text = AppDisplayName + " · 安装";
        ClientSize = new Size(584, 424);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 9F);

        // 标题栏/任务栏图标：提取本 exe 内嵌的应用图标；失败时使用系统默认。
        try
        {
            var exe = Application.ExecutablePath;
            if (!string.IsNullOrWhiteSpace(exe))
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
        }
        catch
        {
            // 忽略，使用 WinForms 默认图标
        }

        var title = new Label
        {
            Text = "安装教室一体机管家",
            Font = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold),
            ForeColor = Color.FromArgb(0x1A, 0x1A, 0x1A),
            Location = new Point(28, 22),
            Size = new Size(520, 34),
        };

        var desc = new Label
        {
            Text = "将程序与 mihomo 内核安装到本机。请选择安装目录（建议非系统盘）。\n" +
                   "安装后首次运行需要管理员权限；卸载需要教师授权。",
            ForeColor = Color.FromArgb(0x68, 0x70, 0x79),
            Location = new Point(28, 60),
            Size = new Size(528, 40),
        };

        var pathLabel = new Label
        {
            Text = "安装目录",
            ForeColor = Color.FromArgb(0x4A, 0x50, 0x55),
            Location = new Point(28, 108),
            Size = new Size(120, 22),
        };

        _pathBox = new TextBox
        {
            Location = new Point(28, 132),
            Size = new Size(428, 26),
            Text = DefaultInstallDir(),
        };

        _browseButton = new Button
        {
            Text = "浏览…",
            Location = new Point(464, 131),
            Size = new Size(92, 27),
            FlatStyle = FlatStyle.System,
        };
        _browseButton.Click += (_, _) => BrowseFolder();

        _desktopShortcut = new CheckBox
        {
            Text = "在桌面创建快捷方式（当前所有用户可见）",
            Checked = true,
            Location = new Point(28, 172),
            Size = new Size(400, 22),
            ForeColor = Color.FromArgb(0x4A, 0x50, 0x55),
        };

        _launchAfter = new CheckBox
        {
            Text = "安装完成后启动程序",
            Checked = true,
            Location = new Point(28, 198),
            Size = new Size(300, 22),
            ForeColor = Color.FromArgb(0x4A, 0x50, 0x55),
        };

        _autoStart = new CheckBox
        {
            Text = "开机自动启动（所有用户，登录后自动运行到托盘）",
            Checked = true,
            Location = new Point(28, 222),
            Size = new Size(460, 22),
            ForeColor = Color.FromArgb(0x4A, 0x50, 0x55),
        };

        _warning = new Label
        {
            Text = string.Empty,
            ForeColor = Color.FromArgb(0xA1, 0x6B, 0x2D),
            Location = new Point(28, 252),
            Size = new Size(528, 34),
        };

        _progress = new ProgressBar
        {
            Location = new Point(28, 292),
            Size = new Size(528, 16),
            Style = ProgressBarStyle.Continuous,
        };

        _status = new Label
        {
            Text = "准备就绪",
            ForeColor = Color.FromArgb(0x8A, 0x90, 0x94),
            Location = new Point(28, 314),
            Size = new Size(528, 20),
            AutoEllipsis = true,
        };

        _installButton = new Button
        {
            Text = "安装",
            Location = new Point(392, 344),
            Size = new Size(164, 38),
            BackColor = Color.FromArgb(0x07, 0xC1, 0x60),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold),
        };
        _installButton.FlatAppearance.BorderSize = 0;
        _installButton.Click += async (_, _) => await InstallAsync();

        _cancelButton = new Button
        {
            Text = "取消",
            Location = new Point(300, 344),
            Size = new Size(82, 38),
            FlatStyle = FlatStyle.System,
        };
        _cancelButton.Click += (_, _) =>
        {
            if (_installing) _cts?.Cancel();
            else Close();
        };

        Controls.AddRange(new Control[]
        {
            title, desc, pathLabel, _pathBox, _browseButton,
            _desktopShortcut, _launchAfter, _autoStart, _warning, _progress, _status,
            _installButton, _cancelButton,
        });

        var existing = ReadInstalledDir();
        if (!string.IsNullOrWhiteSpace(existing))
        {
            _warning.Text = $"检测到已安装：{existing}\n继续安装到新目录会覆盖卸载记录。";
            _pathBox.Text = existing;
        }
    }

    private void BrowseFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择安装目录",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_pathBox.Text) ? _pathBox.Text : DefaultInstallDir(),
            ShowNewFolderButton = true,
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
            _pathBox.Text = dialog.SelectedPath;
    }

    private async Task InstallAsync()
    {
        if (_installing) return;

        var dir = _pathBox.Text.Trim();
        if (dir.Length == 0)
        {
            MessageBox.Show(this, "请选择安装目录。", AppDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            dir = Path.GetFullPath(dir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "安装目录无效：" + ex.Message, AppDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (IsRootDirectory(dir))
        {
            MessageBox.Show(this, "请不要直接安装到磁盘根目录，请使用子目录（如 D:\\SmlApp）。",
                AppDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var target = Path.Combine(dir, "SmlApp.exe");
        if (File.Exists(target))
        {
            var overwrite = MessageBox.Show(this,
                $"目标目录已存在程序：\n{dir}\n\n继续将覆盖安装（保留 data 子目录中的既有配置）。是否继续？",
                "覆盖安装", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (overwrite != DialogResult.Yes) return;
        }

        var running = Process.GetProcessesByName("SmlApp");
        if (running.Length > 0)
        {
            var close = MessageBox.Show(this,
                "检测到程序正在运行。安装前需要先关闭它，是否立即结束进程？",
                "关闭运行中的程序", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (close != DialogResult.Yes) return;

            foreach (var process in running)
            {
                try { process.Kill(entireProcessTree: true); process.WaitForExit(5000); }
                catch { /* 忽略单个失败 */ }
                finally { process.Dispose(); }
            }
            await Task.Delay(800);
        }

        SetInstalling(true);
        _cts = new CancellationTokenSource();

        try
        {
            _status.Text = "正在解压程序文件…";
            var progress = new Progress<(int Percent, string Current)>(p =>
            {
                _progress.Value = Math.Clamp(p.Percent, 0, 100);
                _status.Text = $"正在安装：{p.Current}";
            });

            await Task.Run(() => ExtractPayload(dir, progress, _cts.Token));

            var exePath = Path.Combine(dir, "SmlApp.exe");
            if (!File.Exists(exePath))
                throw new InvalidOperationException("安装包内容不完整：未找到 SmlApp.exe。请用 tools/build-installer.ps1 重新生成安装包。");

            _status.Text = "正在创建快捷方式…";
            CreateShortcuts(exePath);

            _status.Text = "正在写入卸载信息…";
            WriteRegistry(dir, exePath, _autoStart.Checked);

            _progress.Value = 100;
            _status.Text = "安装完成";

            var launch = _launchAfter.Checked;
            var finish = MessageBox.Show(this,
                $"安装完成。\n\n安装目录：{dir}\n\n卸载可在「应用和功能」中发起，需要教师一次性密码或在线批准。",
                AppDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);

            if (launch)
            {
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = exePath, WorkingDirectory = dir, UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "启动程序失败：" + ex.Message, AppDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }

            Close();
        }
        catch (OperationCanceledException)
        {
            _status.Text = "安装已取消";
            SetInstalling(false);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "安装失败：\n" + ex.Message, AppDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            _status.Text = "安装失败";
            SetInstalling(false);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void SetInstalling(bool installing)
    {
        _installing = installing;
        _installButton.Enabled = !installing;
        _browseButton.Enabled = !installing;
        _pathBox.Enabled = !installing;
        _desktopShortcut.Enabled = !installing;
        _launchAfter.Enabled = !installing;
        _autoStart.Enabled = !installing;
        _cancelButton.Text = installing ? "中止" : "取消";
        if (!installing) _progress.Value = 0;
    }

    private static void ExtractPayload(string targetDir, IProgress<(int, string)> progress, CancellationToken token)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResource)
            ?? throw new InvalidOperationException("安装包内缺少程序文件（payload.zip）。请使用 tools/build-installer.ps1 重新生成安装包。");

        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        if (entries.Count == 0)
            throw new InvalidOperationException("安装包内容为空。");

        Directory.CreateDirectory(targetDir);
        var root = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        for (var i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();

            var entry = entries[i];
            var dest = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装包包含非法路径：" + entry.FullName);

            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            entry.ExtractToFile(dest, overwrite: true);
            progress.Report(((i + 1) * 100 / entries.Count, entry.FullName));
        }
    }

    private void CreateShortcuts(string exePath)
    {
        var publicDesktop = Environment.GetEnvironmentVariable("PUBLIC");
        if (_desktopShortcut.Checked && !string.IsNullOrWhiteSpace(publicDesktop))
        {
            var desktopDir = Path.Combine(publicDesktop, "Desktop");
            if (Directory.Exists(desktopDir))
                CreateShortcut(Path.Combine(desktopDir, AppDisplayName + ".lnk"), exePath);
        }

        var startMenu = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            "Programs", AppDisplayName);
        Directory.CreateDirectory(startMenu);
        CreateShortcut(Path.Combine(startMenu, AppDisplayName + ".lnk"), exePath);
    }

    private static void CreateShortcut(string lnkPath, string targetPath)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("当前系统不支持创建快捷方式（WScript.Shell 不可用）。");

        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell is null) throw new InvalidOperationException("创建快捷方式失败。");

            dynamic dynShell = shell;
            dynamic link = dynShell.CreateShortcut(lnkPath);
            link.TargetPath = targetPath;
            link.WorkingDirectory = Path.GetDirectoryName(targetPath) ?? string.Empty;
            link.IconLocation = targetPath + ",0";
            link.Description = AppDisplayName;
            link.Save();
        }
        finally
        {
            if (shell is not null) Marshal.ReleaseComObject(shell);
        }
    }

    private static void WriteRegistry(string installDir, string exePath, bool autoStart)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

        using (var product = Registry.LocalMachine.CreateSubKey(ProductKeyPath))
        {
            if (product is null) throw new InvalidOperationException("无法写入注册表（需要管理员权限）。");
            product.SetValue("InstallDir", installDir);
            product.SetValue("Version", version);
            product.SetValue("Provisioned", 1, RegistryValueKind.DWord);
            product.SetValue("InstalledAt", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        }

        // 开机自启：HKLM Run，所有用户登录都会启动；--startup 让程序直接最小化到托盘
        using (var run = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", writable: true))
        {
            if (run is null) throw new InvalidOperationException("无法写入开机自启注册表项。");
            if (autoStart)
                run.SetValue("SmlApp", $"\"{exePath}\" --startup", RegistryValueKind.String);
            else
                run.DeleteValue("SmlApp", throwOnMissingValue: false);
        }

        using var uninstall = Registry.LocalMachine.CreateSubKey(UninstallKeyPath);
        if (uninstall is null) throw new InvalidOperationException("无法写入卸载注册表项。");

        uninstall.SetValue("DisplayName", AppDisplayName);
        uninstall.SetValue("DisplayVersion", version);
        uninstall.SetValue("Publisher", "SML");
        uninstall.SetValue("InstallLocation", installDir);
        uninstall.SetValue("DisplayIcon", exePath);
        uninstall.SetValue("UninstallString", $"\"{exePath}\" --uninstall");
        uninstall.SetValue("NoModify", 1, RegistryValueKind.DWord);
        uninstall.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        uninstall.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        try
        {
            var sizeKb = (int)Math.Min(int.MaxValue,
                new DirectoryInfo(installDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024);
            uninstall.SetValue("EstimatedSize", sizeKb, RegistryValueKind.DWord);
        }
        catch
        {
            // 体积统计失败不影响安装
        }
    }

    private static string? ReadInstalledDir()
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

    private static bool IsRootDirectory(string dir)
    {
        var trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length <= 2 || string.Equals(trimmed, Path.GetPathRoot(dir)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }

    private static string DefaultInstallDir()
    {
        // 优先 D 盘（避免系统盘占用与权限干扰）；没有可写的 D 盘时退回 Program Files。
        if (CanWrite(@"D:\")) return @"D:\SmlApp";
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SmlApp");
    }

    private static bool CanWrite(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return false;
            var probe = Path.Combine(root, ".smlapp-write-test-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(probe);
            Directory.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

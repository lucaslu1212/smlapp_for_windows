using System.Drawing;
using System.Windows;
using Microsoft.Win32;
using SmlApp.Services;

namespace SmlApp;

public partial class App : System.Windows.Application
{
    // 单实例：同一登录会话只允许一个进程接管 8878/7890/9090 端口、data 目录与系统代理。
    // 第二个实例通过命名事件请已有实例把窗口唤到前台，然后自行退出。
    private const string SingleInstanceMutexName = @"Local\SmlApp.SingleInstance.82F6D1C4";
    private const string ActivateEventName = @"Local\SmlApp.Activate.82F6D1C4";

    private AppRuntime? _runtime;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private string _trayTooltip = "教室一体机管家";
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateSignal;
    private CancellationTokenSource? _activateCts;

    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            LogService.Default.Error("app", "未处理的 UI 异常", e.Exception);
            MessageBox.Show("程序遇到错误，详细信息已写入 D 盘数据目录日志。\n" + e.Exception.Message,
                "教室一体机管家", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                LogService.Default.Error("app", "未处理的后台异常", ex);
        };

        SessionEnding += (_, _) =>
        {
            try
            {
                // 会话结束（关机/注销）时 Windows 只给很短的时间。
                // GetAwaiter().GetResult() 在 UI 线程上会与异步续延互相等待，
                // 既可能死锁、又会拖到超时被杀；这里设一个硬上限，超时就放弃清理。
                var stop = _runtime?.StopAsync();
                if (stop is not null && !stop.Wait(TimeSpan.FromSeconds(8)))
                    LogService.Default.Warn("app", "会话结束时清理超时，已跳过");
            }
            catch (Exception ex)
            {
                LogService.Default.Error("app", "Windows 会话结束时停止服务失败", ex);
            }
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 受控卸载模式：不启动任何服务（代理、内核、连接），只显示教师授权窗口。
        // 由安装器写入的卸载入口调用：SmlApp.exe --uninstall
        if (e.Args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            var uninstall = new Views.UninstallWindow();
            MainWindow = uninstall;
            uninstall.Show();
            return;
        }

        var guardTaskLaunch = e.Args.Any(a => a.Equals("--guard-task", StringComparison.OrdinalIgnoreCase));

        // 计划任务触发的守护启动：存在退出标记说明是教师授权的退出收尾期，不要复活。
        if (guardTaskLaunch && GuardTaskService.IsExitFlagPresent())
        {
            Shutdown();
            return;
        }

        // 手动启动或开机自启（无 --guard-task）时清掉上次退出留下的标记。
        if (!guardTaskLaunch)
            GuardTaskService.ClearExitFlag();

        var startupLaunch = e.Args.Any(a => a.Equals("--startup", StringComparison.OrdinalIgnoreCase));

        // 单实例：重复启动会抢占同一组端口、同写一份 data，并重复接管系统代理与 DNS。
        if (!TryAcquireSingleInstance())
        {
            // 开机自启触发的重复实例静默退出；用户手动双击快捷方式则唤起已有窗口。
            if (!startupLaunch) SignalExistingInstance();
            Shutdown();
            return;
        }

        // 运行时设置在 D 盘程序数据目录读取；不从 C 盘加载服务配置。
        _runtime = new AppRuntime();

        // 启动拆成两段，避免「某项慢操作把窗口卡在未显示状态」：
        //   1) LoadLocalState：只读三个小 JSON，毫秒级，必须在建窗口前完成（界面要显示这些数据）；
        //   2) StartBackgroundAsync：ACL 整树加固、schtasks 计划任务、代理监听、系统代理接管、WS 连接，
        //      这些可能各耗时数十秒，全部放到线程池，窗口先出现再说。
        try
        {
            _runtime.LoadLocalState();
        }
        catch (Exception ex)
        {
            // 本地状态读不出来也要进界面，服务层用默认配置即可。
            LogService.Default.Error("app", "加载本地状态失败，使用默认配置", ex);
        }

        _mainWindow = new MainWindow(_runtime, startupLaunch);
        MainWindow = _mainWindow;
        _mainWindow.Show();

        InitializeTrayIcon();
        StartActivationListener();

        StartBackgroundServices();
    }

    /// <summary>
    /// 在后台启动较重服务，并给整体加时间上限。
    /// 任何一项卡住都只记录日志，不阻塞界面；用户仍可正常操作。
    /// </summary>
    private void StartBackgroundServices()
    {
        var runtime = _runtime;
        if (runtime is null) return;

        _ = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try
            {
                await runtime.StartBackgroundAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LogService.Default.Warn("app", "后台服务启动超时（3 分钟），已跳过剩余步骤");
            }
            catch (Exception ex)
            {
                LogService.Default.Error("app", "后台服务启动失败", ex);
            }
        });
    }

    private void InitializeTrayIcon()
    {
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = _trayTooltip,
            Visible = true,
            ContextMenuStrip = new System.Windows.Forms.ContextMenuStrip(),
        };

        var menu = _trayIcon.ContextMenuStrip;
        menu.Items.Add("打开教室管理", null, (_, _) => ShowMainWindow());
        menu.Items.Add("连接状态", null, (_, _) =>
        {
            var state = _runtime?.Client.IsConnected == true ? "已连接" : "未连接";
            _trayIcon?.ShowBalloonTip(2000, "教室一体机管家", state, System.Windows.Forms.ToolTipIcon.Info);
        });
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, async (_, _) => await ExitAsync());

        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    /// <summary>托盘图标：从 exe 提取应用图标；失败时退回系统默认。</summary>
    private static System.Drawing.Icon LoadAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
            {
                var icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                if (icon is not null) return icon;
            }
        }
        catch
        {
            // 提取失败不影响运行
        }
        return SystemIcons.Application;
    }

    /// <summary>占用命名互斥量；已有实例在运行时返回 false。</summary>
    private bool TryAcquireSingleInstance()
    {
        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
            if (!createdNew)
            {
                _instanceMutex.Dispose();
                _instanceMutex = null;
                return false;
            }

            // AutoReset：主实例若还在启动阶段（尚未开始等待），信号会保留到第一次 WaitOne。
            _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            return true;
        }
        catch (Exception ex)
        {
            // 命名内核对象不可用时降级为允许多实例，避免程序彻底打不开。
            LogService.Default.Error("app", "单实例检测失败，按多实例启动", ex);
            _instanceMutex?.Dispose();
            _instanceMutex = null;
            return true;
        }
    }

    /// <summary>通知已有实例把窗口调到前台。</summary>
    private static void SignalExistingInstance()
    {
        try
        {
            // 命名事件若尚未创建，这里会创建同名对象；主实例随后打开的是同一个对象。
            using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            signal.Set();
        }
        catch (Exception ex)
        {
            LogService.Default.Error("app", "唤起已有实例失败", ex);
        }
    }

    private void StartActivationListener()
    {
        if (_activateSignal is null) return;

        _activateCts = new CancellationTokenSource();
        var token = _activateCts.Token;
        var signal = _activateSignal;

        _ = Task.Run(() =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (signal.WaitOne(500))
                        _ = Dispatcher.InvokeAsync(ShowMainWindow);
                }
            }
            catch (ObjectDisposedException)
            {
                // 正在退出，事件已释放。
            }
            catch (Exception ex)
            {
                LogService.Default.Error("app", "等待唤起信号失败", ex);
            }
        });

        // 启动阶段（连接服务器、创建界面）可能已经有人发过信号，这里补一次。
        if (signal.WaitOne(0))
            ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;

        try
        {
            if (!_mainWindow.IsVisible) _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;

            // 托盘进程里 Activate 常常抢不到前台，切换 Topmost 才能可靠置顶。
            _mainWindow.Activate();
            _mainWindow.Topmost = true;
            _mainWindow.Topmost = false;
            _mainWindow.Focus();
        }
        catch (InvalidOperationException)
        {
            // 窗口已经关闭（正在退出），忽略。
        }
    }

    public void UpdateTrayTooltip(string tooltip)
    {
        _trayTooltip = tooltip.Length <= 63 ? tooltip : tooltip[..63];
        if (_trayIcon is not null) _trayIcon.Text = _trayTooltip;
    }

    private async Task ExitAsync()
    {
        // 退出保护生效时，托盘退出同样需要教师授权；先把主窗口唤到前台再弹授权框。
        if (_runtime is not null && _runtime.Settings.Settings.ExitProtectionEnabled)
        {
            ShowMainWindow();
            var dialog = new Views.ExitAuthDialog(_runtime) { Owner = _mainWindow };
            if (dialog.ShowDialog() != true) return;
            LogService.Default.Warn("app", "退出程序已获教师授权：" + dialog.AuthorizedBy);
        }

        // 先停用守护任务，避免退出后又被计划任务拉起。
        GuardTaskService.DisableForExit();

        try
        {
            if (_runtime is not null) await _runtime.DisposeAsync();
        }
        catch (Exception ex)
        {
            LogService.Default.Error("app", "退出清理失败", ex);
        }

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateCts?.Cancel();
        _activateCts?.Dispose();
        _activateCts = null;

        _activateSignal?.Dispose();
        _activateSignal = null;

        if (_instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); }
            catch { /* 未持有或已释放 */ }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        base.OnExit(e);
    }
}

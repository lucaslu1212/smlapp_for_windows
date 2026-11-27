using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using SmlApp.Models;
using SmlApp.Services;
using SmlApp.Services.Network;
using SmlApp.ViewModels;
using SmlApp.Views;

namespace SmlApp;

public partial class MainWindow : Window
{
    private readonly AppRuntime _runtime;
    private readonly ChatPageViewModel _chat;
    private readonly ObservableCollection<BlockRecord> _visibleRecords = new();
    private readonly DispatcherTimer _pulseTimer;
    private readonly bool _startupLaunch;
    private bool _allowClose;
    private bool _loadingSettings;
    private string _currentPage = "chat";
    private string _originalProxyUrl = string.Empty;

    public MainWindow(AppRuntime runtime, bool startupLaunch = false)
    {
        InitializeComponent();

        _runtime = runtime;
        _startupLaunch = startupLaunch;
        _chat = new ChatPageViewModel(runtime);
        DataContext = new MainViewModel(_chat);
        RecordsGrid.ItemsSource = _visibleRecords;

        // 切换会话时同步标题栏
        _chat.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ChatPageViewModel.SelectedConversation) && _currentPage == "chat")
                HeaderTitle.Text = _chat.SelectedConversation?.Title ?? "消息";
        };

        _pulseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pulseTimer.Tick += (_, _) => UpdateDiagnostics();
        _pulseTimer.Start();

        _runtime.Client.StateChanged += Client_StateChanged;
        _runtime.Commands.CallRequested += Commands_CallRequested;
        _runtime.Commands.NoticeRequested += Commands_NoticeRequested;
        _runtime.Commands.PolicyUpdated += Commands_PolicyUpdated;
        _runtime.Commands.ActivityLogged += Commands_ActivityLogged;
        _runtime.Records.Added += Records_Added;
        _runtime.Records.Cleared += Records_Cleared;
        _runtime.AppGuard.Blocked += AppGuard_Blocked;
        _runtime.Proxy.Blocked += Proxy_Blocked;
        _runtime.VirtualAdapter.Blocked += VirtualAdapter_Blocked;
        _runtime.VirtualAdapter.StatusChanged += VirtualAdapter_StatusChanged;
        _runtime.Network.Kernel.StateChanged += (_, _) => PostToUi(UpdateKernelUi);
        _runtime.Network.PolicyApplied += (_, _) => PostToUi(UpdateKernelUi);
        _runtime.Settings.Changed += Settings_Changed;
        _runtime.Otp.Changed += Otp_Changed;

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        LoadSettingsIntoUi();
        LoadRecords();
        ShowPage("chat");
        UpdateDiagnostics();

        if (_startupLaunch && _runtime.Settings.Settings.MinimizeToTray)
        {
            Hide();
            UpdateTrayTooltip();
        }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;

        if (_runtime.Settings.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            UpdateTrayTooltip();
            return;
        }

        e.Cancel = true;

        // 退出保护生效：必须教师授权（一次性密码或在线批准）才能退出，替代普通确认框。
        if (_runtime.Settings.Settings.ExitProtectionEnabled)
        {
            var dialog = new ExitAuthDialog(_runtime) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                LogService.Default.Warn("app", "退出程序已获教师授权：" + dialog.AuthorizedBy);
                _ = CloseApplicationAsync();
            }
            return;
        }

        var result = MessageBox.Show(
            this,
            "退出后将停止本地代理与程序管控，并还原本程序接管的系统代理与 DNS。确定退出吗？",
            "退出教室管理",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
            _ = CloseApplicationAsync();
    }

    private async Task CloseApplicationAsync()
    {
        _allowClose = true;
        _pulseTimer.Stop();

        // 先停用守护任务，否则退出后 1 分钟内会被计划任务重新拉起。
        GuardTaskService.DisableForExit();

        await _runtime.DisposeAsync();
        Application.Current.Shutdown();
    }

    private void NavChat_Click(object sender, RoutedEventArgs e) => ShowPage("chat");
    private void NavPolicy_Click(object sender, RoutedEventArgs e) { LoadPolicyIntoUi(); ShowPage("policy"); }
    private void NavRecords_Click(object sender, RoutedEventArgs e) { LoadRecords(); ShowPage("records"); }
    private void NavSettings_Click(object sender, RoutedEventArgs e) { LoadSettingsIntoUi(); ShowPage("settings"); }

    private void ShowPage(string page)
    {
        _currentPage = page;
        ChatPage.Visibility = page == "chat" ? Visibility.Visible : Visibility.Collapsed;
        PolicyPage.Visibility = page == "policy" ? Visibility.Visible : Visibility.Collapsed;
        RecordsPage.Visibility = page == "records" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;

        SetNavActive(NavChat, page == "chat");
        SetNavActive(NavPolicy, page == "policy");
        SetNavActive(NavRecords, page == "records");
        SetNavActive(NavSettings, page == "settings");

        if (page == "chat") HeaderTitle.Text = _chat.SelectedConversation?.Title ?? "消息";
        else HeaderTitle.Text = page switch
        {
            "policy" => "管控策略",
            "records" => "拦截记录",
            "settings" => "设置",
            _ => "教室管理",
        };
    }

    private static void SetNavActive(Button button, bool active)
    {
        button.Background = active ? new SolidColorBrush(Color.FromRgb(50, 55, 59)) : Brushes.Transparent;
        button.Foreground = active ? Brushes.White : new SolidColorBrush(Color.FromRgb(190, 193, 197));
    }

    private void LoadSettingsIntoUi()
    {
        var settings = _runtime.Settings.Settings;
        _loadingSettings = true;
        try
        {
            DeviceNameBox.Text = settings.DeviceName;
            ClassroomBox.Text = settings.Classroom;
            ProxyPortBox.Text = settings.ProxyPort.ToString();
            ServerUrlBox.Text = settings.ServerUrl;
            _originalProxyUrl = settings.ServerUrl;
            TokenBox.Password = settings.Token;
            DeviceNameText.Text = string.IsNullOrWhiteSpace(settings.DeviceName) ? Environment.MachineName : settings.DeviceName;
            DeviceClassText.Text = string.IsNullOrWhiteSpace(settings.Classroom) ? "尚未配置教室" : settings.Classroom;
            StartupCheckBox.IsChecked = StartupService.IsEnabled;
            RequireOtpOnExitCheckBox.IsChecked = settings.RequireOtpOnExit;
            RequireOtpOnExitCheckBox.ToolTip = !settings.HasServerConfig
                ? "尚未配置服务器地址与设备码，保护暂不生效"
                : settings.Bound
                    ? "已绑定：退出需要一次性密码或教师在线批准"
                    : "尚未绑定：退出暂不需要授权，首次连接成功后自动生效";
        }
        finally
        {
            _loadingSettings = false;
        }

        LoadPolicyIntoUi();
    }

    private void LoadPolicyIntoUi()
    {
        var settings = _runtime.Settings.Settings;
        _loadingSettings = true;
        try
        {
            SetRadioMode(settings.AppPolicy.Mode, AppOffRadio, AppBlacklistRadio, AppWhitelistRadio);
            SetRadioMode(settings.NetworkPolicy.Mode, WebOffRadio, WebBlacklistRadio, WebWhitelistRadio);
            AppRulesBox.Text = FormatRules(settings.AppPolicy.Mode == FilterMode.Whitelist
                ? settings.AppPolicy.Whitelist : settings.AppPolicy.Blacklist);
            var network = settings.NetworkPolicy;
            WebRulesBox.Text = FormatRules(network.Mode == FilterMode.Whitelist
                ? network.DomainWhitelist : network.DomainBlacklist);
            IpRulesBox.Text = FormatRules(network.Mode == FilterMode.Whitelist
                ? network.IpWhitelist : network.IpBlacklist);

            SystemProxyCheckBox.IsChecked = settings.TakeOverSystemProxy;
            VirtualAdapterCheckBox.IsChecked = settings.VirtualAdapter.Enabled;
            TakeOverDnsCheckBox.IsChecked = settings.VirtualAdapter.TakeOverSystemDns;
            TakeOverDnsCheckBox.IsEnabled = settings.VirtualAdapter.Enabled;

            // TUN / AI
            TunEnabledCheckBox.IsChecked = settings.Clash.Enabled;
            AiEnabledCheckBox.IsChecked = settings.LocalAi.Enabled;
            AiBaseUrlBox.Text = settings.LocalAi.BaseUrl;
            AiApiKeyBox.Password = settings.LocalAi.ApiKey;
            AiModelBox.Text = settings.LocalAi.Model;
            AiEnforceCheckBox.IsChecked = settings.LocalAi.Enforce;
            AiReadPageCheckBox.IsChecked = settings.LocalAi.ReadPageContent;
            OtpStatusText.Text = _runtime.Otp.StatusText;
            UpdateKernelUi();
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private static void SetRadioMode(FilterMode mode, RadioButton off, RadioButton blacklist, RadioButton whitelist)
    {
        off.IsChecked = mode == FilterMode.Off;
        blacklist.IsChecked = mode == FilterMode.Blacklist;
        whitelist.IsChecked = mode == FilterMode.Whitelist;
    }

    private static string FormatRules(IEnumerable<string> rules) => string.Join(Environment.NewLine, rules);

    private static List<string> ParseRules(string text)
        => text.Split(new[] { '\r', '\n', ',', ';', '，', '；', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void LoadRecords()
    {
        _visibleRecords.Clear();
        // Records 现在返回快照副本，遍历期间后台线程继续插入也不会破坏这次刷新。
        foreach (var record in _runtime.Records.Records.OrderByDescending(r => r.At))
            _visibleRecords.Add(record);
        RecordCountText.Text = $"共 {_visibleRecords.Count} 条记录";
    }

    private void Draft_KeyDown(object sender, KeyEventArgs e)
    {
        // Enter 发送；Ctrl+Enter 换行。
        if (e.Key == Key.Enter && Keyboard.Modifiers != ModifierKeys.Control)
        {
            if (DataContext is MainViewModel vm && vm.Chat.SendCommand.CanExecute(null))
                vm.Chat.SendCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            var box = (TextBox)sender;
            var caret = box.CaretIndex;
            box.Text = box.Text.Insert(caret, Environment.NewLine);
            box.CaretIndex = caret + Environment.NewLine.Length;
            e.Handled = true;
        }
    }

    /// <summary>
    /// 敏感操作（改策略、启停 TUN）的教师授权门：
    /// 无可用码时引导；有码时弹出一次性密码输入框，验证通过（并烧毁该码）才放行。
    /// 返回 true 表示已授权，继续执行；false 表示取消或无码。
    /// </summary>
    private bool EnsureOtpAuthorized(string action, string actionText)
    {
        var otp = _runtime.Otp;

        if (!otp.HasValidCodes)
        {
            if (_runtime.Client.IsConnected)
            {
                _ = _runtime.RequestOtpSyncAsync();
                MessageBox.Show(this,
                    "本机没有可用的一次性密码。已向服务器请求同步；请教师在教师端生成后重试。",
                    "需要教师授权", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                MessageBox.Show(this,
                    "本机没有可用的一次性密码，且设备未联网。\n\n" +
                    "请教师在教师端（小程序/网页）生成一次性密码；设备联网后会自动同步到本机。",
                    "需要教师授权", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return false;
        }

        var dialog = new OtpPromptDialog(
            actionText,
            otp.AvailableCount,
            code => otp.LockedRemainingSeconds > 0
                ? $"尝试次数过多，请 {otp.LockedRemainingSeconds} 秒后再试。"
                : otp.VerifyAndConsume(code, action) is null
                    ? "一次性密码不正确或已失效。"
                    : null)
        {
            Owner = this,
        };

        return dialog.ShowDialog() == true;
    }

    private void Otp_Changed(object? sender, EventArgs e)
    {
        if (OtpStatusText is null) return;
        // 用 PostToUi（异步）而不是同步 Invoke：该事件可能在后台线程触发，
        // 若同步等待 UI 线程、而 UI 线程又回读 OtpGuard 内部锁，会死锁。
        PostToUi(() => OtpStatusText.Text = _runtime.Otp.StatusText);
    }

    /// <summary>
    /// 把界面更新投递到 UI 线程，并且**从不阻塞调用方**。
    ///
    /// 这类事件几乎都来自后台线程（WebSocket 收包、内核进程、DNS 适配器、OTP 同步）。
    /// 用同步 Dispatcher.Invoke 时，只要 UI 线程此刻正阻塞等待该后台线程持有的锁/任务，
    /// 就会互相等待形成死锁，表现就是「程序突然卡死、界面无响应」。
    /// 因此统一改为异步投递：后台线程立即返回，UI 线程按序执行。
    /// </summary>
    private void PostToUi(Action action)
    {
        var dispatcher = Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)(() =>
            {
                try { action(); }
                catch (Exception ex) { LogService.Default.Error("ui", "界面更新失败", ex); }
            }));
        }
        catch (Exception ex)
        {
            // 窗口已关闭或调度器不可用：丢弃这次刷新，不能抛回后台线程。
            LogService.Default.Warn("ui", "界面更新投递失败: " + ex.Message);
        }
    }

    private async void SavePolicy_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureOtpAuthorized("policy.save", "保存并应用管控策略"))
            return;

        var settings = _runtime.Settings.Settings;
        settings.AppPolicy.Mode = SelectedMode(AppOffRadio, AppBlacklistRadio, AppWhitelistRadio);

        var network = settings.NetworkPolicy;
        network.Mode = SelectedMode(WebOffRadio, WebBlacklistRadio, WebWhitelistRadio);

        var appRules = ParseRules(AppRulesBox.Text);
        if (settings.AppPolicy.Mode == FilterMode.Whitelist)
            settings.AppPolicy.Whitelist = appRules;
        else
            settings.AppPolicy.Blacklist = appRules;

        var domainRules = ParseRules(WebRulesBox.Text).Select(WebPolicy.NormalizeRule).Where(s => s.Length > 0).ToList();
        var ipRules = ParseRules(IpRulesBox.Text).Select(NetworkPolicy.NormalizeCidr).Where(s => s.Length > 0).ToList();

        if (network.Mode == FilterMode.Whitelist)
        {
            network.DomainWhitelist = domainRules;
            network.IpWhitelist = ipRules;
        }
        else
        {
            network.DomainBlacklist = domainRules;
            network.IpBlacklist = ipRules;
        }

        // AI 配置：用户可随时替换为任意 OpenAI 兼容服务
        settings.LocalAi.Enabled = AiEnabledCheckBox.IsChecked == true;
        settings.LocalAi.BaseUrl = AiBaseUrlBox.Text.Trim();
        settings.LocalAi.ApiKey = AiApiKeyBox.Password.Trim();
        settings.LocalAi.Model = AiModelBox.Text.Trim();
        settings.LocalAi.Enforce = AiEnforceCheckBox.IsChecked == true;
        settings.LocalAi.ReadPageContent = AiReadPageCheckBox.IsChecked == true;
        settings.LocalAi.Normalize();

        settings.Clash.Enabled = TunEnabledCheckBox.IsChecked == true;
        if (!string.IsNullOrWhiteSpace(settings.LocalAi.ApiKey))
            settings.LocalAi.Enabled = AiEnabledCheckBox.IsChecked == true;
        else
            settings.LocalAi.Enabled = false;
        settings.Clash.Normalize();

        if (SystemProxyCheckBox.IsChecked == true && !_runtime.SystemProxy.IsApplied)
        {
            var result = MessageBox.Show(this,
                "保存成功后立即接管当前 Windows 系统代理，并让本机网页流量经过过滤代理。程序停止时会尝试恢复原代理。是否继续？",
                "确认立即接管系统代理", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes)
            {
                settings.TakeOverSystemProxy = false;
                _loadingSettings = true;
                SystemProxyCheckBox.IsChecked = false;
                _loadingSettings = false;
            }
            else if (!_runtime.SystemProxy.Apply(settings.ProxyPort))
            {
                settings.TakeOverSystemProxy = false;
                _loadingSettings = true;
                SystemProxyCheckBox.IsChecked = false;
                _loadingSettings = false;
                MessageBox.Show(this, "系统代理接管失败。程序没有继续修改系统代理。", "接管失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        else if (SystemProxyCheckBox.IsChecked != true)
        {
            _runtime.SystemProxy.Revert();
        }

        _runtime.Settings.Save();
        _runtime.Commands.RaisePolicyUpdated();

        if (_runtime.Network.IsTunRunning)
            await _runtime.Network.ApplyPolicyAsync();

        MessageBox.Show(this, "策略已保存并在本机生效。", "保存成功", MessageBoxButton.OK, MessageBoxImage.Information);
        UpdateDiagnostics();
        UpdateKernelUi();
    }

    private static FilterMode SelectedMode(RadioButton off, RadioButton blacklist, RadioButton whitelist)
        => whitelist.IsChecked == true ? FilterMode.Whitelist
            : blacklist.IsChecked == true ? FilterMode.Blacklist
            : FilterMode.Off;

    private void AppMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || AppRulesBox is null) return;
        AppRulesBox.ToolTip = AppWhitelistRadio.IsChecked == true
            ? "每行一个允许运行的程序进程名；未列入程序将按轮询策略结束"
            : "每行一个禁止运行的程序进程名；支持 *.exe 通配符";
    }

    private void WebMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || WebRulesBox is null) return;
        WebRulesBox.ToolTip = WebWhitelistRadio.IsChecked == true
            ? "每行一个允许访问的域名；未列入的域名将被拒绝"
            : "每行一个禁止访问的域名；*.example.com 同时匹配根域与子域";
        if (IpRulesBox is not null)
            IpRulesBox.ToolTip = WebWhitelistRadio.IsChecked == true
                ? "每行一个允许直连的 IP 或网段，仅 TUN 模式生效"
                : "每行一个禁止连接的 IP 或网段，例如 203.0.113.7、198.51.100.0/24";
    }

    private void SystemProxyCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || SystemProxyCheckBox is null) return;
        if (SystemProxyCheckBox.IsChecked == true)
        {
            var result = MessageBox.Show(this,
                "启用后，Windows 系统代理将指向本机代理端口。这会改变本机网页访问设置；程序退出时会尝试恢复原值。\n\n仅保存此开关不会立即改写系统代理。确认保存吗？",
                "确认系统代理接管", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes) SystemProxyCheckBox.IsChecked = false;
        }
    }

    private void VirtualAdapterCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || VirtualAdapterCheckBox is null) return;
        TakeOverDnsCheckBox.IsEnabled = VirtualAdapterCheckBox.IsChecked == true;

        if (VirtualAdapterCheckBox.IsChecked != true) return;
        var result = MessageBox.Show(this,
            "虚拟网卡功能需配合 Wintun 驱动。默认不会自动启动；启动时会创建网卡并监听本机 DNS。\n\n本功能不会在本次勾选时创建网卡。是否只保存启用标记？",
            "确认启用虚拟网卡模块", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) VirtualAdapterCheckBox.IsChecked = false;
    }

    private void TakeOverDnsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || TakeOverDnsCheckBox is null) return;
        if (TakeOverDnsCheckBox.IsChecked != true) return;

        var result = MessageBox.Show(this,
            "严重提醒：启动虚拟网卡时会把所选物理网卡的 DNS 改为虚拟网卡地址。若本地 DNS 服务异常，可能导致网络域名无法解析。程序会先备份当前 DNS 并在正常退出时恢复。\n\n本机现阶段只允许编译检查，不在本机启动此功能。是否保存此设置（不启动）？",
            "确认 DNS 接管风险", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) TakeOverDnsCheckBox.IsChecked = false;
    }

    private void ResetPolicy_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(this, "将关闭程序和网页管控策略，确定恢复默认吗？", "恢复默认", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        if (!EnsureOtpAuthorized("policy.reset", "恢复默认管控策略"))
            return;

        _runtime.Settings.Settings.AppPolicy = new AppPolicy { Mode = FilterMode.Off };
        _runtime.Settings.Settings.NetworkPolicy = new NetworkPolicy { Mode = FilterMode.Off };
        _runtime.Settings.Settings.TakeOverSystemProxy = false;
        _runtime.Settings.Settings.VirtualAdapter.Enabled = false;
        _runtime.Settings.Settings.VirtualAdapter.TakeOverSystemDns = false;
        _runtime.Settings.Save();
        LoadPolicyIntoUi();
        UpdateDiagnostics();
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var settings = _runtime.Settings.Settings;
        var wasConnected = _runtime.Client.IsConnected;
        var newUrl = ServerUrlBox.Text.Trim();

        if (!int.TryParse(ProxyPortBox.Text.Trim(), out var port) || port is < 1024 or > 65535)
        {
            MessageBox.Show(this, "代理端口必须在 1024–65535 之间。", "配置无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!Uri.TryCreate(newUrl, UriKind.Absolute, out var serverUri) || serverUri.Scheme is not "ws" and not "wss")
        {
            MessageBox.Show(this, "服务器地址必须是完整的 ws:// 或 wss:// 地址。生产环境建议使用 wss://。", "配置无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 只有「设备当前在线」时才把关闭保护开关、改动服务器地址/令牌视为敏感变更并要求授权。
        // 未连接（含首次装机、离线、换服务器前）时，配置一律免密码，避免装好就被锁死。
        var wantRequireOtpOnExit = RequireOtpOnExitCheckBox.IsChecked == true;
        var exitZoneChanged = _runtime.Client.IsConnected && wantRequireOtpOnExit && (
            wantRequireOtpOnExit != _runtime.Settings.Settings.RequireOtpOnExit ||
            !newUrl.Equals(_runtime.Settings.Settings.ServerUrl, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(TokenBox.Password, _runtime.Settings.Settings.Token, StringComparison.Ordinal));
        if (exitZoneChanged && !EnsureOtpAuthorized("policy.save", "修改退出保护或服务器连接配置"))
            return;

        settings.DeviceName = string.IsNullOrWhiteSpace(DeviceNameBox.Text) ? Environment.MachineName : DeviceNameBox.Text.Trim();
        settings.Classroom = ClassroomBox.Text.Trim();
        settings.ProxyPort = port;

        // 换了服务器地址或令牌，绑定关系随之失效：重新连上之前退出不再要求授权。
        var serverConfigChanged =
            !newUrl.Equals(settings.ServerUrl, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(TokenBox.Password, settings.Token, StringComparison.Ordinal);
        if (serverConfigChanged)
            settings.Bound = false;

        settings.ServerUrl = newUrl;
        settings.Token = TokenBox.Password;
        settings.VirtualAdapter.Enabled = VirtualAdapterCheckBox.IsChecked == true;
        settings.VirtualAdapter.TakeOverSystemDns = TakeOverDnsCheckBox.IsChecked == true;
        settings.TakeOverSystemProxy = SystemProxyCheckBox.IsChecked == true;
        settings.RequireOtpOnExit = wantRequireOtpOnExit;
        _runtime.Settings.Save();

        var wantStartup = StartupCheckBox.IsChecked == true;
        if (wantStartup != StartupService.IsEnabled && !StartupService.SetEnabled(wantStartup))
            MessageBox.Show(this, "开机自启设置失败，可能是注册表权限不足。", "设置未生效", MessageBoxButton.OK, MessageBoxImage.Warning);

        if (wasConnected && !newUrl.Equals(_originalProxyUrl, StringComparison.OrdinalIgnoreCase))
            _ = _runtime.Client.StopAsync("服务器配置变更");

        _originalProxyUrl = newUrl;
        DeviceNameText.Text = settings.DeviceName;
        DeviceClassText.Text = string.IsNullOrWhiteSpace(settings.Classroom) ? "尚未配置教室" : settings.Classroom;
        MessageBox.Show(this, "设置已保存。服务器连接配置有变更时，请重新连接。", "保存成功", MessageBoxButton.OK, MessageBoxImage.Information);
        UpdateDiagnostics();
    }

    private void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        SaveSettings_Click(sender, e);
        if (!_runtime.Settings.Settings.HasServerConfig) return;
        _runtime.Client.Start();
    }

    private void CallButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_runtime.Client.IsConnected)
        {
            MessageBox.Show(this, "当前未连接服务器，无法转发给老师。", "尚未连接", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(this, "发送“老师找你”的提醒给教师端？此操作只发出消息，不会控制电脑。", "呼叫教师", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _ = _runtime.Client.SendAsync(Envelope.Create(UpstreamTypes.CallTeacher, new CallTeacherPayload
        {
            DeviceId = _runtime.Settings.Settings.DeviceId,
            DeviceName = _runtime.Settings.Settings.DeviceName,
            Classroom = _runtime.Settings.Settings.Classroom,
        }));
    }

    private void LockButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this,
                "立即锁定这台电脑？解锁需要当前 Windows 账户密码。",
                "锁定桌面", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        if (!PowerControl.Lock())
            MessageBox.Show(this, "锁屏失败，可能被系统策略拦截。", "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var screenshot = new MenuItem { Header = "请求服务器截屏" };
        screenshot.Click += async (_, _) =>
        {
            if (!_runtime.Client.IsConnected)
            {
                MessageBox.Show(this, "当前未连接服务器。", "尚未连接", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (MessageBox.Show(this, "截屏将采集当前屏幕画面并发送至服务器。继续吗？", "确认截屏", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            await _runtime.Client.SendAsync(Envelope.Create(UpstreamTypes.ControlRequest, new ControlRequestPayload
            {
                DeviceId = _runtime.Settings.Settings.DeviceId,
                Action = "screen",
            }));
        };
        menu.Items.Add(screenshot);
        var stop = new MenuItem { Header = "停止并还原代理/DNS" };
        stop.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "停止本地网页管控服务，并恢复本程序接管的系统代理和 DNS？", "安全停止", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await _runtime.VirtualAdapter.StopAsync();
            _runtime.SystemProxy.Revert();
            await _runtime.Proxy.StopAsync();
            UpdateDiagnostics();
        };
        menu.Items.Add(stop);
        menu.PlacementTarget = MoreButton;
        menu.IsOpen = true;
    }

    private async void StartVirtualAdapter_Click(object sender, RoutedEventArgs e)
    {
        if (!VirtualAdapterCheckBox.IsChecked.GetValueOrDefault())
        {
            MessageBox.Show(this, "请先启用虚拟网卡模块并保存设置。", "模块未启用", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(this,
                "本功能启动将创建 Wintun 虚拟网卡，并在其 IPv4 地址上监听 DNS（UDP/53）。若启用了 DNS 接管，还会修改所选物理网卡 DNS。\n\n您已明确表示本机不运行虚拟网卡代理。此按钮仅用于未来交付部署，当前不要点击。\n\n仍要继续启动吗？",
                "高风险网络操作", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        try
        {
            await _runtime.VirtualAdapter.StartAsync(_runtime.Settings.Settings.ProxyPort);
            VirtualAdapterStatusText.Text = _runtime.VirtualAdapter.Status;
            StartVirtualAdapterButton.IsEnabled = false;
            StopVirtualAdapterButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "虚拟网卡启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            VirtualAdapterStatusText.Text = "启动失败：" + ex.Message;
        }
    }

    private async void StopVirtualAdapter_Click(object sender, RoutedEventArgs e)
    {
        await _runtime.VirtualAdapter.StopAsync();
        VirtualAdapterStatusText.Text = _runtime.VirtualAdapter.Status;
        StartVirtualAdapterButton.IsEnabled = true;
        StopVirtualAdapterButton.IsEnabled = false;
    }

    // ---------------- TUN 内核 + AI ----------------

    private void TunEnabledCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || TunEnabledCheckBox is null) return;
        if (TunEnabledCheckBox.IsChecked != true) return;

        var result = MessageBox.Show(this,
            "TUN 代理会把整机流量（TCP/UDP/DNS）导流到虚拟网卡，由 mihomo 内核按规则放行或拒绝。\n\n" +
            "• 需要 core/ 目录下存在 mihomo.exe 与 wintun.dll\n" +
            "• 启动后所有上网流量都会经过本机内核\n" +
            "• 内核异常退出可能导致短时断网\n\n" +
            "这里只是保存启用标记，不会立即启动内核。保存吗？",
            "确认启用 TUN 代理", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) TunEnabledCheckBox.IsChecked = false;
    }

    private void UpdateKernelUi()
    {
        if (KernelStatusText is null) return;

        var kernel = _runtime.Network.Kernel;
        var bypass = kernel.BypassTargets;
        var bypassText = bypass.Count > 0
            ? $"\n已绕行目标 {bypass.Count} 个：{string.Join(", ", bypass.Take(4))}{(bypass.Count > 4 ? " …" : string.Empty)}"
            : string.Empty;

        KernelStatusText.Text = kernel.State switch
        {
            KernelState.NotInstalled => "内核未安装：" + kernel.CoreFullPath,
            KernelState.Failed => kernel.LastError ?? kernel.StatusText,
            _ => kernel.StatusText + bypassText,
        };

        StartTunButton.IsEnabled = kernel.State is KernelState.Stopped or KernelState.Failed or KernelState.NotInstalled;
        StopTunButton.IsEnabled = kernel.State is KernelState.Running or KernelState.Starting;

        var ai = _runtime.Network.Ai;
        var aiText = $"AI 缓存 {ai.CacheCount} 条 · 调用 {ai.TotalCalls} 次 · 建议拦截 {ai.TotalBlocks} 条";
        if (!string.IsNullOrWhiteSpace(ai.LastError)) aiText += $" · {ai.LastError}";
        if (AiStatusText is not null) AiStatusText.Text = aiText;
    }

    private async void StartTun_Click(object sender, RoutedEventArgs e)
    {
        if (TunEnabledCheckBox.IsChecked != true)
        {
            MessageBox.Show(this, "请先勾选「启用 TUN 代理」并保存策略。", "尚未启用", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _runtime.Network.Kernel.ResolveCorePath();
        if (!_runtime.Network.Kernel.IsCorePresent)
        {
            MessageBox.Show(this,
                $"未找到内核文件：\n{_runtime.Network.Kernel.CoreFullPath}\n\n" +
                "请从 mihomo 官方发布页下载 windows-amd64 版本，把 mihomo.exe 与附带 DLL 放入程序目录的 core/ 文件夹。",
                "内核未安装", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(this,
            "即将创建 TUN 虚拟网卡并接管整机流量。\n\n" +
            "启动期间所有上网请求都会经过本机内核；若内核异常，可能出现短时无法上网。\n" +
            "停止内核后网卡与路由会自动回收。\n\n确定启动吗？",
            "启动 TUN 代理", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        if (!EnsureOtpAuthorized("tun.start", "启动 TUN 虚拟网卡代理"))
            return;

        try
        {
            StartTunButton.IsEnabled = false;
            var (ok, message) = await _runtime.Network.StartTunAsync();
            UpdateKernelUi();

            if (!ok)
                MessageBox.Show(this, message, "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            else
                MessageBox.Show(this, message, "已启动", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            UpdateKernelUi();
            MessageBox.Show(this, ex.Message, "启动异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void StopTun_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureOtpAuthorized("tun.stop", "停止 TUN 虚拟网卡代理"))
            return;

        await _runtime.Network.StopTunAsync();
        UpdateKernelUi();
        MessageBox.Show(this, "TUN 内核已停止，虚拟网卡与路由已回收。", "已停止", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void TestAi_Click(object sender, RoutedEventArgs e)
    {
        var options = _runtime.Settings.Settings.LocalAi;
        if (!options.Enabled || string.IsNullOrWhiteSpace(options.ApiKey))
        {
            MessageBox.Show(this, "请先勾选启用 AI 判定并填入 API Key 后保存。", "AI 未配置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var samples = new[] { "www.4399.com", "www.wikipedia.org", "store.steampowered.com" };
        var lines = new List<string>();

        TestAiButton.IsEnabled = false;
        try
        {
            foreach (var domain in samples)
            {
                var verdict = await _runtime.Network.Ai.ClassifyAsync(domain);
                lines.Add(verdict is null
                    ? $"{domain} → 判定失败（{_runtime.Network.Ai.LastError ?? "无响应"}）"
                    : $"{domain} → {verdict.CategoryText} · {(verdict.Block ? "建议拦截" : "建议放行")} · 置信度 {verdict.Confidence:0.00}\n    {verdict.Reason}");
            }
        }
        finally
        {
            TestAiButton.IsEnabled = true;
            UpdateKernelUi();
        }

        MessageBox.Show(this, string.Join("\n\n", lines), "AI 判定测试", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void AnalyzeNow_Click(object sender, RoutedEventArgs e)
    {
        if (!_runtime.Network.IsTunRunning)
        {
            MessageBox.Show(this, "TUN 内核尚未运行，没有可分析的连接。", "无数据", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var (analyzed, blocked) = await _runtime.Network.AnalyzeActiveAsync();
        UpdateKernelUi();
        MessageBox.Show(this,
            $"本次分析 {analyzed} 个新域名，新增 {blocked} 条拦截规则。\n" +
            (_runtime.Settings.Settings.LocalAi.Enforce
                ? "AI 强制拦截已开启，命中的域名会立即生效。"
                : "AI 强制拦截未开启，结果只记录不拦截。"),
            "分析完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ClearAiCache_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "清空本地 AI 判定缓存？下次分析会重新调用接口。", "清空缓存",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _runtime.Network.Ai.ClearCache();
        UpdateKernelUi();
    }

    private void ClearRecords_Click(object sender, RoutedEventArgs e)
    {
        if (_visibleRecords.Count == 0) return;
        if (MessageBox.Show(this, "确定清空全部本机拦截记录吗？此操作不可撤销。", "清空记录", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _runtime.Records.Clear();
    }

    private void Client_StateChanged(object? sender, ConnectionStateChangedEventArgs e)
    {
        PostToUi(() =>
        {
            HeaderStatus.Text = string.IsNullOrWhiteSpace(e.Detail) ? e.State : $"{e.State} · {e.Detail}";
            var color = e.State == "已连接" ? Color.FromRgb(7, 193, 96)
                : e.State.Contains("连接中", StringComparison.Ordinal) ? Color.FromRgb(240, 173, 78)
                : Color.FromRgb(164, 170, 174);
            HeaderConnectionDot.Fill = new SolidColorBrush(color);
            ConnectionDot.Fill = new SolidColorBrush(color);
            ConnectButton.Content = e.State == "已连接" ? "已连接" : "连接服务器";
        });
    }

    private void Commands_CallRequested(object? sender, CallRequest e)
    {
        _chat.AppendTeacherMessage(e.TeacherName, e.Text);
        PostToUi(() =>
        {
            ShowPage("chat");
            _chat.SelectedConversation = _chat.TeacherConversation;
            if (!IsVisible) Show();
            Activate();
            Topmost = true;
            Topmost = false;
        });
    }

    private void Commands_NoticeRequested(object? sender, NoticeRequest e)
    {
        PostToUi(() => ShowNotice(e));
    }

    private void ShowNotice(NoticeRequest e)
    {
        var notice = new Window
        {
            Title = e.Title,
            Owner = this,
            Width = 430,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = true,
            Background = Brushes.White,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
        };

        var color = e.Level == "urgent" ? Color.FromRgb(245, 84, 77)
            : e.Level == "warning" ? Color.FromRgb(240, 173, 78)
            : Color.FromRgb(7, 193, 96);

        var content = new Border
        {
            Padding = new Thickness(24),
            BorderBrush = new SolidColorBrush(color),
            BorderThickness = new Thickness(0, 4, 0, 0),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = e.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(color) },
                    new TextBlock { Text = e.Text, FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(50, 55, 59)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 18) },
                    new Button { Content = "知道了", HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(20, 7, 20, 7), Background = new SolidColorBrush(color), Foreground = Brushes.White, BorderThickness = new Thickness(0), IsDefault = true },
                }
            }
        };

        var closeButton = (Button)((StackPanel)content.Child).Children[2];
        closeButton.Click += (_, _) => notice.Close();
        notice.Content = content;
        notice.Show();

        if (e.DurationSeconds > 0)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(e.DurationSeconds) };
            timer.Tick += (_, _) => { timer.Stop(); notice.Close(); };
            timer.Start();
        }
    }

    private void Commands_PolicyUpdated(object? sender, EventArgs e)
    {
        PostToUi(() =>
        {
            LoadPolicyIntoUi();
            UpdateDiagnostics();
        });
    }

    private void Commands_ActivityLogged(object? sender, string e) => _chat.AppendSystemMessage(e);

    private void Records_Added(object? sender, BlockRecord e)
    {
        PostToUi(() =>
        {
            _visibleRecords.Insert(0, e);
            while (_visibleRecords.Count > 1000) _visibleRecords.RemoveAt(_visibleRecords.Count - 1);
            RecordCountText.Text = $"共 {_visibleRecords.Count} 条记录";
        });
    }

    private void Records_Cleared(object? sender, EventArgs e)
    {
        PostToUi(() =>
        {
            _visibleRecords.Clear();
            RecordCountText.Text = "共 0 条记录";
        });
    }

    private void AppGuard_Blocked(object? sender, BlockRecord e)
    {
        // 仅记入记录，不抢焦点或强制显示弹窗
    }

    private void Proxy_Blocked(object? sender, BlockRecord e) { }
    private void VirtualAdapter_Blocked(object? sender, BlockRecord e) { }

    private void VirtualAdapter_StatusChanged(object? sender, string e)
    {
        PostToUi(() => VirtualAdapterStatusText.Text = e);
    }

    private void Settings_Changed(object? sender, EventArgs e)
    {
        PostToUi(() =>
        {
            DeviceNameText.Text = _runtime.Settings.Settings.DeviceName;
            DeviceClassText.Text = string.IsNullOrWhiteSpace(_runtime.Settings.Settings.Classroom) ? "尚未配置教室" : _runtime.Settings.Settings.Classroom;
            UpdateDiagnostics();
        });
    }

    private void UpdateDiagnostics()
    {
        if (DataPathText is null) return;
        DataPathText.Text = $"数据目录：{AppPaths.DataRoot}";
        AppGuardStatusText.Text = _runtime.AppGuard.IsRunning ? "程序管控：轮询运行中" : "程序管控：已停止";
        ProxyStatusText.Text = _runtime.Proxy.IsRunning
            ? $"HTTP 代理：127.0.0.1:{_runtime.Proxy.Port}（只监听本机；系统代理默认不接管）"
            : "HTTP 代理：已停止";
        VirtualAdapterStatusText.Text = _runtime.VirtualAdapter.Status;
        if (OtpStatusText is not null) OtpStatusText.Text = _runtime.Otp.StatusText;
        UpdateKernelUi();
    }

    private void UpdateTrayTooltip()
    {
        // 系统托盘图标由 App 注册；此处只负责状态更新。
        if (Application.Current is App app)
            app.UpdateTrayTooltip(_runtime.Client.IsConnected ? "教室一体机管家 · 已连接" : "教室一体机管家 · 未连接");
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ConversationList is null) return;
        var text = SearchBox.Text.Trim();
        ICollectionView view = CollectionViewSource.GetDefaultView(_chat.Conversations);
        view.Filter = item => item is Conversation c &&
                              (text.Length == 0 || c.Title.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                               c.Preview.Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class MainViewModel
    {
        public ChatPageViewModel Chat { get; }
        public MainViewModel(ChatPageViewModel chat) => Chat = chat;
    }
}

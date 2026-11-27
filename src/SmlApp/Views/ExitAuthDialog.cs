using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SmlApp.Services;

namespace SmlApp.Views;

/// <summary>
/// 退出程序的教师授权对话框（双通道）。
/// 方式一：一次性密码，本机哈希校验，断网可用（动作码 app.exit，用完即烧毁并进入上报队列）。
/// 方式二：在线申请，通过主连接发送 exit.request，等待教师在小程序/安卓端批准
///         （exit.grant / exit.deny，requestId 必须逐字匹配，授权带 expiresAt 有效期，最多等 90 秒）。
/// DialogResult = true 表示已获授权，可以执行退出。
/// </summary>
public sealed class ExitAuthDialog : Window
{
    private const int OnlineWaitSeconds = 90;

    private static readonly Brush TextPrimary = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A));
    private static readonly Brush TextSecondary = new SolidColorBrush(Color.FromRgb(0x68, 0x70, 0x79));
    private static readonly Brush TextMuted = new SolidColorBrush(Color.FromRgb(0x8A, 0x90, 0x94));
    private static readonly Brush HairLine = new SolidColorBrush(Color.FromRgb(0xDC, 0xE0, 0xE3));
    private static readonly Brush Danger = new SolidColorBrush(Color.FromRgb(0xC0, 0x50, 0x4D));

    private readonly AppRuntime _runtime;
    private readonly PasswordBox _otpBox;
    private readonly Button _verifyButton;
    private readonly Button _onlineButton;
    private readonly TextBlock _status;
    private readonly DispatcherTimer _waitTimer;

    private string? _pendingRequestId;

    /// <summary>授权来源描述（输码或某教师在线批准），供日志与后续提示使用。</summary>
    public string AuthorizedBy { get; private set; } = string.Empty;

    public ExitAuthDialog(AppRuntime runtime)
    {
        _runtime = runtime;

        Title = "退出教室管理 · 教师授权";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Brushes.White;
        Foreground = TextPrimary;

        var root = new StackPanel { Margin = new Thickness(26, 22, 26, 20) };

        root.Children.Add(new TextBlock
        {
            Text = "退出程序需要教师授权",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
        });

        root.Children.Add(new TextBlock
        {
            Text = "退出后会停止程序管控、网页拦截与 TUN 代理，并还原本程序接管的系统代理与 DNS。为防止学生擅自退出，请教师使用下面任意一种方式授权。",
            FontSize = 12,
            Foreground = TextSecondary,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });

        // ---- 方式一：一次性密码 ----
        var otpPanel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        otpPanel.Children.Add(new TextBlock
        {
            Text = $"方式一：一次性密码（可离线使用，本机可用 {_runtime.Otp.AvailableCount} 个）",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
        });

        var otpRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 0),
        };

        _otpBox = new PasswordBox
        {
            Width = 240,
            FontSize = 14,
            Padding = new Thickness(9, 7, 9, 7),
            BorderBrush = HairLine,
            BorderThickness = new Thickness(1),
        };
        otpRow.Children.Add(_otpBox);

        _verifyButton = new Button
        {
            Content = "验证并退出",
            Padding = new Thickness(16, 7, 16, 7),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(Color.FromRgb(0x07, 0xC1, 0x60)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Margin = new Thickness(8, 0, 0, 0),
        };
        _verifyButton.Click += (_, _) => VerifyOtp();
        otpRow.Children.Add(_verifyButton);

        otpPanel.Children.Add(otpRow);
        root.Children.Add(otpPanel);

        // ---- 方式二：在线申请 ----
        var onlinePanel = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        onlinePanel.Children.Add(new TextBlock
        {
            Text = "方式二：请教师在线批准（小程序 / 安卓端）",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
        });

        _onlineButton = new Button
        {
            Content = "发送退出申请",
            Padding = new Thickness(16, 7, 16, 7),
            FontSize = 12,
            Background = Brushes.White,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0x50, 0x55)),
            BorderBrush = HairLine,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 0),
            IsEnabled = false,
        };
        _onlineButton.Click += async (_, _) => await RequestOnlineApprovalAsync();
        onlinePanel.Children.Add(_onlineButton);

        onlinePanel.Children.Add(new TextBlock
        {
            Text = _runtime.Client.IsConnected
                ? $"申请会发到教师端，教师确认后自动继续（最多等待 {OnlineWaitSeconds} 秒）。"
                : "当前未连接服务器，在线申请不可用。若本机也没有可用的一次性密码，请联系教师生成一次性密码，设备联网后会自动同步。",
            FontSize = 11,
            Foreground = TextMuted,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        root.Children.Add(onlinePanel);

        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = Danger,
            Margin = new Thickness(0, 12, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        root.Children.Add(_status);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };

        var cancel = new Button
        {
            Content = "取消",
            Padding = new Thickness(18, 7, 18, 7),
            FontSize = 12,
            Background = Brushes.White,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0x50, 0x55)),
            BorderBrush = HairLine,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
        };
        cancel.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);

        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                VerifyOtp();
                e.Handled = true;
            }
        };
        Loaded += (_, _) =>
        {
            _onlineButton.IsEnabled = _runtime.Client.IsConnected;
            _otpBox.Focus();
        };

        _waitTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(OnlineWaitSeconds) };
        _waitTimer.Tick += (_, _) =>
        {
            _waitTimer.Stop();
            _pendingRequestId = null;
            _onlineButton.IsEnabled = _runtime.Client.IsConnected;
            ShowStatus($"等待教师确认超时（{OnlineWaitSeconds} 秒）。请重试，或改用一次性密码。");
        };

        Closing += (_, _) =>
        {
            _waitTimer.Stop();
            _runtime.Commands.ExitApprovalReceived -= OnExitApprovalReceived;
        };

        _runtime.Commands.ExitApprovalReceived += OnExitApprovalReceived;
    }

    private void VerifyOtp()
    {
        var input = _otpBox.Password;
        if (string.IsNullOrWhiteSpace(input))
        {
            ShowStatus("请输入一次性密码。");
            return;
        }

        if (_runtime.Otp.LockedRemainingSeconds > 0)
        {
            ShowStatus($"尝试次数过多，请 {_runtime.Otp.LockedRemainingSeconds} 秒后再试。");
            return;
        }

        var grant = _runtime.Otp.VerifyAndConsume(input, "app.exit");
        if (grant is null)
        {
            ShowStatus("一次性密码不正确或已失效。");
            _otpBox.Clear();
            _otpBox.Focus();
            return;
        }

        AuthorizedBy = string.IsNullOrWhiteSpace(grant.IssuedBy)
            ? "一次性密码验证通过"
            : $"一次性密码验证通过（由 {grant.IssuedBy} 发放）";
        DialogResult = true;
    }

    private async Task RequestOnlineApprovalAsync()
    {
        if (!_runtime.Client.IsConnected)
        {
            ShowStatus("当前未连接服务器，无法在线申请。");
            return;
        }

        _onlineButton.IsEnabled = false;
        ShowStatus("正在发送退出申请…");

        var request = Models.Envelope.Create(Models.UpstreamTypes.ExitRequest, new Models.ExitRequestPayload
        {
            DeviceId = _runtime.Settings.Settings.DeviceId,
            DeviceName = _runtime.Settings.Settings.DeviceName,
            AppVersion = typeof(ExitAuthDialog).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
            Reason = "设备端发起退出申请",
        });

        try
        {
            await _runtime.Client.SendAsync(request);
        }
        catch (Exception ex)
        {
            _onlineButton.IsEnabled = _runtime.Client.IsConnected;
            ShowStatus("发送失败：" + ex.Message + " 请改用一次性密码。");
            return;
        }

        _pendingRequestId = request.Id;
        ShowStatus($"已发送退出申请，等待教师在教师端确认…（最多 {OnlineWaitSeconds} 秒）");
        _waitTimer.Start();
    }

    private void OnExitApprovalReceived(object? sender, ExitApproval e)
    {
        // 该事件来自 WebSocket 指令处理线程。用异步投递而不是同步 Invoke：
        // 同步等待 UI 线程时，若 UI 线程正阻塞在等待指令处理（或对话框嵌套消息循环），
        // 双方互等就卡死；而且这里会设置 DialogResult，必须在 UI 线程执行。
        var dispatcher = Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

        void Apply()
        {
            if (_pendingRequestId is null) return;

            if (e.Approved)
            {
                if (!string.Equals(e.RequestId, _pendingRequestId, StringComparison.Ordinal))
                {
                    ShowStatus("收到其他授权响应（requestId 不匹配），已忽略。");
                    return;
                }

                if (e.ExpiresAt > 0 && e.ExpiresAt < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                {
                    StopWaiting();
                    ShowStatus("教师授权已过期，请重新申请。");
                    return;
                }

                var teacher = string.IsNullOrWhiteSpace(e.TeacherName) ? "教师" : e.TeacherName;
                AuthorizedBy = $"已获得{teacher}在线批准";
                DialogResult = true;
                return;
            }

            // 拒绝：requestId 为空视为拒绝当前申请；不为空但不匹配的忽略。
            if (!string.IsNullOrEmpty(e.RequestId) &&
                !string.Equals(e.RequestId, _pendingRequestId, StringComparison.Ordinal))
                return;

            StopWaiting();
            ShowStatus("教师拒绝了退出申请：" + (e.Reason ?? "未说明原因"));
        }

        if (dispatcher.CheckAccess()) { Apply(); return; }

        try
        {
            dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)(() =>
            {
                try { Apply(); }
                catch (Exception ex) { LogService.Default.Error("exit-auth", "处理退出授权失败", ex); }
            }));
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("exit-auth", "投递退出授权失败: " + ex.Message);
        }
    }

    private void StopWaiting()
    {
        _waitTimer.Stop();
        _pendingRequestId = null;
        _onlineButton.IsEnabled = _runtime.Client.IsConnected;
    }

    private void ShowStatus(string message)
    {
        _status.Text = message;
        _status.Visibility = Visibility.Visible;
    }
}

using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SmlApp.Models;
using SmlApp.Services;

namespace SmlApp.Views;

/// <summary>
/// 受控卸载窗口（SmlApp.exe --uninstall）。
/// 卸载必须由教师授权：离线用一次性密码（本机哈希校验），在线可请教师在小程序/安卓端批准。
/// 授权通过后写一个延迟清理脚本，删除安装目录、快捷方式与卸载注册表项。
/// </summary>
public sealed class UninstallWindow : Window
{
    private static readonly Brush TextPrimary = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A));
    private static readonly Brush TextSecondary = new SolidColorBrush(Color.FromRgb(0x68, 0x70, 0x79));
    private static readonly Brush TextMuted = new SolidColorBrush(Color.FromRgb(0x8A, 0x90, 0x94));
    private static readonly Brush HairLine = new SolidColorBrush(Color.FromRgb(0xDC, 0xE0, 0xE3));

    private readonly SettingsStore _settings;
    private readonly OtpGuard _otp;
    private readonly string _installDir;
    private readonly bool _provisioned;

    private readonly PasswordBox _otpBox;
    private readonly TextBlock _status;
    private readonly Button _verifyButton;
    private readonly Button _onlineButton;
    private readonly Button _directButton;

    private bool _authorized;

    public UninstallWindow()
    {
        _installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        _provisioned = UninstallService.IsProvisioned;

        _settings = new SettingsStore();
        _settings.Load();
        _otp = new OtpGuard(_settings);
        _otp.Load();

        Title = "卸载 · 教室一体机管家";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brushes.White;
        ShowInTaskbar = true;

        var root = new StackPanel { Margin = new Thickness(28, 24, 28, 22) };

        root.Children.Add(new TextBlock
        {
            Text = "卸载教室一体机管家",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
        });

        root.Children.Add(new TextBlock
        {
            Text = $"安装目录：{_installDir}",
            FontSize = 12,
            Foreground = TextSecondary,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });

        root.Children.Add(new TextBlock
        {
            Text = _provisioned
                ? "为防止学生擅自卸载，卸载需要教师授权。请使用下面任意一种方式："
                : "未检测到安装包安装记录（可能是开发版或绿色版），可直接卸载。",
            FontSize = 12,
            Foreground = _provisioned ? TextPrimary : TextSecondary,
            Margin = new Thickness(0, 14, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });

        // ---- 一次性密码 ----
        var otpPanel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        otpPanel.Children.Add(new TextBlock
        {
            Text = "方式一：一次性密码（可离线使用）",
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
            Width = 220,
            FontSize = 14,
            Padding = new Thickness(9, 7, 9, 7),
            BorderBrush = HairLine,
            BorderThickness = new Thickness(1),
            IsEnabled = _provisioned,
        };
        otpRow.Children.Add(_otpBox);

        _verifyButton = new Button
        {
            Content = "验证并卸载",
            Padding = new Thickness(16, 7, 16, 7),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(Color.FromRgb(0x07, 0xC1, 0x60)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Margin = new Thickness(8, 0, 0, 0),
            IsEnabled = _provisioned,
        };
        _verifyButton.Click += (_, _) => VerifyOtp();
        otpRow.Children.Add(_verifyButton);

        otpPanel.Children.Add(otpRow);
        otpPanel.Children.Add(new TextBlock
        {
            Text = $"本机可用一次性密码 {_otp.AvailableCount} 个",
            FontSize = 11,
            Foreground = TextMuted,
            Margin = new Thickness(0, 6, 0, 0),
        });
        root.Children.Add(otpPanel);

        // ---- 在线授权 ----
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
            Content = "发送卸载申请",
            Padding = new Thickness(16, 7, 16, 7),
            FontSize = 12,
            Background = Brushes.White,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0x50, 0x55)),
            BorderBrush = HairLine,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 0),
            IsEnabled = _provisioned && _settings.Settings.HasServerConfig,
        };
        _onlineButton.Click += async (_, _) => await RequestOnlineAuthorizationAsync();
        onlinePanel.Children.Add(_onlineButton);

        onlinePanel.Children.Add(new TextBlock
        {
            Text = _settings.Settings.HasServerConfig
                ? "申请会发到教师端，教师确认后自动继续（最多等待 90 秒）。"
                : "本机尚未配置服务器，无法在线申请；请使用一次性密码。",
            FontSize = 11,
            Foreground = TextMuted,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        root.Children.Add(onlinePanel);

        _status = new TextBlock
        {
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC0, 0x50, 0x4D)),
            Margin = new Thickness(0, 12, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        root.Children.Add(_status);

        root.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.FromRgb(0xEC, 0xEE, 0xEF)),
            Margin = new Thickness(0, 16, 0, 14),
        });

        root.Children.Add(new TextBlock
        {
            Text = "卸载会删除安装目录内的全部文件，包括程序、内核、本机配置、日志、拦截记录与授权码。",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0xA1, 0x6B, 0x2D)),
            TextWrapping = TextWrapping.Wrap,
        });

        root.Children.Add(new TextBlock
        {
            Text = $"数据目录：{AppPaths.DataRoot}",
            FontSize = 11,
            Foreground = TextMuted,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });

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
        cancel.Click += (_, _) => Close();
        buttons.Children.Add(cancel);

        _directButton = new Button
        {
            Content = "直接卸载",
            Padding = new Thickness(18, 7, 18, 7),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(Color.FromRgb(0xC0, 0x50, 0x4D)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Margin = new Thickness(8, 0, 0, 0),
            Visibility = _provisioned ? Visibility.Collapsed : Visibility.Visible,
        };
        _directButton.Click += (_, _) => Authorize("未安装记录，直接卸载");
        buttons.Children.Add(_directButton);

        root.Children.Add(buttons);
        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _verifyButton.IsEnabled)
            {
                VerifyOtp();
                e.Handled = true;
            }
        };
    }

    private void VerifyOtp()
    {
        var input = _otpBox.Password;
        if (string.IsNullOrWhiteSpace(input))
        {
            ShowStatus("请输入一次性密码。");
            return;
        }

        if (_otp.LockedRemainingSeconds > 0)
        {
            ShowStatus($"尝试次数过多，请 {_otp.LockedRemainingSeconds} 秒后再试。");
            return;
        }

        var grant = _otp.VerifyAndConsume(input, "app.uninstall");
        if (grant is null)
        {
            ShowStatus("一次性密码不正确或已失效。");
            _otpBox.Clear();
            _otpBox.Focus();
            return;
        }

        var by = string.IsNullOrWhiteSpace(grant.IssuedBy) ? string.Empty : $"（由 {grant.IssuedBy} 发放）";
        Authorize("一次性密码验证通过" + by);
    }

    private async Task RequestOnlineAuthorizationAsync()
    {
        var settings = _settings.Settings;
        if (!settings.HasServerConfig)
        {
            ShowStatus("本机尚未配置服务器，无法在线申请。");
            return;
        }

        _onlineButton.IsEnabled = false;
        ShowStatus("正在连接服务器并发送卸载申请…");

        ClientWebSocket? socket = null;
        try
        {
            if (!Uri.TryCreate(settings.ServerUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme is not "ws" and not "wss")
            {
                ShowStatus("服务器地址无效，请改用一次性密码。");
                return;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Authorization", "Bearer " + settings.Token);
            socket.Options.SetRequestHeader("X-Device-Id", settings.DeviceId);

            await socket.ConnectAsync(uri, cts.Token);

            await SendTextAsync(socket, Envelope.Create(UpstreamTypes.Hello, new HelloPayload
            {
                DeviceId = settings.DeviceId,
                DeviceName = settings.DeviceName,
                Classroom = settings.Classroom,
                AppVersion = typeof(UninstallWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
                OsVersion = Environment.OSVersion.VersionString,
                UserName = Environment.UserName,
            }), cts.Token);

            var request = Envelope.Create(UpstreamTypes.UninstallRequest, new UninstallRequestPayload
            {
                DeviceId = settings.DeviceId,
                DeviceName = settings.DeviceName,
                AppVersion = typeof(UninstallWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
                Reason = "设备端发起卸载申请（--uninstall）",
            });
            await SendTextAsync(socket, request, cts.Token);

            ShowStatus("已发送卸载申请，等待教师在小程序/安卓端确认…（最多 90 秒）");

            while (!cts.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var json = await ReceiveTextAsync(socket, cts.Token);
                if (json is null) break;

                Envelope message;
                try { message = Envelope.Parse(json); }
                catch { continue; }

                if (message.Type == DownstreamTypes.UninstallGrant)
                {
                    var grant = message.Read<UninstallGrantPayload>();
                    if (grant is null || !string.Equals(grant.RequestId, request.Id, StringComparison.Ordinal))
                    {
                        ShowStatus("收到无效授权（requestId 不匹配），已忽略。");
                        continue;
                    }

                    if (grant.ExpiresAt > 0 && grant.ExpiresAt < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                    {
                        ShowStatus("教师授权已过期，请重新申请。");
                        continue;
                    }

                    var teacher = string.IsNullOrWhiteSpace(grant.TeacherName) ? "教师" : grant.TeacherName;
                    Authorize($"已获得{teacher}在线批准");
                    return;
                }

                if (message.Type == DownstreamTypes.UninstallDeny)
                {
                    var deny = message.Read<UninstallDenyPayload>();
                    ShowStatus("教师拒绝了卸载申请：" + (deny?.Reason ?? "未说明原因"));
                    return;
                }
            }

            ShowStatus("等待超时或连接中断。请重试，或改用一次性密码。");
        }
        catch (OperationCanceledException)
        {
            ShowStatus("等待教师确认超时（90 秒）。请重试，或改用一次性密码。");
        }
        catch (Exception ex)
        {
            ShowStatus("在线申请失败：" + ex.Message + " 请改用一次性密码。");
        }
        finally
        {
            if (socket is not null)
            {
                try { socket.Dispose(); } catch { /* 忽略 */ }
            }

            _onlineButton.IsEnabled = _provisioned && _settings.Settings.HasServerConfig;
        }
    }

    private static async Task SendTextAsync(ClientWebSocket socket, Envelope envelope, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(Json.Serialize(envelope));
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token);
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();

        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
            if (result.MessageType == WebSocketMessageType.Close) return null;

            ms.Write(buffer, 0, result.Count);
            if (ms.Length > 4 * 1024 * 1024) throw new InvalidDataException("服务器消息超过 4 MiB 上限");

            if (result.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private void Authorize(string reason)
    {
        if (_authorized) return;
        _authorized = true;

        var text = $"确认卸载？\n\n安装目录：{_installDir}\n数据目录：{AppPaths.DataRoot}\n\n" +
                   "程序文件、快捷方式、卸载入口以及本机数据都会被删除，且不可恢复。\n\n" +
                   $"授权方式：{reason}";

        var confirm = MessageBox.Show(this, text, "确认卸载", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            _authorized = false;
            return;
        }

        try
        {
            // 1. 恢复可能残留的系统代理 / DNS 接管，避免卸载后断网
            UninstallService.RecoverNetworkState();

            // 2. 结束仍在运行的主程序实例
            var killed = UninstallService.KillRunningInstances();

            // 3. 生成延迟清理脚本（等本进程退出后再删目录）
            var script = UninstallService.CreateCleanupScript(_installDir);

            UninstallService.RunCleanup(script);

            MessageBox.Show(this,
                "卸载已开始。程序文件、快捷方式、卸载入口与本机数据将被删除。",
                "正在卸载", MessageBoxButton.OK, MessageBoxImage.Information);

            LogService.Default.Info("uninstall", $"卸载已授权（{reason}），清理脚本: {script}，结束运行实例 {killed} 个");
            Close();
        }
        catch (Exception ex)
        {
            _authorized = false;
            ShowStatus("卸载失败：" + ex.Message);
            LogService.Default.Error("uninstall", "执行卸载失败", ex);
        }
    }

    private void ShowStatus(string message)
    {
        _status.Text = message;
        _status.Visibility = Visibility.Visible;
    }
}

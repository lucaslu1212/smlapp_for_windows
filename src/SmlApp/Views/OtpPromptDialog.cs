using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SmlApp.Views;

/// <summary>
/// 一次性密码输入对话框。
/// verify 回调：返回 null 表示验证通过；返回字符串作为错误提示继续留在对话框内。
/// 点「确认」触发验证；点「取消」或关闭窗口视为放弃授权。
/// </summary>
public sealed class OtpPromptDialog : Window
{
    private readonly Func<string, string?> _verify;
    private readonly PasswordBox _box;
    private readonly TextBlock _error;

    /// <summary>验证通过时的归一化输入（供调用方展示或记录）。</summary>
    public string? AcceptedCode { get; private set; }

    public OtpPromptDialog(string actionText, int availableCount, Func<string, string?> verify)
    {
        _verify = verify ?? throw new ArgumentNullException(nameof(verify));

        Title = "教师授权";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SizeToContent = SizeToContent.Height;
        Width = 400;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = Brushes.White;
        Foreground = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A));

        var root = new StackPanel { Margin = new Thickness(26, 22, 26, 20) };

        root.Children.Add(new TextBlock
        {
            Text = actionText,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
        });

        root.Children.Add(new TextBlock
        {
            Text = "此操作需要教师授权。请输入教师在小程序/网页端生成的一次性密码。",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x68, 0x70, 0x79)),
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });

        root.Children.Add(new TextBlock
        {
            Text = $"本机可用密码 {availableCount} 个 · 每个用完即失效，使用记录将上报服务器",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x90, 0x94)),
            Margin = new Thickness(0, 6, 0, 12),
            TextWrapping = TextWrapping.Wrap,
        });

        _box = new PasswordBox
        {
            FontSize = 15,
            Padding = new Thickness(10, 8, 10, 8),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xE0, 0xE3)),
            BorderThickness = new Thickness(1),
        };
        root.Children.Add(_box);

        _error = new TextBlock
        {
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC0, 0x50, 0x4D)),
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        root.Children.Add(_error);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };

        var cancel = new Button
        {
            Content = "取消",
            Padding = new Thickness(18, 7, 18, 7),
            FontSize = 12,
            Background = Brushes.White,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0x50, 0x55)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xE0, 0xE3)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
        };
        cancel.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(cancel);

        var ok = new Button
        {
            Content = "确认",
            Padding = new Thickness(22, 7, 22, 7),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(Color.FromRgb(0x07, 0xC1, 0x60)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Margin = new Thickness(8, 0, 0, 0),
        };
        ok.Click += (_, _) => Submit();
        buttons.Children.Add(ok);

        root.Children.Add(buttons);
        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Submit();
                e.Handled = true;
            }
        };

        Loaded += (_, _) => _box.Focus();
    }

    private void Submit()
    {
        var input = _box.Password;
        if (string.IsNullOrWhiteSpace(input))
        {
            ShowError("请输入一次性密码。");
            return;
        }

        var error = _verify(input);
        if (error is null)
        {
            AcceptedCode = input;
            DialogResult = true;
            return;
        }

        ShowError(error);
        _box.Clear();
        _box.Focus();
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
    }
}

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SmlApp.Models;
using SmlApp.Services;

namespace SmlApp.ViewModels;

public enum ChatRole
{
    Teacher,
    Student,
    System,
}

public sealed class ChatMessage
{
    public ChatRole Role { get; init; }
    public string Text { get; init; } = string.Empty;
    public DateTime At { get; init; } = DateTime.Now;

    public bool IsMine => Role == ChatRole.Student;
    public bool IsTeacher => Role == ChatRole.Teacher;
    public bool IsSystem => Role == ChatRole.System;
    public string TimeText => At.ToString("HH:mm");
}

public sealed class Conversation : ObservableObject
{
    private int _unread;
    private bool _selected;

    public Conversation(string id, string title, string avatarText, string avatarColor)
    {
        Id = id;
        Title = title;
        AvatarText = avatarText;
        AvatarBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(avatarColor));
        AvatarBrush.Freeze();

        Messages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(Preview));
            OnPropertyChanged(nameof(TimeText));
        };
    }

    public string Id { get; }
    public string Title { get; }
    public string AvatarText { get; }
    public Brush AvatarBrush { get; }
    public ObservableCollection<ChatMessage> Messages { get; } = new();

    public int Unread
    {
        get => _unread;
        set
        {
            if (SetProperty(ref _unread, value)) OnPropertyChanged(nameof(HasUnread));
        }
    }

    public bool HasUnread => Unread > 0;

    public bool IsSelected
    {
        get => _selected;
        set => SetProperty(ref _selected, value);
    }

    public string Preview
    {
        get
        {
            var last = Messages.LastOrDefault();
            if (last is null) return "暂无消息";
            var text = last.Text.Replace("\r", " ").Replace("\n", " ");
            return text.Length > 28 ? text[..28] + "…" : text;
        }
    }

    public string TimeText => Messages.LastOrDefault()?.At.ToString("HH:mm") ?? string.Empty;
}

public sealed class ChatPageViewModel : ObservableObject
{
    private readonly AppRuntime _runtime;
    private Conversation? _selected;
    private string _draft = string.Empty;

    public ObservableCollection<Conversation> Conversations { get; } = new();

    public Conversation TeacherConversation { get; }
    public Conversation SystemConversation { get; }

    public Conversation? SelectedConversation
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value)) return;

            foreach (var conversation in Conversations)
                conversation.IsSelected = ReferenceEquals(conversation, value);

            if (value is not null) value.Unread = 0;
            OnPropertyChanged(nameof(HasSelection));
        }
    }

    public bool HasSelection => SelectedConversation is not null;

    public string Draft
    {
        get => _draft;
        set => SetProperty(ref _draft, value);
    }

    public ICommand SendCommand { get; }

    public ChatPageViewModel(AppRuntime runtime)
    {
        _runtime = runtime;

        TeacherConversation = new Conversation("teacher", "班主任", "班", "#07C160");
        SystemConversation = new Conversation("system", "系统通知", "系", "#5B8DEF");

        Conversations.Add(TeacherConversation);
        Conversations.Add(SystemConversation);

        TeacherConversation.Messages.Add(new ChatMessage
        {
            Role = ChatRole.Teacher,
            Text = "这台一体机已接入教室管理。有问题可以直接在这里留言。",
            At = DateTime.Now.AddMinutes(-30),
        });

        SystemConversation.Messages.Add(new ChatMessage
        {
            Role = ChatRole.System,
            Text = "设备已就绪，等待与服务器建立连接。",
            At = DateTime.Now.AddMinutes(-30),
        });

        SelectedConversation = TeacherConversation;
        SendCommand = new AsyncRelayCommand(SendAsync);
    }

    public void AppendTeacherMessage(string? teacherName, string text)
    {
        Dispatch(() =>
        {
            TeacherConversation.Messages.Add(new ChatMessage
            {
                Role = ChatRole.Teacher,
                Text = text,
            });

            if (!ReferenceEquals(SelectedConversation, TeacherConversation))
                TeacherConversation.Unread++;
        });
    }

    public void AppendSystemMessage(string text)
    {
        Dispatch(() =>
        {
            SystemConversation.Messages.Add(new ChatMessage
            {
                Role = ChatRole.System,
                Text = text,
            });
        });
    }

    private async Task SendAsync()
    {
        var text = Draft.Trim();
        if (text.Length == 0) return;

        Draft = string.Empty;
        TeacherConversation.Messages.Add(new ChatMessage
        {
            Role = ChatRole.Student,
            Text = text,
        });

        if (!_runtime.Client.IsConnected)
        {
            SystemConversation.Messages.Add(new ChatMessage
            {
                Role = ChatRole.System,
                Text = "未连接服务器，这条留言仅保存在本机。",
            });
            return;
        }

        try
        {
            await _runtime.Client.SendAsync(Envelope.Create(UpstreamTypes.StudentMessage, new StudentMessagePayload
            {
                Text = text,
                DeviceId = _runtime.Settings.Settings.DeviceId,
                DeviceName = _runtime.Settings.Settings.DeviceName,
            }));
        }
        catch (Exception ex)
        {
            SystemConversation.Messages.Add(new ChatMessage
            {
                Role = ChatRole.System,
                Text = "发送失败：" + ex.Message,
            });
        }
    }

    /// <summary>
    /// 把界面集合的变更投递到 UI 线程，且**不阻塞调用方**。
    ///
    /// 这些方法几乎都由后台线程调用（WebSocket 收包、指令处理、策略通知）。
    /// 用同步 Invoke 时，一旦 UI 线程正在等待该后台线程持有的锁，就会互相等待死锁，
    /// 表现为界面卡死。异步投递可以先返回，UI 线程按序处理。
    /// </summary>
    private static void Dispatch(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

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
                catch (Exception ex) { LogService.Default.Error("chat", "界面更新失败", ex); }
            }));
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("chat", "界面更新投递失败: " + ex.Message);
        }
    }
}

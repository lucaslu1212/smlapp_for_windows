using System.Reflection;
using System.Runtime.InteropServices;

namespace SmlApp.Services;

/// <summary>语音播报与提示音。优先调用系统 SAPI 语音，失败时退化为提示音。</summary>
public static class SpeechService
{
    private const uint MbIconExclamation = 0x00000030;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MessageBeep(uint uType);

    public static void PlayAlarm(int times = 3)
    {
        for (var i = 0; i < times; i++)
        {
            try
            {
                MessageBeep(MbIconExclamation);
            }
            catch
            {
                // 无音频设备时忽略
            }

            Thread.Sleep(220);
        }
    }

    /// <summary>异步朗读一段中文，不阻塞调用方。</summary>
    public static Task SpeakAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;

        return Task.Run(() =>
        {
            try
            {
                var type = Type.GetTypeFromProgID("SAPI.SpVoice");
                if (type is null)
                {
                    PlayAlarm(2);
                    return;
                }

                var voice = Activator.CreateInstance(type);
                if (voice is null)
                {
                    PlayAlarm(2);
                    return;
                }

                // 0 = 同步朗读（在此后台线程内）
                type.InvokeMember("Speak", BindingFlags.InvokeMethod, null, voice, new object[] { text, 0 });

                if (Marshal.IsComObject(voice)) Marshal.ReleaseComObject(voice);
            }
            catch
            {
                PlayAlarm(2);
            }
        });
    }
}

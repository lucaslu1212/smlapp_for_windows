using System.Runtime.InteropServices;

namespace SmlApp.Services;

/// <summary>音量控制。使用 waveOut 主音量接口，对绝大多数板载声卡有效。</summary>
public static class AudioControl
{
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int waveOutSetVolume(IntPtr hwo, uint dwVolume);

    /// <summary>percent 取 0-100；传负数表示静音。</summary>
    public static bool SetVolume(int percent)
    {
        try
        {
            var value = percent < 0 ? 0 : Math.Clamp(percent, 0, 100);
            var level = (uint)(value * 0xFFFF / 100);
            var stereo = level | (level << 16);
            return waveOutSetVolume(IntPtr.Zero, stereo) == 0;
        }
        catch
        {
            return false;
        }
    }
}

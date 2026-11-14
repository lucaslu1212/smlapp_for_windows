using System.Runtime.InteropServices;

namespace SmlApp.Services.VirtualAdapter;

/// <summary>
/// Wintun 用户态虚拟网卡驱动的原生绑定。
/// 运行前需要把与进程位数一致的 wintun.dll 放到程序目录（随包分发，需签名版本）。
/// 本类只声明能力，不主动加载或创建网卡。
/// </summary>
internal static class WintunNative
{
    private const string Dll = "wintun.dll";

    internal const int AdapterNameMax = 128;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern IntPtr WintunCreateAdapter(
        [MarshalAs(UnmanagedType.LPWStr)] string name,
        [MarshalAs(UnmanagedType.LPWStr)] string tunnelType,
        IntPtr requestedGuid);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern IntPtr WintunOpenAdapter([MarshalAs(UnmanagedType.LPWStr)] string name);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern void WintunCloseAdapter(IntPtr adapter);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern void WintunDeleteDriver();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern IntPtr WintunGetAdapterLuid(IntPtr adapter);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern uint WintunGetRunningDriverVersion();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern IntPtr WintunStartSession(IntPtr adapter, uint capacity);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern void WintunEndSession(IntPtr session);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern IntPtr WintunGetReadWaitEvent(IntPtr session);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern IntPtr WintunReceivePacket(IntPtr session, out uint packetSize);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern void WintunReleaseReceivePacket(IntPtr session, IntPtr packet);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern IntPtr WintunAllocateSendPacket(IntPtr session, uint packetSize);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    internal static extern void WintunSendPacket(IntPtr session, IntPtr packet);

    internal const uint ErrorNoMoreItems = 259;   // ERROR_NO_MORE_ITEMS
    internal const uint ErrorBufferOverflow = 111; // ERROR_BUFFER_OVERFLOW

    /// <summary>检测 wintun.dll 是否可加载，仅做存在性判断，不创建任何网卡。</summary>
    internal static (bool available, string detail) Probe()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, Dll);
            if (!File.Exists(path))
                return (false, "未找到 wintun.dll");

            var handle = NativeLibrary.Load(path);
            try
            {
                var version = WintunGetRunningDriverVersion();
                var major = version >> 16;
                var minor = version & 0xFFFF;
                return (true, $"wintun {major}.{minor} 已就绪");
            }
            finally
            {
                NativeLibrary.Free(handle);
            }
        }
        catch (Exception ex)
        {
            return (false, "wintun.dll 加载失败: " + ex.Message);
        }
    }
}

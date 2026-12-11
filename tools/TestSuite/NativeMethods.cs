using System.Runtime.InteropServices;

namespace LanRemote.TestSuite;

/// <summary>
/// 进程级 DPI 声明。测坐标的进程必须是 DPI 感知的，否则
/// <c>PointToScreen</c> / <c>GetCursorPos</c> 拿到的都是被系统缩放过一遍的假坐标，
/// 和被控端注入用的物理像素差一个缩放比，点击就会落偏。
/// </summary>
internal static class NativeMethods
{
    private const int PER_MONITOR_AWARE_V2 = -4;

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("shcore.dll")]
    private static extern int SetProcessDpiAwareness(int value);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    public static void EnablePerMonitorDpi()
    {
        try
        {
            if (SetProcessDpiAwarenessContext(new IntPtr(PER_MONITOR_AWARE_V2))) return;
        }
        catch
        {
            // 老系统上没有这个 API，往下退
        }

        try
        {
            if (SetProcessDpiAwareness(2) == 0) return;
        }
        catch
        {
            // 同上
        }

        try { SetProcessDPIAware(); } catch { /* 最后的兜底 */ }
    }
}
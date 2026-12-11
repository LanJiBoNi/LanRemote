using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 改 Windows 系统缩放（设置 → 显示 → 缩放与布局 → "更改文本、应用等项目的大小"）。
/// 这是真正的 DPI 缩放：界面元素真的变大、可用桌面区域变小，分辨率与宽高比都不动。
/// 跟"编码缩放"（把画面缩小编码再放大显示）完全不是一回事。
///
/// 做法与设置面板一致：写 LogPixels / Win8DpiScaling，并给每块屏幕的 PerMonitorSettings 写 DpiValue，
/// 然后 SPI_SETLOGICALDPIOVERRIDE + 广播 WM_SETTINGCHANGE。
/// 已经运行的、老式的 per-monitor 不感知程序要重新启动才跟得上（设置面板也一样会提示"需要注销"）。
/// </summary>
internal static class DpiScale
{
    private const int SPI_SETLOGICALDPIOVERRIDE = 0x009F;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;
    private const int HWND_BROADCAST = 0xFFFF;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr hdc, int index);

    private const int LOGPIXELSX = 88;

    /// <summary>当前系统 DPI 百分比（96 DPI = 100%）。</summary>
    public static int CurrentPercent()
    {
        IntPtr dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return 100;
        try
        {
            int dpi = GetDeviceCaps(dc, LOGPIXELSX);
            return dpi <= 0 ? 100 : (int)Math.Round(dpi * 100.0 / 96.0);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, dc);
        }
    }

    /// <summary>把系统缩放设成 <paramref name="percent"/>（100/125/150/175/200）。</summary>
    public static bool Apply(int percent, out string detail)
    {
        percent = Math.Clamp(percent, 100, 500);
        int index = (int)Math.Round((percent - 100) / 25.0);
        int logPixels = (int)Math.Round(96.0 * percent / 100.0);

        int before = CurrentPercent();

        try
        {
            using (var desktop = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: true))
            {
                if (desktop == null)
                {
                    detail = "打不开 HKCU\\Control Panel\\Desktop";
                    return false;
                }

                desktop.SetValue("LogPixels", logPixels, RegistryValueKind.DWord);
                desktop.SetValue("Win8DpiScaling", 1, RegistryValueKind.DWord);
                desktop.SetValue("DpiScalingVer", 0x00001010, RegistryValueKind.DWord);
            }

            // 每块屏幕的 DpiValue：0=100% 1=125% 2=150% 3=175% 4=200% …
            using (var pm = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop\PerMonitorSettings"))
            {
                if (pm != null)
                {
                    var names = pm.GetSubKeyNames();
                    foreach (string name in names)
                    {
                        using var sub = pm.OpenSubKey(name, writable: true);
                        sub?.SetValue("DpiValue", index, RegistryValueKind.DWord);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            detail = "写注册表失败：" + ex.Message;
            return false;
        }

        // 让系统立刻生效（设置面板用的就是这一条）
        bool spi = SystemParametersInfo(SPI_SETLOGICALDPIOVERRIDE, (uint)index, IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);

        // 再广播一轮，让任务栏/桌面/已经开始渲染的窗口重排
        SendMessageTimeout((IntPtr)HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "WindowMetrics", SMTO_ABORTIFHUNG, 1500, out _);
        SendMessageTimeout((IntPtr)HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "Environment", SMTO_ABORTIFHUNG, 1500, out _);

        Thread.Sleep(600);
        int after = CurrentPercent();

        detail = after == before
            ? $"已写入 {percent}%（当前仍报 {after}%，部分程序需重新登录才更新）"
            : $"系统缩放 {before}% → {after}%";

        return true;
    }
}
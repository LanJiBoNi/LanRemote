using System.Runtime.InteropServices;
using LanRemote.Shared;
using Microsoft.Win32;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 改 Windows 系统缩放（设置 → 显示 → 缩放与布局 → "更改文本、应用等项目的大小"）。
/// 真·DPI 缩放：界面元素变大、可用桌面区域变小，分辨率与宽高比一个像素都不动。
/// 跟"把画面缩小编码再放大显示"完全不是一回事。
///
/// 2026-12-12 在 MENGYAN（TMX1601 2560×1600）实测出可用配方，之前失败的原因有两个：
///   1) <c>Win8DpiScaling=0</c> + <c>LogPixels</c> 为空时，系统压根不读 PerMonitorSettings 里的 DpiValue，
///      写进去等于写进垃圾桶——这就是"写了注册表当场没反应"的真因。
///   2) 光调 SPI_SETLOGICALDPIOVERRIDE 不够，必须先把上面两个键摆正，再 SPI + 广播 WM_SETTINGCHANGE。
/// 摆正之后实测（读任务栏 Shell_TrayWnd 的 DPI，任务栏是 per-monitor 感知的，最接近用户看到的效果）：
///   DpiValue -2 → 100%、-1 → 125%、0 → 150%、1 → 175%、2 → 200%、3 → 225%、4 → 250%，
///   即 index = 百分比 / 25 - 6，且**改完 1~2 秒内任务栏就跟着变**，不用注销、不用重启资源管理器。
/// </summary>
internal static class DpiScale
{
    private const int SPI_SETLOGICALDPIOVERRIDE = 0x009F;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;
    private const int HWND_BROADCAST = 0xFFFF;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private const string DesktopKey = @"Control Panel\Desktop";
    private const string PerMonitorKey = @"Control Panel\Desktop\PerMonitorSettings";

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr hdc, int index);

    private const int LOGPIXELSX = 88;

    /// <summary>是否已经改过（退出/断开时要还原）。</summary>
    public static bool Changed { get; private set; }

    private static bool _snapshotTaken;
    private static object? _oldLogPixels;
    private static object? _oldWin8;
    private static readonly Dictionary<string, int> _oldPerMonitor = new(StringComparer.OrdinalIgnoreCase);

    // 快照必须落盘：进程被强杀 / 服务重启时，内存里的 _old* 全没了，缩放就永久留在被改过的值上
    //（LAN 那台机器就被回环测试留成了 100%，用户整屏变小）。
    private static string SnapshotFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LanRemote", "dpi-snapshot.txt");

    private static void WriteSnapshot()
    {
        try
        {
            string dir = Path.GetDirectoryName(SnapshotFile)!;
            Directory.CreateDirectory(dir);
            var lines = new List<string>
            {
                "LogPixels=" + (_oldLogPixels?.ToString() ?? "-"),
                "Win8DpiScaling=" + (_oldWin8?.ToString() ?? "-"),
            };
            foreach (var (name, value) in _oldPerMonitor)
                lines.Add($"PM|{name}|{value}");
            File.WriteAllLines(SnapshotFile, lines);
        }
        catch (Exception ex)
        {
            Log.Warn("DPI 快照落盘失败（强杀后将无法自动还原）：" + ex.Message);
        }
    }

    private static void DeleteSnapshot()
    {
        try { if (File.Exists(SnapshotFile)) File.Delete(SnapshotFile); } catch { /* 忽略 */ }
    }

    /// <summary>
    /// 启动自检用：如果盘上还留着上次没还原的缩放快照，说明上次进程被强杀/服务重启了，
    /// 这里按快照把注册表写回去并广播，别让用户一开机就是"整屏变小"。
    /// </summary>
    public static bool RestoreFromDisk(out string detail)
    {
        detail = string.Empty;
        if (!File.Exists(SnapshotFile)) return false;

        try
        {
            object? logPixels = null;
            object? win8 = null;
            var per = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (string line in File.ReadAllLines(SnapshotFile))
            {
                if (line.StartsWith("LogPixels=", StringComparison.Ordinal))
                {
                    string v = line["LogPixels=".Length..];
                    logPixels = v == "-" ? null : int.Parse(v);
                }
                else if (line.StartsWith("Win8DpiScaling=", StringComparison.Ordinal))
                {
                    string v = line["Win8DpiScaling=".Length..];
                    win8 = v == "-" ? null : int.Parse(v);
                }
                else if (line.StartsWith("PM|", StringComparison.Ordinal))
                {
                    var parts = line.Split('|');
                    if (parts.Length == 3 && int.TryParse(parts[2], out int dv)) per[parts[1]] = dv;
                }
            }

            using (var desktop = Registry.CurrentUser.OpenSubKey(DesktopKey, writable: true))
            {
                if (desktop != null)
                {
                    if (logPixels is int lp) desktop.SetValue("LogPixels", lp, RegistryValueKind.DWord);
                    else desktop.DeleteValue("LogPixels", throwOnMissingValue: false);

                    if (win8 is int w8) desktop.SetValue("Win8DpiScaling", w8, RegistryValueKind.DWord);
                    else desktop.DeleteValue("Win8DpiScaling", throwOnMissingValue: false);
                }
            }

            using (var pm = Registry.CurrentUser.OpenSubKey(PerMonitorKey, writable: true))
            {
                if (pm != null)
                {
                    foreach (var (name, value) in per)
                    {
                        using var sub = pm.OpenSubKey(name, writable: true);
                        sub?.SetValue("DpiValue", value, RegistryValueKind.DWord);
                    }
                }
            }

            int index = per.Count > 0 ? per.Values.First() : 2;
            SystemParametersInfo(SPI_SETLOGICALDPIOVERRIDE, unchecked((uint)index), IntPtr.Zero,
                SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
            SendMessageTimeout((IntPtr)HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "WindowMetrics", SMTO_ABORTIFHUNG, 1500, out _);

            DeleteSnapshot();
            detail = $"启动自检：已按快照还原上次没还原的系统缩放（当前 {CurrentPercent()}%）";
            Log.Ok(detail);
            return true;
        }
        catch (Exception ex)
        {
            detail = "按快照还原缩放失败：" + ex.Message;
            Log.Warn(detail);
            return false;
        }
    }

    /// <summary>
    /// 当前缩放百分比。优先读任务栏窗口的 DPI（per-monitor 感知，代表用户真正看到的比例），
    /// 读不到再退回系统 DC 的 LOGPIXELSX。
    /// </summary>
    public static int CurrentPercent()
    {
        int dpi = 0;
        try
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero) dpi = (int)GetDpiForWindow(tray);
        }
        catch
        {
            // 忽略，下面还有退路
        }

        if (dpi <= 0)
        {
            IntPtr dc = GetDC(IntPtr.Zero);
            if (dc != IntPtr.Zero)
            {
                try { dpi = GetDeviceCaps(dc, LOGPIXELSX); }
                finally { ReleaseDC(IntPtr.Zero, dc); }
            }
        }

        return dpi <= 0 ? 100 : (int)Math.Round(dpi * 100.0 / 96.0);
    }

    /// <summary>把系统缩放设成 <paramref name="percent"/>（按 25 的整数倍取整：100/125/150/175/200…）。</summary>
    public static bool Apply(int percent, out string detail)
    {
        int target = (int)(Math.Round(Math.Clamp(percent, 100, 500) / 25.0) * 25);
        int before = CurrentPercent();
        int index = target / 25 - 6;   // 100% → -2、125% → -1、150% → 0、200% → 2

        TakeSnapshot();

        try
        {
            using (var desktop = Registry.CurrentUser.OpenSubKey(DesktopKey, writable: true))
            {
                if (desktop == null)
                {
                    detail = "打不开 HKCU\\Control Panel\\Desktop";
                    return false;
                }

                // 这两个键是"开关"：Win8DpiScaling=0 时系统根本不看 DpiValue，写多少都白写。
                desktop.SetValue("Win8DpiScaling", 1, RegistryValueKind.DWord);
                desktop.SetValue("LogPixels", (int)Math.Round(96.0 * target / 100.0), RegistryValueKind.DWord);
                desktop.SetValue("DpiScalingVer", 0x00001010, RegistryValueKind.DWord);
            }

            using (var pm = Registry.CurrentUser.CreateSubKey(PerMonitorKey))
            {
                if (pm != null)
                {
                    // 每块屏都要写：物理屏和超级屏（MTT VDD）各有一份，切来切去才不会一个跟着变一个不变。
                    foreach (string name in pm.GetSubKeyNames())
                    {
                        using var sub = pm.OpenSubKey(name, writable: true);
                        if (sub == null) continue;
                        sub.SetValue("DpiValue", index, RegistryValueKind.DWord);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            detail = "写注册表失败：" + ex.Message;
            return false;
        }

        // 摆正开关之后再叫系统重排：SPI 负责通知新 DPI，广播负责让资源管理器/任务栏重画。
        SystemParametersInfo(SPI_SETLOGICALDPIOVERRIDE, unchecked((uint)index), IntPtr.Zero,
            SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
        SendMessageTimeout((IntPtr)HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "WindowMetrics", SMTO_ABORTIFHUNG, 1500, out _);
        SendMessageTimeout((IntPtr)HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "Environment", SMTO_ABORTIFHUNG, 1500, out _);

        // 实测 1~2 秒内任务栏就换档，这里最多等 2.5 秒再给结论，免得回执比真实状态早。
        int after = before;
        for (int waited = 0; waited < 2500; waited += 250)
        {
            Thread.Sleep(250);
            after = CurrentPercent();
            if (Math.Abs(after - target) <= 6) break;
        }

        Changed = true;

        if (Math.Abs(after - target) <= 6)
        {
            detail = before == after ? $"系统缩放已是 {after}%" : $"系统缩放 {before}% → {after}%（分辨率与比例不变）";
            Log.Ok(detail);
            return true;
        }

        detail = $"已写入 {target}%，当前屏报 {after}%；多数界面会在 1~2 秒内跟上，个别已开的程序需要重开窗口";
        Log.Warn(detail);
        return true;
    }

    /// <summary>还原成本次远控前的缩放（退出/断开时调用）。</summary>
    public static bool Restore(out string detail)
    {
        detail = string.Empty;
        if (!_snapshotTaken || !Changed) return false;

        try
        {
            using (var desktop = Registry.CurrentUser.OpenSubKey(DesktopKey, writable: true))
            {
                if (desktop != null)
                {
                    if (_oldLogPixels == null) desktop.DeleteValue("LogPixels", throwOnMissingValue: false);
                    else desktop.SetValue("LogPixels", _oldLogPixels, RegistryValueKind.DWord);

                    if (_oldWin8 == null) desktop.DeleteValue("Win8DpiScaling", throwOnMissingValue: false);
                    else desktop.SetValue("Win8DpiScaling", _oldWin8, RegistryValueKind.DWord);
                }
            }

            using (var pm = Registry.CurrentUser.OpenSubKey(PerMonitorKey, writable: true))
            {
                if (pm != null)
                {
                    foreach (var (name, value) in _oldPerMonitor)
                    {
                        using var sub = pm.OpenSubKey(name, writable: true);
                        sub?.SetValue("DpiValue", value, RegistryValueKind.DWord);
                    }
                }
            }

            // 还原时给 SPI 一个"中间值"再回到目标值，系统才会真的重算一遍
            int index = _oldPerMonitor.Count > 0 ? _oldPerMonitor.Values.First() : 2;
            SystemParametersInfo(SPI_SETLOGICALDPIOVERRIDE, unchecked((uint)index), IntPtr.Zero,
                SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
            SendMessageTimeout((IntPtr)HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "WindowMetrics", SMTO_ABORTIFHUNG, 1500, out _);
            Thread.Sleep(400);

            Changed = false;
            detail = $"已还原系统缩放到 {CurrentPercent()}%";
            DeleteSnapshot();
            Log.Ok(detail);
            return true;
        }
        catch (Exception ex)
        {
            detail = "还原系统缩放失败：" + ex.Message;
            Log.Warn(detail);
            return false;
        }
    }

    private static void TakeSnapshot()
    {
        if (_snapshotTaken) return;
        _snapshotTaken = true;

        try
        {
            using var desktop = Registry.CurrentUser.OpenSubKey(DesktopKey, writable: false);
            _oldLogPixels = desktop?.GetValue("LogPixels");
            _oldWin8 = desktop?.GetValue("Win8DpiScaling");

            using var pm = Registry.CurrentUser.OpenSubKey(PerMonitorKey, writable: false);
            if (pm != null)
            {
                foreach (string name in pm.GetSubKeyNames())
                {
                    using var sub = pm.OpenSubKey(name, writable: false);
                    if (sub?.GetValue("DpiValue") is int v) _oldPerMonitor[name] = v;
                }
            }
        }
        catch
        {
            // 快照失败就退化成"不还原"，但绝不能挡住本次缩放
        }

        WriteSnapshot();
    }
}
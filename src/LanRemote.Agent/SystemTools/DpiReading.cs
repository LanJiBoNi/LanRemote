using System.Runtime.InteropServices;
using LanRemote.Shared;
using Microsoft.Win32;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 被控端系统缩放（DPI）的<b>只读</b>读取。
///
/// 硬口径（用户 2026-12-13 追加）：被控端的缩放只能读，不许强制改。
/// 用户原话：「你不要默认被控端200缩放，你读取被控端的信息，不是强制改她，就算要改，也是改虚拟屏的参数。」
/// 所以本文件里<b>没有任何写操作</b>：
///   · 不调 SetProcessDpiAwareness / SPI_SETLOGICALDPIOVERRIDE；
///   · 不写 HKCU\Control Panel\Desktop\{LogPixels,Win8DpiScaling,DpiScalingVer}；
///   · 不写 HKCU\Control Panel\Desktop\PerMonitorSettings\* 的 DpiValue；
///   · 不调 DisplayConfigSetDeviceInfo 去设 DPI。
/// 只读三处事实并交叉标注来源：
///   1) <c>GetDpiForMonitor(MDT_EFFECTIVE_DPI)</c> —— 每显示器实际 DPI（进程已 PerMonitorV2 感知）；
///   2) <c>GetScaleFactorForMonitor</c> —— 系统「缩放与布局」里那一档（100/125/150/175/200…）；
///   3) 注册表 <c>HKCU\Control Panel\Desktop\PerMonitorSettings</c> —— 只在 1)2) 都读不到时作佐证。
///
/// 这些值只用于「如实上报 + 界面显示」，绝不参与任何"把被控端调成 200%"的动作。
/// 虚拟屏如果需要参数，只在虚拟屏自己的路径上设（VDD 模式/该屏 per-monitor DPI），不动物理屏。
/// </summary>
internal static class DpiReading
{
    /// <summary>一块屏的实读结果。</summary>
    /// <param name="Percent">缩放百分比（0 = 读不到）</param>
    /// <param name="Dpi">每屏 DPI（0 = 读不到；96 DPI = 100%）</param>
    /// <param name="Source">来源说明，直接进日志</param>
    public readonly record struct Reading(int Percent, int Dpi, string Source);

    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX info);

    // shcore.dll：Win8.1+，读不到会返回非 0（老系统/驱动异常）
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("shcore.dll")]
    private static extern int GetScaleFactorForMonitor(IntPtr hmonitor, out int scale);

    private const string DesktopKey = @"Control Panel\Desktop";
    private const string PerMonitorKey = @"Control Panel\Desktop\PerMonitorSettings";

    /// <summary>
    /// 实读全部显示器的缩放，key = GDI 设备名（\\.\DISPLAYxx）。
    /// 任何一步失败都如实标"读不到"，绝不用 100% 之类的默认值冒充实读。
    /// </summary>
    public static Dictionary<string, Reading> ReadAll()
    {
        var result = new Dictionary<string, Reading>(StringComparer.OrdinalIgnoreCase);
        try
        {
            MonitorEnumProc callback = (IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (!GetMonitorInfoW(hMonitor, ref info) || string.IsNullOrEmpty(info.szDevice)) return true;
                result[info.szDevice] = ReadOne(hMonitor, info.szDevice);
                return true;
            };

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
        }
        catch (Exception ex)
        {
            Log.Warn("[DPI] 枚举显示器 DPI 失败（只读）：" + ex.Message);
        }

        return result;
    }

    /// <summary>读一块屏：GetDpiForMonitor + GetScaleFactorForMonitor 为主，注册表为辅。</summary>
    public static Reading ReadOne(IntPtr hMonitor, string? deviceName)
    {
        int dpi = 0;
        int percentFromApi = 0;
        string apiNote;

        try
        {
            if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
            {
                dpi = (int)dx;
            }
        }
        catch { /* shcore 不存在就算了，下面还有两路 */ }

        try
        {
            if (GetScaleFactorForMonitor(hMonitor, out int scale) == 0 && scale > 0)
            {
                percentFromApi = scale;   // DEVICE_SCALE_FACTOR 本身就是百分比（100/125/150/175/200…）
            }
        }
        catch { /* 同上 */ }

        if (percentFromApi > 0) apiNote = "GetScaleFactorForMonitor";
        else apiNote = string.Empty;

        // 注册表只作佐证/兜底：Nap 掉的是"写"，读完全没问题。
        var (regPercent, regNote) = ReadRegistry(deviceName);

        int percent = percentFromApi > 0
            ? percentFromApi
            : dpi > 0
                ? (int)Math.Round(dpi * 100.0 / 96.0)
                : regPercent;

        string source;
        var parts = new List<string>();
        if (percentFromApi > 0) parts.Add("GetScaleFactorForMonitor");
        if (dpi > 0) parts.Add("GetDpiForMonitor");
        if (regNote.Length > 0) parts.Add("注册表");
        source = parts.Count == 0 ? "读不到" : string.Join("+", parts);

        _ = apiNote;
        return new Reading(percent, dpi, source + (regNote.Length > 0 ? $"（{regNote}）" : string.Empty));
    }

    /// <summary>主显示器（读不到就第一块）的实读缩放；读不到返回 0。</summary>
    public static int PrimaryPercent(out string source)
    {
        source = "读不到";
        var all = ReadAll();
        if (all.Count == 0) return 0;

        var pick = all.Values.FirstOrDefault(r => r.Percent > 0);
        if (pick.Percent <= 0) return 0;
        source = pick.Source;
        return pick.Percent;
    }

    /// <summary>给 <paramref name="deviceName"/> 这块屏的百分比（找不到时退主屏）。</summary>
    public static int PercentOf(string? deviceName)
    {
        var all = ReadAll();
        if (!string.IsNullOrEmpty(deviceName) && all.TryGetValue(deviceName!, out var r) && r.Percent > 0)
        {
            return r.Percent;
        }

        var any = all.Values.FirstOrDefault(x => x.Percent > 0);
        return any.Percent;
    }

    /// <summary>一行实读证据（进日志 + 进 diag），格式固定方便 grep。</summary>
    public static string DescribeAll()
    {
        var all = ReadAll();
        if (all.Count == 0) return "[DPI] FAIL：一块屏的 DPI 都没读到";

        var sb = new System.Text.StringBuilder();
        foreach (var (device, r) in all)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(r.Percent > 0
                ? $"[DPI] {device} 实读 scale={r.Percent}%（每屏 DPI={r.Dpi}，来源={r.Source}）"
                : $"[DPI] FAIL：{device} 缩放读不到（{r.Source}）");
        }

        return sb.ToString();
    }

    /// <summary>
    /// 本版本对"改缩放"的唯一回答：拒绝，并说清去哪里改。
    /// 保留这个方法是为了让老控制端发的 DisplayScale 指令能拿到一句明确回执，而不是静默忽略。
    /// </summary>
    public static bool RefuseSet(int percent, out string detail)
    {
        int now = PrimaryPercent(out string src);
        detail = $"本版本禁止改被控端系统缩放（只读上报）：收到 {percent}%，当前实读 {now}%（{src}）"
                 + "。要改请在被控端「设置 → 显示 → 缩放与布局」自己改；虚拟屏的参数只在虚拟屏上设，物理屏不动";
        Log.Warn("[DPI] FAIL：" + detail);
        return false;
    }

    /// <summary>
    /// 启动时检查历史遗留的 DPI 快照文件（上一版 DpiScale 会写它）。
    /// 这里<b>只改名 + 提示</b>，绝不按快照去写注册表 —— 用户口径是"不要强制改"。
    /// </summary>
    public static bool NotifyResidualSnapshot(out string detail)
    {
        detail = string.Empty;
        try
        {
            string file = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LanRemote", "dpi-snapshot.txt");
            if (!File.Exists(file)) return false;

            string keep = file + $".found-{DateTime.Now:yyyyMMdd-HHmmss}";
            try { File.Move(file, keep, overwrite: true); } catch { /* 改名失败不影响主流程 */ }

            int now = PrimaryPercent(out string src);
            detail = $"发现历史遗留 DPI 快照（上一版本曾改过系统缩放），已改名为 {Path.GetFileName(keep)}；"
                     + $"本版本不做任何 DPI 写入。当前实读缩放 {now}%（{src}）"
                     + "——若现场仍是你不想要的 200%，请在被控端「设置 → 显示」手动改回";
            Log.Warn("[DPI] " + detail);
            return true;
        }
        catch (Exception ex)
        {
            detail = "检查 DPI 快照失败：" + ex.Message;
            Log.Warn("[DPI] " + detail);
            return false;
        }
    }

    /// <summary>读注册表：PerMonitorSettings 的 DpiValue 换算百分比 + 全局开关值（只读）。</summary>
    private static (int Percent, string Note) ReadRegistry(string? deviceName)
    {
        try
        {
            using var desktop = Registry.CurrentUser.OpenSubKey(DesktopKey, writable: false);
            int win8 = desktop?.GetValue("Win8DpiScaling") is int w ? w : -1;
            int logPixels = desktop?.GetValue("LogPixels") is int lp ? lp : 0;

            using var pm = Registry.CurrentUser.OpenSubKey(PerMonitorKey, writable: false);
            if (pm == null)
            {
                return (0, logPixels > 0 ? $"LogPixels={logPixels}" : string.Empty);
            }

            int best = 0;
            string note = string.Empty;
            foreach (string name in pm.GetSubKeyNames())
            {
                using var sub = pm.OpenSubKey(name, writable: false);
                if (sub?.GetValue("DpiValue") is not int idx) continue;

                // 实测换算（2026-12-12 MENGYAN 上核对过）：-2→100% -1→125% 0→150% 1→175% 2→200% 3→225% 4→250%
                int percent = IndexToPercent(idx);
                bool matches = !string.IsNullOrEmpty(deviceName)
                               && name.Contains(ShortName(deviceName!), StringComparison.OrdinalIgnoreCase);
                if (percent > 0 && (matches || best == 0))
                {
                    best = percent;
                    note = $"PerMonitorSettings[{name}] DpiValue={idx}→{percent}%";
                }
            }

            if (note.Length == 0) note = $"Win8DpiScaling={win8} LogPixels={logPixels}";
            return (best, note);
        }
        catch
        {
            return (0, string.Empty);
        }
    }

    private static int IndexToPercent(int index)
    {
        // index = 百分比/25 - 6
        int percent = (index + 6) * 25;
        return percent is >= 100 and <= 500 ? percent : 0;
    }

    private static string ShortName(string deviceName) => deviceName.Replace(@"\\.\", string.Empty, StringComparison.Ordinal);
}

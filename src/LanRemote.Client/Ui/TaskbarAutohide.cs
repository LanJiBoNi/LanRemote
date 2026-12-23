using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using LanRemote.Shared;

namespace LanRemote.Client;

/// <summary>
/// 真·全屏期间让本机任务栏「自动隐藏」：画面不再被任务栏盖住，鼠标移到底部才浮出来。
///
/// 为什么不用 &lt;TOPMOST&gt; 硬压：任务栏本身是 topmost，且它会周期性重排 z 序，
/// 全屏窗口再 topmost 也会被它盖住（现场实测：鼠标扫到屏幕底部，任务栏直接压在画面上）。
/// 改任务栏自身的状态（ABM_SETSTATE + ABS_AUTOHIDE）才是系统认可的做法，
/// 退出全屏时按进入前读到的原值还原。
///
/// 还原保障（三道，缺一不可）：
/// ① 正常退出全屏 → <see cref="Exit"/>；
/// ② 正常关窗/进程结束 → ProcessExit 兜底调 <see cref="Exit"/>；
/// ③ 崩溃 / 被强杀 / 断电 → 进场时先写标记文件，下次启动 <see cref="RecoverOnStartup"/> 读标记还原。
/// 标记文件只在「任务栏确实被改过」时存在，还原后立刻删除，不会残留。
/// </summary>
public static class TaskbarAutohide
{
    private const int ABM_GETSTATE = 0x00000004;
    private const int ABM_SETSTATE = 0x0000000A;
    private const int ABS_AUTOHIDE = 0x00000001;
    private const int ABS_ALWAYSONTOP = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    [DllImport("shell32.dll")]
    private static extern UIntPtr SHAppBarMessage(int dwMessage, ref APPBARDATA pData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    private static readonly object Gate = new();
    private static bool _active;
    private static int _savedState = -1;

    private static string MarkerPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LanRemote", "taskbar-autohide.json");

    static TaskbarAutohide()
    {
        // 正常关窗 / 进程正常结束时的兜底还原（强杀走标记文件那条路）
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Exit();
    }

    /// <summary>进入全屏时调用：把任务栏切成自动隐藏。可重复调用（幂等）。</summary>
    public static void Enter()
    {
        lock (Gate)
        {
            if (_active) return;
            var bars = FindTaskbars();
            if (bars.Count == 0)
            {
                Log.Warn("任务栏自动隐藏：没找到 Shell_TrayWnd，跳过（不影响全屏）");
                return;
            }

            int state;
            try
            {
                state = ReadState(bars[0]);
            }
            catch (Exception ex)
            {
                Log.Warn($"任务栏自动隐藏：读状态失败 {ex.Message}，跳过");
                return;
            }

            _savedState = state;
            _active = true;
            WriteMarker(state);

            int applied = 0;
            foreach (var h in bars)
            {
                if (SetState(h, ABS_AUTOHIDE)) applied++;
            }
            Log.Info($"全屏：任务栏自动隐藏已开（原状态=0x{state:X}，作用 {applied}/{bars.Count} 条任务栏）");
        }
    }

    /// <summary>退出全屏 / 进程结束：按进场前读到的原值还原。可重复调用（幂等）。</summary>
    public static void Exit()
    {
        lock (Gate)
        {
            if (!_active) return;
            _active = false;
            int restore = _savedState;
            _savedState = -1;
            if (restore < 0) return;

            int applied = 0;
            foreach (var h in FindTaskbars())
            {
                if (SetState(h, restore)) applied++;
            }
            DeleteMarker();
            Log.Info($"全屏退出：任务栏已还原到 0x{restore:X}（{applied} 条）");
        }
    }

    /// <summary>
    /// 启动时调用：上次若是崩溃/被强杀退出，任务栏还停在自动隐藏，这里读标记还原并清掉标记。
    /// </summary>
    public static void RecoverOnStartup()
    {
        try
        {
            if (!File.Exists(MarkerPath)) return;
            int state;
            using (var fs = File.OpenRead(MarkerPath))
            {
                var doc = JsonDocument.Parse(fs);
                state = doc.RootElement.GetProperty("state").GetInt32();
            }

            int applied = 0;
            foreach (var h in FindTaskbars())
            {
                if (SetState(h, state)) applied++;
            }
            DeleteMarker();
            Log.Warn($"检测到上次异常退出遗留的「任务栏自动隐藏」，已还原到 0x{state:X}（{applied} 条）");
        }
        catch (Exception ex)
        {
            Log.Warn($"任务栏状态还原失败（不影响使用）：{ex.Message}");
            DeleteMarker();
        }
    }

    private static List<IntPtr> FindTaskbars()
    {
        var list = new List<IntPtr>();
        var primary = FindWindow("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero) list.Add(primary);

        // 多屏：每块副屏各有自己的 Shell_SecondaryTrayWnd
        IntPtr after = IntPtr.Zero;
        for (int guard = 0; guard < 16; guard++)
        {
            after = FindWindowEx(IntPtr.Zero, after, "Shell_SecondaryTrayWnd", null);
            if (after == IntPtr.Zero) break;
            list.Add(after);
        }
        return list;
    }

    private static APPBARDATA NewData(IntPtr hwnd) => new()
    {
        cbSize = Marshal.SizeOf<APPBARDATA>(),
        hWnd = hwnd,
    };

    private static int ReadState(IntPtr hwnd)
    {
        var data = NewData(hwnd);
        return (int)SHAppBarMessage(ABM_GETSTATE, ref data).ToUInt64();
    }

    private static bool SetState(IntPtr hwnd, int state)
    {
        try
        {
            var data = NewData(hwnd);
            data.lParam = (IntPtr)state;
            SHAppBarMessage(ABM_SETSTATE, ref data);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"任务栏状态设置失败：{ex.Message}");
            return false;
        }
    }

    private static void WriteMarker(int state)
    {
        try
        {
            var dir = Path.GetDirectoryName(MarkerPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(MarkerPath, JsonSerializer.Serialize(new { state, savedAt = DateTime.Now }));
        }
        catch (Exception ex)
        {
            Log.Warn($"任务栏标记写入失败（崩溃后可能需手工关自动隐藏）：{ex.Message}");
        }
    }

    private static void DeleteMarker()
    {
        try
        {
            if (File.Exists(MarkerPath)) File.Delete(MarkerPath);
        }
        catch
        {
            // 删不掉不影响功能，下次启动会再还原一次（幂等）
        }
    }
}

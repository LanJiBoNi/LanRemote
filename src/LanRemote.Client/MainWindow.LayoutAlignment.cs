using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LanRemote.Client.Diag;
using LanRemote.Shared;

namespace LanRemote.Client;

/// <summary>
/// 窗口布局与分辨率对齐：全屏 / 最大化还原 / 最小化恢复 / 拖拽改大小 / 跨不同分辨率与 DPI 的显示器。
/// 解码渲染面按“当前画面区域物理像素 + 远端编码宽高比”等比 contain 计算；
/// 窗口拖拽过程去抖，不在最小化或布局未完成时用 0/极小尺寸重建解码器。
/// 「跟随当前显示屏」模式下，窗口移到另一块分辨率不同的显示器后自动把新尺寸同步给被控端虚拟屏。
/// </summary>
public sealed partial class MainWindow
{
    private DispatcherTimer? _layoutAlignTimer;
    private DispatcherTimer? _clientFollowTimer;
    private bool _layoutAlignmentHooked;
    private bool _layoutMinimizedLogged;
    private int _layoutCompactRetries;
    private string _layoutAlignReason = "layout";
    private int _lastClientScreenReqW;
    private int _lastClientScreenReqH;
    private long _lastClientScreenReqTicks;
    private string _lastClientMonitorKey = string.Empty;
    private int _lastClientLabelW;
    private int _lastClientLabelH;

    /// <summary>在 Loaded（HookRenderLoop）里调用一次：挂窗口/画面区域/显示器设置变化事件。</summary>
    private void HookLayoutAlignment()
    {
        if (_layoutAlignmentHooked) return;
        _layoutAlignmentHooked = true;

        // 画面控件自 2026-12-18 起按 1:1 像素对齐摆放（Stretch=None + 显式宽高），它的 SizeChanged
        // 由我们自己写宽高触发，挂在这里会变成自我触发。可用区域的变化统一看舞台：
        // _stage.SizeChanged 已在构造里挂到 OnStageSizeChanged（见 MainWindow 初始化）。
        SizeChanged += (_, _) => NoteLayoutChanged("window-size");
        LocationChanged += (_, _) => NoteLayoutChanged("window-move");
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                if (!_layoutMinimizedLogged)
                {
                    _layoutMinimizedLogged = true;
                    Log.Info("[布局对齐] 窗口最小化：暂停画面重排，恢复后再按实际画面区域对齐");
                }
                return;
            }

            _layoutMinimizedLogged = false;
            NoteLayoutChanged("window-state=" + WindowState);
        };
        DpiChanged += (_, _) => NoteLayoutChanged("dpi-changed");
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) NoteLayoutChanged("visible");
        };
        Closed += (_, _) => UnhookLayoutAlignment();

        try
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChanged;
        }
        catch
        {
            // 系统事件不可用时仍由窗口/画面区域的 SizeChanged 覆盖常规窗口状态变化
        }

        var (w, h) = ClientScreenSize();
        _lastClientLabelW = w;
        _lastClientLabelH = h;
        _lastClientMonitorKey = CurrentMonitorKey();
    }

    private void UnhookLayoutAlignment()
    {
        try { Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged; } catch { }
        if (_stage != null) _stage.SizeChanged -= OnClientVideoAreaSizeChanged;
        if (_image != null) _image.SizeChanged -= OnClientVideoAreaSizeChanged;
        _layoutAlignTimer?.Stop();
        _clientFollowTimer?.Stop();
    }

    private void OnClientVideoAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        NoteLayoutChanged("video-area");
    }

    private void OnSystemDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnSystemDisplaySettingsChanged(sender, e)));
            return;
        }

        Log.Info("[布局对齐] 系统显示设置发生变化（分辨率/缩放/显示器插拔），重新对齐画面");
        if (_nativeWidth > 0) RefreshOutputModeLabels(_nativeWidth, _nativeHeight);
        NoteLayoutChanged("display-settings");
    }

    /// <summary>去抖入口：窗口/画面区域连续变化时只保留最后一次，停稳约 180ms 后再重排。</summary>
    private void NoteLayoutChanged(string reason)
    {
        if (_pipeline == null || _nativeWidth <= 0) return;

        if (WindowState == WindowState.Minimized || !IsVisible)
        {
            return;
        }

        _layoutAlignReason = reason;
        _layoutCompactRetries = 0;

        if (_layoutAlignTimer == null)
        {
            _layoutAlignTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _layoutAlignTimer.Tick += (_, _) => OnLayoutAlignTick();
        }

        _layoutAlignTimer.Stop();
        _layoutAlignTimer.Start();
    }

    private void OnLayoutAlignTick()
    {
        _layoutAlignTimer?.Stop();
        if (_pipeline == null || _nativeWidth <= 0) return;

        if (WindowState == WindowState.Minimized || !IsVisible)
        {
            return;
        }

        var (vw, vh) = VideoAreaPixels();
        if (vw < 160 || vh < 100)
        {
            // 刚恢复/刚切全屏时 WPF 可能还没算完布局；最多再等 ~1.2s，期间绝不用极小尺寸重建解码器。
            _layoutCompactRetries++;
            if (_layoutCompactRetries <= 10)
            {
                _layoutAlignTimer!.Interval = TimeSpan.FromMilliseconds(120);
                _layoutAlignTimer.Start();
                return;
            }

            Log.Warn($"[布局对齐] 画面区域持续过小（{vw}×{vh}），暂不重建解码器");
            _layoutCompactRetries = 0;
            return;
        }

        _layoutCompactRetries = 0;

        // 先同步“跟随当前显示屏”的显示器信息（窗口拖到另一块屏/系统分辨率变化）。
        MaybeFollowClientScreenSize(_layoutAlignReason);

        var (encW, encH, renW, renH) = ResolveVideoSize();
        bool changed = encW != _encodeWidth || encH != _encodeHeight
                       || renW != _renderWidth || renH != _renderHeight;
        if (changed)
        {
            Log.Info($"[布局对齐] {_layoutAlignReason}：窗口 {WindowState}，画面区域 {vw}×{vh}，"
                     + $"目标 编码 {encW}×{encH} / 渲染 {renW}×{renH}"
                     + $"（当前 {_encodeWidth}×{_encodeHeight} / {_renderWidth}×{_renderHeight}）");
            ApplyVideoSize();
        }
    }

    private void OnClientFollowTick()
    {
        _clientFollowTimer?.Stop();
        MaybeFollowClientScreenSize("retry");
    }

    /// <summary>
    /// 「跟随当前显示屏」：以窗口当前所在显示器的物理分辨率为准；只有目标尺寸与上次请求不同才下发，
    /// 避免被控端把尺寸压回支持范围后无限重发。切屏进行中（_modeSwitchDeadline 未到）延后重试。
    /// </summary>
    private void MaybeFollowClientScreenSize(string reason)
    {
        if (_outputMode != OutputMode.ClientScreen) return;
        if (_session is not { IsConnected: true }) return;
        if (WindowState == WindowState.Minimized || !IsVisible) return;

        var (cw, ch) = ClientScreenSize();
        if (cw != _lastClientLabelW || ch != _lastClientLabelH)
        {
            _lastClientLabelW = cw;
            _lastClientLabelH = ch;
            if (_nativeWidth > 0) RefreshOutputModeLabels(_nativeWidth, _nativeHeight);
        }

        string monitorKey = CurrentMonitorKey();
        if (monitorKey != _lastClientMonitorKey)
        {
            Log.Info($"[跟随] 窗口所在显示器变化：{_lastClientMonitorKey} → {monitorKey}");
            _lastClientMonitorKey = monitorKey;
        }

        if (cw == _lastClientScreenReqW && ch == _lastClientScreenReqH) return;

        long now = Environment.TickCount64;
        if (_lastClientScreenReqW > 0 && now - _lastClientScreenReqTicks < 700)
        {
            ScheduleClientFollow((int)Math.Max(80, 700 - (now - _lastClientScreenReqTicks)));
            return;
        }

        if (_modeSwitchDeadline > now && _lastClientScreenReqW > 0)
        {
            ScheduleClientFollow((int)Math.Min(1200, Math.Max(150, _modeSwitchDeadline - now)));
            return;
        }

        Log.Info($"[跟随] 跟随当前显示屏（{cw}×{ch}）：窗口当前显示器 {monitorKey}（{reason}）→ 更新被控端虚拟屏尺寸");
        ShowToast($"跟随当前显示屏：{cw} × {ch}");
        SendDisplayMode(cw, ch, follow: 1);
    }

    private void ScheduleClientFollow(int delayMs)
    {
        if (_clientFollowTimer == null)
        {
            _clientFollowTimer = new DispatcherTimer();
            _clientFollowTimer.Tick += (_, _) => OnClientFollowTick();
        }

        _clientFollowTimer.Stop();
        _clientFollowTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(delayMs, 60, 1500));
        _clientFollowTimer.Start();
    }

    /// <summary>
    /// 窗口现在在哪块屏上的指纹。用「设备名 + 物理尺寸」而不是 rcMonitor：
    /// rcMonitor 在系统 DPI 感知进程里是被虚拟化过的坐标，两块不同 DPI 的屏可能算出很像的数字，
    /// 拖过去也认不出"换屏了"；设备名（\\.\DISPLAY1/2/62…）是唯一身份。
    /// </summary>
    private string CurrentMonitorKey()
    {
        try
        {
            IntPtr hwnd = _hwndSource?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero) hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return "no-hwnd";

            IntPtr monitor = MonitorFromWindow(hwnd, 2);
            if (monitor == IntPtr.Zero) return "no-monitor";
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref mi)) return "no-info";

            var r = mi.rcMonitor;
            // 缩放按"这块屏自己的 DPI"报，不能再用 VisualTreeHelper.GetDpi：系统 DPI 感知下它对
            // 所有窗口都返回系统 DPI（1.25），拖到 150% 的副屏也照样写 125% —— 用户看到的就是"识别错"。
            double scale = 0;
            try
            {
                if (GetDpiForMonitor(monitor, 0, out uint dx, out _) == 0 && dx > 0) scale = dx / 100.0;
            }
            catch
            {
                // 取不到就退回旧口径
            }
            if (scale <= 0) scale = VisualTreeHelper.GetDpi(this).DpiScaleX;

            // 物理尺寸优先（设备模式真读），拿不到才用 rcMonitor
            if (TryMonitorModeByDevice(monitor, out int pw, out int ph, out int phz, out string device)
                && pw > 0 && ph > 0)
            {
                return $"{device} {pw}×{ph}@{phz}Hz (rc {r.Left},{r.Top} {r.Right - r.Left}×{r.Bottom - r.Top} @{scale * 100:F0}%)";
            }

            return $"{r.Left},{r.Top} {r.Right - r.Left}×{r.Bottom - r.Top}@{scale * 100:F0}%";
        }
        catch
        {
            return "error";
        }
    }
}
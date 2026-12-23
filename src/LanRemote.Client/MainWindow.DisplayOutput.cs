using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using LanRemote.Client.Audio;
using LanRemote.Client.Diag;
using LanRemote.Shared.Diag;
using LanRemote.Client.Net;
using LanRemote.Client.Ui;
using LanRemote.Shared;
using LanRemote.Shared.Net;
using LanRemote.Shared.Video;
using RButton = LanRemote.Shared.MouseButton;
using RAction = LanRemote.Shared.MouseAction;
using WpfMouseButton = System.Windows.Input.MouseButton;

namespace LanRemote.Client;

public sealed partial class MainWindow
{
    /// <summary>为帧率开虚拟屏的进入时间戳（Environment.TickCount64，摘屏防抖窗口用）。</summary>
    private long _virtualForFpsEnteredTicks;

    /// <summary>摘屏防抖定时器：建屏后短时间内回到面板内档时延迟摘屏，消除短时摘/建拓扑乒乓。</summary>
    private DispatcherTimer? _virtualExitTimer;

    // ─────────────────────────── 侧栏 / 标签 ───────────────────────────

    private void ToggleSidebar()
    {
        _sidebarVisible = !_sidebarVisible;
        _sidebar.Visibility = _sidebarVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectTab(bool transfer)
    {
        _tabTransfer.IsChecked = transfer;
        _tabControl.IsChecked = !transfer;
        _transferPanel.Visibility = transfer ? Visibility.Visible : Visibility.Collapsed;
        _controlPanel.Visibility = transfer ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>传输开始/结束时把侧栏和「文件传输」页签亮出来，省得用户自己去找。</summary>
    private void EnsureTransferVisible()
    {
        if (!_sidebarVisible)
        {
            _sidebarVisible = true;
            _sidebar.Visibility = Visibility.Visible;
        }

        SelectTab(true);
    }

    private void OnMonitorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMonitorChange) return;
        if (_monitorBox.SelectedIndex < 0) return;

        _session?.SelectMonitor(_monitorBox.SelectedIndex);
        _monitorBox.IsEnabled = false;
        ShowToast("正在切换显示器…");

        // 被控端重建后会补发 HelloAck，之后重新启用下拉
        DispatcherTimer? reenable = null;
        reenable = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        reenable.Tick += (_, _) =>
        {
            reenable!.Stop();
            _monitorBox.IsEnabled = true;
        };
        reenable.Start();
    }

    /// <summary>点开虚拟屏/显示器下拉的那一刻，问一次被控端当前的真实分辨率。</summary>
    private void RequestDisplayInfo()
    {
        var session = _session;
        if (session == null || _nativeWidth <= 0) return;

        long now = Environment.TickCount64;
        if (now - _lastDisplayQueryTicks < 300) return;   // 两个下拉连着点也别连发
        _lastDisplayQueryTicks = now;
        session.QueryDisplay();
    }

    private void OnDisplayInfo(DisplayInfoMessage info)
    {
        if (info.Monitors.Count == 0) return;

        // 显示器下拉正展开时不能清 Items（WPF 弹层重入会闪），先记着，关掉再换
        if (_monitorBox.IsDropDownOpen)
        {
            _pendingDisplayInfo = info;
            ApplyDisplayInfo(info, rebuildList: false);
            return;
        }

        ApplyDisplayInfo(info, rebuildList: true);
    }

    /// <summary>
    /// 把被控端回报的显示器/分辨率落到界面：显示器列表、"跟随被控端"那行文字、
    /// 以及本机的 native 基线（分辨率真变了才重建，没变就一个字都不动）。
    /// </summary>
    private void ApplyDisplayInfo(DisplayInfoMessage info, bool rebuildList)
    {
        if (info.Monitors.Count == 0) return;

        _remoteMonitors = info.Monitors;
        _remoteActiveMonitor = Math.Clamp(info.ActiveMonitor, 0, info.Monitors.Count - 1);

        if (rebuildList)
        {
            _suppressMonitorChange = true;
            try
            {
                _monitorBox.Items.Clear();
                for (int i = 0; i < info.Monitors.Count; i++)
                {
                    var m = info.Monitors[i];
                    _monitorBox.Items.Add($"[{i}] {m.Width}×{m.Height}{(m.Primary ? " 主屏" : string.Empty)}");
                }
                _monitorBox.SelectedIndex = _remoteActiveMonitor;
            }
            finally
            {
                _suppressMonitorChange = false;
            }
        }

        var active = _remoteMonitors[_remoteActiveMonitor];
        int newW = Math.Max(2, active.Width & ~1);
        int newH = Math.Max(2, active.Height & ~1);

        // 帧率不再按"目标 120"骗显示：上限取被控端这块屏<b>实际刷新率</b>。
        if (active.Hz > 0) _remoteHz = active.Hz;

        // 拿到真实刷新率后立刻把"哪些档位超上限"标到下拉里，别让用户去猜。
        RefreshFpsLabels();

        // 系统缩放同样是"实读显示"，不是"我们能设多少"：只更新展示，绝不下发指令。
        if (active.ScalePercent > 0)
        {
            _remoteScale = active.ScalePercent;
            SelectScaleItem(active.ScalePercent, silent: true);
        }

        RefreshOutputModeLabels(newW, newH);

        if (newW == _nativeWidth && newH == _nativeHeight) return;

        // 基线真变了：本机重新算一遍尺寸并让被控端跟上，避免"下拉显示 A、画面还是 B"
        _nativeWidth = newW;
        _nativeHeight = newH;
        _rescaleCount = 0;
        UpdateOutputModeText();
        ApplyVideoSize(force: true);
        ShowToast($"被控端分辨率已更新：{newW} × {newH}");
    }

    /// <summary>下拉里那几档的文字带上被控端当前的真实像素，一眼看出"现在是多少"。</summary>
    private void RefreshOutputModeLabels(int nativeW, int nativeH)
    {
        void Set(ComboBox box, int index, string text)
        {
            if (index < 0 || index >= box.Items.Count) return;
            if (box.Items[index] is ComboBoxItem item) item.Content = text;
        }

        // 下拉项的文案跟着真值走（三档：跟随当前显示屏 / 跟随被控端 / 改被控端分辨率）
        var (scw, sch) = ClientScreenSize();
        Set(_outputBox, 0, $"跟随当前显示屏（{scw} × {sch}）");
        Set(_outputBox, 1, $"跟随被控端（{nativeW} × {nativeH}）");
        Set(_outputBox, 2, $"其他分辨率…（当前 {nativeW} × {nativeH}）");

        if (_outputModeBox.Items.Count == _outputBox.Items.Count)
        {
            for (int i = 0; i < _outputBox.Items.Count; i++)
            {
                if (_outputBox.Items[i] is ComboBoxItem src && _outputModeBox.Items[i] is ComboBoxItem dst)
                {
                    dst.Content = src.Content;
                }
            }
        }
    }

    private void OnOutputModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_outputBox.SelectedItem is not ComboBoxItem item) return;
        if (item.Tag is not string tag || !Enum.TryParse(tag, out OutputMode mode)) return;

        _outputMode = mode;
        _rescaleCount = 0;

        // 切到「其他分辨率」的瞬间必须先把档位对齐到原生比例，
        // 否则 _customResW/H 还停在旧默认值（1920×1080）上，一点就先把 16:10 改成 16:9。
        if (mode == OutputMode.Custom)
        {
            var ladder = AvailableResolutions();
            if (!ladder.Contains((_customResW, _customResH)))
            {
                var (w, h) = ladder[0];
                _customResW = w;
                _customResH = h;
                _syncingCustomRes = true;
                RebuildCustomResItems();
                _syncingCustomRes = false;
            }
        }

        // 换输出尺寸会让被控端重建编码器并按当前 _maxFps/_trueColor 起流；这里不再抢先发 SetQuality：
        // 旧管线先被预热切一次、随后又被分辨率切换整条拆掉，会白白多一次编码器重启和卡顿窗口。
        _pressure = 0;
        _currentFps = _targetFps;
        _prevOutputMode = mode;

        // 选了非原生档（其他分辨率 / 跟随当前显示屏）就自动走超级屏，不用用户先手动勾"关闭屏幕"；
        // 切回跟随被控端（原生）再自动收回开关、还原物理屏。开关状态全部用 _syncingDisplayOff 包住，
        // 不触发它自己的回发逻辑；实际超级屏/物理屏由下面的 SendDisplayMode 指令落地。
        var (reqW, reqH) = RequestedOutputSize();
        bool needSuper = OutputPolicy.NeedsSuperScreen((int)mode, reqW, reqH, _nativeWidth, _nativeHeight);
        bool restorePhysical = OutputPolicy.RestorePhysical((int)mode);
        _syncingDisplayOff = true;
        if (needSuper)
        {
            if (_displayOffSwitch.IsChecked != true) _displayOffSwitch.IsChecked = true;
            ShowToast("已自动切换到超级屏（原因：所选档非物理原生）");
            ClientDiag.Cut($"自动进超级屏：请求 {reqW}×{reqH}，原生 {_nativeWidth}×{_nativeHeight}");
        }
        else if (restorePhysical)
        {
            if (_displayOffSwitch.IsChecked == true) _displayOffSwitch.IsChecked = false;
            ShowToast("已自动还原物理屏");
            ClientDiag.Cut("自动还原物理屏：切回跟随被控端（原生）档");
        }
        _syncingDisplayOff = false;

        if (_session is { IsConnected: true } && !_syncingOutputMode)
        {
            if (mode == OutputMode.Custom)
            {
                Log.Info($"[跟随] 其他分辨率（{_customResW}×{_customResH}）→ 请求超级屏（物理屏保持无信号）");
                SendDisplayMode(_customResW, _customResH, follow: 2);
            }
            else if (mode == OutputMode.ClientScreen)
            {
                var (cw, ch) = ClientScreenSize();
                Log.Info($"[跟随] 跟随当前显示屏（{cw}×{ch}）→ 按本机屏尺寸建超级屏"
                         + $"（被控端原生 {_nativeWidth}×{_nativeHeight}，允许放大）");
                SendDisplayMode(cw, ch, follow: 1);
            }
            else
            {
                Log.Info($"[跟随] 跟随被控端（{_nativeWidth}×{_nativeHeight}）→ 退出超级屏，物理屏接回");
                SendDisplayMode(0, 0, follow: 0);
            }
        }

        UpdateOutputModeText();
        ApplyVideoSize(force: true);
    }

    /// <summary>
    /// 发"改被控端分辨率"指令。0×0 = 还原成连接前的模式。
    /// follow 只是让被控端把"跟随被控端 / 跟随当前显示屏 / 其他分辨率"三条路径分开记日志。
    /// 同时记一笔时间：切换后十几秒内画面会抖，这段时间不参与管线自愈判定。
    /// </summary>
    private void SendDisplayMode(int width, int height, byte follow = 0, bool forceVirtual = false, int fps = 0)
    {
        // 解码预算截断：被控端能编 8K，本机管线却吃不下（8K 一帧 BGRA 就 132MB，
        // 实测解码端 0 fps、画面冻在旧帧、重同步无限涨）。超预算的档位按比例缩到 4K 以内再请求，
        // 并在界面上如实说明——不静默改档，也不让用户对着一块死不动的画面。
        if (width > 0 && height > 0 && (long)width * height > MaxDecodePixels)
        {
            double k = Math.Sqrt(MaxDecodePixels / ((double)width * height));
            int cw = Math.Max(2, ((int)(width * k)) & ~1);
            int ch = Math.Max(2, ((int)(height * k)) & ~1);
            Log.Warn($"解码预算截断：请求 {width}×{height}（{width * (long)height / 1_000_000.0:F1} MP）"
                     + $" 超出本机解码上限 {MaxDecodePixels / 1_000_000.0:F1} MP → 按 {cw}×{ch} 起流");
            ShowToast($"这个档位本机解不动（{width}×{height}），已按 {cw}×{ch} 起流");
            width = cw;
            height = ch;
        }

        _lastDisplayModeTicks = Environment.TickCount64;
        _pipelineSlowTicks = 0;
        if (follow == 1 && width > 0 && height > 0)
        {
            // 记下"跟随当前显示屏"最近一次请求的尺寸，窗口跨屏后只有目标显示器分辨率真的变了才重发。
            _lastClientScreenReqW = width;
            _lastClientScreenReqH = height;
            _lastClientScreenReqTicks = Environment.TickCount64;
        }
        if (width > 0 && height > 0)
        {
            _modeSwitchWantW = width;
            _modeSwitchWantH = height;
            _modeSwitchBaseFrames = Interlocked.Read(ref _framesReceived);
            _modeSwitchDeadline = Environment.TickCount64 + 10_000;
            // 这次切档是"为了帧率才开虚拟屏"：ack 回来后要按所选帧率重新起流，
            // 而不是停在"面板 Hz 压下来的帧率"上（见 OnVirtualScreenAck）。
            _virtualForFps = forceVirtual;
        }
        else
        {
            _modeSwitchDeadline = 0;
            _virtualForFps = false;
        }
        _session?.SendDisplayMode(width, height, follow, forceVirtual, fps);
    }

    /// <summary>真正会生效的真彩状态：本机开了、且被控端这一版支持。</summary>
    private bool EffectiveTrueColor() => _trueColor && _agentSupportsTrueColor;

    /// <summary>切换真彩 4:4:4：色度不抽样，文字与彩色细边不再糊，代价是码率约翻倍。</summary>
    private void ApplyTrueColor()
    {
        _trueColor = _trueColorSwitch.IsChecked == true;
        if (_trueColor && !_agentSupportsTrueColor)
        {
            _trueColorSwitch.IsChecked = false;
            _trueColor = false;
            ShowToast("被控端版本不支持真彩 4:4:4，请先更新被控端");
            return;
        }

        _settings.TrueColor = _trueColor;
        DeviceStore.Save(_settings);
        _trueColorSlowTicks = 0;
        // 用户刚手动切过：两个看门狗计数都清零，否则会把切换前的旧证据算到新档头上。
        _trueColorFpsSlowTicks = 0;

        // 4:4:4 改的是像素格式，被控端必须重建编码器，所以强制要一帧关键帧，避免糊半秒
        _session?.SendQuality(_targetFps, 0, forceKeyframe: true, trueColor: _trueColor);
        ShowToast(_trueColor
            ? "真彩 4:4:4 已开：色度不抽样，码率约翻倍"
            : "真彩 4:4:4 已关：回到 4:2:0，省一半码率");
        UpdateStats();
    }

    /// <summary>侧栏那行"输出画面"只说人话：跟谁 + 缩放 + 最终像素。</summary>
    private void UpdateOutputModeText()
    {
        var text = Find<TextBlock>("OutputModeText");
        string head = _outputMode switch
        {
            OutputMode.Custom => $"其他分辨率 {_customResW} × {_customResH}（超级屏）",
            OutputMode.ClientScreen => "跟随当前显示屏",
            _ => "跟随被控端",
        };

        string tail = "";
        if (_nativeWidth > 0)
        {
            // 编码尺寸取唯一事实源 ActualEncodeSize()（协商编码尺寸，非实测到达帧尺寸）。
            var (encW, encH) = ActualEncodeSize();
            tail = $" · 编码 {encW} × {encH}";
        }

        // 系统缩放是"被控端实读"，客户端不算、不猜、不改（用户口径：读，不要强制改）
        if (_remoteScale > 0) tail += $" · 系统缩放 {_remoteScale}%（实读·只读）";
        else tail += " · 系统缩放 未知";

        text.Text = head + tail;

        // 「其他分辨率」才把那排档位露出来
        _customResBox.Visibility = _outputMode == OutputMode.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 侧栏与控制台两边同一步，不管这次是从哪儿改的
        if (_outputModeBox.Items.Count > 0 && _outputModeBox.SelectedIndex != _outputBox.SelectedIndex)
        {
            _syncingOutputMode = true;
            _outputModeBox.SelectedIndex = _outputBox.SelectedIndex;
            _syncingOutputMode = false;
        }
    }

    private void OnFpsChanged(object sender, SelectionChangedEventArgs e)
    {
        // 程序自己改选中项（被控端把帧率压回真实值）时不要再下发一次，否则会来回打。
        if (_syncingFps) return;
        if (_fpsBox.SelectedItem is not ComboBoxItem item) return;
        if (item.Tag is not int fps || fps <= 0) return;

        // V3 纯观测：记录本次切档入口快照，便于事后区分"手动点档"与"程序回弹"触发（台账 V3）。
        Log.Info($"[切档] OnFpsChanged 选中={fps} 当前目标={_targetFps} 面板Hz={_remoteHz} 帧率虚拟屏={_virtualForFps}");

        // 面板 Hz 做不到所选帧率时不再拦截：按用户口径「同分辨率 + 所选帧率」把它做成，
        // 被控端把虚拟屏建成该刷新率（TryEnter/ApplyActiveMode 里 fps 直接当 Hz 用），抓屏也就真能出这个帧率。
        // 旧行为是把档位置灰/退回原档，用户看到的是"我改了帧率，软件不认"。
        if (_remoteHz > 0 && fps > _remoteHz)
        {
            if (OpenVirtualForFps(fps)) return;
        }

        int prevFps = _targetFps;
        _targetFps = fps;
        _currentFps = fps;
        // 切档立刻同步到管线：在途帧上限按帧率换算，慢一拍就会用旧帧率的上限去掐新码流
        if (_pipeline != null) _pipeline.TargetFps = fps;
        // 帧率切换只改节拍，不碰真彩：漏传 trueColor 会被被控端当成"关 4:4:4"而重建编码器。
        _session?.SendQuality(fps, 0, forceKeyframe: true, trueColor: EffectiveTrueColor());

        // "为帧率开的虚拟屏"在目标帧率回到面板能力内之后要复位：物理屏接回，别让用户莫名其妙
        // 一直挂在一块虚拟屏上（他的输出模式可能还是"跟随被控端"）。
        if (_virtualForFps && fps <= _remoteHz)
        {
            ScheduleVirtualExit(fps);
        }

        // 切档只改目标帧率（+被控端 -framerate/GOP），**不再重算画面尺寸**。
        // 以前这里调 ApplyVideoSize(true)：帧率预算一变，渲染尺寸就变 → 解码器重建 → 收包队列整段
        // 当成"等关键帧"丢弃，实测就是切 120 时"收包 31/s、挤掉 202 帧、画面 392ms"。
        // 尺寸交给输出模式/窗口布局去定，帧率只管帧率。
        if (prevFps != fps)
        {
            Log.Info($"[切档] 目标帧率 {prevFps} → {fps} fps（不重建解码器、不清队列，等被控端在新 GOP 上换节拍）");
        }

        RefreshFpsLabels();
    }

    /// <summary>
    /// 当前输出档"该请求多大"：跟随当前显示屏=本机窗口所在显示器、其他分辨率=选中的自定义档、
    /// 跟随被控端=被控端原生。帧率驱动开虚拟屏时必须按同一尺寸建，不能再猜一个。
    /// </summary>
    private (int W, int H) CurrentOutputRequestSize()
    {
        switch (_outputMode)
        {
            case OutputMode.ClientScreen:
            {
                var (w, h) = ClientScreenSize();
                return (w, h);
            }
            case OutputMode.Custom:
                return (_customResW > 0 ? _customResW : _nativeWidth,
                        _customResH > 0 ? _customResH : _nativeHeight);
            default:
                return (_nativeWidth, _nativeHeight);
        }
    }

    /// <summary>与 <see cref="CurrentOutputRequestSize"/> 配套的跟随语义（发给被控端只为分清日志路径）。</summary>
    private byte FollowForCurrentOutput() => _outputMode switch
    {
        OutputMode.ClientScreen => (byte)1,
        OutputMode.Custom => (byte)2,
        _ => (byte)0,
    };

    /// <summary>
    /// 面板 Hz 做不到这个帧率时，按"当前分辨率 + 所选帧率"把虚拟屏开起来。
    /// 返回 true 表示已经接管这次切档（调用方不要再走 SendQuality 那条老路）。
    /// 走的是 DisplayMode 的 ForceVirtual 通道：被控端把虚拟屏按 Fps 建刷新率，物理屏断开，
    /// 编码尺寸 = 虚拟屏实际像素（不缩放），帧率 = 所选帧率。这正是用户要的"不支持就把虚拟屏开出来"。
    /// </summary>
    private bool OpenVirtualForFps(int fps)
    {
        if (_remoteHz <= 0 || fps <= _remoteHz) return false;

        var (vw, vh) = CurrentOutputRequestSize();
        if (_session is not { IsConnected: true })
        {
            ShowToast($"目标屏 {_remoteHz}Hz：连上后会自动按 {fps}Hz 开虚拟屏");
            return false;
        }
        if (vw <= 0 || vh <= 0) return false;

        int prev = _targetFps;
        _targetFps = fps;
        _currentFps = fps;
        if (_pipeline != null) _pipeline.TargetFps = fps;
        Log.Info($"[切档] 目标帧率 {prev} → {fps} fps 高于目标屏 {_remoteHz}Hz → "
                 + $"按 {vw}×{vh}@{fps}Hz 打开虚拟屏（同分辨率、所选帧率；物理屏断开）");
        ShowToast($"面板 {_remoteHz}Hz 不够：已按 {vw} × {vh} @ {fps}Hz 打开虚拟屏");
        SendDisplayMode(vw, vh, FollowForCurrentOutput(), forceVirtual: true, fps: fps);
        // 记下本次建屏时间戳并取消可能挂着的待摘定时器：进入防抖窗口，窗口内不再摘屏。
        _virtualForFpsEnteredTicks = Environment.TickCount64;
        _virtualExitTimer?.Stop();
        RefreshFpsLabels();
        return true;
    }

    /// <summary>为帧率开的虚拟屏回到面板能力内时的摘屏防抖窗口（毫秒，保守默认，可回调）。</summary>
    private const long VirtualExitDebounceMs = 1500;

    /// <summary>
    /// 帧率回到面板能力内 → 复位摘屏。建屏后不足防抖窗口的摘屏请求挂延迟定时器，
    /// 消除"超面板档↔面板内档"短时来回切换引发的摘/建拓扑乒乓；窗口内再次开屏则由
    /// <see cref="OpenVirtualForFps"/> 取消待摘定时器。
    /// </summary>
    private void ScheduleVirtualExit(int fps)
    {
        var (rw, rh) = CurrentOutputRequestSize();
        if (rw <= 0 || rh <= 0)
        {
            _virtualForFps = false;
            return;
        }

        long elapsed = Environment.TickCount64 - _virtualForFpsEnteredTicks;
        if (elapsed < VirtualExitDebounceMs)
        {
            Log.Info($"[切档] 帧率回到 {fps} fps（{_remoteHz}Hz 够用），进入 {VirtualExitDebounceMs}ms 摘屏防抖"
                     + $"（{elapsed}ms 前刚建屏，窗口内不摘屏）");
            _virtualExitTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(VirtualExitDebounceMs) };
            _virtualExitTimer.Stop();
            int exitW = rw;
            int exitH = rh;
            byte exitFollow = FollowForCurrentOutput();
            _virtualExitTimer.Tick -= OnVirtualExitTimerTick;
            _virtualExitTimer.Tick += OnVirtualExitTimerTick;
            _virtualExitTimer.Tag = (exitW, exitH, exitFollow);
            _virtualExitTimer.Start();
            return;
        }

        _virtualForFps = false;
        Log.Info($"[切档] 目标帧率回到 {fps} fps（{_remoteHz}Hz 够用）→ 复位显示模式（{rw}×{rh}），物理屏接回");
        SendDisplayMode(rw, rh, FollowForCurrentOutput());
    }

    /// <summary>防抖窗口结束后的待摘定时器回调：触发时重检会话/档位仍满足摘屏条件才摘，否则取消。</summary>
    private void OnVirtualExitTimerTick(object? sender, EventArgs e)
    {
        _virtualExitTimer?.Stop();
        if (_session is not { IsConnected: true } || !_virtualForFps || _targetFps > _remoteHz) return;
        if (_virtualExitTimer?.Tag is not (int w, int h, byte follow)) return;
        _virtualForFps = false;
        Log.Info($"[切档] 防抖窗口结束 → 复位显示模式（{w}×{h}），物理屏接回");
        SendDisplayMode(w, h, follow);
    }

    /// <summary>
    /// 握手后补一次"帧率可达性"检查：用户连上就选了高于面板的帧率时，握手只回执了面板压下来的值，
    /// 这里隔一拍把虚拟屏按所选帧率开起来（等种子显示指令先落地，别和建屏抢同一次拓扑提交）。
    /// </summary>
    private void ScheduleFpsVirtualScreen()
    {
        _fpsVirtualTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _fpsVirtualTimer.Stop();
        _fpsVirtualTimer.Tick += (_, _) =>
        {
            _fpsVirtualTimer!.Stop();
            if (_session is not { IsConnected: true }) return;
            if (_remoteHz <= 0 || _targetFps <= _remoteHz) return;
            OpenVirtualForFps(_targetFps);
        };
        _fpsVirtualTimer.Start();
    }

    /// <summary>
    /// 把下拉框改成指定帧率但不触发下发。被控端压回真实帧率、或握手拿到被控端实际 fps 时用。
    /// 档位表里没有这个值（例如屏是 50Hz）就原样留在当前项，只把数字显示对。
    /// </summary>
    private void SelectFpsItem(int fps)
    {
        int idx = Array.IndexOf(FpsLadder, fps);
        if (idx < 0) return;
        _syncingFps = true;
        try { _fpsBox.SelectedIndex = idx; }
        finally { _syncingFps = false; }
    }

    private void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            if (_session is not { IsConnected: true })
            {
                ShowToast("先连上一台电脑再全屏");
                return;
            }

            ShowHome(false);
            // 真·全屏：工具栏/侧栏/状态栏全部让位，只留画面。
            // _fullscreen 必须先置真，WM_GETMINMAXINFO 才会按整块显示器而不是工作区算最大化尺寸。
            _fullscreen = true;
            _topBar.Visibility = Visibility.Collapsed;
            _statusBar.Visibility = Visibility.Collapsed;
            _sidebar.Visibility = Visibility.Collapsed;
            _stageBorder.Margin = new Thickness(0);

            // 宿主底色压成纯黑：Image 是 Stretch=Uniform 等比居中，多出来的那一维由这块黑底对称补黑边，
            // 不允许露出深灰/白底形成空条。
            _stageBorder.Background = FullscreenBlackBrush;
            _stage.Background = FullscreenBlackBrush;

            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;

            // 任务栏改成自动隐藏：画面不再被它盖住，鼠标移到底部才浮出来。
            // 退出全屏/关窗/崩溃三种情况都会还原（见 TaskbarAutohide 的还原保障）。
            TaskbarAutohide.Enter();

            // 全屏瞬间画面区域尺寸变了，不能等 SizeChanged 那条 12%/1.5s 防抖闸门再重排——
            // 否则画面会停在小尺寸帧被放大上屏，看着又糊又卡。布局走完后强制按新画面区域重算一次。
            Dispatcher.BeginInvoke(new Action(() => ApplyVideoSize(force: true)),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else
        {
            _fullscreen = false;
            WindowState = WindowState.Normal;
            ResizeMode = ResizeMode.CanResize;

            // 还原任务栏原状态（用户原本开着自动隐藏的，就还它自动隐藏）
            TaskbarAutohide.Exit();
            _topBar.Visibility = Visibility.Visible;
            _statusBar.Visibility = Visibility.Visible;
            _sidebar.Visibility = _sidebarVisible ? Visibility.Visible : Visibility.Collapsed;
            _stageBorder.Margin = new Thickness(12);

            // 还原宿主底色与舞台透明背景
            _stageBorder.Background = StageBorderDefaultBrush;
            _stage.Background = System.Windows.Media.Brushes.Transparent;

            Dispatcher.BeginInvoke(new Action(() => ApplyVideoSize(force: true)),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }

    }
}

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
    // ─────────────────────────── 系统控制 ───────────────────────────

    /// <summary>
    /// 进入相对模式的指针锁定：用 ClipCursor 把系统指针钉在画面区域内，并按是否自绘光标隐藏系统光标。
    /// 为什么要钉住：旧实现只 CaptureMouse + 藏光标，本地指针撞到屏幕边缘就被系统夹住，
    /// Raw Input 增量随之丢失，手感就是"转不过去 / 越转越偏"。钉在区域内指针永不撞边，
    /// 增量始终由 Raw Input 提供。
    /// </summary>
    private void EnterRelativeLock()
    {
        bool clipOk = false;
        try
        {
            if (_stage.ActualWidth >= 2 && _stage.ActualHeight >= 2)
            {
                // 舞台四角的屏幕坐标 → ClipCursor 的裁剪矩形（指针被限制在这个矩形内）
                var tl = _stage.PointToScreen(new Point(0, 0));
                var br = _stage.PointToScreen(new Point(_stage.ActualWidth, _stage.ActualHeight));
                var rect = new RECT
                {
                    Left = (int)Math.Round(tl.X),
                    Top = (int)Math.Round(tl.Y),
                    Right = (int)Math.Round(br.X),
                    Bottom = (int)Math.Round(br.Y),
                };
                // 以系统返回值为准：裁剪没生效就不记"已锁定"，退出路径才不会误以为还钉着指针。
                clipOk = ClipCursor(ref rect);
            }
        }
        catch
        {
            // 窗口最小化 / 正在关闭时坐标换算会抛，按未锁定处理，退出路径再兜底解一次
            clipOk = false;
        }
        _cursorClipped = clipOk;

        _stage.CaptureMouse();

        // 相对模式：指针钉在舞台中心、发的是相对增量，本地系统光标留在画面上只会遮挡远端画面。
        // 这里不再绑"远端是否自绘光标"：远端覆盖层只在自绘能力位下才画（Diagnostics 显隐判定），
        // 老被控端的光标画在视频帧里；本地 Arrow 一律隐藏，避免本地指针压在远端光标/画面上。
        // ShowCursor 是全局计数，退出路径（ExitRelativeLock/断线/热键）必须配对 ShowCursor(true)。
        _stage.Cursor = Cursors.None;
        if (!_cursorHidden)
        {
            ShowCursor(false);
            _cursorHidden = true;
        }

        // 锁定态已变：按唯一口径刷新自绘光标覆盖层（裁剪未生效时不显示）。
        RefreshCursorOverlay();
    }

    /// <summary>
    /// 退出相对模式的指针锁定：ClipCursor(null) 解除裁剪、恢复系统光标与鼠标捕获。
    /// 退出相对模式 / 失焦 / 断线 / 关窗都必须走这里，不许把用户指针留在钉住状态。
    /// </summary>
    private void ExitRelativeLock()
    {
        if (_cursorClipped)
        {
            try { ClipCursor(IntPtr.Zero); } catch { /* 兜底：解除失败也不能留着裁剪 */ }
            _cursorClipped = false;
        }
        // 只在舞台真持有捕获时释放，避免对未捕获对象调 ReleaseMouseCapture 产生副作用。
        if (_stage.IsMouseCaptured) _stage.ReleaseMouseCapture();
        if (_cursorHidden)
        {
            ShowCursor(true);
            _cursorHidden = false;
        }
        _stage.Cursor = Cursors.Arrow;

        // 退出锁定即收起自绘光标：本地 Arrow 恢复，不与残留覆盖层叠加。
        HideCursorOverlay();
    }

    /// <summary>
    /// 按被控端实际输入后端刷新相对鼠标副标题：VHID 说明游戏内可用，MSG 明确提示可能被过滤，
    /// 避免用户在 MSG 后端对着"适合 3D 游戏"的固定文案反复试视角。
    /// </summary>
    /// <summary>按被控端实际后端生成相对鼠标提示文案（主面板副标题与弹出菜单共用）。</summary>
    private string RelativeHint() => _agentInputBackend == InputBackendKind.Vhid
        ? "虚拟 HID：游戏内视角/键鼠可用"
        : "消息注入：游戏内键鼠可能无效，视角不转需加载虚拟 HID 驱动";

    private void UpdateRelativeHint()
    {
        if (_relativeHintText == null) return;
        _relativeHintText.Text = RelativeHint();
    }

    private void ApplyRelativeMouse()
    {
        _relativeMouse = _relativeSwitch.IsChecked == true;

        _rawDx = 0;
        _rawDy = 0;
        _movePending = false;

        if (_relativeMouse)
        {
            // 进入相对模式：ClipCursor 钉住指针 + 隐藏系统光标（见 EnterRelativeLock）
            EnterRelativeLock();
            _lastMousePoint = new Point(_stage.ActualWidth / 2, _stage.ActualHeight / 2);
            if (_selfDrawnCursor) RecenterLocalCursor();
        }
        else
        {
            // 退出：必须解开指针锁定、恢复光标，不许把用户指针留在钉住状态
            ExitRelativeLock();
            // 绝对模式：落点由本地指针决定，本地指针自己就是最准的指示器，不再叠自绘
            RefreshCursorOverlay();
        }

        UpdateRelativeHint();

        string hint = !_relativeMouse
            ? "已恢复绝对鼠标"
            : _agentInputBackend == InputBackendKind.Msg
                ? "相对鼠标已开启：当前为消息注入后端，游戏内视角/键鼠可能无效"
                : _selfDrawnCursor
                    ? "相对鼠标：原始计数 + 光标自绘（虚拟 HID）"
                    : "相对鼠标已开启：本地光标已隐藏，远端光标跟随画面帧；看不到光标请切回绝对模式";

        ShowToast(hint);
    }

    /// <summary>
    /// 关闭屏幕（对标 UU 的"关闭显示屏"，这里统一叫"关闭屏幕"）：走超级屏——
    /// 桌面整体搬到虚拟显示器（VDD），物理输出从拓扑里摘掉，物理屏真的无信号，
    /// 而抓到的是虚拟屏的合成结果，帧率与画质完全不受影响。关掉即原样回灌物理拓扑。
    /// 和"分辨率"是同一套机制：分辨率下拉里选具体档位时也会自动切到超级屏。
    /// </summary>
    private void ToggleDisplayOff()
    {
        if (_syncingDisplayOff) return;

        if (_session is not { IsConnected: true })
        {
            _syncingDisplayOff = true;
            _displayOffSwitch.IsChecked = false;
            _syncingDisplayOff = false;
            return;
        }

        bool on = _displayOffSwitch.IsChecked == true;

        // 关掉"关闭屏幕"等于把桌面交回物理屏，分辨率自然回到"跟随被控端"：
        // 这里只同步下拉的显示，不再多发一条改分辨率指令（被控端退出超级屏时已经还原了）。
        if (!on && _outputMode == OutputMode.Custom && _outputBox.Items.Count > 1)
        {
            _syncingOutputMode = true;
            _outputBox.SelectedIndex = 1;
            _syncingOutputMode = false;
            _outputMode = OutputMode.Native;
            _prevOutputMode = OutputMode.Native;
            UpdateOutputModeText();
        }

        _session.SendControl(on ? ControlAction.MonitorOff : ControlAction.MonitorOn);
        ShowToast(on ? "已切到超级屏：被控端物理屏无信号，画面照常传输" : "已恢复被控端屏幕");
    }

    private void ToggleMute()
    {
        if (_session is not { IsConnected: true }) return;

        bool on = _muteSwitch.IsChecked == true;
        _muteOn = on;
        _session.SendControl(on ? ControlAction.MuteOn : ControlAction.MuteOff);
        ShowToast(on ? "已静音被控端本机：这边照常能听到它的声音" : "已恢复被控端本机声音");
    }

    private void SendControl(ControlAction action, string label)
    {
        if (_session is not { IsConnected: true })
        {
            ShowToast("未连接");
            return;
        }

        _session.SendControl(action);
        ShowToast($"{label}：已发送");
    }

    private void ApplyRemoteStats(StatsMessage stats)
    {
        _remoteCaptureUs = stats.CaptureUs;
        _remoteEncodeUs = stats.EncodeUs;
        _remoteQueued = stats.QueuedFrames;
        UpdateStats();
    }

    private long _clickWarnTicks;

    /// <summary>
    /// 被控端说"这一下系统没认"时，直接告诉用户为什么，别让人对着没反应的界面反复点。
    /// 最常见的一种：被控端前台是管理员权限的窗口（任务管理器、游戏启动器、安装包），
    /// 而被控端自己是普通权限——Windows 的 UIPI 会把注入的键鼠悄悄丢掉，且不报任何错。
    /// </summary>
    private void ExplainRejectedClick(string diag)
    {
        if (diag.Contains("verdict=已被系统接受", StringComparison.Ordinal)) return;

        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _clickWarnTicks) < 15_000) return;
        Interlocked.Exchange(ref _clickWarnTicks, now);

        bool notElevated = diag.Contains("被控端权限=普通权限", StringComparison.Ordinal);
        bool notAccepted = diag.Contains("系统没有接受左键按下", StringComparison.Ordinal)
                           || diag.Contains("系统拒绝了这次注入", StringComparison.Ordinal);
        bool offTarget = diag.Contains("光标没有落到目标位置", StringComparison.Ordinal);

        string text;
        if (notAccepted && notElevated)
        {
            int cut = diag.IndexOf("点中=", StringComparison.Ordinal);
            string target = cut >= 0 ? diag[(cut + 3)..].Split(' ')[0] : "管理员权限的程序";
            text = $"点击没有生效：被控端当前前台是管理员权限的「{target}」，" +
                   "被控端需要以管理员身份运行才能操作它";
        }
        else if (offTarget)
        {
            text = "点击没有生效：被控端的光标没能移到目标位置（可能正弹着 UAC 提示或锁屏）";
        }
        else
        {
            text = "点击没有生效：被控端没有接受这次鼠标操作";
        }

        ShowToast(text);
        Log.Warn(text);
    }

    private void OnControlAck(ControlAckMessage ack)
    {
        // 被控端把请求帧率压低了（屏刷新不够 / gdigrab 通道只有 60Hz）：
        // 界面必须改成真实值并说清原因。以前这里什么都不做，用户选 120、界面写着 120、
        // 实际跑 60，观感就是"切了没反应、越切越卡"。
        if (ack.Ok && ack.Fps > 0 && ack.Action == ControlAction.RestartVideo && ack.Fps != _targetFps)
        {
            // 2026-12-21 现场：用户选了 120fps，被控端回执报「本机抓屏通道上限 60Hz → 已按 60fps 起流」，
            // 这里立刻把目标帧率改成 60 并把下拉弹回 60 —— 用户看到的就是「改帧率不生效」。
            // 处在超级屏（虚拟屏）里时，抓屏通道的上限是虚拟屏自己的刷新率，回执里的 60 只代表
            // “这一拍还没换过来”，不能拿它覆盖用户所选的目标帧率；只记日志，等下一条回执/实测收敛。
            bool superScreen = _displayOffSwitch.IsChecked == true || _outputMode != OutputMode.Native;
            if (superScreen)
            {
                Log.Warn($"帧率回执：请求 {_targetFps}fps，被控端本拍报告 {ack.Fps}fps（{ack.Detail}）；"
                         + "当前在超级屏，保留用户所选目标帧率，不回落");
            }
            else
            {
                int requested = _targetFps;
                int actual = Math.Clamp(ack.Fps, 5, 240);
                Log.Warn($"帧率回执：请求 {requested}fps → 被控端实际 {actual}fps（{ack.Detail}）");
                _targetFps = actual;
                _currentFps = actual;
                if (_pipeline != null) _pipeline.TargetFps = actual;
                SelectFpsItem(actual);
                RefreshFpsLabels();
                ShowToast(actual < requested
                    ? $"请求 {requested}fps → 被控端按 {actual}fps 跑：{ack.Detail}"
                    : $"请求 {requested}fps 已就位（{ack.Detail}）");
            }
        }
        // 改虚拟屏缩放的回执：必须让用户看到"到底改成了没、系统读回是多少"。
        if (ack.Action == ControlAction.DisplayScale)
        {
            Log.Info($"改缩放回执：{ack.Detail}");
            ShowToast(ack.Ok ? ack.Detail : $"缩放没改成：{ack.Detail}");
            int at = ack.Detail.LastIndexOf("缩放 → ", StringComparison.Ordinal);
            if (at >= 0)
            {
                string rest = ack.Detail[(at + 4)..];
                int cut = 0;
                while (cut < rest.Length && char.IsDigit(rest[cut])) cut++;
                if (cut > 0 && int.TryParse(rest[..cut], out int want) && want > 0)
                {
                    // 用户点的档位 = 已经写进虚拟屏的那一档（回执里同时带着系统此刻读回值，
                    // 那个值要等桌面重建才跟上来，所以界面按"用户选的档"显示，日志留真实读回）。
                    _remoteScale = want;
                    SelectScaleItem(want, silent: true);
                    UpdateOutputModeText();
                }
            }

            return;
        }

        // 被控端每次左键按下后的现场快照：只进日志，不打扰界面。
        // "点了没反应"的答案就在这一行里（系统认没认、点中了谁、对方是不是管理员权限）。
        if (ack.Action == ControlAction.ClickDiag)
        {
            Log.Info(ack.Detail);
            ExplainRejectedClick(ack.Detail);
            return;
        }
        // 被控端汇报"真正在跑的编码器"：不必弹 toast，放到编码药丸的 tooltip 里
        bool encoderReport = ack.Ok && ack.Action == ControlAction.RestartVideo
                             && (ack.Detail.Contains("硬件编码", StringComparison.Ordinal)
                                 || ack.Detail.Contains("软件编码", StringComparison.Ordinal));
        if (encoderReport)
        {
            _agentEncoderDetail = ack.Detail;
            UpdateStats();
            return;
        }

        // 改分辨率成功不弹 toast（画面本身就会变，另有一条"被控端分辨率已更新"）；
        // 失败必须弹，用户才知道是这块屏不支持还是驱动拒绝。
        if (ack.Ok && ack.Action == ControlAction.DisplayMode)
        {
            Log.Info($"改分辨率回执：{ack.Detail}");
            if (_virtualForFps)
            {
                Log.Info($"[切档] 为帧率开的虚拟屏已就位：目标 {_targetFps}fps（面板给不了 → 虚拟屏按 {_targetFps}Hz 建）");
            }

            // 档位名和真实生效的模式不一致时不许静默：被控端回执里带了"已降级"，必须弹给用户看。
            // 用户被"选了某档、实际却是另一档"坑过，这条提示就是他要的"写清降级到 X 的原因"。
            if (ack.Detail.Contains("降级", StringComparison.Ordinal))
            {
                ShowToast($"分辨率{ack.Detail.Substring(ack.Detail.IndexOf("降级", StringComparison.Ordinal))}");
                Log.Warn($"分辨率降级：{ack.Detail}");
            }

            _lastDisplayModeTicks = Environment.TickCount64;
            _pipelineSlowTicks = 0;

            // 尺寸刚变过：立刻丢掉旧尺寸的积压帧、只管等关键帧，
            // 不然会先花一秒多把旧画面放完，看起来就是"切完分辨率卡一下"。
            _pipeline?.ForceResync();

            // 「关闭屏幕」和「分辨率」其实是同一件事：两者都靠超级屏（虚拟显示器）实现。
            // 所以只要被控端说这次走的是超级屏，开关就要跟着亮/灭，别让界面和真实状态打架。
            bool onSuper = ack.Detail.Contains("超级屏", StringComparison.Ordinal)
                           || ack.Detail.Contains("虚拟屏", StringComparison.Ordinal);
            bool followAgent = ack.Detail.Contains("跟随被控端", StringComparison.Ordinal);
            _syncingDisplayOff = true;
            if (onSuper)
            {
                if (_displayOffSwitch.IsChecked != true) _displayOffSwitch.IsChecked = true;
            }
            else if (followAgent)
            {
                if (_displayOffSwitch.IsChecked == true) _displayOffSwitch.IsChecked = false;
            }

            _syncingDisplayOff = false;

            // 以前这里会挂一个"9 秒后无条件重建管线"的定时器，用来救 DXGI 假活。
            // 实测那就是用户说的"切完分辨率还要再顿一下"：画面本来已经好了，9 秒后又被自己断一次。
            // 现在抓屏在超级屏上走 gdigrab、物理屏上也有基于延迟的按需自愈，这条无条件重建已删除。
            return;
        }

        // 降级也算"画面尺寸真的变了"：必须按新尺寸重新对齐解码器，否则会先放完旧尺寸的积压帧，
        // 看起来就是"切完卡一下"，和用户报的卡顿是同一现象。
        if (!ack.Ok && ack.Action == ControlAction.DisplayMode)
        {
            Log.Warn($"改分辨率未生效：{ack.Detail}");
            // 与成功分支口径对齐：先丢本地排队包、催一个 IDR，再让管线重对齐；session 空则跳过。
            var backlogSession = _session;
            if (backlogSession != null)
            {
                backlogSession.FlushVideoQueue();
                backlogSession.RequestKeyframe();
            }
            _pipeline?.ForceResync();

            // 被控端已把拓扑退回物理屏（Detail 含"恢复原拓扑"）：界面开关跟着收回，别让界面还亮着超级屏。
            // 回执完整原因原样带进 toast，不许静默。
            bool rolledBack = ack.Detail.Contains("恢复原拓扑", StringComparison.Ordinal);
            if (rolledBack)
            {
                _syncingDisplayOff = true;
                if (_displayOffSwitch.IsChecked == true) _displayOffSwitch.IsChecked = false;
                _syncingDisplayOff = false;
                ClientDiag.Cut($"分辨率请求被回滚，已还原物理屏：{ack.Detail}");
            }
            ShowToast($"分辨率没切过去：{ack.Detail}");
            return;
        }

        // 系统缩放的回执：把回执里描述的结果播报出来（用户要知道"要不要重新登录才生效"）
        if (ack.Action == ControlAction.DisplayScale)
        {
            // 只读口径：被控端会拒绝这类"设缩放"的指令并说明去哪改。这里如实弹出，不改下拉、不假装成功。
            Log.Info($"系统缩放回执（只读）：{ack.Detail}");
            ShowToast(ack.Ok ? ack.Detail : $"系统缩放只读：{ack.Detail}");
            SelectScaleItem(_remoteScale > 0 ? _remoteScale : 100, silent: true);
            return;
        }

        // 诊断靶子回执：只记日志 + 播报，不联动任何开关状态
        if (ack.Action == ControlAction.LaunchDiagnostic)
        {
            if (ack.Ok) Log.Info($"[诊断靶子] {ack.Detail}");
            else Log.Warn($"[诊断靶子] {ack.Detail}");
            ShowToast(ack.Detail);
            return;
        }

        // 「关闭屏幕」成功：开关要落在"开"，否则界面和真实状态打架（用户会以为没生效）
        if (ack.Action == ControlAction.MonitorOff && ack.Ok)
        {
            Log.Info($"关闭屏幕回执：{ack.Detail}");
            _syncingDisplayOff = true;
            if (_displayOffSwitch.IsChecked != true) _displayOffSwitch.IsChecked = true;
            _syncingDisplayOff = false;
            // 切超级屏会重建被控端管线：立刻丢掉旧尺寸积压并等新关键帧，避免切完卡一下/放旧画面。
            _lastDisplayModeTicks = Environment.TickCount64;
            _pipelineSlowTicks = 0;
            _pipeline?.ForceResync();
            ShowToast(ack.Detail);
            return;
        }

        // 退出超级屏/恢复物理屏成功：同样要重同步，否则旧虚拟屏尺寸的积压在解码器里回放。
        if (ack.Action == ControlAction.MonitorOn && ack.Ok)
        {
            Log.Info($"恢复屏幕回执：{ack.Detail}");
            _syncingDisplayOff = true;
            if (_displayOffSwitch.IsChecked == true) _displayOffSwitch.IsChecked = false;
            _syncingDisplayOff = false;
            _lastDisplayModeTicks = Environment.TickCount64;
            _pipelineSlowTicks = 0;
            _pipeline?.ForceResync();
            ShowToast(ack.Detail);
            return;
        }

        ShowToast(ack.Ok ? ack.Detail : $"失败：{ack.Detail}");

        if (!ack.Ok)
        {
            if (ack.Action == ControlAction.MuteOn) _muteSwitch.IsChecked = false;
            // 关屏/点亮被被控端拒绝（禁用显示器控制、抓屏未就绪等）：把开关收回去，别假装成功
            if (ack.Action is ControlAction.MonitorOff or ControlAction.MonitorOn)
                _displayOffSwitch.IsChecked = false;

            // 被控端说"4:4:4 出不来"：把开关和状态栏一起收回去，别让用户以为还开着
            if (ack.Detail.Contains("4:4:4", StringComparison.Ordinal))
            {
                _agentSupportsTrueColor = false;
                _trueColor = false;
                _trueColorSwitch.IsChecked = false;
                _trueColorSwitch.IsEnabled = false;
                _settings.TrueColor = false;
                DeviceStore.Save(_settings);
                UpdateStats();
            }
        }
    }
}

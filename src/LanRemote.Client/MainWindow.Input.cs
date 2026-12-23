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
    // ─────────────────────────── 输入 ───────────────────────────

    private void RegisterRawMouse(IntPtr hwnd)
    {
        try
        {
            var devices = new[]
            {
                new RAWINPUTDEVICE
                {
                    usUsagePage = 0x01,          // Generic Desktop
                    usUsage = 0x02,              // Mouse
                    dwFlags = 0,                 // 只在本窗口前台时收，不做后台监听
                    hwndTarget = hwnd,
                },
            };

            _rawMouseReady = RegisterRawInputDevices(devices, 1,
                (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            if (_rawMouseReady) Log.Info("[鼠标] Raw Input 注册成功，相对移动走原始设备计数");
            else Log.Warn("[鼠标] Raw Input 注册失败：相对移动退回指针位置差分（精度差、可能丢增量）");
        }
        catch (Exception ex)
        {
            _rawMouseReady = false;
            System.Diagnostics.Debug.WriteLine("Raw Input 注册失败：" + ex.Message);
            Log.Warn($"[鼠标] Raw Input 注册异常：{ex.Message}；相对移动退回指针位置差分");
        }
    }

    private IntPtr _rawBuffer;
    private const uint RID_INPUT = 0x10000003;

    /// <summary>
    /// 相对模式的位移来源。这里只做"累加"，不发送、不注入——
    /// 发送节奏由 _moveTimer 统一控制，收发彻底解耦，读多快都不会把网络打爆。
    /// </summary>
    private void OnRawMouse(IntPtr hRawInput)
    {
        if (!_relativeMouse || _inputReleased) return;
        if (_session is not { IsConnected: true }) return;

        if (_rawBuffer == IntPtr.Zero) _rawBuffer = Marshal.AllocHGlobal(128);

        uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        uint size = 128;
        uint got = GetRawInputData(hRawInput, RID_INPUT, _rawBuffer, ref size, headerSize);
        if (got == 0 || got == uint.MaxValue) return;

        var raw = Marshal.PtrToStructure<RAWINPUTMOUSE>(_rawBuffer);
        if (raw.header.dwType != 0) return;              // 0 = RIM_TYPEMOUSE

        // 只累加原始计数（物理鼠标计数，不乘灵敏度）：灵敏度在 FlushPendingMove 里统一乘一次，
        // 避免 1.0 以外的档位被乘两次；取整误差也按同一单位留在累加器里。
        _rawDx += raw.mouse.lLastX;
        _rawDy += raw.mouse.lLastY;

        if (_rawDx != 0 || _rawDy != 0) QueueMove();
    }

    /// <summary>相对模式：把本地光标钉回画面中心，才能一直往外甩而不撞屏幕边缘。</summary>
    private void RecenterLocalCursor()
    {
        try
        {
            if (_stage.ActualWidth < 2 || _stage.ActualHeight < 2) return;
            var center = _stage.PointToScreen(
                new Point(_stage.ActualWidth / 2, _stage.ActualHeight / 2));
            SetCursorPos((int)Math.Round(center.X), (int)Math.Round(center.Y));
        }
        catch
        {
            // 窗口最小化/正在关闭时 PointToScreen 会抛，忽略即可
        }
    }

    private void OnStageMouseMove(object sender, MouseEventArgs e)
    {
        if (_inputReleased) return;
        if (_session is not { IsConnected: true }) return;

        var position = e.GetPosition(_stage);

        if (_relativeMouse)
        {
            // 相对模式的位移全部来自 Raw Input（见 OnRawMouse）：
            // WM_MOUSEMOVE 的坐标被加速度曲线和屏幕边缘夹过，拿它算位移会漂、会丢。
            if (!_rawMouseReady) OnStageMouseMoveFallback(position);
            return;
        }

        // 拖拽时鼠标会被捕获到舞台外（甚至窗口外），这时不能把事件丢掉：
        // 夹到画面边缘继续发，否则"长按拖拽出界"会变成远端光标卡住不动。
        bool dragging = _leftDown || _rightDown || _middleDown;
        if (!TryMapPoint(position, out int rx, out int ry, clamp: dragging)) return;

        // 绝对定位只需要最新那一个：中间位置对最终光标落点没有意义
        _movePendingX = rx;
        _movePendingY = ry;
        QueueMove();
    }

    /// <summary>画面流像素 → 舞台上的显示坐标（和 TryMapPoint 用同一套缩放/居中）。</summary>
    private bool RemoteToStage(double streamX, double streamY, out double stageX, out double stageY)
    {
        stageX = 0;
        stageY = 0;

        if (_videoWidth <= 0) return false;

        double viewWidth = _stage.ActualWidth;
        double viewHeight = _stage.ActualHeight;
        if (viewWidth <= 1 || viewHeight <= 1) return false;

        double scale = Math.Min(viewWidth / _videoWidth, viewHeight / _videoHeight);
        double offsetX = (viewWidth - _videoWidth * scale) / 2.0;
        double offsetY = (viewHeight - _videoHeight * scale) / 2.0;

        stageX = offsetX + streamX * scale;
        stageY = offsetY + streamY * scale;
        return true;
    }

    /// <summary>一个舞台显示像素对应多少远端原生像素（相对模式按它换算，手感才和本机一致）。</summary>
    private double NativePerStagePixel()
    {
        if (_videoWidth <= 0 || _nativeWidth <= 0) return 1;

        double viewWidth = _stage.ActualWidth;
        double viewHeight = _stage.ActualHeight;
        if (viewWidth <= 1 || viewHeight <= 1) return 1;

        double scale = Math.Min(viewWidth / _videoWidth, viewHeight / _videoHeight);
        double drawWidth = _videoWidth * scale;
        if (drawWidth < 1) return 1;

        return _nativeWidth / drawWidth;
    }

    private void MoveCursorOverlay()
    {
        if (!_selfDrawnCursor) return;
        // 与 RefreshCursorOverlay 同一口径：非相对模式、未进入指针锁定（失焦/未锁定）时
        // 不把残留自绘光标又画出来，避免本地 Arrow 与覆盖层叠加成多个鼠标。
        if (!_relativeMouse || !_cursorClipped) return;
        if (!RemoteToStage(_curX, _curY, out double sx, out double sy)) return;

        _remoteCursorShift.X = sx;
        _remoteCursorShift.Y = sy;

        if (_remoteCursor.Visibility != Visibility.Visible)
            _remoteCursor.Visibility = Visibility.Visible;
    }

    /// <summary>断开/切源时把自绘光标收起来，免得停在画面上变成"假鼠标"。</summary>
    private void HideCursorOverlay()
    {
        _remoteCursor.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 切到新画面尺寸：旧光标坐标、未发完的位移累加器对新尺寸已失效，清掉再等新帧；
    /// 否则覆盖层会拿旧流坐标锚到新画面，表现为"多个光标、位置对不上"。
    /// </summary>
    private void ResetCursorForNewSize()
    {
        _curX = 0;
        _curY = 0;
        _rawDx = 0;
        _rawDy = 0;
        _cursorDirty = false;
        HideCursorOverlay();
    }

    /// <summary>
    /// 按当前会话 / 相对模式 / 锁定态统一刷新自绘光标覆盖层显隐——全工程唯一口径。
    /// 判定必须含 <see cref="_cursorClipped"/>：失焦、未进入指针锁定时覆盖层不显示，
    /// 避免本地 Arrow 与残留自绘光标叠加成"多个鼠标"。
    /// </summary>
    private void RefreshCursorOverlay()
    {
        bool show = _selfDrawnCursor && _relativeMouse && _cursorClipped
                    && _session is { IsConnected: true };
        _remoteCursor.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Raw Input 注册不上时的退路：还是用指针位置差分，精度差但不至于不能动。</summary>
    private void OnStageMouseMoveFallback(Point position)
    {
        if (!_rawFallbackLogged)
        {
            _rawFallbackLogged = true;
            Log.Warn("[鼠标] 相对移动正走指针位置差分（Raw Input 不可用）：视角可能发漂、撞边丢增量");
        }

        double dx = position.X - _lastMousePoint.X;
        double dy = position.Y - _lastMousePoint.Y;
        _lastMousePoint = position;

        if (Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01) return;

        // 指针位置是 DIP，转成物理像素再进累加器（与 Raw Input 的物理计数同单位）
        double dpiX = 1, dpiY = 1;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(_stage);
            dpiX = dpi.DpiScaleX;
            dpiY = dpi.DpiScaleY;
        }
        catch { /* 未进视觉树按 100% */ }

        _rawDx += dx * dpiX;
        _rawDy += dy * dpiY;
        QueueMove();
    }

    private void QueueMove()
    {
        _movePending = true;
        _moveTimer?.Change(4, Timeout.Infinite);
    }

    /// <summary>把攒下的位移发出去（相对模式 ≈250Hz 一拍，绝对模式取最新位置）。跑在线程池线程上。</summary>
    private void FlushPendingMove()
    {
        // 上一拍还没发完就别叠：宁可少发一次，也不要让两次发送挤在同一瞬间（那就是"卡一下再窜一下"）
        if (Interlocked.Exchange(ref _moveInFlight, 1) == 1) return;
        try
        {
            if (!_movePending) return;
            _movePending = false;

            var session = _session;
            if (session is not { IsConnected: true }) return;

            if (_relativeMouse)
            {
                // 舞台尺寸用物理像素：Raw Input 是物理鼠标计数，画面也是物理像素渲染；
// 跨 125%/150% DPI 显示器时若拿 DIP 宽度算比例，远端相对位移会凭空放大 1.25/1.5 倍。
                double dpiX = 1, dpiY = 1;
                try
                {
                    var dpi = VisualTreeHelper.GetDpi(_stage);
                    dpiX = dpi.DpiScaleX;
                    dpiY = dpi.DpiScaleY;
                }
                catch { /* 未进视觉树按 100% */ }

                double viewW = _stage.ActualWidth * dpiX;
                double viewH = _stage.ActualHeight * dpiY;
                double drawScale = Math.Min(viewW / Math.Max(1, _videoWidth), viewH / Math.Max(1, _videoHeight));
                double drawW = Math.Max(1, _videoWidth * drawScale);
                double drawH = Math.Max(1, _videoHeight * drawScale);

                // 灵敏度只在这里乘一次；余数回退也使用同一灵敏度与物理比例，长距离甩动不丢精度。
                double sens = _rawSensitivity > 0 ? _rawSensitivity : 1.0;
                var rel = RemoteInputMath.ToNativeDelta(
                    _rawDx * sens, _rawDy * sens,
                    drawW, drawH, _nativeWidth, _nativeHeight);
                int dx = rel.Dx;
                int dy = rel.Dy;

                double fx = _nativeWidth > 0 ? _nativeWidth / drawW * sens : 0;
                double fy = _nativeHeight > 0 ? _nativeHeight / drawH * sens : 0;
                _rawDx -= fx == 0 ? 0 : dx / fx;
                _rawDy -= fy == 0 ? 0 : dy / fy;

                if (dx != 0 || dy != 0)
                {
                    SendMouseStream(new MouseEvent
                    {
                        Action = RAction.MoveRelative,
                        X = dx,
                        Y = dy,
                    }, echo: false);

                    // 相对位移按"远端原生像素"发（被控端是 1:1 加到光标上），
                    // 但画面上画的光标是流坐标，所以这里换算一次
                    double toStream = _nativeWidth > 0 ? (double)_videoWidth / _nativeWidth : 1.0;
                    _curX = Math.Clamp(_curX + dx * toStream, 0, Math.Max(0, _videoWidth - 1));
                    _curY = Math.Clamp(_curY + dy * toStream, 0, Math.Max(0, _videoHeight - 1));
                    _curX = Math.Round(_curX);
                    _curY = Math.Round(_curY);
                    _cursorDirty = true;
                }

                // 只有在"光标由我们画"时才把本地指针钉到中心。
                // 老被控端还在画面里画光标，这时候钉中心=本机光标消失、画面上什么都没动，
                // 就是"鼠标一进软件就丢了"的那个 bug。
                if (_selfDrawnCursor) _needRecenter = true;
                return;
            }

            int x = _movePendingX;
            int y = _movePendingY;

            _curX = x;
            _curY = y;
            _cursorDirty = true;

            // 移动不回执：回执是给"点一下到底多久才生效"用的，移动每次都回只会自己堵自己
            SendMouseStream(new MouseEvent
            {
                Action = RAction.Move,
                X = x,
                Y = y,
            }, echo: false);
        }
        finally
        {
            Interlocked.Exchange(ref _moveInFlight, 0);
        }
    }

    /// <summary>界面侧补画远端光标：网络发送跑在别的线程，画光标必须回 UI 线程（每帧最多一次）。</summary>
    private void PumpCursorVisual()
    {
        if (_cursorDirty)
        {
            _cursorDirty = false;
            MoveCursorOverlay();
        }

        if (_needRecenter)
        {
            _needRecenter = false;
            RecenterLocalCursor();
        }
    }

    /// <summary>
    /// 发鼠标事件前统一把坐标变成"画面比例"（0..65535），而不是像素。
    ///
    /// 为什么不用像素：像素坐标只在"发的人"和"收的人"用同一套尺寸时才成立。
    /// 只要中间有一层缩放——远端换分辨率、编码降尺寸、本机窗口拉伸、改显示比例——
    /// 同一个像素值就指向画面上的不同位置，点击会整体偏移。这不是某个分辨率的毛病，
    /// 是像素坐标本身的毛病，换成任何一对尺寸都会再犯一次。
    ///
    /// 比例坐标没有这个问题：它描述的是"在画面里的位置"，被控端按自己屏幕多大还原，
    /// 于是远端 1080p、1440p、4K、超宽屏，本机窗口拉到多大，落点都在画面同一个点上。
    /// 老被控端不认这个格式（会当成像素），所以只在对方声明支持时才用，否则退回像素换算。
    /// </summary>
    private void SendMouseStream(MouseEvent evt, bool echo = true)
    {
        var session = _session;
        if (session is not { IsConnected: true }) return;

        bool absolute = evt.Action is RAction.Move or RAction.Down or RAction.Up or RAction.Wheel or RAction.HWheel;

        if (absolute && evt.X >= 0 && evt.Y >= 0 && _videoWidth > 1 && _videoHeight > 1
            && _agentSupportsNormalizedMouse)
        {
            // rx/ry 是"画面像素"，这里换成它在画面里的相对位置：左边缘=0，右边缘=65535。
            int nx = Math.Clamp((int)Math.Round(evt.X * 65535.0 / (_videoWidth - 1)), 0, 65535);
            int ny = Math.Clamp((int)Math.Round(evt.Y * 65535.0 / (_videoHeight - 1)), 0, 65535);

            if (evt.Action != RAction.Move && _mouseDbg < 120)
            {
                _mouseDbg++;
                Log.Info($"[鼠标] 比例坐标 画面({evt.X},{evt.Y}) {_videoWidth}×{_videoHeight} → 比例({nx},{ny})/65535");
            }

            evt = new MouseEvent
            {
                Action = evt.Action,
                Button = evt.Button,
                X = nx,
                Y = ny,
                Delta = evt.Delta,
                Normalized = true,
            };
        }
        else if (absolute && evt.X >= 0 && evt.Y >= 0
            && _encodeWidth > 0 && _encodeHeight > 0 && _videoWidth > 0 && _videoHeight > 0
            && (_encodeWidth != _videoWidth || _encodeHeight != _videoHeight))
        {
            // 老被控端：只能收像素，按比例换算成它认识的编码尺寸
            int sx = Math.Clamp((int)Math.Round(evt.X * (double)_encodeWidth / _videoWidth), 0, _encodeWidth - 1);
            int sy = Math.Clamp((int)Math.Round(evt.Y * (double)_encodeHeight / _videoHeight), 0, _encodeHeight - 1);

            if (evt.Action != RAction.Move && _mouseDbg < 120)
            {
                _mouseDbg++;
                Log.Info($"[鼠标] 坐标换算 渲染({evt.X},{evt.Y}) {_videoWidth}×{_videoHeight} → 流({sx},{sy}) {_encodeWidth}×{_encodeHeight}");
            }

            evt = new MouseEvent
            {
                Action = evt.Action,
                Button = evt.Button,
                X = sx,
                Y = sy,
                Delta = evt.Delta,
            };
        }

        session.SendMouse(evt, echo);
    }

    private void OnStageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_mouseDbg < 20)
        {
            _mouseDbg++;
            var pt0 = e.GetPosition(_stage);
            var origin = _stage.PointToScreen(new Point(0, 0));
            var imgOrigin = _image.PointToScreen(new Point(0, 0));
            Log.Info($"[鼠标] 按下 舞台({pt0.X:F0},{pt0.Y:F0}) 舞台尺寸 {_stage.ActualWidth:F0}x{_stage.ActualHeight:F0} " +
                     $"图像尺寸 {_image.ActualWidth:F0}x{_image.ActualHeight:F0} " +
                     $"舞台原点({origin.X:F0},{origin.Y:F0}) 图像原点({imgOrigin.X:F0},{imgOrigin.Y:F0}) " +
                     $"画面 {_videoWidth}x{_videoHeight} 释放={_inputReleased}");
        }

        // 释放状态下点舞台 = 主动把输入锁回去（这一下不透传给远端，避免误点）
        if (_inputReleased)
        {
            LockInput();
            e.Handled = true;
            return;
        }

        _stage.Focus();

        if (_session is not { IsConnected: true }) return;

        // 失焦时已经解除了指针锁定：相对模式下再点舞台，重新把指针钉进画面区域
        if (_relativeMouse && !_cursorClipped) EnterRelativeLock();

        int rx = -1, ry = -1;
        // 相对模式不携带绝对坐标：被控端只需在原光标位置按下/抬起/滚轮，
        // 若带坐标会被绝对定位（SetCursorPos / 虚拟 HID 绝对报文）把 3D 游戏视角瞬间拽偏。
        if (!_relativeMouse && !TryMapPoint(e.GetPosition(_stage), out rx, out ry))
        {
            if (_mouseDbg < 40) { _mouseDbg++; Log.Info("[鼠标] 映射失败（点在画面外）"); }
            return;
        }

        var button = ToRemoteButton(e.ChangedButton);
        if (button == RButton.None) return;

        switch (button)
        {
            case RButton.Left: _leftDown = true; break;
            case RButton.Right: _rightDown = true; break;
            case RButton.Middle: _middleDown = true; break;
        }

        // 点之前先把攒着的移动补发出去，否则光标还在上一处就点了
        FlushPendingMove();
        SendMouseStream(new MouseEvent { Action = RAction.Down, Button = button, X = rx, Y = ry });
        LogMouseForegroundOnce();   // 同口径核查：只记录不拦点击，详见 LogMouseForegroundOnce 注释
        if (_mouseDbg < 60)
        {
            _mouseDbg++;
            double sc = Math.Min(_stage.ActualWidth / Math.Max(1, _videoWidth), _stage.ActualHeight / Math.Max(1, _videoHeight));
            double ow = _stage.ActualWidth - _videoWidth * sc;
            double oh = _stage.ActualHeight - _videoHeight * sc;
            Log.Info($"[鼠标] 发出按下 {button} → 流({rx},{ry}) 缩放{sc:F4} 留边({ow / 2:F0},{oh / 2:F0})");
        }
        _stage.CaptureMouse();
        e.Handled = true;
    }

    private void OnStageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_inputReleased) return;
        if (_session is not { IsConnected: true }) return;

        var button = ToRemoteButton(e.ChangedButton);
        if (button == RButton.None) return;

        // 松开必须发出去，哪怕光标已经在画面外：不然远端会一直卡在"按下"状态（拖拽粘死）
        bool wasDown = button switch
        {
            RButton.Left => _leftDown,
            RButton.Right => _rightDown,
            RButton.Middle => _middleDown,
            _ => false,
        };

        int rx = -1, ry = -1;
        if (!_relativeMouse && !TryMapPoint(e.GetPosition(_stage), out rx, out ry, clamp: wasDown)) return;

        switch (button)
        {
            case RButton.Left: _leftDown = false; break;
            case RButton.Right: _rightDown = false; break;
            case RButton.Middle: _middleDown = false; break;
        }

        FlushPendingMove();
        SendMouseStream(new MouseEvent { Action = RAction.Up, Button = button, X = rx, Y = ry });

        if (_mouseDbg < 80)
        {
            _mouseDbg++;
            Log.Info($"[鼠标] 发出抬起 {button} → 流({rx},{ry})");
        }

        if (!_leftDown && !_rightDown && !_middleDown && !_relativeMouse)
        {
            _stage.ReleaseMouseCapture();
        }

        e.Handled = true;
    }

    private void OnStageMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_inputReleased) return;
        if (_session is not { IsConnected: true }) return;
        int rx = -1, ry = -1;
        if (!_relativeMouse && !TryMapPoint(e.GetPosition(_stage), out rx, out ry)) return;

        FlushPendingMove();
        SendMouseStream(new MouseEvent { Action = RAction.Wheel, X = rx, Y = ry, Delta = e.Delta });
        e.Handled = true;
    }

    private void ReleaseButtons()
    {
        if (_session is not { IsConnected: true }) return;

        if (_leftDown) SendMouseStream(new MouseEvent { Action = RAction.Up, Button = RButton.Left });
        if (_rightDown) SendMouseStream(new MouseEvent { Action = RAction.Up, Button = RButton.Right });
        if (_middleDown) SendMouseStream(new MouseEvent { Action = RAction.Up, Button = RButton.Middle });

        _leftDown = _rightDown = _middleDown = false;
    }

    private bool TryMapPoint(Point point, out int remoteX, out int remoteY, bool clamp = false)
    {
        remoteX = 0;
        remoteY = 0;

        if (_videoWidth <= 0 || _videoHeight <= 0) return false;

        double viewWidth = _stage.ActualWidth;
        double viewHeight = _stage.ActualHeight;
        if (viewWidth <= 1 || viewHeight <= 1) return false;

        // DPI 缩放比：物理像素 ↔ DIP 的换算下沉给 Shared 纯函数，这里只取比值。
        double dpiX = 1.0, dpiY = 1.0;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(_stage);
            dpiX = dpi.DpiScaleX;
            dpiY = dpi.DpiScaleY;
        }
        catch
        {
            // 还没进视觉树，按 100% 算
        }

        // 映射统一走 ViewportMap 纯函数：渲染物理宽高 ÷ DPI → DIP 图幅 → contain 居中 → 归一化 → 流坐标；
        // 不再在本方法里把 DIP（ActualWidth）和渲染物理像素直除混式计算。
        var (mx, my, inside) = ViewportMap.MapPoint(
            viewWidth, viewHeight, _videoWidth, _videoHeight,
            dpiX, dpiY, point.X, point.Y, clamp);

        // 旧语义保留：落在黑边/画面外且不夹取（非拖拽）时，不发送这次点击。
        if (!inside && !clamp) return false;

        remoteX = mx;
        remoteY = my;
        return true;
    }

    /// <summary>
    /// 这次按键要不要转给远端。
    /// 以前只在「画面控件有键盘焦点」时转发，连上后先点侧栏按钮/输入框再打字就全丢；
    /// 现在改成：只要焦点不在本机输入类控件里，就转发。
    /// </summary>
    private bool RemoteKeyboardActive()
    {
        if (_session is not { IsConnected: true } || _inputReleased) return false;

        return Keyboard.FocusedElement switch
        {
            TextBox => false,
            PasswordBox => false,
            ComboBox => false,
            _ => true
        };
    }
}

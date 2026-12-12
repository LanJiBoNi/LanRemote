using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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
using LanRemote.Client.Net;
using LanRemote.Client.Ui;
using LanRemote.Shared;
using RButton = LanRemote.Shared.MouseButton;
using RAction = LanRemote.Shared.MouseAction;
using WpfMouseButton = System.Windows.Input.MouseButton;

namespace LanRemote.Client;

/// <summary>控制端主窗口：连接、渲染、输入转发、文件传输、系统控制、自适应画质。</summary>
public sealed partial class MainWindow : Window, IVideoSurface
{
    /// <summary>命令行 <c>--no-autoconnect</c> 时置真：启动停在设备页，不自动连上次的电脑（测试/多开用）。</summary>
    public bool SuppressAutoConnect { get; set; }

    /// <summary>帧率档位：与下拉框、自适应共用同一份，见 Shared/Video/QualityLadder。</summary>
    private static int[] FpsLadder => LanRemote.Shared.Video.QualityLadder.Fps;

    /// <summary>
    /// 虚拟屏的"跟谁"，语义对齐 ToDesk：
    /// ① 跟随当前显示屏 —— 按控制端本机屏幕尺寸出图；
    /// ② 跟随被控端 —— 按被控端原生分辨率出图；
    /// ③ 其他分辨率 —— 从"不高于本机屏幕"的档位里挑一个。
    /// 缩放百分比在这三种基线上统一相乘。
    /// </summary>
    private enum OutputMode
    {
        ClientScreen,
        Native,
        Custom,
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    /// <summary>0 = 主屏宽（物理像素），1 = 主屏高。</summary>
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool ShowCursor(bool show);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extra);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    // ── Raw Input：相对模式必须拿设备原始计数 ──
    // WM_MOUSEMOVE 给的是系统"加工过"的指针位置：经过加速度曲线、被屏幕边缘夹住、
    // 还按 DPI 缩放取整。三者叠加的结果就是瞄不准。Raw Input 给的是鼠标真实计数，
    // 游戏本身也是这么读的，所以我们转给被控端的数据才和本机游戏一致。
    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RAWMOUSE
    {
        [FieldOffset(0)] public ushort usFlags;
        [FieldOffset(4)] public uint ulButtons;
        [FieldOffset(4)] public ushort usButtonFlags;
        [FieldOffset(6)] public ushort usButtonData;
        [FieldOffset(8)] public uint ulRawButtons;
        [FieldOffset(12)] public int lLastX;
        [FieldOffset(16)] public int lLastY;
        [FieldOffset(20)] public uint ulExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTMOUSE
    {
        public RAWINPUTHEADER header;
        public RAWMOUSE mouse;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CURSORPOINT point);

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORPOINT { public int X, Y; }

    // ── 低级键盘钩子：绕开 WPF 的按键分发（焦点/输入法都会改流程）拿物理按键 ──
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern IntPtr SetWindowsHookEx(int hookId, LowLevelKeyboardProc proc, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr extraInfo;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMaxTrackSize;
        public POINT ptMinTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    // ── 界面控件 ──
    private readonly Grid _root;
    private readonly TextBox _hostBox;
    private readonly TextBox _portBox;
    private readonly TextBox _tokenBox;
    private readonly ComboBox _fpsBox;
    private readonly ComboBox _monitorBox;
    private readonly ComboBox _outputBox;
    private readonly Button _connectButton;
    private readonly WrapPanel _advancedBar;
    private readonly Button _advancedButton;
    private readonly TextBlock _targetName;
    private readonly TextBlock _targetState;
    private readonly System.Windows.Shapes.Ellipse _targetDot;
    private readonly TextBlock _heroPairedText;
    private readonly TextBlock _heroOnlineText;
    private readonly Button _controlCenterButton;
    private readonly ComboBox _outputModeBox;
    private readonly ComboBox _customResBox;
    private readonly ComboBox _scaleBox;
    private readonly ToggleButton _lockOnExitSwitch;
    private readonly Button _lockNowButton;
    private readonly Button _configFolderButton;
    private readonly System.Windows.Shapes.Path _remoteCursor;
    private readonly System.Windows.Media.TranslateTransform _remoteCursorShift;
    private readonly Border _remoteControlCard;
    private readonly Button _fullscreenButton;
    private readonly Button _sidebarButton;
    private readonly Button _minButton;
    private readonly Button _maxButton;
    private readonly Button _closeButton;
    private readonly Border _sidebar;
    private readonly Border _stageBorder;
    private readonly Border _topBar;
    private readonly Border _statusBar;
    private readonly Grid _stage;
    private readonly Image _image;
    private readonly StackPanel _placeholder;
    private readonly Border _toast;
    private readonly TextBlock _toastText;
    private readonly ToggleButton _tabTransfer;
    private readonly ToggleButton _tabControl;
    private readonly Grid _transferPanel;
    private readonly ScrollViewer _controlPanel;
    private readonly TextBox _pathBox;
    private readonly ListBox _fileList;
    private readonly ListBox _transferList;
    private readonly TextBlock _transferHint;
    private readonly ToggleButton _displayOffSwitch;

    private readonly ToggleButton _muteSwitch;
    private readonly ToggleButton _relativeSwitch;
    private readonly ToggleButton _autoQualitySwitch;
    private readonly ToggleButton _trueColorSwitch;
    private readonly ToggleButton _panicSwitch;
    private readonly ComboBox _panicKeyBox;
    private readonly TextBlock _panicHint;
    private readonly Button _releaseButton;
    private readonly TextBlock _gamepadText;
    private readonly TextBlock _qualityText;
    private readonly System.Windows.Shapes.Ellipse _statusDot;
    private readonly TextBlock _statusText;
    private readonly TextBlock _resolutionText;
    private readonly TextBlock _latencyText;
    private readonly TextBlock _fpsText;
    private readonly TextBlock _codecText;
    private string _agentEncoderDetail = string.Empty;

    /// <summary>被控端每秒上报的采集/编码耗时与积压帧数，用来判断"卡在哪一侧"。</summary>
    private int _remoteCaptureUs;
    private int _remoteEncodeUs;
    private int _remoteQueued;
    private int _trueColorSlowTicks;
    private int _pipelineSlowTicks;
    private long _lastPipelineHealTicks;
    /// <summary>本机侧视频自愈（丢积压+重开解码器）的上次时刻：10 秒内最多一次，别把好画面反复打断。</summary>
    private long _lastLocalHealTicks;
    private long _lastDisplayModeTicks;

    /// <summary>程序化改开关时置位，避免"同步界面状态"又反手给被控端发一条指令。</summary>
    private bool _syncingDisplayOff;
    private readonly TextBlock _bitrateText;
    private readonly TextBlock _keyText;
    private readonly ToggleButton _infoSwitch;
    private readonly Border _infoOverlay;
    private readonly TextBlock _ovTime;
    private readonly TextBlock _ovTransport;
    private readonly TextBlock _ovFps;
    private readonly TextBlock _ovBitrate;
    private readonly TextBlock _ovLatency;
    private readonly TextBlock _ovFrame;
    private readonly TextBlock _ovLoss;
    private readonly TextBlock _ovResolution;
    private readonly TextBlock _ovTraffic;
    private readonly TextBlock _trafficText;
    private readonly TextBlock _trafficHint;
    private readonly Grid _infoGrid;
    private readonly ToggleButton[] _ovPosButtons;
    private readonly Slider _infoOpacitySlider;
    private readonly TextBlock _infoOpacityText;
    private Border? _infoOpacityFill;
    private InfoCorner _ovCorner = InfoCorner.LeftTop;
    private double _ovOpacity = 0.92;

    /// <summary>信息面板吸附的角：左右决定贴哪条竖边，上下决定贴哪条横边。</summary>
    private enum InfoCorner
    {
        LeftTop,
        RightTop,
        LeftBottom,
        RightBottom,
    }

    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _clipboardTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _qualityTimer;

    // ── 会话状态 ──
    private ClientSession? _session;
    private VideoPipeline? _pipeline;
    private FileClient? _fileClient;
    private GamepadPoller? _gamepad;
    private WriteableBitmap? _bitmap;

    private int _nativeWidth;
    private int _nativeHeight;
    private int _encodeWidth;
    private int _encodeHeight;
    private int _renderWidth;
    private int _renderHeight;
    private int _sentOutputW;
    private int _sentOutputH;
    private int _videoWidth;
    private int _videoHeight;
    private VideoCodec _videoCodec;
    /// <summary>真彩 4:4:4 开关（请求值）。被控端不支持时不会真的生效。</summary>
    private bool _trueColor;
    private bool _agentSupportsTrueColor;
    private OutputMode _outputMode = OutputMode.Native;
    private OutputMode _prevOutputMode = OutputMode.Native;
    /// <summary>编码缩放百分比，固定 100：缩放功能已改为"被控端系统缩放"，编码一律按原生尺寸。</summary>
    private int _outputScale = 100;
    private int _customResW = 0;
    private int _customResH = 0;

    /// <summary>正在程序内部重排分辨率档位，别把 SelectedIndex 的变化当成用户操作。</summary>
    private bool _syncingCustomRes;
    private int _targetFps = 60;
    private int _currentFps = 60;
    private int _rescaleCount;
    private long _lastResizeApplyTicks;

    private long _framesReceived;
    /// <summary>收到的视频包数（含解码器丢掉的）：用来分清"网没到"还是"解码没出"。</summary>
    private long _videoPackets;
    private long _framesPresented;
    // WPF 合成节拍计数：和"显示 fps"分开看，才能分清是帧没到还是本机画不动
    private long _renderTicks;
    private long _statsBaseTicks;        // 上次统计基线时刻
    private long _statsBaseFrames;
    private long _statsBasePresented;
    private long _statsBaseTicksCount;
    private long _statsBasePackets;
    private double _fpsRecv;             // 解码帧率（平滑）
    private double _fpsShow;             // 实际上屏帧率（平滑）
    private double _tickRate;            // 渲染节拍（平滑）
    /// <summary>收包速率（个/s，平滑）；与解码/显示帧率同口径，不再用窗口内原始包数。</summary>
    private double _packetRate;
    /// <summary>已经排了一次"帧到达即渲染"，同一时刻只允许一个，避免消息队列堆积。</summary>
    private volatile int _videoLatencyMs = -1;

    /// <summary>近期见过的画面延迟最低值：只有"比它高出很多"才算积压，稳定偏高不算。</summary>
    private int _videoLatencyFloorMs = -1;
    private long _lastLatencySplitLog;

    /// <summary>采集→收到的网络侧延迟（毫秒）；-1 表示被控端没打时间戳。</summary>
    private volatile int _netLatencyMs = -1;

    /// <summary>最近一次输入事件"发出 → 被控端注入完成"的往返耗时（毫秒）。</summary>
    private volatile int _inputLatencyMs = -1;
    private volatile int _inputLatencyPeakMs = -1;
    private uint _inputEchoSeq;
    private int _inputDropped;
    private int _pressure;
    private long _lastQualityChange;

    /// <summary>连上被控端的时刻（UTC），信息面板里的时长从这儿算。</summary>
    private DateTime _connectedAtUtc;

    private readonly object _frameLock = new();
    // 待上屏的帧按到达顺序排（最多 2 帧）：只留一个槽位的话，帧只要晚半个刷新周期就丢，
    // 丢帧在时间上是不均匀的，60fps 看着也一抖一抖。留 1 帧缓冲把抖动吃掉，
    // 代价是 +16ms，换来的是"匀速 60 帧"的观感。超过 2 帧说明本机画不过来，丢最老的。
    private readonly Queue<(byte[] Buffer, int Length, int X, int Y, int W, int H, uint Pts, long ArriveQpc)> _pendingFrames = new();
    private const int MaxPendingPaints = 6;
    private long _paintDropped;
    private bool _renderHooked;          // CompositionTarget.Rendering 是否已挂上（按屏幕刷新拉帧）

    // 分段打点：帧到本机（收到解码结果）→ 真正画进窗口，中间这段是 UI 排队
    private long _frameArriveTicks;
    private int _paintWaitMs = -1;
    private long _lastStatsLog;           // 上一次落"画面统计"的时间，5 秒一条
    private int _renderCostMs = -1;       // 单帧写屏耗时：这个数大说明是 WPF 写图太慢，不是网络

    // 分段埋点（LR_PERF_TRACE=1 才启用）：S5a 排队等待、S5b 写位图，单位 µs
    private readonly PerfRing _perfS5a = new();
    private readonly PerfRing _perfS5b = new();

    private string _lastClipboard = string.Empty;
    private bool _suppressMonitorChange;

    // 被控端当前的显示器与分辨率：握手给一次，之后每次点开下拉再问一次（不常驻轮询）
    private List<MonitorInfo> _remoteMonitors = new();
    private int _remoteActiveMonitor;
    private long _lastDisplayQueryTicks;
    private DisplayInfoMessage? _pendingDisplayInfo;
    private bool _leftDown;
    private bool _rightDown;
    private bool _middleDown;
    private Point _lastMousePoint;

    /// <summary>
    /// 鼠标移动合并器：高回报率鼠标（500/1000Hz）每秒能产生上千个 Move 事件，
    /// 一个个往远端发，等于把上行当洪水灌，被控端排队注入，光标就越拖越远。
    /// 这里只保留"最新一个位置"，最多 4ms 发一次（≈250Hz），点按/滚轮不排队。
    ///
    /// 关键：这个拍子必须跑在"跟界面无关"的线程上。原来用 DispatcherTimer，
    /// 它和写图（每帧 16MB）抢同一个 UI 线程——拖动时 UI 线程一忙，心跳就被拖成
    /// "憋 20ms、然后连发两三下"，手感就是一卡一卡。现在换成线程池定时器，
    /// 网络发送的节奏和界面卡不卡彻底解耦，画面只负责画光标。
    /// </summary>
    private System.Threading.Timer? _moveTimer;
    private int _moveInFlight;
    private volatile bool _cursorDirty;
    private volatile bool _needRecenter;
    private bool _movePending;
    private int _movePendingX;
    private int _movePendingY;
    private bool _relativeMouse;
    private bool _rawMouseReady;          // Raw Input 注册成功才走原始计数
    private double _rawDx, _rawDy;        // 还没发出去的累计位移（浮点累加，取整误差留到下一拍）
    private double _rawSensitivity = 1.0; // 1 个设备计数 = 1 个屏幕像素；和游戏内灵敏度相乘用

    // ── 自绘远端光标 ──
    private bool _selfDrawnCursor;        // 被控端已把系统光标从画面里拿掉，轮到我们画
    private double _curX, _curY;          // 远端光标位置（画面流像素）
    private bool _fullscreen;
    private bool _sidebarVisible = true;
    private List<FileEntry> _fileEntries = new();
    private readonly List<string> _transfers = new();
    private bool _agentSupportsQuit = true;
    private bool _agentSupportsSleep = true;
    private bool _agentSupportsNormalizedMouse;   // 被控端认"0..65535 比例坐标"，坐标从此与尺寸无关
    private bool _agentSupportsMute = true;
    private bool _agentSupportsSelfUpdate;  // 新版被控端能自己换自己，不用再模拟键盘敲命令
    private long _agentBuildTicksUtc;      // 被控端正在跑的那个包的生成时间（握手时带过来）
    private bool _connecting;               // 一次只允许一条连接请求在飞
    private int _sessionGeneration;         // 会话代次：换连接就 +1，旧会话迟到的帧/事件全部作废

    // ── 画面断流自愈 ──
    private long _lastVideoTicks;           // 最近一帧到达的时刻（TickCount64）
    private int _stallStage;                // 0=正常 1=已让被控端重建 2=已重连

    // ── 安全快捷键（防锁死） ──
    private const int HotkeyId = 0x4C52; // 'LR'
    private readonly record struct HotkeyPreset(string Name, uint Modifiers, uint VirtualKey);
    private static readonly HotkeyPreset[] HotkeyPresets =
    {
        new("Ctrl+Alt+Shift+Q（默认）", 0x0007, 0x51),
        new("Ctrl+Alt+Shift+X", 0x0007, 0x58),
        new("Ctrl+Alt+Q", 0x0003, 0x51),
        new("Ctrl+Alt+Pause", 0x0003, 0x13),
        new("F9", 0x0000, 0x78),
    };

    // ── 设备页 / 自动发现 / 最近连接 ──
    private readonly ClientSettings _settings = DeviceStore.Load();
    private DiscoveryListener? _discovery;
    private Grid _homePanel = null!;
    private ListBox _deviceList = null!;
    private ListBox _recentList = null!;
    private StackPanel _deviceEmpty = null!;
    private TextBox _quickCodeBox = null!;
    private TextBlock _quickCodeHint = null!;
    private TextBlock _discoverText = null!;
    private TextBlock _lastDeviceName = null!;
    private TextBlock _lastDeviceInfo = null!;
    private Button _quickConnectButton = null!;
    private Button _reconnectButton = null!;
    private Button _devicesButton = null!;
    private Button _copyCodeButton = null!;
    private ToggleButton _autoConnectSwitch = null!;
    private bool _homeVisible = true;
    private string _connectedHost = string.Empty;
    private int _connectedPort;
    private string _connectedToken = string.Empty;
    private string _connectedDeviceId = string.Empty;
    private string _connectedName = string.Empty;

    private System.Windows.Interop.HwndSource? _hwndSource;
    private int _hotkeyIndex = 0;
    private bool _hotkeyRegistered;
    private bool _inputReleased;
    private int _mouseDbg;

    /// <summary>
    /// 自动化验收用的注入钩子：启动参数 --click 2119,1273（画面流像素），
    /// 连上之后自动在远端那个点按一下。省得脚本去摆本机光标——本机光标会被窗口抢、会偏。
    /// </summary>
    public string? TestClickSpec { get; set; }

    private void RunTestClick()
    {
        if (string.IsNullOrWhiteSpace(TestClickSpec)) return;
        var parts = TestClickSpec.Split(',');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y)) return;

        Log.Info($"[鼠标] 测试注入 ({x},{y})");

        // 参数是"画面流像素"，走和真人点击完全相同的发送路径（含比例坐标换算），
        // 否则测出来的结果代表不了真实鼠标。
        int vx = x;
        int vy = y;
        if (_encodeWidth > 0 && _encodeHeight > 0 && _videoWidth > 0 && _videoHeight > 0
            && (_encodeWidth != _videoWidth || _encodeHeight != _videoHeight))
        {
            vx = (int)Math.Round(x * (double)_videoWidth / _encodeWidth);
            vy = (int)Math.Round(y * (double)_videoHeight / _encodeHeight);
        }

        SendMouseStream(new MouseEvent { Action = RAction.Move, X = vx, Y = vy }, echo: false);
        Thread.Sleep(60);
        SendMouseStream(new MouseEvent { Action = RAction.Down, Button = RButton.Left, X = vx, Y = vy });
        Thread.Sleep(60);
        SendMouseStream(new MouseEvent { Action = RAction.Up, Button = RButton.Left, X = vx, Y = vy });
    }
    private bool _suppressHotkeyChange;

    // 低级键盘钩子状态
    private IntPtr _kbHook = IntPtr.Zero;
    private LowLevelKeyboardProc? _kbProc;
    private IntPtr _myHwnd = IntPtr.Zero;
    private int _kbForwarded;

    /// <summary>远端此刻按着哪些键（扫描码+扩展位 → 扫描码/是否扩展），用于补发 key-up。</summary>
    /// <remarks>
    /// 表键用**扫描码**而不是 vk：左右 Shift/Ctrl/Alt 公用同一个 vk（0x10/0x11/0x12），
    /// 用 vk 当键的话"两个 Shift 一起按、只松开一个"会把另一只的抬起记录冲掉，
    /// 远端就留下一个永远按着的 Shift。
    /// </remarks>
    private readonly Dictionary<int, (int Scan, bool Ext)> _fwdKeys = new();

    private static int KeyIdOf(int scan, bool ext) => scan | (ext ? 0x200 : 0);

    /// <summary>把我们转发出去、但一直没等到抬起的所有键补一个 key-up。</summary>
    private void ReleaseRemoteKeys()
    {
        var session = _session;
        if (session is not { IsConnected: true })
        {
            _fwdKeys.Clear();
            return;
        }

        foreach (var info in _fwdKeys.Values)
        {
            try { session.SendKey(new KeyEvent { Down = false, ScanCode = info.Scan, Extended = info.Ext }); }
            catch { /* 断开路径，忽略 */ }
        }
        _fwdKeys.Clear();

        // 鼠标三键不在 _fwdKeys 里：交给会话记账表统一补 up（含拖拽残留的左/右/中键）。
        session.PanicReleaseInputs();
    }

    /// <summary>
    /// 把本机这几个修饰键状态清干净。
    /// 我们会在前台吞掉 Alt/Ctrl/Shift/Win（不让本机系统接走），一旦"按下被吞、抬起没吞"
    /// 或者退出时正好按着，本机就会一直以为 Alt 是按下状态，所有快捷键全废。
    /// 这里补一次 key-up，对没按下的键是无害的。
    /// </summary>
    private void ReleaseLocalModifiers()
    {
        foreach (byte vk in new byte[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C })
        {
            try { keybd_event(vk, 0, 0x0002 /*KEYEVENTF_KEYUP*/, UIntPtr.Zero); }
            catch { /* 退出路径，忽略 */ }
        }
        _hkAlt = _hkCtrl = _hkShift = false;
    }
    private int _kbSeen;
    private bool _hkCtrl;
    private bool _hkAlt;
    private bool _hkShift;
    private string _kbLastState = "未接管";
    private static readonly bool _kbTraceOn = Environment.GetEnvironmentVariable("LANREMOTE_KEYTRACE") == "1";

    /// <summary>键盘链路诊断：设置环境变量 LANREMOTE_KEYTRACE=1 后写 %TEMP%\lanremote-keytrace.log。</summary>
    private static void KbTrace(string message)
    {
        if (!_kbTraceOn) return;
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "lanremote-keytrace.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch { /* 诊断日志写不进去不能影响远控 */ }
    }

    public MainWindow()
    {
        Title = "LanRemote";
        Width = 1520;
        Height = 940;
        MinWidth = 1040;
        MinHeight = 660;
        Background = new SolidColorBrush(Color.FromRgb(10, 13, 18));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Icon = BuildWindowIcon();

        // 不要系统标题栏（Win10 开了“标题栏显示强调色”时没法改色，只能自己画），
        // 但通过 WindowChrome 保留原生的拖拽/缩放/贴边吸附/最大化动画。
        WindowStyle = WindowStyle.None;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(5),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        // 滚动条由 ScrollViewer 模板内部生成，窗口级隐式样式不可靠；
        // 这里把细滚动条注册成应用级默认样式，模板生成的 ScrollBar 会自动套上。
        EventManager.RegisterClassHandler(typeof(ScrollBar), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnScrollBarLoaded));

        _root = (Grid)XamlReader.Parse(MainLayout.Xaml);
        Content = _root;
        ApplyScrollBarStyle();

        _hostBox = Find<TextBox>("HostBox");
        _portBox = Find<TextBox>("PortBox");
        _tokenBox = Find<TextBox>("TokenBox");
        _fpsBox = Find<ComboBox>("FpsBox");
        _monitorBox = Find<ComboBox>("MonitorBox");
        _outputBox = Find<ComboBox>("OutputBox");
        _connectButton = Find<Button>("ConnectButton");
        _advancedBar = Find<WrapPanel>("AdvancedBar");
        _advancedButton = Find<Button>("AdvancedButton");
        _targetName = Find<TextBlock>("TargetName");
        _targetState = Find<TextBlock>("TargetState");
        _targetDot = Find<System.Windows.Shapes.Ellipse>("TargetDot");
        _heroPairedText = Find<TextBlock>("HeroPairedText");
        _heroOnlineText = Find<TextBlock>("HeroOnlineText");
        _controlCenterButton = Find<Button>("ControlCenterButton");
        _outputModeBox = Find<ComboBox>("OutputModeBox");
        _customResBox = Find<ComboBox>("CustomResBox");
        _scaleBox = Find<ComboBox>("ScaleBox");
        _lockOnExitSwitch = Find<ToggleButton>("LockOnExitSwitch");
        _lockNowButton = Find<Button>("LockNowButton");
        _configFolderButton = Find<Button>("ConfigFolderButton");
        _remoteCursor = Find<System.Windows.Shapes.Path>("RemoteCursor");
        _remoteCursorShift = Find<System.Windows.Media.TranslateTransform>("RemoteCursorShift");
        _remoteControlCard = Find<Border>("RemoteControlCard");
        BuildControlCenter();
        _advancedButton.Click += (_, _) => ToggleAdvancedBar();
        _fullscreenButton = Find<Button>("FullscreenButton");
        _sidebarButton = Find<Button>("SidebarButton");
        _minButton = Find<Button>("MinButton");
        _maxButton = Find<Button>("MaxButton");
        _closeButton = Find<Button>("CloseButton");

        _minButton.Click += (_, _) => WindowState = WindowState.Minimized;
        _maxButton.Click += (_, _) => ToggleMaximize();
        _closeButton.Click += (_, _) => Close();
        _sidebar = Find<Border>("Sidebar");
        _stageBorder = Find<Border>("StageBorder");
        _topBar = Find<Border>("TopBar");
        _statusBar = Find<Border>("StatusBar");
        _stage = Find<Grid>("Stage");
        _image = Find<Image>("ScreenImage");
        _placeholder = Find<StackPanel>("Placeholder");
        _toast = Find<Border>("Toast");
        _toastText = Find<TextBlock>("ToastText");
        _tabTransfer = Find<ToggleButton>("TabTransfer");
        _tabControl = Find<ToggleButton>("TabControl");
        _transferPanel = Find<Grid>("TransferPanel");
        _controlPanel = Find<ScrollViewer>("ControlPanel");
        _pathBox = Find<TextBox>("PathBox");
        var pathHint = Find<TextBlock>("PathHint");
        _pathBox.TextChanged += (_, _) =>
            pathHint.Visibility = string.IsNullOrEmpty(_pathBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        _fileList = Find<ListBox>("FileList");
        _transferList = Find<ListBox>("TransferList");
        _transferHint = Find<TextBlock>("TransferHint");
        _displayOffSwitch = Find<ToggleButton>("DisplayOffSwitch");
        _muteSwitch = Find<ToggleButton>("MuteSwitch");
        _relativeSwitch = Find<ToggleButton>("RelativeSwitch");
        _autoQualitySwitch = Find<ToggleButton>("AutoQualitySwitch");
        _trueColorSwitch = Find<ToggleButton>("TrueColorSwitch");
        // 上次的选择要记着，别每回重连都退回 4:2:0
        _trueColor = _settings.TrueColor;
        _trueColorSwitch.IsChecked = _trueColor;
        _panicSwitch = Find<ToggleButton>("PanicSwitch");
        _panicKeyBox = Find<ComboBox>("PanicKeyBox");
        _panicHint = Find<TextBlock>("PanicHint");
        _releaseButton = Find<Button>("ReleaseButton");
        _gamepadText = Find<TextBlock>("GamepadText");
        _qualityText = Find<TextBlock>("QualityText");
        _statusDot = Find<System.Windows.Shapes.Ellipse>("StatusDot");
        _statusText = Find<TextBlock>("StatusText");
        _resolutionText = Find<TextBlock>("ResolutionText");
        _latencyText = Find<TextBlock>("LatencyText");
        _fpsText = Find<TextBlock>("FpsText");
        _codecText = Find<TextBlock>("CodecText");
        _bitrateText = Find<TextBlock>("BitrateText");
        _keyText = Find<TextBlock>("KeyText");
        _infoSwitch = Find<ToggleButton>("InfoSwitch");
        _infoOverlay = Find<Border>("InfoOverlay");
        _ovTime = Find<TextBlock>("OvTime");
        _ovTransport = Find<TextBlock>("OvTransport");
        _ovFps = Find<TextBlock>("OvFps");
        _ovBitrate = Find<TextBlock>("OvBitrate");
        _ovLatency = Find<TextBlock>("OvLatency");
        _ovFrame = Find<TextBlock>("OvFrame");
        _ovLoss = Find<TextBlock>("OvLoss");
        _ovResolution = Find<TextBlock>("OvResolution");
        _ovTraffic = Find<TextBlock>("OvTraffic");
        _trafficText = Find<TextBlock>("TrafficText");
        _trafficHint = Find<TextBlock>("TrafficHint");
        _infoGrid = Find<Grid>("InfoGrid");
        _ovPosButtons = new[]
        {
            Find<ToggleButton>("OvPosLT"),
            Find<ToggleButton>("OvPosRT"),
            Find<ToggleButton>("OvPosLB"),
            Find<ToggleButton>("OvPosRB"),
        };
        _infoOpacitySlider = Find<Slider>("InfoOpacitySlider");
        _infoOpacityText = Find<TextBlock>("InfoOpacityText");

        _homePanel = Find<Grid>("HomePanel");
        _deviceList = Find<ListBox>("DeviceList");
        _recentList = Find<ListBox>("RecentList");
        _deviceEmpty = Find<StackPanel>("DeviceEmpty");
        _quickCodeBox = Find<TextBox>("QuickCodeBox");
        _quickCodeHint = Find<TextBlock>("QuickCodeHint");
        _quickCodeBox.TextChanged += (_, _) =>
            _quickCodeHint.Visibility = string.IsNullOrEmpty(_quickCodeBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        _discoverText = Find<TextBlock>("DiscoverText");
        _lastDeviceName = Find<TextBlock>("LastDeviceName");
        _lastDeviceInfo = Find<TextBlock>("LastDeviceInfo");
        _quickConnectButton = Find<Button>("QuickConnectButton");
        _reconnectButton = Find<Button>("ReconnectButton");
        _copyCodeButton = Find<Button>("CopyCodeButton");
        _devicesButton = Find<Button>("DevicesButton");
        _autoConnectSwitch = Find<ToggleButton>("AutoConnectSwitch");

        BuildSelectors();
        WireEvents();
        InitDevicePage();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statusTimer.Tick += (_, _) => UpdateStats();
        _statusTimer.Start();

        _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _clipboardTimer.Tick += (_, _) => PollClipboard();
        _clipboardTimer.Start();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toast.Visibility = Visibility.Collapsed;
        };

        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _resizeTimer.Tick += (_, _) => _resizeTimer.Stop();

        _qualityTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _qualityTimer.Tick += (_, _) =>
        {
            AdaptiveTick();
            VideoStallTick();
        };
        _qualityTimer.Start();

        // 鼠标移动的发送节拍：线程池定时器，4ms 一拍，跟 UI 线程解耦（见字段注释）
        _moveTimer = new System.Threading.Timer(_ => FlushPendingMove(), null, Timeout.Infinite, Timeout.Infinite);

        _stage.SizeChanged += OnStageSizeChanged;

        // 切回窗口时把键盘焦点收回画面，避免焦点停在按钮上导致打字发不出去
        Activated += (_, _) =>
        {
            if (_session is not { IsConnected: true } || _inputReleased) return;
            if (Keyboard.FocusedElement is TextBox or PasswordBox or ComboBox) return;
            _stage.Focus();
        };

        SourceInitialized += (_, _) => { ApplyBorderlessStyles(); ApplyDarkTitleBar(); InitHotkey(); };

        // 进程级兜底钩子：崩溃 / 正常退出 / Ctrl+C 等窗口事件到不了的路径，
        // 让还活着的会话把按着的键和鼠标三键补 up。钩子随进程终点回收，不反注册。
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SessionPanicRegistry.PanicReleaseAll();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => SessionPanicRegistry.PanicReleaseAll();
        Console.CancelKeyPress += (_, _) => SessionPanicRegistry.PanicReleaseAll();

        // 窗口一失焦就把"按着没抬"的键全部补齐：用户切出去时不会有 key-up 事件，
        // 远端与本机都会留下幽灵按住状态。
        Deactivated += (_, _) => { ReleaseRemoteKeys(); ReleaseLocalModifiers(); };
        // 最大化/还原/贴边后系统会重画非客户区，重设一次保证标题栏始终是深色，按钮图标跟着换
        StateChanged += (_, _) =>
        {
            ApplyDarkTitleBar();
            _maxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };
        Loaded += (_, _) => { _hostBox.Focus(); RefreshHotkey(); RefreshScrollBars(); HookRenderLoop(); };
        Closing += (_, _) =>
        {
            // 退出顺序很关键：先把"按着没抬"的键补出去（远端一份、本机一份），
            // 再拆钩子。否则用户关掉远控之后，本机与远端都会以为 Alt 还按着，
            // 所有组合键失灵，只能重启电脑才好。
            try { ReleaseRemoteKeys(); } catch { }
            try { ReleaseLocalModifiers(); } catch { }
            RestoreRemoteScreenBeforeExit();
            Shutdown();
            ReleaseHotkey();
            UninstallKeyboardHook();
        };
    }

    // ─────────────────────────── 安全快捷键（防锁死） ───────────────────────────

    /// <summary>取窗口 HWND，首次调用时挂上 WM_HOTKEY 钩子。</summary>
    private void InitHotkey()
    {
        try
        {
            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            IntPtr hwnd = helper.Handle;
            if (hwnd == IntPtr.Zero) return;

            _hwndSource ??= System.Windows.Interop.HwndSource.FromHwnd(hwnd);
            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(HotkeyHook);
                _hwndSource.AddHook(HotkeyHook);
            }

            RegisterRawMouse(hwnd);

            RefreshHotkey();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("热键初始化失败：" + ex.Message);
            // 热键不可用不影响其它功能，用「立即释放输入」按钮兜底
        }
    }

    private IntPtr HotkeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_HOTKEY = 0x0312;
        const int WM_NCHITTEST = 0x0084;
        const int WM_GETMINMAXINFO = 0x0024;
        const int WM_INPUT = 0x00FF;
        const int HTCAPTION = 2;

        if (msg == WM_INPUT)
        {
            OnRawMouse(wParam);
            return IntPtr.Zero;   // 不吞掉，让系统照常处理（否则会影响本地光标）
        }

        if (msg == WM_GETMINMAXINFO)
        {
            // 无边框窗口默认会按“带 8px 边框”算最大化区域，
            // 结果最大化后四面各溢出屏幕 8px、盖住任务栏。这里按显示器工作区纠正。
            ApplyMaximizedBounds(lParam);
            return IntPtr.Zero;
        }

        if (msg == WM_NCHITTEST)
        {
            // 顶栏空白处交给系统当标题栏处理：按住即可拖动窗口，
            // 拖到屏幕边缘自动吸附（Aero Snap），双击最大化/还原，
            // Win+方向键的贴边平铺也一并由系统接管。
            if (IsInCaptionArea(hwnd, lParam))
            {
                handled = true;
                return new IntPtr(HTCAPTION);
            }

            return IntPtr.Zero;
        }

        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            ToggleInputRelease();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void ApplyMaximizedBounds(IntPtr lParam)
    {
        try
        {
            IntPtr hwnd = _hwndSource?.Handle ?? new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var monitor = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
            if (monitor == IntPtr.Zero) return;

            var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref monitorInfo)) return;

            var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            var work = monitorInfo.rcWork;
            var screen = monitorInfo.rcMonitor;

            // F11 真·全屏：铺满整个显示器（连任务栏一起盖住）；
            // 普通最大化：只占工作区，任务栏留着。
            var area = _fullscreen ? screen : work;
            info.ptMaxPosition.X = area.Left - screen.Left;
            info.ptMaxPosition.Y = area.Top - screen.Top;
            info.ptMaxSize.X = area.Right - area.Left;
            info.ptMaxSize.Y = area.Bottom - area.Top;
            Marshal.StructureToPtr(info, lParam, false);
        }
        catch
        {
            // 失败就走系统默认行为
        }
    }

    /// <summary>命中测试：该屏幕点是否落在顶栏的空白（非交互控件）区域。</summary>
    private bool IsInCaptionArea(IntPtr hwnd, IntPtr lParam)
    {
        var topBar = _topBar;
        if (topBar == null || !topBar.IsVisible || _fullscreen) return false;

        long lp = lParam.ToInt64();
        int screenX = (short)(lp & 0xFFFF);
        int screenY = (short)((lp >> 16) & 0xFFFF);

        // 客户区原点（物理像素），再按当前 DPI 折算成 DIP 交给 WPF 做命中测试
        var origin = new POINT { X = 0, Y = 0 };
        if (!ClientToScreen(hwnd, ref origin)) return false;

        var dpi = VisualTreeHelper.GetDpi(this);
        double x = (screenX - origin.X) / dpi.DpiScaleX;
        double y = (screenY - origin.Y) / dpi.DpiScaleY;

        if (x < 0 || y < 0 || x > topBar.ActualWidth || y > topBar.ActualHeight) return false;

        // 顶栏里的按钮/输入框/下拉框必须保留正常点击，不能变成拖窗口
        var hit = topBar.InputHitTest(new Point(x, y)) as DependencyObject;
        while (hit != null && !ReferenceEquals(hit, topBar))
        {
            if (hit is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Primitives.TextBoxBase
                or ComboBox
                or PasswordBox
                or ScrollBar)
                return false;

            hit = hit is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(hit)
                : LogicalTreeHelper.GetParent(hit);
        }

        return true;
    }

    /// <summary>按当前开关/预设（重新）注册全局热键。开关关掉或注册失败时释放。</summary>
    private void RefreshHotkey()
    {
        ReleaseHotkey();

        if (_panicSwitch.IsChecked != true)
        {
            UpdatePanicHint();
            return;
        }

        if (_panicKeyBox.SelectedIndex >= 0) _hotkeyIndex = _panicKeyBox.SelectedIndex;
        if (_hotkeyIndex < 0 || _hotkeyIndex >= HotkeyPresets.Length) _hotkeyIndex = 0;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var preset = HotkeyPresets[_hotkeyIndex];
        _hotkeyRegistered = RegisterHotKey(hwnd, HotkeyId, preset.Modifiers, preset.VirtualKey);

        if (!_hotkeyRegistered)
        {
            // 常用组合可能被别的软件占了，退一档再试，仍失败就提示换一个
            for (int i = 0; i < HotkeyPresets.Length; i++)
            {
                if (i == _hotkeyIndex) continue;
                var alt = HotkeyPresets[i];
                if (RegisterHotKey(hwnd, HotkeyId, alt.Modifiers, alt.VirtualKey))
                {
                    _hotkeyIndex = i;
                    _suppressHotkeyChange = true;
                    try { _panicKeyBox.SelectedIndex = i; }
                    finally { _suppressHotkeyChange = false; }
                    _hotkeyRegistered = true;
                    ShowToast($"原快捷键被占用，已换成 {alt.Name}");
                    break;
                }
            }
        }

        UpdatePanicHint();
        if (!_hotkeyRegistered && _panicSwitch.IsChecked == true)
        {
            ShowToast("安全快捷键注册失败（可能被占用），请换一个组合");
        }
    }

    private void ReleaseHotkey()
    {
        if (!_hotkeyRegistered) return;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) UnregisterHotKey(hwnd, HotkeyId);
        _hotkeyRegistered = false;
    }

    private void UpdatePanicHint()
    {
        string name = HotkeyPresets[Math.Clamp(_hotkeyIndex, 0, HotkeyPresets.Length - 1)].Name;
        if (name.Contains('（')) name = name[..name.IndexOf('（')];

        // 资源在解析出来的界面树里，不在 Window.Resources，用元素自身向上找
        var muted = _panicHint.TryFindResource("MutedBrush") as Brush ?? Brushes.Gray;
        var green = _panicHint.TryFindResource("GreenBrush") as Brush ?? Brushes.LightGreen;

        if (!_hotkeyRegistered && _panicSwitch.IsChecked != true)
        {
            _panicHint.Text = _inputReleased
                ? "远控输入：已释放到本机（点舞台或「立即释放输入」可回去）"
                : "远控输入：已经接管（安全快捷键已关闭）";
            _panicHint.Foreground = muted;
            return;
        }

        if (!_hotkeyRegistered)
        {
            _panicHint.Text = "安全快捷键没生效（被占用或系统不允许），请换一个组合；下方按钮仍可用";
            _panicHint.Foreground = muted;
            return;
        }

        if (_inputReleased)
        {
            _panicHint.Text = $"远控输入：已释放，本机可正常操作 · 按 {name} 或点舞台可重新锁进去";
            _panicHint.Foreground = green;
        }
        else
        {
            _panicHint.Text = $"远控输入：已经接管 · 按 {name} 随时释放鼠标";
            _panicHint.Foreground = muted;
        }
    }

    /// <summary>
    /// 切换「远控接管 / 释放到本机」。
    /// 释放：放掉鼠标捕获、显示光标、停止转发输入，激活本窗口并发一次 Alt+Tab 切出去；
    /// 再按一次：收回焦点、重新捕获鼠标、恢复转发。
    /// </summary>
    private void ToggleInputRelease()
    {
        if (_inputReleased) LockInput();
        else ReleaseInput();
    }

    private void ReleaseInput()
    {
        if (_inputReleased) return;

        ReleaseRemoteKeys();
        ReleaseButtons();
        _inputReleased = true;
        _stage.ReleaseMouseCapture();
        ShowCursor(true);
        Mouse.OverrideCursor = null;

        _stage.Focus();
        Activate();
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);

        // 真正"切出去"：模拟一次 Alt+Tab，把前台交回上一个窗口
        SendAltTab();

        UpdatePanicHint();
        ShowToast("已释放输入：鼠标交还本机（再按一次安全快捷键可重新锁进远控）");
    }

    private void LockInput()
    {
        if (!_inputReleased) return;

        _inputReleased = false;
        Activate();
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);

        _stage.Focus();
        if (_relativeMouse)
        {
            _stage.CaptureMouse();
            ShowCursor(false);
        }
        else
        {
            ShowCursor(true);
        }

        UpdatePanicHint();
        ShowToast(_relativeMouse ? "已重新锁进远控（相对鼠标）" : "已重新锁进远控");
    }

    private static void SendAltTab()
    {
        const byte VK_MENU = 0x12;
        const byte VK_TAB = 0x09;
        const uint KEYEVENTF_KEYUP = 0x0002;

        keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
        keybd_event(VK_TAB, 0, 0, UIntPtr.Zero);
        keybd_event(VK_TAB, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    /// <summary>
    /// 标题栏与窗口边框跟随界面配色。
    /// 只设 20（沉浸式深色）不够：Win11 开了“标题栏显示强调色”时依然是系统亮蓝，
    /// 所以逐条把标题背景/文字/边框色换成设计稿的深色，并开启圆角。
    /// </summary>
    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int enabled = 1;
            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE（Win10 20H1+），19 = Win10 1809~1909
            if (DwmSetWindowAttribute(hwnd, 20, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, 19, ref enabled, sizeof(int));
            }

            // 33 = DWMWA_WINDOW_CORNER_PREFERENCE，2 = DWMWCP_ROUND
            int round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));

            // 35 = DWMWA_CAPTION_COLOR，36 = DWMWA_TEXT_COLOR，34 = DWMWA_BORDER_COLOR
            // 都是 COLORREF（0x00BBGGRR），不是 #RRGGBB
            int caption = Rgb(0x11, 0x16, 0x20);
            int border = Rgb(0x23, 0x2B, 0x38);
            int text = Rgb(0xE9, 0xEE, 0xF7);
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
        }
        catch
        {
            // 老系统不支持就算了，不影响功能
        }
    }

    /// <summary>WPF 颜色 → Win32 COLORREF。</summary>
    private static int Rgb(int r, int g, int b) => b << 16 | g << 8 | r;

    /// <summary>
    /// 无边框窗口补上原生窗口样式：WS_THICKFRAME 让 Windows 仍然认为这是个可缩放窗口，
    /// 于是拖到屏幕边缘吸附、Win+方向键贴边、最大化动画、系统菜单全都照旧可用。
    /// </summary>
    private void ApplyBorderlessStyles()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            const int GWL_STYLE = -16;
            const long WS_THICKFRAME = 0x00040000;
            const long WS_MAXIMIZEBOX = 0x00010000;
            const long WS_MINIMIZEBOX = 0x00020000;
            const long WS_SYSMENU = 0x00080000;

            long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            style |= WS_THICKFRAME | WS_MAXIMIZEBOX | WS_MINIMIZEBOX | WS_SYSMENU;
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));

            const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_FRAMECHANGED = 0x0020;
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_FRAMECHANGED);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("窗口样式设置失败：" + ex.Message);
        }
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    // ─────────────────────────── 窗口外观细节 ───────────────────────────

    /// <summary>
    /// 把 MainLayout 里的 SlimScroll 提成应用级默认样式。
    /// ScrollViewer 的滚动条是模板内部生成的，窗口级隐式样式管不到，
    /// 只有 Application.Resources 里的隐式样式才会对它生效。
    /// </summary>
    private void ApplyScrollBarStyle()
    {
        try
        {
            if (Application.Current == null) return;
            if (_root.TryFindResource("SlimScroll") is Style style)
            {
                Application.Current.Resources[typeof(ScrollBar)] = style;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("滚动条样式注册失败：" + ex.Message);
        }
    }

    /// <summary>新出现的滚动条（切换页签、列表刷新）统一套上细样式。</summary>
    private void OnScrollBarLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ScrollBar bar) return;
        if (TryFindResource("SlimScroll") is Style style && !ReferenceEquals(bar.Style, style)) bar.Style = style;
    }

    /// <summary>已经建好的滚动条兜底巡检一遍。</summary>
    private void RefreshScrollBars()
    {
        var style = TryFindResource("SlimScroll") as Style;
        if (style == null) return;
        Walk(_root);

        void Walk(DependencyObject node)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is ScrollBar bar && !ReferenceEquals(bar.Style, style)) bar.Style = style;
                Walk(child);
            }
        }
    }

    /// <summary>窗口/任务栏图标：和顶栏 logo 同一套渐变方块 + 白色播放箭头。</summary>
    private static ImageSource BuildWindowIcon()
    {
        const int size = 64;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var brush = new LinearGradientBrush(
                Color.FromRgb(0x4C, 0x8D, 0xFF), Color.FromRgb(0x2F, 0x67, 0xE0), 90);
            dc.DrawRoundedRectangle(brush, null, new Rect(0, 0, size, size), 15, 15);

            var glyph = new StreamGeometry();
            using (var g = glyph.Open())
            {
                g.BeginFigure(new Point(25, 19), true, true);
                g.LineTo(new Point(47, 32), true, false);
                g.LineTo(new Point(25, 45), true, false);
            }
            glyph.Freeze();
            dc.DrawGeometry(Brushes.White, null, glyph);
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        stream.Position = 0;

        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        frame.Freeze();
        return frame;
    }

    private T Find<T>(string name) where T : class
    {
        return _root.FindName(name) as T
               ?? throw new InvalidOperationException($"界面缺少控件：{name}");
    }

    private void BuildSelectors()
    {
        foreach (var fps in FpsLadder)
        {
            _fpsBox.Items.Add(new ComboBoxItem { Content = fps.ToString() });
        }
        // 默认选中 60：档位表加了 40/45/50 之后，写死索引会错位，必须按值找
        int defaultIndex = Array.IndexOf(FpsLadder, LanRemote.Shared.Video.QualityLadder.DefaultFps);
        _fpsBox.SelectedIndex = defaultIndex >= 0 ? defaultIndex : 0;

        // 三档，语义必须各自独立、文案不能撞：
        //   ① 跟随当前显示屏：按我这台电脑的屏幕大小传，不在被控端动分辨率
        //   ② 跟随被控端：被控端多少就传多少，1:1
        //   ③ 其他分辨率：从超级屏支持的档位里挑一个，把虚拟显示器真的切成那个模式（物理屏不动，断开自动还原）
        var (cw, ch) = ClientScreenSize();
        AddOutputItem($"跟随当前显示屏（{cw} × {ch}）", OutputMode.ClientScreen);
        AddOutputItem($"跟随被控端（{_nativeWidth} × {_nativeHeight}）", OutputMode.Native);
        AddOutputItem($"其他分辨率…（当前 {_nativeWidth} × {_nativeHeight}）", OutputMode.Custom);
        _outputBox.SelectedIndex = 1;

        RebuildCustomResItems();
        BuildScaleItems();
        UpdateOutputModeText();
        BuildConsolePanelControls();

        for (int i = 0; i < HotkeyPresets.Length; i++)
        {
            _panicKeyBox.Items.Add(new ComboBoxItem { Content = HotkeyPresets[i].Name, Tag = i.ToString() });
        }
        _panicKeyBox.SelectedIndex = 0;

        _fileList.Items.Add("正在连接…");
    }

    private void AddOutputItem(string label, OutputMode mode)
    {
        _outputBox.Items.Add(new ComboBoxItem { Content = label, Tag = mode.ToString() });
    }

    /// <summary>
    /// 「改被控端分辨率」的候选：常见桌面档位。
    /// 不按本机屏幕过滤（这台是 3440×1440，过滤了反而选不到 2560×1600），
    /// 这块屏到底支不支持由被控端用 ChangeDisplaySettingsEx 判定，不支持会回报原因。
    /// </summary>
    private void RebuildCustomResItems()
    {
        var list = AvailableResolutions();

        int keep = _customResBox.SelectedIndex;
        _customResBox.Items.Clear();
        foreach (var (w, h) in list)
        {
            _customResBox.Items.Add(new ComboBoxItem { Content = $"{w} × {h}", Tag = $"{w}x{h}" });
        }

        int idx = list.FindIndex(t => t.W == _customResW && t.H == _customResH);
        if (idx < 0) idx = keep >= 0 && keep < list.Count ? keep : 0;

        _customResW = list[idx].W;
        _customResH = list[idx].H;
        _customResBox.SelectedIndex = idx;
    }

    private void BuildScaleItems()
    {
        _scaleBox.Items.Clear();
        foreach (int p in new[] { 100, 125, 150, 175, 200 })
        {
            _scaleBox.Items.Add(new ComboBoxItem
            {
                Content = p == 100 ? "100%（系统缩放）" : $"{p}%（系统缩放）",
                Tag = p.ToString(),
            });
        }
        _scaleBox.SelectedIndex = 0;
    }

    /// <summary>
    /// 缩放 = 被控端 Windows 的「缩放与布局 → 更改文本、应用等项目的大小」。
    /// 改的是被控端 DPI（界面真的变大），不是把画面缩小编码——
    /// 编码缩放会让文字发虚、二次缩放再糊一遍，正是之前"灰蒙蒙"的来源之一。
    /// </summary>
    private void OnScaleChanged()
    {
        if (_scaleBox.SelectedItem is not ComboBoxItem item) return;
        if (!int.TryParse(item.Tag?.ToString(), out int pct)) return;
        if (_session == null) return;

        _session.SendControl(ControlAction.DisplayScale, pct);
    }

    private void OnCustomResChanged()
    {
        if (_syncingCustomRes) return;
        if (_customResBox.SelectedItem is not ComboBoxItem item) return;
        var raw = item.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return;

        var parts = raw.Split('x');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h)) return;
        if (w == _customResW && h == _customResH)
        {
            UpdateOutputModeText();
            return;
        }

        _customResW = w;
        _customResH = h;
        _rescaleCount = 0;
        UpdateOutputModeText();
        if (_outputMode == OutputMode.Custom)
        {
            // 真改被控端显示器模式（不被支持的话被控端会回执原因）
            SendDisplayMode(w, h);
            ApplyVideoSize(force: true);
        }
    }

    private void WireEvents()
    {
        _connectButton.Click += (_, _) => ToggleConnection();
        _fullscreenButton.Click += (_, _) => ToggleFullscreen();
        _sidebarButton.Click += (_, _) => ToggleSidebar();

        _tabTransfer.Click += (_, _) => SelectTab(true);
        _tabControl.Click += (_, _) => SelectTab(false);

        _stage.PreviewMouseMove += OnStageMouseMove;
        _stage.PreviewMouseDown += OnStageMouseDown;
        _stage.PreviewMouseUp += OnStageMouseUp;
        _stage.PreviewMouseWheel += OnStageMouseWheel;
        _stage.LostMouseCapture += (_, _) => ReleaseButtons();

        _monitorBox.SelectionChanged += OnMonitorChanged;
        _outputBox.SelectionChanged += OnOutputModeChanged;
        _customResBox.SelectionChanged += (_, _) => OnCustomResChanged();
        _scaleBox.SelectionChanged += (_, _) => OnScaleChanged();
        _fpsBox.SelectionChanged += OnFpsChanged;

        // 「点开那一刻才问一次」：下拉一展开就问被控端当前几块屏、多少分辨率。
        // 不做每秒轮询，平时零开销，展开时看到的就是此刻的真值。
        _outputModeBox.DropDownOpened += (_, _) => RequestDisplayInfo();
        _monitorBox.DropDownOpened += (_, _) => RequestDisplayInfo();
        _customResBox.DropDownOpened += (_, _) => RequestDisplayInfo();
        _monitorBox.DropDownClosed += (_, _) =>
        {
            var pending = _pendingDisplayInfo;
            _pendingDisplayInfo = null;
            if (pending != null) ApplyDisplayInfo(pending, rebuildList: true);
        };

        _panicSwitch.Click += (_, _) =>
        {
            if (_suppressHotkeyChange) return;
            RefreshHotkey();
        };
        _panicKeyBox.SelectionChanged += (_, _) =>
        {
            if (_suppressHotkeyChange) return;
            RefreshHotkey();
        };
        _releaseButton.Click += (_, _) => ToggleInputRelease();

        _pathBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                NavigateTo(_pathBox.Text.Trim());
                e.Handled = true;
            }
        };

        Find<Button>("UpButton").Click += (_, _) => NavigateUp();
        Find<Button>("RefreshButton").Click += (_, _) => NavigateTo(_pathBox.Text.Trim());
        Find<Button>("UploadButton").Click += (_, _) => PickAndUpload();
        Find<Button>("DownloadButton").Click += (_, _) => DownloadSelected();

        _fileList.MouseDoubleClick += (_, _) => OpenSelected();

        _muteSwitch.Click += (_, _) => ToggleMute();
        _relativeSwitch.Click += (_, _) => ApplyRelativeMouse();
        _trueColorSwitch.Click += (_, _) => ApplyTrueColor();

        Find<Button>("LockButton").Click += (_, _) => SendControl(ControlAction.LockSession, "锁定远端");

        // 整行可点：点标题也能切换开关（点在开关本体上时交给开关自己处理，避免切两次）
        void ClickableRow(string rowName, ToggleButton box, Action? afterFlip)
        {
            var row = Find<Grid>(rowName);
            row.MouseLeftButtonUp += (_, e) =>
            {
                if (box.IsMouseOver) return;
                box.IsChecked = box.IsChecked != true;
                afterFlip?.Invoke();
                e.Handled = true;
            };
        }

        // 关闭屏幕（走超级屏）：同样走 Checked/Unchecked，状态才是唯一真相
        _displayOffSwitch.Checked += (_, _) => ToggleDisplayOff();
        _displayOffSwitch.Unchecked += (_, _) => ToggleDisplayOff();
        ClickableRow("DisplayOffRow", _displayOffSwitch, null);
        ClickableRow("MuteRow", _muteSwitch, ToggleMute);
        ClickableRow("RelativeRow", _relativeSwitch, ApplyRelativeMouse);
        ClickableRow("AutoQualityRow", _autoQualitySwitch, null);
        ClickableRow("TrueColorRow", _trueColorSwitch, ApplyTrueColor);
        ClickableRow("PanicRow", _panicSwitch, RefreshHotkey);
        ClickableRow("InfoRow", _infoSwitch, UpdateOverlayVisibility);
        _infoSwitch.Click += (_, _) => UpdateOverlayVisibility();
        SetupInfoPanelOptions();
        Find<Button>("RebuildButton").Click += (_, _) => SendControl(ControlAction.RestartVideo, "重建视频管线");
        Find<Button>("QuitAgentButton").Click += (_, _) =>
        {
            var result = MessageBox.Show(
                "结束被控端程序后，远端将无法再被控制，需要有人在那边手动启动。\n确定要结束吗？",
                "结束被控端", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (result == MessageBoxResult.Yes) SendControl(ControlAction.QuitAgent, "结束被控端");
        };

        PreviewKeyDown += OnWindowKeyDown;
        PreviewKeyUp += OnWindowKeyUp;
    }

    // ─────────────────────────── 设备页（在线电脑 / 上次连接 / 连接串） ───────────────────────────

    private void InitDevicePage()
    {
        _autoConnectSwitch.IsChecked = _settings.AutoConnectLast;
        _autoConnectSwitch.Click += (_, _) => SaveAutoConnectPreference();

        var autoRow = Find<Grid>("AutoConnectRow");
        autoRow.MouseLeftButtonUp += (_, e) =>
        {
            if (_autoConnectSwitch.IsMouseOver) return;
            _autoConnectSwitch.IsChecked = _autoConnectSwitch.IsChecked != true;
            SaveAutoConnectPreference();
            e.Handled = true;
        };

        _quickConnectButton.Click += (_, _) => ConnectFromQuickCode();
        _quickCodeBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            ConnectFromQuickCode();
            e.Handled = true;
        };

        _reconnectButton.Click += (_, _) => ConnectRecent(_settings.Recent.FirstOrDefault());
        _copyCodeButton.Click += (_, _) =>
        {
            var last = _settings.Recent.FirstOrDefault();
            if (last == null) return;

            try
            {
                Clipboard.SetText(Discovery.BuildShareCode(last.Host, last.Port, last.Token));
                ShowToast("连接串已复制，发给对方粘贴就能连");
            }
            catch (Exception ex)
            {
                ShowToast($"复制失败：{ex.Message}");
            }
        };

        _deviceList.MouseDoubleClick += (_, _) => ConnectDevice(_deviceList.SelectedItem as DeviceRow);
        _recentList.MouseDoubleClick += (_, _) => ConnectRecent(_recentList.SelectedItem as RecentDevice);

        _devicesButton.Click += (_, _) =>
        {
            // 连着的时候这个按钮是"返回画面"，断开状态就是回设备页
            if (_homeVisible && _session != null) ShowHome(false);
            else ShowHome(true);
        };

        StartDiscovery();
        RefreshRecentUi();
        RefreshDeviceList();
        ShowHome(true);

        Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(TryAutoConnectLast), DispatcherPriority.Background);
    }

    private void SaveAutoConnectPreference()
    {
        _settings.AutoConnectLast = _autoConnectSwitch.IsChecked == true;
        DeviceStore.Save(_settings);
    }

    private void StartDiscovery()
    {
        try
        {
            _discovery = new DiscoveryListener();
            _discovery.Changed += () => Dispatcher.BeginInvoke(new Action(RefreshDeviceList));
            _discoverText.Text = "正在搜索局域网…";
        }
        catch (Exception ex)
        {
            _discoverText.Text = "自动发现不可用";
            ShowToast($"局域网发现启动失败：{ex.Message}");
        }
    }

    private void RefreshDeviceList()
    {
        var entries = _discovery?.Snapshot() ?? new List<DiscoveryListener.Entry>();
        var rows = new List<DeviceRow>(entries.Count);

        foreach (var entry in entries)
        {
            var beacon = entry.Beacon;
            var known = DeviceStore.Find(_settings, beacon.DeviceId)
                        ?? DeviceStore.Find(_settings, beacon.Address, beacon.Port);

            string size = beacon.ScreenWidth > 0 ? $" · {beacon.ScreenWidth}×{beacon.ScreenHeight}" : string.Empty;
            string name = string.IsNullOrWhiteSpace(beacon.Name) ? "另一台电脑" : beacon.Name;

            rows.Add(new DeviceRow
            {
                Name = entry.IsLocal ? $"{name}（本机）" : name,
                // 列表里不显示 IP:端口，只讲清"同网段 · 什么状态"
                Detail = $"局域网{size}",
                Tags = known != null ? (string.IsNullOrEmpty(known.Token) ? "需要连接码" : "已配对") : "双击连接",
                Address = beacon.Address,
                Port = beacon.Port,
                DeviceId = beacon.DeviceId,
                Token = known?.Token ?? string.Empty,
                IsLocal = entry.IsLocal,
            });
        }

        _deviceList.ItemsSource = rows;
        _deviceEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _heroOnlineText.Text = $"{rows.Count} 台";

        _discoverText.Text = rows.Count == 0
            ? "正在搜索局域网…（被控端启动后会自动出现）"
            : $"{rows.Count} 台在线 · 每 1 秒自动刷新";
    }

    private void RefreshRecentUi()
    {
        var last = _settings.Recent.FirstOrDefault();

        _recentList.ItemsSource = null;
        _recentList.ItemsSource = _settings.Recent.ToList();
        _heroPairedText.Text = $"{_settings.Recent.Count(r => !string.IsNullOrEmpty(r.Token))} 台";
        RefreshTargetPill();

        if (last == null)
        {
            _lastDeviceName.Text = "还没连过电脑";
            _lastDeviceInfo.Text = "连一次之后这里会出现「一键连接」";
            _reconnectButton.IsEnabled = false;
            _copyCodeButton.IsEnabled = false;
            return;
        }

        _lastDeviceName.Text = last.Title;
        _lastDeviceInfo.Text = $"{last.Detail} · {last.TimeText}";
        _reconnectButton.IsEnabled = true;
        _copyCodeButton.IsEnabled = true;
    }

    private void ShowHome(bool show)
    {
        _homeVisible = show;
        _homePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _devicesButton.Content = show && _session != null ? "返回画面" : "设备";
        UpdateOverlayVisibility();

        if (!show) return;

        RefreshDeviceList();
        _deviceList.Focus();
    }

    private void TryAutoConnectLast()
    {
        if (SuppressAutoConnect) return;
        if (!_settings.AutoConnectLast) return;
        if (_session != null) return;

        // 命令行已经指定了目标（Prefill 会自己连），别抢方向盘
        if (!string.IsNullOrWhiteSpace(_tokenBox.Text)) return;

        var last = _settings.Recent.FirstOrDefault();
        if (last == null || string.IsNullOrEmpty(last.Token)) return;

        ConnectTo(last.Host, last.Port, last.Token, CurrentFpsSelection(),
            string.IsNullOrEmpty(last.DeviceId) ? null : last.DeviceId, last.Name);
    }

    private void ConnectRecent(RecentDevice? device)
    {
        if (device == null)
        {
            ShowToast("先选一台电脑");
            return;
        }

        ConnectTo(device.Host, device.Port, device.Token, CurrentFpsSelection(),
            string.IsNullOrEmpty(device.DeviceId) ? null : device.DeviceId, device.Name);
    }

    private void ConnectDevice(DeviceRow? row)
    {
        if (row == null) return;

        string token = row.Token;
        if (string.IsNullOrEmpty(token))
        {
            token = DeviceStore.Find(_settings, row.Address, row.Port)?.Token ?? string.Empty;
        }

        if (string.IsNullOrEmpty(token))
        {
            // 第一次连这台：把地址填好、焦点给连接码，别让用户自己拼
            _hostBox.Text = row.Address;
            _portBox.Text = row.Port.ToString();
            _tokenBox.Text = string.Empty;
            ShowHome(false);
            _tokenBox.Focus();
            ShowToast($"第一次连「{row.Name}」，填一下它的连接码");
            return;
        }

        ConnectTo(row.Address, row.Port, token, CurrentFpsSelection(), row.DeviceId.ToString(), row.Name);
    }

    private void ConnectFromQuickCode()
    {
        string text = _quickCodeBox.Text.Trim();
        if (text.Length == 0)
        {
            ShowToast("粘贴连接串，或者只粘连接码");
            return;
        }

        var last = _settings.Recent.FirstOrDefault();
        string fallbackHost = last?.Host ?? _hostBox.Text.Trim();
        int fallbackPort = last?.Port ?? (int.TryParse(_portBox.Text.Trim(), out int p) ? p : 8765);

        var (host, port, token) = Discovery.ParseShareCode(text, fallbackHost, fallbackPort);

        if (token.Length == 0)
        {
            token = DeviceStore.Find(_settings, host, port)?.Token ?? string.Empty;
        }

        if (token.Length == 0)
        {
            _hostBox.Text = host;
            _portBox.Text = port.ToString();
            ShowHome(false);
            _tokenBox.Focus();
            ShowToast("这段里没有连接码，请补一下");
            return;
        }

        ConnectTo(host, port, token, CurrentFpsSelection(), null, host);
    }

    // ─────────────────────────── 连接管理 ───────────────────────────

    public void Prefill(string host, int port, string? token, int fps = 0)
    {
        _hostBox.Text = host;
        _portBox.Text = port.ToString();

        if (fps > 0)
        {
            for (int i = 0; i < _fpsBox.Items.Count; i++)
            {
                if (_fpsBox.Items[i] is ComboBoxItem item && item.Content?.ToString() == fps.ToString())
                {
                    _fpsBox.SelectedIndex = i;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            _tokenBox.Focus();
            return;
        }

        _tokenBox.Text = token;

        // 命令行给的目标就是"要连这台"：已连着别的电脑时应该切过去，
        // 走 ToggleConnection 的话会先断开（因为它按"再点一次就断"的逻辑走）——那就白连了。
        Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            ConnectTo(host, port, token, fps > 0 ? fps : CurrentFpsSelection(), null, host)),
            DispatcherPriority.Background);
    }

    private void ToggleConnection()
    {
        if (_session != null)
        {
            Disconnect("已断开");
            return;
        }

        string host = _hostBox.Text.Trim();
        if (!int.TryParse(_portBox.Text.Trim(), out int port) || port <= 0 || port > 65535)
        {
            ShowToast("端口不合法");
            return;
        }

        string token = _tokenBox.Text.Trim();
        if (host.Length == 0 || token.Length == 0)
        {
            ShowToast("请填写地址和连接码");
            return;
        }

        int fps = CurrentFpsSelection();
        ConnectTo(host, port, token, fps, deviceId: null, displayName: host);
    }

    private int CurrentFpsSelection()
    {
        if (_fpsBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Content?.ToString(), out int parsed))
        {
            return parsed;
        }

        return 60;
    }

    /// <summary>建立连接（工具条、设备列表、最近连接、连接串都走这里）。</summary>
    private void ConnectTo(string host, int port, string token, int fps, string? deviceId, string displayName)
    {
        // 上一次连接还在路上就不要再开一条：被控端同一时刻只认一条会话，
        // 第二条会被判定"重复连接"，第一条的动画就永远不再来（0 fps 死流）
        if (_connecting)
        {
            Log.Info("连接已在进行中，忽略这次重复的 ConnectTo");
            return;
        }

        // 硬规则：控制端同一时刻只允许一条会话活着。
        // 以前这里直接覆盖 _session，旧会话没人拆：它的解码线程还在往同一块画面上写，
        // 表现就是"两台电脑的画面叠在一起、按帧互相覆盖地闪"。切目标必须先拆干净。
        if (_session != null || _pipeline != null || _fileClient != null)
        {
            Log.Info($"切换连接：先结束上一条会话（{_connectedName}）");
            Disconnect("正在切换连接…");
        }

        _connecting = true;

        _hostBox.Text = host;
        _portBox.Text = port.ToString();
        _tokenBox.Text = token;
        _connectedHost = host;
        _connectedPort = port;
        _connectedToken = Auth.Normalize(token);
        _connectedDeviceId = deviceId ?? string.Empty;
        _connectedName = displayName;

        _targetFps = fps;
        _currentFps = fps;

        var ffmpeg = FfmpegLocator.Locate(null);
        if (ffmpeg == null)
        {
            ShowToast("未找到 ffmpeg，可能无法解码画面");
        }

        var session = new ClientSession();
        var pipeline = new VideoPipeline(this, ffmpeg);
        // "解码器垫了太多帧"时管线会要一帧关键帧重新起头，这里接上会话的请求通道
        pipeline.NeedKeyframe = () => session.RequestKeyframe();
        var fileClient = new FileClient(payload => SendFilePayload(payload), GetDownloadDir());

        // 会话代次：每条新连接 +1。旧会话迟到的帧/事件一律按代次丢掉，
        // 谁也不许往新会话的画面上写一个像素。
        int generation = ++_sessionGeneration;

        session.VideoHandler = payload =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            // 记一帧到达的时刻：断流看门狗靠它判断"到底还有没有画面"
            Interlocked.Exchange(ref _lastVideoTicks, Environment.TickCount64);
            Interlocked.Increment(ref _videoPackets);
            pipeline.Feed(payload);
        };
        session.VideoResynced += () => pipeline.ClearPendingPts();
        session.InputEchoed += (seq, latency) =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            _inputLatencyMs = latency;
            if (latency > _inputLatencyPeakMs) _inputLatencyPeakMs = latency;

            // 序号跳号 = 有事件没到；记下来才能在状态栏暴露"丢事件"
            uint expected = _inputEchoSeq + 1;
            if (_inputEchoSeq != 0 && seq > expected)
            {
                _inputDropped += (int)(seq - expected);
            }

            _inputEchoSeq = seq;
        };
        session.HandshakeCompleted += ack => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            OnHandshake(ack);
        }));
        session.DisplayInfoReceived += info => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            OnDisplayInfo(info);
        }));
        session.Disconnected += message => Dispatcher.BeginInvoke(new Action(() =>
        {
            // 旧会话掉线的迟到通知不能拿来拆新连接
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            Disconnect(message);
        }));
        session.ClipboardReceived += text => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            ApplyRemoteClipboard(text);
        }));
        session.ControlAckReceived += ack => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            OnControlAck(ack);
        }));
        session.StatsUpdated += stats => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            ApplyRemoteStats(stats);
        }));
        session.FileXferReceived += payload =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            fileClient.Handle(payload);
        };

        fileClient.Listed += (path, entries) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            ApplyListing(path, entries);
        }));
        fileClient.Progress += progress => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            ApplyTransferProgress(progress);
        }));

        _session = session;
        _pipeline = pipeline;
        _fileClient = fileClient;
        SetConnectAppearance(true);
        _connectButton.IsEnabled = false;
        SetStatus("连接中…", "#F0B429");
        Interlocked.Exchange(ref _lastVideoTicks, 0);
        _stallStage = 0;
        _videoLatencyFloorMs = -1;

        Task.Run(() =>
        {
            bool ok;
            try
            {
                ok = session.Connect(host, port, token, 0, fps, true, true);
            }
            catch
            {
                ok = false;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                // 这条连接如果已经被"切换目标"作废，它的成败与当前会话无关
                if (Volatile.Read(ref _sessionGeneration) != generation) return;
                _connecting = false;
                if (!ok) Disconnect("连接失败");
            }));
        });
    }

    private bool SendFilePayload(byte[] payload)
    {
        _session?.SendFilePayload(payload);
        return _session is { IsConnected: true };
    }

    private void OnHandshake(HelloAckMessage ack)
    {
        if (_pipeline == null) return;

        _suppressMonitorChange = true;
        _monitorBox.Items.Clear();
        for (int i = 0; i < ack.Monitors.Count; i++)
        {
            var monitor = ack.Monitors[i];
            _monitorBox.Items.Add($"[{i}] {monitor.Width}×{monitor.Height}{(monitor.Primary ? " 主屏" : string.Empty)}");
        }
        if (ack.ActiveMonitor >= 0 && ack.ActiveMonitor < _monitorBox.Items.Count)
        {
            _monitorBox.SelectedIndex = ack.ActiveMonitor;
        }
        _suppressMonitorChange = false;
        _monitorBox.IsEnabled = true;

        var active = ack.ActiveMonitor >= 0 && ack.ActiveMonitor < ack.Monitors.Count
            ? ack.Monitors[ack.ActiveMonitor]
            : ack.Monitors.FirstOrDefault();

        _nativeWidth = Math.Max(2, (active?.Width ?? 1920) & ~1);
        _nativeHeight = Math.Max(2, (active?.Height ?? 1080) & ~1);

        // 记住这份显示器清单，下拉里的"跟随被控端（W × H）"立刻显示真值
        _remoteMonitors = ack.Monitors;
        _remoteActiveMonitor = Math.Clamp(ack.ActiveMonitor, 0, Math.Max(0, ack.Monitors.Count - 1));
        _lastDisplayQueryTicks = Environment.TickCount64;
        RefreshOutputModeLabels(_nativeWidth, _nativeHeight);

        // 原生尺寸刚拿到，分辨率档位必须按它的宽高比重算——这就是"不改变比例"的基准。
        _syncingCustomRes = true;
        RebuildCustomResItems();
        _syncingCustomRes = false;

        // 缩放下拉框显示被控端真实的系统缩放（以前固定选 100%，用户以为"缩放没生效"）
        if (ack.ScalePercent >= 100)
        {
            foreach (ComboBoxItem si in _scaleBox.Items)
            {
                if (si.Tag?.ToString() == ack.ScalePercent.ToString())
                {
                    _scaleBox.SelectedItem = si;
                    break;
                }
            }
        }
        _videoCodec = ack.Codec;
        _encodeWidth = 0;
        _encodeHeight = 0;
        _renderWidth = 0;
        _renderHeight = 0;
        _sentOutputW = 0;
        _sentOutputH = 0;
        _rescaleCount = 0;
        int agentFps = ack.Fps > 0 ? ack.Fps : _targetFps;
        if (_targetFps > agentFps) _targetFps = agentFps;
        _currentFps = _targetFps;

        _agentSupportsQuit = (ack.Capabilities & AgentCapabilities.RemoteQuit) != 0;
        _agentSupportsSleep = (ack.Capabilities & AgentCapabilities.MonitorPower) != 0;
        _agentSupportsMute = (ack.Capabilities & AgentCapabilities.AudioMute) != 0;
        _selfDrawnCursor = (ack.Capabilities & AgentCapabilities.SelfDrawnCursor) != 0;
        _agentSupportsSelfUpdate = (ack.Capabilities & AgentCapabilities.SelfUpdate) != 0;
        _agentBuildTicksUtc = ack.BuildTicksUtc;
        _agentSupportsNormalizedMouse = (ack.Capabilities & AgentCapabilities.NormalizedMouse) != 0;
        Log.Info(_agentSupportsNormalizedMouse
            ? "[鼠标] 坐标系=画面比例（0..65535），与远端分辨率/编码尺寸/窗口大小无关"
            : "[鼠标] 坐标系=像素（被控端较旧，升级后自动变成与尺寸无关的比例坐标）");
        _agentSupportsTrueColor = (ack.Capabilities & AgentCapabilities.TrueColor444) != 0;
        _trueColorSwitch.IsEnabled = _agentSupportsTrueColor;
        _trueColorSwitch.ToolTip = _agentSupportsTrueColor ? null : "被控端版本较旧，不支持真彩 4:4:4";
        _trueColorSwitch.IsChecked = _trueColor && _agentSupportsTrueColor;
        ApplyCapabilities();

        ApplyVideoSize(force: true);

        if (!string.IsNullOrWhiteSpace(TestClickSpec))
        {
            var click = TestClickSpec;
            TestClickSpec = null;
            var clickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
            clickTimer.Tick += (_, _) =>
            {
                clickTimer.Stop();
                TestClickSpec = click;
                RunTestClick();
            };
            clickTimer.Start();
        }

        // 被控端默认可能跑更高帧率，这里把控制端选的帧率同步过去，避免白烧带宽。
        // 真彩 4:4:4 也在这里一次性同步：否则重连后会被被控端的默认 4:2:0 顶掉。
        if (_targetFps < agentFps || (_trueColor && _agentSupportsTrueColor))
        {
            _session?.SendQuality(_targetFps, 0, forceKeyframe: true,
                trueColor: _trueColor && _agentSupportsTrueColor);
        }

        _placeholder.Visibility = Visibility.Collapsed;
        _connectButton.IsEnabled = true;
        SetStatus($"已连接 {ack.HostName}", "#3ED598");
        _connectedAtUtc = DateTime.UtcNow;

        // 键盘钩子只在真正进了会话才装。装在启动时的话，没连上之前它会挂住整台机器的键盘：
        // 低层钩子回调一慢，系统就把按键当超时丢掉，表现就是"还没进操控界面，本机快捷键就全废了"。
        InstallKeyboardHook();

        // 连上了就记进「最近连接」：下次一键重连、设备列表里免输连接码都靠它
        _connectedDeviceId = string.IsNullOrEmpty(ack.DeviceId) ? _connectedDeviceId : ack.DeviceId;
        _connectedName = string.IsNullOrEmpty(ack.HostName) ? _connectedName : ack.HostName;
        DeviceStore.Remember(_settings, _connectedDeviceId, _connectedName, _connectedHost, _connectedPort, _connectedToken);
        RefreshRecentUi();
        ShowHome(false);

        StartGamepad();

        if (_fileClient != null)
        {
            _fileList.Items.Clear();
            _fileList.Items.Add("正在读取目录…");
            _fileClient.RequestList(string.Empty);
        }

        _stage.Focus();
        Keyboard.Focus(_stage);

        // 版本闸门：两端版本对不上就先拦下来，点一次确认后由程序自己把旧的那头换掉。
        // （以前是"手边包更新就静默推"，现在改成必须先让人点一下——换程序要断线重启，不该偷偷来）
        GateCheck(ack);
    }

    private void ApplyCapabilities()
    {
        _muteSwitch.IsEnabled = _agentSupportsMute;
        Find<Button>("QuitAgentButton").IsEnabled = _agentSupportsQuit;
        _muteSwitch.ToolTip = _agentSupportsMute ? null : "被控端已禁用音频控制";

        // 只有被控端把系统光标从画面里拿掉了，才轮得到我们自绘；
        // 老被控端还在画面里画光标，我们再画一个就是双光标。
        // 绝对模式下本地指针就是最准的那个指示器，也不再叠一层自绘。
        _remoteCursor.Visibility = _selfDrawnCursor && _relativeMouse && _session is { IsConnected: true }
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void StartGamepad()
    {
        if (_gamepad != null) return;

        var session = _session;
        if (session == null) return;

        var poller = new GamepadPoller(state =>
        {
            session.SendGamepad(state);
            return true;
        });
        poller.StateChanged += (connected, message) =>
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _gamepadText.Text = connected ? "手柄：已连接，按 A/摇杆直接操作远端" : "手柄：未检测到";
            }));
        poller.Start();
        _gamepad = poller;
        _gamepadText.Text = "手柄：检测中…";

        // 没人插手柄时也要给个明确结论，别一直挂着“检测中”
        var probe = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        probe.Tick += (_, _) =>
        {
            probe.Stop();
            if (_gamepad == null) return;
            if (!_gamepad.IsConnected) _gamepadText.Text = "手柄：未检测到（插上后自动生效）";
        };
        probe.Start();
    }

    /// <summary>
    /// 断开 / 退出软件前，把被控端屏幕恢复回物理屏。
    /// 开着"关闭屏幕"时物理屏此刻是真没信号的（桌面在超级屏上），
    /// 如果就这么把 socket 拆了走人，用户回到机器前就是一块黑屏——所以先明确发一条点亮，
    /// 给链路一点时间，再把开关状态同步回来。被控端那边在 Teardown 里也有一道同样的兜底。
    /// </summary>
    private void RestoreRemoteScreenBeforeExit()
    {
        if (_displayOffSwitch.IsChecked != true && _outputMode != OutputMode.Custom) return;
        if (_session is not { IsConnected: true } session) return;

        try
        {
            session.SendControl(ControlAction.MonitorOn);
            Thread.Sleep(500);
        }
        catch
        {
            // 链路已经断了也没关系，被控端收尾时会自己退出超级屏
        }

        _syncingDisplayOff = true;
        _displayOffSwitch.IsChecked = false;
        _syncingDisplayOff = false;
    }

    private void Disconnect(string message)
    {
        _stallStage = 0;
        _connecting = false;
        // 代次作废：还在管道里的旧帧、旧回调从这一刻起一律不许再碰画面和状态
        _sessionGeneration++;
        GateOnDisconnected();   // 闸门跟着会话走，断开就收掉，别把"正在更新"留在屏幕上
        RestoreRemoteScreenBeforeExit();
        // 「安全 → 结束后锁定被控端」：先把锁屏发出去并给链路一点时间，再拆会话
        if (_ccLockOnExit && _session is { IsConnected: true })
        {
            try
            {
                _session.SendControl(ControlAction.LockSession);
                Thread.Sleep(150);
            }
            catch
            {
                // 锁不上也不该卡住断开
            }
        }

        // 断开时一定把输入还给本机，别让光标留在锁定状态
        ReleaseRemoteKeys();
        ReleaseLocalModifiers();
        UninstallKeyboardHook();   // 没连上就不该占用本机键盘
        if (_inputReleased)
        {
            _inputReleased = false;
            ShowCursor(true);
            _stage.ReleaseMouseCapture();
            UpdatePanicHint();
        }

        _gamepad?.Dispose();
        _gamepad = null;
        _fileClient?.Dispose();
        _fileClient = null;

        _session?.Dispose();
        _session = null;
        _pipeline?.Dispose();
        _pipeline = null;

        _bitmap = null;
        _image.Source = null;
        _videoWidth = _videoHeight = 0;

        if (_relativeMouse)
        {
            _relativeMouse = false;
            _relativeSwitch.IsChecked = false;
            ShowCursor(true);
        }

        _connectButton.Content = "连接";
        _connectButton.IsEnabled = true;
        SetConnectAppearance(false);
        _monitorBox.IsEnabled = false;
        _monitorBox.Items.Clear();
        _connectedAtUtc = default;
        _placeholder.Visibility = Visibility.Visible;
        SetStatus(message, "#8B94A6");

        _resolutionText.Text = "—";
        _latencyText.Text = "—";
        _fpsText.Text = "—";
        _bitrateText.Text = "—";
        _codecText.Text = "—";
        _agentEncoderDetail = string.Empty;
        _qualityText.Text = "—";
        _gamepadText.Text = "手柄：未检测到";
        _displayOffSwitch.IsChecked = false;
        _muteSwitch.IsChecked = false;
        _fileList.Items.Clear();
        _fileList.Items.Add("未连接");
        _transfers.Clear();
        _transferList.Items.Clear();

        // 断开了就回设备页，用户下一次动作永远是"挑一台电脑连"
        ShowHome(true);
        RefreshDeviceList();
    }

    private void Shutdown()
    {
        _statusTimer.Stop();
        _clipboardTimer.Stop();
        _toastTimer.Stop();
        _qualityTimer.Stop();
        _gamepad?.Dispose();
        _gamepad = null;
        _fileClient?.Dispose();
        _session?.Dispose();
        _session = null;
        _pipeline?.Dispose();
        _pipeline = null;
    }

    // ─────────────────────────── 画面尺寸 ───────────────────────────

    private void ApplyVideoSize(bool force = false)
    {
        var pipeline = _pipeline;
        if (pipeline == null || _nativeWidth <= 0) return;
        if (!force && _rescaleCount > 500) return;

        var (encW, encH, renW, renH) = ResolveVideoSize();
        bool same = encW == _encodeWidth && encH == _encodeHeight
                    && renW == _renderWidth && renH == _renderHeight;
        if (!force && same) return;

        _encodeWidth = encW;
        _encodeHeight = encH;
        _renderWidth = renW;
        _renderHeight = renH;
        if (!force) _rescaleCount++;

        // 解码端必须按“实际到达的帧尺寸”出图：原始分辨率下由本机缩放，端侧缩放时两者一致
        pipeline.Start(encW, encH, _videoCodec, renW, renH, _trueColor);

        int wantW = encW == _nativeWidth && encH == _nativeHeight ? 0 : encW;
        int wantH = encW == _nativeWidth && encH == _nativeHeight ? 0 : encH;
        if (wantW != _sentOutputW || wantH != _sentOutputH)
        {
            _sentOutputW = wantW;
            _sentOutputH = wantH;
            _session?.SendOutputSize(wantW, wantH);
            _session?.RequestKeyframe();
        }

        Log.Info($"画面 编码 {encW}×{encH} / 渲染 {renW}×{renH}" +
                 $"（远端 {_nativeWidth}×{_nativeHeight}，模式 {_outputMode}）");

        // 侧栏那行"→ W × H"取的就是这套尺寸，改完必须立刻跟着刷，
        // 否则会出现"下拉写着 1920×1080、旁边还写着 2560×1600"的自相矛盾
        UpdateOutputModeText();
    }

    /// <summary>
    /// 编码尺寸（远端要传多少像素）与渲染尺寸（本机画多少像素）分开算。
    /// 先按"跟谁"定基线，再乘缩放，最后卡硬件上限。
    /// </summary>
    private (int EncW, int EncH, int RenW, int RenH) ResolveVideoSize()
    {
        // 尺寸策略已抽到 Shared/Video/RenderSizePolicy（纯函数、有单测）：
        // 这里只负责"取输入"和"读环境变量开关"，不再自己算缩放。
        // 渲染上限可被环境变量顶掉，用来做"原生渲染 vs 缩到 2560"的 A/B 实测
        int maxRender = LanRemote.Shared.Video.RenderSizePolicy.DefaultMaxRenderWidth;
        if (int.TryParse(Environment.GetEnvironmentVariable("LR_MAX_RENDER"), out int mr) && mr >= 640)
        {
            maxRender = mr;
        }

        var (cw, ch) = _outputMode == OutputMode.ClientScreen ? ClientScreenSize() : (0, 0);

        var mode = _outputMode switch
        {
            OutputMode.ClientScreen => LanRemote.Shared.Video.OutputSizeMode.ClientScreen,
            OutputMode.Custom => LanRemote.Shared.Video.OutputSizeMode.Custom,
            _ => LanRemote.Shared.Video.OutputSizeMode.Native,
        };

        var (encW, encH, renW, renH) = LanRemote.Shared.Video.RenderSizePolicy.Resolve(
            _nativeWidth, _nativeHeight, mode, _outputScale, cw, ch, maxRender);

        // ── 像素预算：这是"高帧率"能不能成立的硬约束 ──
        // 每一帧都要在本机搬 4×W×H 字节（ffmpeg 出图 → 写图 → WPF 上传纹理），
        // 实测这条链在 2560×1600（410 万像素）上能稳定到 ~90 帧，也就是每秒约
        // 3.5 亿像素的搬运能力。目标帧率越高，单帧能画的像素就越少——这不是参数没调好，
        // 是内存带宽和 WPF 合成路径的物理上限。所以 120/144 档必须自动收尺寸，
        // 否则就会出现"设了 120 实际 30、画面撕裂"。
        //
        // 收尺寸只收"本机要画多大"（渲染）+被控端输出，两者同比例收，
        // 保证 4×W×H×fps 不超预算；画质靠 GPU lanczos 缩放补，窗口本来就不到那么大。
        long budgetPxPerSec = 300_000_000L;
        long capPx = budgetPxPerSec / Math.Max(30, _effectiveFpsCap());
        (renW, renH) = ShrinkToFit(renW, renH, capPx);
        (encW, encH) = ShrinkToFit(encW, encH, capPx);

        // 渲染尺寸不该超过画面区域的实际像素：窗口只有 1600 宽却画 2000 宽，
        // 每帧白搬 4MB，上屏节拍直接被压到 100 以下，120 档就永远顶不上去。
        // 卡到 1:1 之后既更清楚（不做二次缩放）也更快。
        // 渲染面必须严格等于"编码帧的宽高比"：装不下就等比缩到能装下的最大尺寸，差出来的那一维
        // 留黑边（letterbox），绝不允许宽高各自独立夹取。
        //
        // 旧写法两行 `renW = Math.Min(renW, vw); renH = Math.Min(renH, vh);` 就是"改分辨率变成拉宽高比"
        // 的根：16:9 的帧被塞进 16:10 的画面盒（现场实测 编码 2560×1440 / 渲染 1448×904），
        // 比例当场被改掉。现在渲染面直接取编码帧尺寸（1:1 不缩放，最清楚），只在装不下时按同一个 k 等比收。
        renW = encW;
        renH = encH;
        var (vw, vh) = VideoAreaPixels();
        var (fitW, fitH) = LanRemote.Shared.Video.RenderSizePolicy.FitInto(encW, encH, vw, vh);
        if (fitW > 0 && fitH > 0)
        {
            renW = fitW;
            renH = fitH;
        }

        Log.Info($"[渲染面] 编码 {encW}×{encH} → 渲染 {renW}×{renH}"
                 + $"（比例 {(double)renW / renH:F4} / 编码 {(double)encW / encH:F4}，画面区域 {vw}×{vh}，"
                 + $"{(renW == encW && renH == encH ? "1:1 不缩放" : "等比缩放 + 黑边")}）");

        return (encW, encH, renW, renH);
    }

    /// <summary>画面区域（不是窗口）的实际像素尺寸，已按 DPI 折算成物理像素。</summary>
    private (int W, int H) VideoAreaPixels()
    {
        var image = _image;
        if (image == null) return (0, 0);

        double sx = 1, sy = 1;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(image);
            sx = dpi.DpiScaleX;
            sy = dpi.DpiScaleY;
        }
        catch
        {
            // 还没进视觉树，按 100% 算
        }

        int w = (int)(image.ActualWidth * sx) & ~1;
        int h = (int)(image.ActualHeight * sy) & ~1;
        return (w, h);
    }

    /// <summary>这一档实际能跑到的帧率上限：目标帧率，但不会超过显示器刷新率。</summary>
    private int _effectiveFpsCap() => Math.Max(30, _targetFps);

    /// <summary>按像素总量等比收小（保持 16:9 之类的原比例，宽高都取偶数，编码器要求）。</summary>
    private static (int W, int H) ShrinkToFit(int w, int h, long capPixels)
    {
        if (w <= 0 || h <= 0) return (w, h);
        long pixels = (long)w * h;
        if (pixels <= capPixels) return (w, h);

        double k = Math.Sqrt((double)capPixels / pixels);
        int nw = Math.Max(320, (int)(w * k)) & ~1;
        int nh = Math.Max(180, (int)(h * k)) & ~1;
        return (nw, nh);
    }

    /// <summary>控制端主显示器物理像素（不是 DIP，125% 缩放下也对）。</summary>
    private static (int W, int H) ClientScreenSize()
    {
        int w = GetSystemMetrics(0);
        int h = GetSystemMetrics(1);
        if (w <= 0 || h <= 0) return (1920, 1080);
        return (w, h);
    }

    /// <summary>
    /// 「改分辨率」的候选档：<b>真实分辨率档</b>，不是"在原生比例里等比缩"。
    ///
    /// 用户的原话：改分辨率不是拉宽高比，是真实地改动了分辨率。所以这里给的是
    /// 16:9 / 21:9 / 4K / 5K / 8K 这些真档位加被控端原生档，选中即走真实模式切换
    /// （原生档 ApplyMode、非原生档建虚拟屏）；驱动没有该模式时由被控端按
    /// VirtualModeLadder 降级，并把"已降级到 X"连同原因写进回执。
    ///
    /// 以前这段用 `差 1.5% 就 continue` 把 16:9/21:9 全筛掉了，只剩原生 16:10 的等比档，
    /// 于是在原生比例里缩放——用户看到的正是"改分辨率只是把画面缩了一下/比例被拉动"。
    /// </summary>
    private List<(int W, int H)> AvailableResolutions()
    {
        int nw = _nativeWidth > 0 ? _nativeWidth : 2560;
        int nh = _nativeHeight > 0 ? _nativeHeight : 1600;

        // 第一档永远是被控端原生（物理屏直采，不建虚拟屏）
        var list = new List<(int W, int H)> { (nw, nh) };

        // 真实分辨率档（宽高都是偶数，编码器要）
        foreach (var (w, h) in new[]
                 {
                     (1920, 1080), (2560, 1440), (3440, 1440),
                     (3840, 2160), (5120, 2880), (7680, 4320),
                 })
        {
            if (!list.Contains((w, h))) list.Add((w, h));
        }

        // 原生比例的小档留两档：同一块屏想省带宽时用（比例严格不变）
        foreach (double k in new[] { 0.75, 0.5 })
        {
            int w = Math.Max(640, (int)Math.Round(nw * k / 8.0) * 8);
            int h = Math.Max(400, (int)Math.Round(nh * k / 8.0) * 8);
            if (!list.Contains((w, h))) list.Add((w, h));
        }

        return list;
    }

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // ScreenImage 是 Stretch=Uniform，窗口变化由布局自己重排；
        // 虚拟屏三种模式的编码尺寸都不跟窗口走，所以这里不再触发重编码。
    }

    // ─────────────────────────── 渲染 ───────────────────────────

    public void OnVideoSize(int width, int height)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnVideoSize(width, height)));
            return;
        }

        _videoWidth = width;
        _videoHeight = height;

        // P0-A 保帧：这里**不再**立刻换一张空白 WriteableBitmap。
        // 以前的做法是"尺寸一变就换图"——用户在新管道吐出第一帧之前，看到的就是一张纯黑的图，
        // 看起来和断链一模一样。现在只记下目标尺寸，真正的换图放到 RenderPending 里
        // （"换图 + 写帧"在同一个 UI 节拍内完成，中间没有空白期，旧画面一直挂到新尺寸的第一帧到达）。
    }

    /// <summary>
    /// 按需换渲染面。只有在"真的收到新尺寸的帧"时才调用，保证换图那一刻就有内容写进去。
    /// WPF 的合成面就是 Pbgra32，声明成 Bgra32 的话每帧 WritePixels 都会在 UI 线程上
    /// 做一次逐像素"直通→预乘"转换（3440×1440 实测 16 ms，一帧就吃光 60Hz 的 16.6 ms 预算）。
    /// 我们的帧 alpha 恒为 255，此时预乘与直通字节完全一致，直接按 Pbgra32 写就是 memcpy。
    /// </summary>
    private WriteableBitmap EnsureBitmap(int width, int height)
    {
        if (_bitmap != null && _bitmap.PixelWidth == width && _bitmap.PixelHeight == height)
        {
            return _bitmap;
        }

        var bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
        _bitmap = bitmap;
        _image.Source = bitmap;
        Log.Info($"渲染面切到 {width}×{height}（旧画面保留到这一帧才换，切换期不黑屏）");
        return bitmap;
    }

    public void OnVideoLatency(int milliseconds) => _netLatencyMs = milliseconds;

    public void OnFrame(byte[] bgra, int length, int x, int y, int width, int height, uint ptsMs)
    {
        Interlocked.Increment(ref _framesReceived);
        Interlocked.Exchange(ref _frameArriveTicks, Environment.TickCount64);
        long arriveQpc = PerfTrace.Enabled ? Stopwatch.GetTimestamp() : 0L;

        lock (_frameLock)
        {
            if (_pendingFrames.Count >= MaxPendingPaints)
            {
                var stale = _pendingFrames.Dequeue();
                ArrayPool<byte>.Shared.Return(stale.Buffer);
                _paintDropped++;
            }

            _pendingFrames.Enqueue((bgra, length, x, y, width, height, ptsMs, arriveQpc));
        }

        // 只由屏幕刷新节拍驱动上屏：一帧一个 tick，画面匀速、不抢 UI 线程。
        // 帧到达时不再额外补画（那会让两帧挤在同一个刷新周期里、下一个周期又空着，看着就是顿一下）。
        // 抖动交给 _pendingFrames 那 1 帧缓冲吸收。
    }

    /// <summary>
    /// 画面渲染改由屏幕刷新节拍驱动：每个 tick 只取"最新一帧"写上屏。
    /// 不再用 Dispatcher.BeginInvoke 排队，避免被海量鼠标移动事件挤到几百毫秒之后才画。
    /// </summary>
    private void HookRenderLoop()
    {
        if (_renderHooked) return;
        _renderHooked = true;
        System.Windows.Media.CompositionTarget.Rendering += (_, _) => RenderPending();

        // 窗口拉伸/全屏后，渲染尺寸要跟着画面区域走（否则要么白搬像素、要么糊）。
        // 但解码器重启是有代价的：只在尺寸变化超过 12% 且距上次超过 1.5 秒时才动手，
        // 拖窗口的过程里不会被猛拉几十次。
        if (_image != null)
        {
            _image.SizeChanged += (_, _) =>
            {
                if (_targetFps <= 0 || _pipeline == null) return;
                var (vw, vh) = VideoAreaPixels();
                if (vw < 320 || vh < 200) return;

                double diff = Math.Abs(vw - _renderWidth) / (double)Math.Max(1, _renderWidth);
                if (diff < 0.12) return;
                if (Environment.TickCount64 - _lastResizeApplyTicks < 1500) return;

                _lastResizeApplyTicks = Environment.TickCount64;
                ApplyVideoSize();
            };
        }
    }

    private void RenderPending()
    {
        Interlocked.Increment(ref _renderTicks);

        // 远端光标的绘制跟着刷新节拍走（发送在线程池，绘制必须在 UI 线程）
        PumpCursorVisual();

        byte[]? buffer = null;
        int x = 0, y = 0, w = 0, h = 0;
        uint pts = 0;
        long arriveQpc = 0;

        lock (_frameLock)
        {
            if (_pendingFrames.Count == 0)
            {
                return;
            }

            // 一次只取一帧、按到达顺序画：攒着的那几帧由后续 tick 慢慢消化，
            // 这样成批到达的帧不会变成"一 tick 画一帧、下一 tick 空着"的顿感。
            (buffer, _, x, y, w, h, pts, arriveQpc) = _pendingFrames.Dequeue();
        }

        try
        {
            // P0-A 保帧：尺寸变了才换图，而且换图与写帧在同一个 UI 节拍里完成。
            int needW = _videoWidth > 0 ? _videoWidth : w;
            int needH = _videoHeight > 0 ? _videoHeight : h;
            var bitmap = _bitmap;
            if (needW > 0 && needH > 0
                && (bitmap == null || bitmap.PixelWidth != needW || bitmap.PixelHeight != needH))
            {
                bitmap = EnsureBitmap(needW, needH);
            }

            if (buffer != null && bitmap != null && w > 0 && h > 0 &&
                x >= 0 && y >= 0 && x + w <= bitmap.PixelWidth && y + h <= bitmap.PixelHeight)
            {
                long paintStart = Stopwatch.GetTimestamp();
                bitmap.WritePixels(new Int32Rect(x, y, w, h), buffer, w * 4, 0);
                long paintCostUs = PerfTrace.Us(Stopwatch.GetTimestamp() - paintStart);
                _renderCostMs = (int)(paintCostUs / 1000);
                if (PerfTrace.Enabled) _perfS5b.Add(paintCostUs);
                Interlocked.Increment(ref _framesPresented);

                // S5a：本帧自己的到达时刻 → 被节拍取出，这才是"这一帧等了多久"。
                // 旧口径用全局最后一帧到达时刻，帧一旦成批到达就会算小。
                if (arriveQpc != 0)
                {
                    long waitUs = PerfTrace.Us(Stopwatch.GetTimestamp() - arriveQpc);
                    if (waitUs >= 0 && waitUs < 5_000_000)
                    {
                        _paintWaitMs = (int)(waitUs / 1000);
                        if (PerfTrace.Enabled) _perfS5a.Add(waitUs);
                    }
                }
                else
                {
                    int wait = (int)(Environment.TickCount64 - Interlocked.Read(ref _frameArriveTicks));
                    if (wait >= 0 && wait < 5000) _paintWaitMs = wait;
                }

                // 真正"看到"的延迟：从被控端采集这一帧，到它被画进窗口
                if (pts != 0)
                {
                    int felt = unchecked((int)((uint)Environment.TickCount64 - pts));
                    if (felt >= 0 && felt < 10_000) _videoLatencyMs = felt;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"写帧失败：{ex.Message}");
        }
        finally
        {
            // 必须归还：WritePixels 是同步拷贝，写完这块内存就没人用了。
            // 漏了这一句等于每帧丢一个 11MB 的大对象（2560×1072×4），
            // LOH 每秒被灌进 600MB 垃圾，GC2 每 5 秒跑 100 次——
            // 表现就是开播前半分钟帧率一路爬坡、时不时整屏卡一下、CPU 空转发烫。
            if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
        }

        // 一次刷新周期只画一帧：剩下的交给下一个 Rendering tick，UI 线程不会被画面独占，
        // 鼠标/键盘事件照常插进来。
    }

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
        }
        catch (Exception ex)
        {
            _rawMouseReady = false;
            System.Diagnostics.Debug.WriteLine("Raw Input 注册失败：" + ex.Message);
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

        // 相对位移累加：取整误差留到下一拍（_rawDx 是 double，不丢物理距离）
        _rawDx += raw.mouse.lLastX * _rawSensitivity;
        _rawDy += raw.mouse.lLastY * _rawSensitivity;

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

    /// <summary>Raw Input 注册不上时的退路：还是用指针位置差分，精度差但不至于不能动。</summary>
    private void OnStageMouseMoveFallback(Point position)
    {
        double dx = position.X - _lastMousePoint.X;
        double dy = position.Y - _lastMousePoint.Y;
        _lastMousePoint = position;

        if (Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01) return;

        _rawDx += dx;
        _rawDy += dy;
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
                // 一个舞台像素对应多少原生像素：这样"手上划过一个屏幕宽"就是"光标走过一个屏幕宽"，
                // 不这么换算的话 2560 宽的远端会比 1440 宽的窗口快 1.7 倍，甩起来完全控不住
                double f = NativePerStagePixel() * _rawSensitivity;

                int dx = (int)Math.Round(_rawDx * f);
                int dy = (int)Math.Round(_rawDy * f);

                // 取整余数退回累加器（换算成原始计数），长距离甩动不会累积偏差
                _rawDx -= f == 0 ? 0 : dx / f;
                _rawDy -= f == 0 ? 0 : dy / f;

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
        if (!TryMapPoint(e.GetPosition(_stage), out int rx, out int ry))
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

        if (!TryMapPoint(e.GetPosition(_stage), out int rx, out int ry, clamp: wasDown)) return;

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
        if (!TryMapPoint(e.GetPosition(_stage), out int rx, out int ry)) return;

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

        double scale = Math.Min(viewWidth / _videoWidth, viewHeight / _videoHeight);
        double drawWidth = _videoWidth * scale;
        double drawHeight = _videoHeight * scale;
        double offsetX = (viewWidth - drawWidth) / 2.0;
        double offsetY = (viewHeight - drawHeight) / 2.0;

        double x = (point.X - offsetX) / scale;
        double y = (point.Y - offsetY) / scale;

        if (x < 0 || y < 0 || x >= _videoWidth || y >= _videoHeight)
        {
            if (!clamp) return false;

            // 拖拽中越界：夹到画面边缘，别让远端光标停住
            x = Math.Clamp(x, 0, _videoWidth - 1);
            y = Math.Clamp(y, 0, _videoHeight - 1);
        }

        // 统一发"画面流坐标"：被控端知道自己的流尺寸和显示器尺寸，换算只做一次、且永远是最新的。
        // 以前在这里按 _nativeWidth 换算再让被控端直接用，一旦远端改了分辨率（_nativeWidth 还没刷新）
        // 点击就整体偏移——用户看到的"程序里点不动"。
        remoteX = Math.Clamp((int)x, 0, Math.Max(0, _videoWidth - 1));
        remoteY = Math.Clamp((int)y, 0, Math.Max(0, _videoHeight - 1));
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

    // ─────────────────────── 低级键盘钩子（真正决定"有没有反应"的一段） ───────────────────────

    /// <summary>
    /// 之前只用 WPF 的 PreviewKeyDown 转发按键，只要命中下面任一情况就整条链路静默失效：
    /// ① 窗口不是前台（切了一下别的窗口再点画面）；② 键盘焦点落在本机 TextBox 上（连上后先点地址栏/连接码）；
    /// ③ 本机开着中文输入法，按键被 IME 变成 VK_PROCESSKEY(0xE5)，MapVirtualKey 映射不出扫描码；
    /// ④ 按键被 WPF 的路由事件在某个子控件里 Mark handled。
    /// 现在改成装 WH_KEYBOARD_LL：拿到的是物理键的 vkCode/scanCode，完全绕开焦点与输入法，
    /// 只要「本窗口是前台 + 不在本机输入框里打字」就转发给被控端。
    /// </summary>
    private void InstallKeyboardHook()
    {
        try
        {
            _myHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (_kbHook != IntPtr.Zero) return;

            _kbProc = KeyboardHookProc;
            _kbHook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, _kbProc, GetModuleHandle(null), 0);
            KbTrace($"install hook={_kbHook} err={Marshal.GetLastWin32Error()} hwnd={_myHwnd.ToInt64()} pid={Environment.ProcessId}");
            if (_kbHook == IntPtr.Zero)
                System.Diagnostics.Debug.WriteLine($"键盘钩子安装失败：{Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("键盘钩子安装异常：" + ex.Message);
        }
    }

    private void UninstallKeyboardHook()
    {
        try
        {
            if (_kbHook != IntPtr.Zero) UnhookWindowsHookEx(_kbHook);
        }
        catch { /* 退出路径，忽略 */ }
        finally
        {
            _kbHook = IntPtr.Zero;
            _kbProc = null;
        }
    }

    private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        KbTrace($"hit nCode={nCode} msg=0x{(long)wParam:X4}");
        if (nCode < 0) return CallNextHookEx(_kbHook, nCode, wParam, lParam);

        int msg = unchecked((int)(long)wParam);
        if (msg is not (0x0100 or 0x0101 or 0x0104 or 0x0105))
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);

        KBDLLHOOKSTRUCT info;
        try { info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam); }
        catch { return CallNextHookEx(_kbHook, nCode, wParam, lParam); }

        _kbSeen++;

        // 只在本窗口前台时接管，别影响用户在本机别的程序里打字
        if (_myHwnd == IntPtr.Zero || GetForegroundWindow() != _myHwnd)
        {
            _kbLastState = $"后台({_myHwnd.ToInt64()},{GetForegroundWindow().ToInt64()})";
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        if (_session is not { IsConnected: true } || _inputReleased)
        {
            _kbLastState = _inputReleased ? "已释放" : "未连接";
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        // 本机正在地址栏/连接码/文本直送框里打字：放行给本机
        if (Keyboard.FocusedElement is TextBox or PasswordBox or ComboBox)
        {
            _kbLastState = "本机输入";
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        uint vk = info.vkCode & 0xFF;
        bool down = msg is 0x0100 or 0x0104;

        // 修饰键状态自己记：安全快捷键在本机判定，不能再依赖 RegisterHotKey（键被拦下后系统热键不会触发）
        if (vk == 0x11) _hkCtrl = down;
        else if (vk == 0x10) _hkShift = down;
        else if (vk == 0x12) _hkAlt = down;

        // 中文输入法的合成键（VK_PROCESSKEY）拿不到真实键，交给本机的输入法，别乱映射
        if (vk is 0xE5 or 0xFF or 0x00)
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);

        // 本机自己的按键：F11 全屏、全屏下 Esc 退出、安全快捷键。都不往远端发，也不让本机再处理
        if (vk == 0x7A)
        {
            if (down) ToggleFullscreen();
            _kbLastState = "本机全屏";
            return (IntPtr)1;
        }

        if (vk == 0x1B && _fullscreen)
        {
            if (down) ToggleFullscreen();
            _kbLastState = "退出全屏";
            return (IntPtr)1;
        }

        if (down && MatchesPanicHotkey(vk))
        {
            _kbLastState = "安全快捷键";
            ToggleInputRelease();
            return (IntPtr)1;
        }

        int scanCode = (int)(info.scanCode & 0xFF);
        bool extended = (info.flags & 0x01) != 0;

        // 极少数按键（含合成的 keybd_event）扫不到扫描码，用 vk 反查一次兜底
        if (scanCode == 0)
        {
            uint mapped = MapVirtualKeyW(vk, 0);
            scanCode = (int)(mapped & 0xFF);
            if (((mapped >> 8) & 0xFF) == 0xE0) extended = true;
        }

        if (scanCode == 0)
        {
            _kbLastState = $"无扫描码 {vk:X2}";
            return CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        _session.SendKey(new KeyEvent { Down = down, ScanCode = scanCode, Extended = extended });
        _kbForwarded++;
        _kbLastState = down ? $"转发 {vk:X2}" : "转发";

        // 记下"远端此刻按着哪些键"。窗口一切走、或者会话一断，就照这个表逐个补 key-up，
        // 否则远端会留着一个幽灵 Alt/Ctrl/Space（用户看到的是"没按却一直长按"）。
        if (down) _fwdKeys[KeyIdOf(scanCode, extended)] = (scanCode, extended);
        else _fwdKeys.Remove(KeyIdOf(scanCode, extended));

        // 全部吞掉：本机不再看到这些键。
        // 少了这一步，Ctrl+Esc / Win+X / Alt+Tab 之类会被本机系统接走（开始菜单、任务视图抢前台），
        // 后面再打字就全进本机了 —— 这正是"点了画面打字没反应"的另一半原因。
        return (IntPtr)1;
    }

    /// <summary>当前按下的修饰键是否正好等于安全快捷键预设。</summary>
    private bool MatchesPanicHotkey(uint vk)
    {
        if (_panicSwitch.IsChecked != true) return false;
        if (_hotkeyIndex < 0 || _hotkeyIndex >= HotkeyPresets.Length) return false;

        var preset = HotkeyPresets[_hotkeyIndex];
        if (vk != preset.VirtualKey) return false;

        bool needAlt = (preset.Modifiers & 0x1) != 0;
        bool needCtrl = (preset.Modifiers & 0x2) != 0;
        bool needShift = (preset.Modifiers & 0x4) != 0;

        return needCtrl == _hkCtrl && needAlt == _hkAlt && needShift == _hkShift;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _fullscreen)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        // 钩子在工作时按键已经由钩子转发，这里再发一次就是双发（远端会看到重复字符）
        if (_kbHook != IntPtr.Zero) return;

        if (!RemoteKeyboardActive()) return;

        var mapped = MapKey(e, down: true);
        if (mapped.HasValue)
        {
            _session?.SendKey(mapped.Value);
            e.Handled = true;
        }
    }

    private void OnWindowKeyUp(object sender, KeyEventArgs e)
    {
        if (_kbHook != IntPtr.Zero) return;
        if (!RemoteKeyboardActive()) return;

        var mapped = MapKey(e, down: false);
        if (mapped.HasValue)
        {
            _session?.SendKey(mapped.Value);
            e.Handled = true;
        }
    }

    // ─────────────────────── 剪贴板通路（保留给快捷键用） ───────────────────────

    private void SendScan(int scanCode, bool extended, bool down)
        => _session?.SendKey(new KeyEvent { Down = down, ScanCode = scanCode, Extended = extended });

    /// <summary>
    /// 把一段文本送到远端光标处：先经 Clipboard 消息写进远端剪贴板，再发一次远端 Ctrl+V。
    /// 侧栏的「文本直送」卡片已按用户要求移除，这个方法留给"粘贴剪贴板到远端"这类入口复用。
    /// </summary>
    private async void SendTextToRemote(string text)
    {
        var session = _session;
        if (session is not { IsConnected: true })
        {
            ShowToast("还没连上被控端");
            return;
        }

        if (string.IsNullOrEmpty(text)) return;

        _lastClipboard = text;                 // 别让本机剪贴板轮询把这句又发一遍
        session.SendClipboard(text);

        // 本机剪贴板也放同一份：否则 700ms 后的轮询会把本机旧剪贴板推过去、覆盖掉远端那份
        try { Clipboard.SetText(text); } catch { /* 剪贴板被占用就算了 */ }

        await Task.Delay(180);                 // 等被控端把手写进剪贴板

        SendScan(0x1D, false, true);           // Ctrl ↓
        SendScan(0x2F, false, true);           // V ↓
        SendScan(0x2F, false, false);          // V ↑
        SendScan(0x1D, false, false);          // Ctrl ↑

        ShowToast($"已把 {text.Length} 个字符粘贴到远端");
    }

    private static KeyEvent? MapKey(KeyEventArgs e, bool down)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.None or Key.DeadCharProcessed) return null;

        int virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey == 0) return null;

        uint scan = MapVirtualKeyW((uint)virtualKey, 4);
        int scanCode = (int)(scan & 0xFF);
        bool extended = ((scan >> 8) & 0xFF) == 0xE0;

        if (scanCode == 0)
        {
            scan = MapVirtualKeyW((uint)virtualKey, 0);
            scanCode = (int)(scan & 0xFF);
            if (scanCode == 0) return null;
        }

        return new KeyEvent { Down = down, ScanCode = scanCode, Extended = extended };
    }

    private static RButton ToRemoteButton(WpfMouseButton button)
    {
        return button switch
        {
            WpfMouseButton.Left => RButton.Left,
            WpfMouseButton.Right => RButton.Right,
            WpfMouseButton.Middle => RButton.Middle,
            WpfMouseButton.XButton1 => RButton.X1,
            WpfMouseButton.XButton2 => RButton.X2,
            _ => RButton.None,
        };
    }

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

        // 换输出尺寸会让被控端重建编码器、补一帧关键帧，这一瞬间的堆积不该算进自适应判定，
        // 否则会因为一次换挡把帧率一路降到 30 帧不回来。
        _pressure = 0;
        _currentFps = _targetFps;
        _session?.SendQuality(_targetFps, 0, forceKeyframe: true, trueColor: EffectiveTrueColor());

        // 关键（P1-E）：三条路径必须真的落到被控端，而不是只在本机缩放。
        // 以前"跟随被控端 ↔ 跟随当前显示屏"之间来回切根本不发指令，于是选了「跟随当前显示屏（3440×1440）」
        // 被控端什么也没发生——既没建超级屏、也没断物理屏，用户看到的只是画面被缩了一下。
        // 现在：
        //   跟随被控端（W×H）      → 发 0×0，退出超级屏、物理屏接回；
        //   跟随当前显示屏（W×H）   → 发本机屏尺寸，让被控端按这个尺寸建超级屏（可大于被控端原生）；
        //   其他分辨率（W×H）       → 发档位表里的尺寸。
        _prevOutputMode = mode;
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
    private void SendDisplayMode(int width, int height, byte follow = 0)
    {
        _lastDisplayModeTicks = Environment.TickCount64;
        _pipelineSlowTicks = 0;
        _session?.SendDisplayMode(width, height, follow);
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
            var (encW, encH, _, _) = ResolveVideoSize();
            tail = $" · 编码 {encW} × {encH}";
        }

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
        if (_fpsBox.SelectedItem is not ComboBoxItem item) return;
        if (!int.TryParse(item.Content?.ToString(), out int fps)) return;

        _targetFps = fps;
        _currentFps = fps;
        _session?.SendQuality(fps, 0, forceKeyframe: true);

        // 换帧率会改变"每帧能画多大"的预算（见 ResolveVideoSize），尺寸得跟着重算：
        // 60 → 120 要把画面收到预算内，120 → 60 再放回去。不重算的话，
        // 120 档会一直用 60 档的大尺寸，然后掉帧撕裂。
        ApplyVideoSize(true);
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
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
        }
        else
        {
            _fullscreen = false;
            WindowState = WindowState.Normal;
            ResizeMode = ResizeMode.CanResize;
            _topBar.Visibility = Visibility.Visible;
            _statusBar.Visibility = Visibility.Visible;
            _sidebar.Visibility = _sidebarVisible ? Visibility.Visible : Visibility.Collapsed;
            _stageBorder.Margin = new Thickness(12);
        }

    }

    // ─────────────────────────── 系统控制 ───────────────────────────

    private void ApplyRelativeMouse()
    {
        _relativeMouse = _relativeSwitch.IsChecked == true;

        _rawDx = 0;
        _rawDy = 0;
        _movePending = false;

        // 本地指针只在"光标由我们画"时藏起来，而且只作用于舞台，不再全局 ShowCursor(false)：
        // 全局隐藏会让鼠标一进窗口就消失，连点侧栏都找不到指针。
        bool ownsCursor = _relativeMouse && _selfDrawnCursor;
        _stage.Cursor = ownsCursor ? Cursors.None : Cursors.Arrow;

        if (_relativeMouse)
        {
            _stage.CaptureMouse();
            _lastMousePoint = new Point(_stage.ActualWidth / 2, _stage.ActualHeight / 2);
            if (ownsCursor) RecenterLocalCursor();
        }
        else
        {
            _stage.ReleaseMouseCapture();
            // 绝对模式：落点由本地指针决定，本地指针自己就是最准的指示器，不再叠自绘
            _remoteCursor.Visibility = Visibility.Collapsed;
        }

        string hint = !_relativeMouse
            ? "已恢复绝对鼠标"
            : _selfDrawnCursor
                ? "相对鼠标：原始计数 + 光标自绘"
                : "相对鼠标已开启（被控端还是旧版，光标跟随画面帧）";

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
        _session.SendControl(on ? ControlAction.MuteOn : ControlAction.MuteOff);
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

        // 系统缩放的回执：把回执里描述的结果播报出来（用户要知道"要不要重新登录才生效"）
        if (ack.Action == ControlAction.DisplayScale)
        {
            Log.Info($"系统缩放回执：{ack.Detail}");
            ShowToast(ack.Ok ? ack.Detail : $"失败：{ack.Detail}");
            return;
        }

        // 「关闭屏幕」成功：开关要落在"开"，否则界面和真实状态打架（用户会以为没生效）
        if (ack.Action == ControlAction.MonitorOff && ack.Ok)
        {
            Log.Info($"关闭屏幕回执：{ack.Detail}");
            _syncingDisplayOff = true;
            if (_displayOffSwitch.IsChecked != true) _displayOffSwitch.IsChecked = true;
            _syncingDisplayOff = false;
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

    // ─────────────────────────── 自适应画质 ───────────────────────────

    /// <summary>
    /// 画面断流看门狗。会话连着、但一帧都不来，就是用户看到的"指令到得很快、回显半天不出来"。
    /// 分两级自愈：先让被控端重建视频管线（2.5 秒），还不行就整条连接重来（7 秒）。
    /// </summary>
    private void VideoStallTick()
    {
        var session = _session;
        if (session is not { IsConnected: true }) return;
        if (_inputReleased) return;   // 用户自己按了安全键把画面停了

        long last = Interlocked.Read(ref _lastVideoTicks);
        if (last == 0) return;        // 还没收到过第一帧，交给握手的 timeout 处理

        long idleMs = Environment.TickCount64 - last;

        // 关键区分：画面静止 ≠ 断流。
        // 息屏、停在壁纸、桌面没动，这些情况下编码器做差分去重，本来就不发帧；
        // 只要被控端还在回 Stats/心跳，链路就是好的，这时去"重建管线/整条重连"
        // 反而是自己把好好的连接掐断——表现就是"一点息屏就掉线"。
        long linkIdleMs = session.LastServerTicks == 0
            ? idleMs
            : Environment.TickCount64 - session.LastServerTicks;

        if (linkIdleMs < 4000)
        {
            // 链路活着，只是这一帧没变化：不重建、不重连。
            if (idleMs >= 5000 && _stallStage != 0)
            {
                Log.Info($"画面静止 {idleMs} ms（被控端仍在回包），按静止处理，不重建");
            }

            // P0-C 本机这半边：链路活着但画面超过 2.5s 一帧都没动，
            // 先只动本机（丢积压 + 重开解码器），绝不碰被控端的编码器、不断连接——
            // 用户看到的"有连接、点击有效、就是画面不动"，十次里有九次是本机解码端卡住了。
            if (idleMs >= 2500 && Environment.TickCount64 - _lastLocalHealTicks > 10_000)
            {
                _lastLocalHealTicks = Environment.TickCount64;
                bool healed = _pipeline?.RestartDecoder() == true;
                if (healed)
                {
                    session.FlushVideoQueue();
                    session.RequestKeyframe();
                    Log.Warn($"[视频自愈] 本机：{idleMs}ms 无新帧（链路仍在线），已丢弃积压并重开解码器");
                }
            }

            _stallStage = 0;
            return;
        }

        // 弹 UAC 时被控端要切换桌面、重建抓屏和编码，画面会停两三秒，这是正常过渡；
        // 这期间它也顾不上回包，所以门槛放宽到 3 秒，不要在它正忙着恢复的时候再去添乱。
        if (idleMs < 3000)
        {
            _stallStage = 0;
            return;
        }

        if (_stallStage == 0)
        {
            _stallStage = 1;
            Log.Warn($"画面已 {idleMs} ms 没有新帧，让被控端重建视频管线");
            session.SendControl(ControlAction.RestartVideo);

            // 断流最常见的原因不是我们这边坏了：被控端弹了 UAC 授权框（Windows 安全桌面）、
            // 锁屏、或者有人在那台电脑前切了用户。UAC 授权框现在可以直接远程点，
            // 要说的是"画面在恢复"，而不是"远程操作无效"。
            ShowToast(idleMs > 9000
                ? "被控端画面中断：可能锁屏或切换了用户，正在尝试恢复画面"
                : "被控端切换了桌面（UAC 授权框或锁屏），画面正在恢复；UAC 授权框可以直接远程点击");
            return;
        }

        if (_stallStage == 1 && idleMs > 12000)
        {
            _stallStage = 2;
            Log.Warn($"重建后仍然 {idleMs} ms 无帧，整条连接重来");

            string host = _connectedHost;
            int port = _connectedPort;
            string token = _connectedToken;
            string device = _connectedDeviceId;
            string name = _connectedName;
            int fps = _targetFps;

            Disconnect("画面中断，正在重连");
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _connecting = false;
                ConnectTo(host, port, token, fps, device, name);
            }));
        }
    }

    private void AdaptiveTick()
    {
        // 真彩 4:4:4 的延迟看门狗（先于自动画质判断，且不受"自动画质"开关影响）：
        // 色度不抽样要付编码吞吐的代价，部分显卡上只能到 ~30fps，ffmpeg 管道会越积越多帧，
        // "画面"延迟一路涨到秒级。连续 3 次超过 300ms 就自己把开关收回去，不给用户留一个卡死的开关。
        var trueColorSession = _session;
        // 画面完全静止时（UAC 框、锁屏、菜单不动）被控端根本不产新帧，
        // 最后一帧的时间戳永远是"很久以前"，实测延迟就被算成 1 秒甚至更多。
        // 这不是积压、也不是管线坏了——重建只会白白黑一下，还把键鼠弄断。
        long lastFrameAgo = Environment.TickCount64 - Interlocked.Read(ref _frameArriveTicks);
        int liveLatency = lastFrameAgo > 400 ? -1 : _videoLatencyMs;

        if (_trueColor && trueColorSession is { IsConnected: true })
        {
            if (liveLatency > 300) _trueColorSlowTicks++;
            else _trueColorSlowTicks = 0;

            if (_trueColorSlowTicks >= 3)
            {
                _trueColorSlowTicks = 0;
                _trueColor = false;
                _trueColorSwitch.IsChecked = false;
                _settings.TrueColor = false;
                DeviceStore.Save(_settings);
                trueColorSession.SendQuality(_targetFps, 0, forceKeyframe: true, trueColor: false);
                ShowToast("真彩 4:4:4 延迟超过 300ms，已自动关掉（这台被控端编码器跑不动 4:4:4）");
                UpdateStats();
            }
        }

        // 管线自愈：换分辨率 / 切显示器之后，被控端偶发"编码器假活"——进程在、
        // 也吐帧，但只有 ~11fps、画面延迟固定在 1~2 秒。补关键帧救不回来，
        // 必须让被控端把整条管线重建一次。
        //
        // 阈值取 500ms 而不是 1200ms：实测这种假活经常停在 900~1100ms 正好卡在
        // 老阈值下面，用户看到的就是"改完分辨率画面慢半拍、怎么等都不好"。
        // 正常局域网的画面延迟是 15~90ms，500ms 已经明显异常，不会误判。
        if (trueColorSession is { IsConnected: true } healSession)
        {
            // 延迟是不是在"越堆越多"，要看它比近期最低点高了多少。
            // 只看绝对值会误判：这条管线如果本来节奏就是 1 秒，那数字一直是一秒，
            // 重建一次治不好，却每 12 秒把画面打断两次——用户看到的断链就是这么来的。
            int latencyNow = liveLatency;
            if (latencyNow > 0 && (_videoLatencyFloorMs <= 0 || latencyNow < _videoLatencyFloorMs))
            {
                _videoLatencyFloorMs = latencyNow;
            }

            bool justChangedMode = Environment.TickCount64 - _lastDisplayModeTicks < 10_000;
            bool backlog = latencyNow > 500 && _videoLatencyFloorMs > 0
                           && latencyNow - _videoLatencyFloorMs > 350;
            if (backlog && !justChangedMode) _pipelineSlowTicks++;
            else _pipelineSlowTicks = 0;

            // 切完分辨率 10 秒内先不动手（被控端自己要 2.5 秒重建），
            // 但只要过了这段时间还是慢，就立刻救一次；12 秒内最多救一次。
            if (_pipelineSlowTicks >= 3 && Environment.TickCount64 - _lastPipelineHealTicks > 12_000)
            {
                _pipelineSlowTicks = 0;
                _lastPipelineHealTicks = Environment.TickCount64;
                Log.Warn($"画面延迟积压（{_videoLatencyMs}ms，基线 {_videoLatencyFloorMs}ms），本地丢弃积压帧并重开解码器");
                // 先在本机把积压扔掉：重开解码器 + 只要关键帧。
                // 不动被控端编码器、不断连接、不碰注入器——原来那条"让被控端重建"的路
                // 会把画面断一下，键鼠跟着失灵，用户看到的就是"断链"。
                if (_pipeline != null && _pipeline.RestartDecoder())
                {
                    healSession.FlushVideoQueue();
                    healSession.RequestKeyframe();
                }
                else
                {
                    healSession.SendControl(ControlAction.RestartVideo);
                }
            }
        }

        var session = _session;
        if (session is not { IsConnected: true }) return;
        // 诊断开关：LR_NOADAPT=1 时冻结自适应，用来单独量"解码端到底能跑多少帧"。
        if (Environment.GetEnvironmentVariable("LR_NOADAPT") == "1") return;
        if (_autoQualitySwitch.IsChecked != true) return;
        if (Environment.TickCount64 - _lastQualityChange < 6000) return;

        long latency = session.LatencyMs;
        if (latency < 0) return;

        // 判定依据只看"链路"：RTT + 采集→到达（网络侧）。绝不再用"采集→上屏"——
        // 那是本机解码+上屏的耗时，跟链路带宽没关系。用它降帧会走进死循环：
        // 本机慢 → 降帧 → 每帧排队更久 → 看到更慢 → 接着降到 30 帧（实测就是这么掉到 30 的）。
        // 本机慢只有一种正确解法：丢掉旧帧、只画最新（见 VideoPipeline / ClientSession 的迟到帧丢弃）。
        int netLatency = _netLatencyMs;
        bool netKnown = netLatency >= 0;

        if ((netKnown && netLatency > 150) || latency > 200) _pressure = Math.Min(6, _pressure + 2);
        else if ((netKnown && netLatency > 80) || latency > 100) _pressure = Math.Min(6, _pressure + 1);
        else if ((!netKnown || netLatency < 40) && latency < 50) _pressure = Math.Max(-6, _pressure - 1);
        else _pressure = 0;

        if (_pressure >= 3)
        {
            int next = NextLowerFps(_currentFps);
            if (next != _currentFps)
            {
                _currentFps = next;
                _lastQualityChange = Environment.TickCount64;
                _pressure = 0;
                session.SendQuality(next, 0, trueColor: EffectiveTrueColor());
                ShowToast($"链路延迟 {latency} ms / 网络 {netLatency} ms，帧率降到 {next} fps");
            }
        }
        else if (_pressure <= -3)
        {
            int next = NextHigherFps(_currentFps);
            if (next != _currentFps && next <= _targetFps)
            {
                _currentFps = next;
                _lastQualityChange = Environment.TickCount64;
                _pressure = 0;
                session.SendQuality(next, 0, trueColor: EffectiveTrueColor());
                ShowToast($"链路通畅，帧率回到 {next} fps");
            }
        }
        // 兜底自愈：被控端因为历史原因停在低帧率时，只要链路一直干净就自己爬回目标帧率。
        // 没有这条，"降到 30 帧"之后只有重连才回得来。
        else if (_currentFps < _targetFps && _pressure <= 0 &&
                 Environment.TickCount64 - _lastQualityChange > 15_000)
        {
            int next = NextHigherFps(_currentFps);
            if (next != _currentFps && next <= _targetFps)
            {
                _currentFps = next;
                _lastQualityChange = Environment.TickCount64;
                session.SendQuality(next, 0, trueColor: EffectiveTrueColor());
                Log.Info($"链路持续通畅满 15 秒，帧率自行回到 {next} fps");
            }
        }
    }

    private static int NextLowerFps(int current) => LanRemote.Shared.Video.QualityLadder.NextLower(current);

    private static int NextHigherFps(int current) => LanRemote.Shared.Video.QualityLadder.NextHigher(current);

    // ─────────────────────────── 文件传输 ───────────────────────────

    private static string GetDownloadDir()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LanRemote");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private void NavigateTo(string path)
    {
        if (_fileClient == null) return;
        _pathBox.Text = path;
        _fileList.Items.Clear();
        _fileList.Items.Add("读取中…");
        _fileClient.RequestList(path);
    }

    private void NavigateUp()
    {
        string path = _pathBox.Text.Trim();
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            var parent = Directory.GetParent(path);
            NavigateTo(parent?.FullName ?? string.Empty);
        }
        catch
        {
            NavigateTo(string.Empty);
        }
    }

    private void ApplyListing(string path, List<FileEntry> entries)
    {
        _fileEntries = entries;
        _pathBox.Text = path;
        _fileList.Items.Clear();

        if (!string.IsNullOrEmpty(path))
        {
            _fileList.Items.Add(".. 返回上级");
        }

        foreach (var entry in entries)
        {
            string prefix = entry.IsDirectory ? "📁 " : "📄 ";
            string size = entry.IsDirectory ? string.Empty : $"    {FileXfer.FormatSize(entry.Size)}";
            _fileList.Items.Add($"{prefix}{entry.Name}{size}");
        }

        if (entries.Count == 0 && string.IsNullOrEmpty(path))
        {
            _fileList.Items.Add("（没有可访问的驱动器）");
        }

        int dirs = entries.Count(e => e.IsDirectory);
        _transferHint.Text = $"{dirs} 个文件夹 · {entries.Count - dirs} 个文件";
    }

    private void OpenSelected()
    {
        int index = _fileList.SelectedIndex;
        if (index < 0) return;

        if (!string.IsNullOrEmpty(_pathBox.Text))
        {
            if (index == 0)
            {
                NavigateUp();
                return;
            }
            index--;
        }

        if (index < 0 || index >= _fileEntries.Count) return;

        var entry = _fileEntries[index];
        if (entry.IsDirectory)
        {
            string basePath = _pathBox.Text.Trim();
            string combined = basePath.Length > 0 && basePath.EndsWith("\\")
                ? basePath + entry.Name
                : Path.Combine(basePath.Length > 0 ? basePath : "\\", entry.Name);
            NavigateTo(combined);
            return;
        }

        DownloadSelected();
    }

    private void DownloadSelected()
    {
        int index = _fileList.SelectedIndex;
        if (index < 0 || _fileClient == null)
        {
            ShowToast("先选中一个文件");
            return;
        }

        if (!string.IsNullOrEmpty(_pathBox.Text))
        {
            if (index == 0) return;
            index--;
        }

        if (index < 0 || index >= _fileEntries.Count) return;

        var entry = _fileEntries[index];
        if (entry.IsDirectory)
        {
            ShowToast("目录不支持直接下载，请进入后选文件");
            return;
        }

        string basePath = _pathBox.Text.Trim();
        string full = basePath.Length > 0 && basePath.EndsWith("\\")
            ? basePath + entry.Name
            : Path.Combine(basePath.Length > 0 ? basePath : "\\", entry.Name);

        _fileClient.Download(full);
        EnsureTransferVisible();
        ShowToast($"开始下载 {entry.Name}");
    }

    private void PickAndUpload()
    {
        if (_fileClient == null)
        {
            ShowToast("未连接");
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要上传到被控端的文件",
            Filter = "所有文件|*.*",
            Multiselect = true,
        };

        if (dialog.ShowDialog(this) != true) return;

        foreach (string file in dialog.FileNames)
        {
            _fileClient.Upload(file);
        }

        EnsureTransferVisible();
        ShowToast($"已加入 {dialog.FileNames.Length} 个上传任务");
    }

    private void ApplyTransferProgress(TransferProgress progress)
    {
        string arrow = progress.Direction == FileDirection.Upload ? "↑" : "↓";
        string text;

        if (progress.Finished)
        {
            text = progress.Failed
                ? $"{arrow} {progress.Name}  失败：{progress.Message}"
                : $"{arrow} {progress.Name}  完成（{FileXfer.FormatSize(progress.Done)}）";
        }
        else
        {
            text = $"{arrow} {progress.Name}  {progress.Percent:F0}%  " +
                   $"{FileXfer.FormatSize(progress.Done)} / {FileXfer.FormatSize(progress.Total)}";
        }

        if (progress.Id > 0)
        {
            for (int i = 0; i < _transfers.Count; i++)
            {
                if (_transfers[i].StartsWith($"#{progress.Id} ")) 
                {
                    _transfers[i] = $"#{progress.Id} {text}";
                    _transferList.Items[i] = _transfers[i];
                    return;
                }
            }

            _transfers.Add($"#{progress.Id} {text}");
            _transferList.Items.Add(_transfers[^1]);
        }
        else
        {
            _transfers.Add(text);
            _transferList.Items.Add(text);
        }

        _transferList.ScrollIntoView(_transferList.Items[^1]);
    }

    // ─────────────────────────── 状态 / 剪贴板 ───────────────────────────

    private void SetStatus(string text, string color)
    {
        _statusText.Text = text;
        _statusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        _statusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    }

    private void ShowToast(string message)
    {
        _toastText.Text = message;
        _toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    /// <summary>连接按钮和画面边框跟着连接状态换肤：连着是红色「断开」+ 亮边框，断了回到蓝色「连接」。</summary>
    private void SetConnectAppearance(bool connected)
    {
        _connectButton.Content = connected ? "断开" : "连接";
        if (_root.TryFindResource(connected ? "Danger" : "Primary") is Style style)
        {
            _connectButton.Style = style;
        }

        _stageBorder.BorderBrush = connected
            ? new SolidColorBrush(Color.FromRgb(36, 56, 88))
            : (Brush)(_root.TryFindResource("StrokeBrush") ?? Brushes.Transparent);

        // 连上就把「高级」收回去：地址、端口、连接码不该长期摆在别人眼皮底下
        if (connected && _advancedBar.Visibility == Visibility.Visible)
        {
            _advancedBar.Visibility = Visibility.Collapsed;
            _advancedButton.Content = "高级";
        }

        // 显示器 / 控制中心只在连着的时候才有意义
        Find<StackPanel>("MonitorGroup").Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        _controlCenterButton.IsEnabled = connected;

        RefreshTargetPill();
    }

    private void ToggleAdvancedBar()
    {
        bool show = _advancedBar.Visibility != Visibility.Visible;
        _advancedBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _advancedButton.Content = show ? "收起" : "高级";

        // 展开时把连接码点到最前面，但别把光标塞进输入框（避免误改已完成的一次授权）
        if (show) _advancedBar.BringIntoView();
    }

    /// <summary>
    /// 顶栏只交代"连的是哪台、什么状态"。IP、端口、连接码一个字都不写在界面上——
    /// 同屋的人、路过的人、录屏截图都不会顺手把连接串带走。
    /// </summary>
    private void RefreshTargetPill()
    {
        if (_session is { IsConnected: true })
        {
            _targetName.Text = string.IsNullOrWhiteSpace(_connectedName) ? "另一台电脑" : _connectedName;
            _targetState.Text = "已连接 · 局域网直连";
            _targetDot.Fill = new SolidColorBrush(Color.FromRgb(62, 213, 152));
            return;
        }

        var last = _settings.Recent.FirstOrDefault();
        if (last != null)
        {
            _targetName.Text = last.Title;
            _targetState.Text = "已配对 · 再点一下就进去";
            _targetDot.Fill = new SolidColorBrush(Color.FromRgb(94, 155, 255));
            return;
        }

        _targetName.Text = "还没连过电脑";
        _targetState.Text = "下面挑一台，或输入连接码";
        _targetDot.Fill = new SolidColorBrush(Color.FromRgb(90, 101, 119));
    }

    /// <summary>信息面板只在「连着 + 没停在设备页」时叠在画面上。</summary>
    private void UpdateOverlayVisibility()
    {
        bool show = _infoSwitch.IsChecked == true && _session is { IsConnected: true } && !_homeVisible;
        _infoOverlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 信息面板的位置（四角贴边）与透明度：从配置恢复 + 绑定交互。
    /// 位置不是"居中"——左右两档分别贴画面左右边，上下两档贴上下边，留 22px 边距。
    /// </summary>
    private void SetupInfoPanelOptions()
    {
        _ovCorner = _settings.InfoOverlayCorner switch
        {
            "RightTop" => InfoCorner.RightTop,
            "LeftBottom" => InfoCorner.LeftBottom,
            "RightBottom" => InfoCorner.RightBottom,
            _ => InfoCorner.LeftTop,
        };
        _ovOpacity = Math.Clamp(_settings.InfoOverlayOpacity, 0.35, 1.0);

        for (int i = 0; i < _ovPosButtons.Length; i++)
        {
            var index = i;
            var button = _ovPosButtons[i];
            button.Click += (_, _) =>
            {
                _ovCorner = (InfoCorner)index;
                ApplyInfoPlacement();
                SaveInfoPanelOptions();
            };
        }

        _infoOpacitySlider.Value = _ovOpacity * 100;
        _infoOpacitySlider.ValueChanged += (_, e) =>
        {
            _ovOpacity = Math.Clamp(e.NewValue / 100.0, 0.35, 1.0);
            ApplyInfoPlacement();
        };
        // 拖动结束再落盘，避免拖动过程中反复写文件
        _infoOpacitySlider.PreviewMouseLeftButtonUp += (_, _) => SaveInfoPanelOptions();

        // 填充条在模板里，模板应用后（Loaded）才拿得到
        _infoOpacitySlider.Loaded += (_, _) =>
        {
            _infoOpacityFill = _infoOpacitySlider.Template.FindName("FillBar", _infoOpacitySlider) as Border;
            UpdateInfoOpacityFill();
        };
        _infoOpacitySlider.SizeChanged += (_, _) => UpdateInfoOpacityFill();

        ApplyInfoPlacement();
    }

    private void ApplyInfoPlacement()
    {
        bool left = _ovCorner is InfoCorner.LeftTop or InfoCorner.LeftBottom;
        bool top = _ovCorner is InfoCorner.LeftTop or InfoCorner.RightTop;

        _infoOverlay.HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        _infoOverlay.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        const double edge = 22;
        _infoOverlay.Margin = new Thickness(left ? edge : 0, top ? edge : 0, left ? 0 : edge, top ? 0 : edge);
        _infoOverlay.Opacity = _ovOpacity;

        // 面板里的文字跟着位置走：贴左边就左对齐，贴右边就右对齐，不再居中
        _infoGrid.HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        for (int i = 0; i < _ovPosButtons.Length; i++)
        {
            _ovPosButtons[i].IsChecked = (InfoCorner)i == _ovCorner;
        }

        if (_infoOpacityText != null)
        {
            _infoOpacityText.Text = $"{(int)Math.Round(_ovOpacity * 100)}%";
        }

        UpdateInfoOpacityFill();
    }

    private void UpdateInfoOpacityFill()
    {
        if (_infoOpacityFill == null) return;

        double width = _infoOpacitySlider.ActualWidth;
        if (width <= 0) return;

        // 滑块行程扣掉拇指直径，填充条跟着拇指中心走
        double t = (_infoOpacitySlider.Value - _infoOpacitySlider.Minimum) /
                   Math.Max(1, _infoOpacitySlider.Maximum - _infoOpacitySlider.Minimum);
        _infoOpacityFill.Width = Math.Max(4, (width - 12) * t + 6);
    }

    private void SaveInfoPanelOptions()
    {
        _settings.InfoOverlayCorner = _ovCorner.ToString();
        _settings.InfoOverlayOpacity = _ovOpacity;
        DeviceStore.Save(_settings);
    }

    /// <summary>刷新画面上的叠层信息（Moonlight 那套：时长 / 协议 / 帧率 / 码率 / 延迟 / 帧耗时 / 丢包 / 分辨率）。</summary>
    private void UpdateOverlay(int rttMs, int videoLatency, int netLatency, int kbps, long presented, int resolutionP)
    {
        if (_infoOverlay.Visibility != Visibility.Visible) return;

        var elapsed = _connectedAtUtc == default ? TimeSpan.Zero : DateTime.UtcNow - _connectedAtUtc;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

        _ovTime.Text = $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
        _ovTransport.Text = "TCP LAN";
        _ovFps.Text = $"{presented} fps";
        _ovBitrate.Text = kbps >= 1000 ? $"{kbps:F0} Kbps" : $"{kbps:F1} Kbps";

        int net = netLatency >= 0 ? netLatency : rttMs;
        _ovLatency.Text = net >= 0 ? $"{net} ms" : "— ms";
        _ovFrame.Text = videoLatency >= 0 ? $"{videoLatency} ms" : "— ms";

        double loss = _inputEchoSeq > 0 ? _inputDropped * 100.0 / _inputEchoSeq : 0;
        _ovLoss.Text = $"{loss:F1}%";

        _ovResolution.Text = resolutionP > 0 ? $"{resolutionP}P" : "—";
        double ovMbPerMin = kbps / 8.0 / 1024.0 * 60.0;
        _ovTraffic.Text = ovMbPerMin < 0.1 ? "— MB/分" : $"{ovMbPerMin:F0} MB/分";
    }

    private void UpdateStats()
    {
        var session = _session;
        if (session is not { IsConnected: true }) return;

        // 帧率统计必须按"时间"算，不能按"被调用了几次"算。
        // 原来这里是 Exchange 清零再当成 fps 打印：UpdateStats 会被状态栏定时器（1s）、
        // 被控端的 Stats（1s）、以及十来个界面回调各调一次，窗口长短完全随机，
        // 于是同一个 60fps 的画面能在 25/47/60 之间乱跳——用户看到的"帧率显示不准"就是这个。
        // 现在计数器只增不清零，用单调时钟算真实速率，再做指数平滑（Moonlight/Parsec 也是这么显示的）。
        long frames = Interlocked.Read(ref _framesReceived);
        long presentedRaw = Interlocked.Read(ref _framesPresented);
        long renderTicksRaw = Interlocked.Read(ref _renderTicks);
        long packets = Interlocked.Read(ref _videoPackets);
        long nowTicks = Environment.TickCount64;
        double windowSec = (nowTicks - _statsBaseTicks) / 1000.0;
        double packetsDelta = packets - _statsBasePackets;
        if (windowSec >= 0.25)
        {
            double instRecv = (frames - _statsBaseFrames) / windowSec;
            double instShow = (presentedRaw - _statsBasePresented) / windowSec;
            double instTick = (renderTicksRaw - _statsBaseTicksCount) / windowSec;
            // 收包速率 = 窗口内包数差 ÷ 窗口秒数，与解码/显示帧率同口径（个/s）。
            double instPackets = packetsDelta / windowSec;

            _fpsRecv = _fpsRecv <= 0 ? instRecv : _fpsRecv * 0.65 + instRecv * 0.35;
            _fpsShow = _fpsShow <= 0 ? instShow : _fpsShow * 0.65 + instShow * 0.35;
            _tickRate = _tickRate <= 0 ? instTick : _tickRate * 0.65 + instTick * 0.35;
            _packetRate = _packetRate <= 0 ? instPackets : _packetRate * 0.65 + instPackets * 0.35;

            _statsBaseTicks = nowTicks;
            _statsBaseFrames = frames;
            _statsBasePresented = presentedRaw;
            _statsBaseTicksCount = renderTicksRaw;
            _statsBasePackets = packets;
        }

        long presented = (long)Math.Round(_fpsShow);
        int kbps = session.SampleBitrateKbps();
        long latency = session.LatencyMs;

        string resolution = $"{_nativeWidth}×{_nativeHeight}";
        if (_encodeWidth > 0 && _encodeWidth != _nativeWidth)
        {
            resolution += $" → {_encodeWidth}×{_encodeHeight}";
        }

        _resolutionText.Text = resolution;
        int videoLatency = Environment.TickCount64 - Interlocked.Read(ref _frameArriveTicks) > 400
            ? -1
            : _videoLatencyMs;

        // 每 5 秒落一条常规统计：帧率、写图耗时一次看全，省得来回猜是网络慢还是本机画不动
        if (Environment.TickCount64 - _lastStatsLog > 5000)
        {
            _lastStatsLog = Environment.TickCount64;
            // 收包与解码/显示同为速率口径（个/s）；被控采集/编码 μs 在不可测路径上为 0（见被控端心跳标注）。
            Log.Info($"画面统计：收包 {_packetRate:F0} 个/s，解码 {_fpsRecv:F1} fps，显示 {_fpsShow:F1} fps，节拍 {_tickRate:F0}/s，目标 {_targetFps} fps，" +
                     $"写图 {_renderCostMs} ms，上屏排队 {_paintWaitMs} ms，画面 {videoLatency} ms，RTT {latency} ms，" +
                     $"编码 {_encodeWidth}×{_encodeHeight}，被控采集 {_remoteCaptureUs} μs，被控编码 {_remoteEncodeUs} μs，在途 {_remoteQueued} 帧，" +
                     $"丢帧 {session.TakeDroppedOldest()}+{session.TakeDroppedResync()}(挤/等) 迟到 {_pipeline?.TakeDroppedLate() ?? 0}，" +
                     $"GC2 {GC.CollectionCount(2)} / 暂停 {GC.GetTotalPauseDuration().TotalMilliseconds:N0}ms");

            // 分段行单独一条：不改上面这条的字段顺序，run-bench 的既有正则不受影响。
            if (PerfTrace.Enabled)
            {
                var s5a = _perfS5a.TakeWindow();
                var s5b = _perfS5b.TakeWindow();
                var s3 = _pipeline?.PerfS3.TakeWindow() ?? default(PerfRing.Stat);
                var s4 = _pipeline?.PerfS4.TakeWindow() ?? default(PerfRing.Stat);
                Log.Info($"[分段] 端=控制端 窗口=5s " +
                         $"环路={s3.TextMs}ms 样本={s3.Count} 解码={s4.TextMs}ms 样本={s4.Count} " +
                         $"上屏排队={s5a.TextMs}ms 样本={s5a.Count} 写位图={s5b.TextMs}ms 样本={s5b.Count} " +
                         $"待绘={_pendingFrames.Count} 挤掉={_paintDropped}");
            }
        }
        int netLatency = _netLatencyMs;
        string latencyText = latency < 0 ? "RTT —" : $"RTT {latency} ms";
        if (videoLatency >= 0) latencyText += $" · 画面 {videoLatency} ms";

        int inputLatency = _inputLatencyMs;
        if (inputLatency >= 0)
        {
            latencyText += $" · 输入 {inputLatency} ms";
            if (_inputDropped > 0) latencyText += $"（丢 {_inputDropped}）";
        }

        _latencyText.Text = latencyText;

        // 画面慢的时候把三个环节分开记：传输+解码慢 = 问题在被控端或网络；
        // 上屏排队慢 = 问题在本机渲染。不分段就只能看到"1 秒"这一个数字，根本没法下手。
        if (videoLatency > 300 && Environment.TickCount64 - _lastLatencySplitLog > 5000)
        {
            _lastLatencySplitLog = Environment.TickCount64;
            Log.Warn($"画面分段：采集→收到 {netLatency} ms，采集→上屏 {videoLatency} ms，" +
                     $"上屏排队 {_paintWaitMs} ms，写图 {_renderCostMs} ms，RTT {(latency < 0 ? -1 : latency)} ms，" +
                     $"缓冲帧 {_session?.BufferedVideoFrames ?? -1}");
        }
        _latencyText.ToolTip = $"画面 {videoLatency} ms = 被控端采集到本机画出来。" +
                               $"其中 传输+解码 {netLatency} ms、上屏排队 {_paintWaitMs} ms。\n" +
                               $"输入 {inputLatency} ms = 本机按下到被控端注入完成的往返；峰值 {_inputLatencyPeakMs} ms，丢事件 {_inputDropped} 个。";
        _fpsText.Text = $"解码 {frames} · 显示 {presented} fps";
        _codecText.Text = CodecLabel();
        _codecText.ToolTip = string.IsNullOrEmpty(_agentEncoderDetail)
            ? "被控端还没汇报编码器"
            : $"被控端实际编码：{_agentEncoderDetail}";
        _bitrateText.Text = $"{kbps / 1000.0:F1} Mbps";

        // 网络占用：kbps → 每分钟多少 MB。用户问的是"这画质一分钟吃多少流量"，
        // 直接给 MB/分钟，比 Mbps 好懂（Mbps 还得自己乘 7.5）。
        double mbPerMin = kbps / 8.0 / 1024.0 * 60.0;
        _trafficText.Text = mbPerMin < 0.1 ? "—" : $"{mbPerMin:F0} MB/分钟";
        _trafficHint.Text = _nativeWidth > 0
            ? $"{_encodeWidth}×{_encodeHeight} · {_targetFps} fps · {CodecLabel()}" +
              (EffectiveTrueColor() ? " 4:4:4" : " 4:2:0") +
              "｜局域网内不计费，走公网/热点时按这个数估算"
            : "按当前画质与分辨率实测：一分钟大约吃掉多少流量";
        _keyText.Text = _kbHook == IntPtr.Zero
            ? "键盘 钩子未装载"
            : $"键盘 {_kbLastState}·{_kbSeen}→{_kbForwarded}";
        _keyText.ToolTip = _kbLastState == "本机输入"
            ? "当前焦点在本机输入框，按键不会发给远端（点一下画面即可接管）"
            : $"上一次按键状态：{_kbLastState}";

        int overlayHeight = _encodeHeight > 0 ? _encodeHeight : _nativeHeight;
        UpdateOverlay((int)latency, videoLatency, netLatency, kbps, presented, overlayHeight);

        _latencyText.Foreground = videoLatency > 220 || latency > 180
            ? new SolidColorBrush(Color.FromRgb(255, 93, 93))
            : videoLatency > 120 || latency > 100
                ? new SolidColorBrush(Color.FromRgb(240, 180, 41))
                : new SolidColorBrush(Color.FromRgb(183, 194, 212));

        _qualityText.Text = $"目标 {_targetFps} fps · 当前 {_currentFps} fps · " +
                            $"{(_autoQualitySwitch.IsChecked == true ? "自适应开启" : "自适应关闭")} · " +
                            $"{CodecLabel()}";
    }

    /// <summary>状态栏那半句"编码"：告诉用户这一刻到底走的是 H.265 / H.264 / RAW，以及是不是真彩。</summary>
    private string CodecLabel()
    {
        string codec = _videoCodec switch
        {
            VideoCodec.H265 => "H.265",
            VideoCodec.H264 => "H.264",
            _ => "RAW",
        };

        if (_videoCodec is VideoCodec.H264 or VideoCodec.H265)
        {
            codec += EffectiveTrueColor() ? " 4:4:4" : " 4:2:0";
        }

        return codec;
    }

    private void PollClipboard()
    {
        var session = _session;
        if (session is not { IsConnected: true }) return;

        try
        {
            if (!Clipboard.ContainsText()) return;
            string text = Clipboard.GetText();
            if (string.IsNullOrEmpty(text) || text.Length > 200_000) return;
            if (text == _lastClipboard) return;

            _lastClipboard = text;
            session.SendClipboard(text);
        }
        catch
        {
            // 剪贴板被占用，下一轮再试
        }
    }

    private void ApplyRemoteClipboard(string text)
    {
        _lastClipboard = text;
        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            // 忽略
        }
    }
}

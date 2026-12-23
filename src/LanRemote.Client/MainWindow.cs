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

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    // GA_ROOT=2：把"我这个窗口"折到顶层根窗口再比。全屏/浮层/子窗口都是同一棵根树上的节点，
    // 只要根相同就是"我们自己在前面"，不必要求 GetForegroundWindow() 恰好等于某个缓存下来的句柄。
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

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

    // ── 相对模式指针锁定：ClipCursor 把系统指针限制在画面区域内，退出时必须传 null 恢复 ──
    [DllImport("user32.dll")]
    private static extern bool ClipCursor(ref RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ClipCursor([In] IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool GetClipCursor(out RECT rect);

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

    /// <summary>
    /// 单块显示器的实际 DPI（MDT_EFFECTIVE_DPI=0）。本进程是"系统 DPI 感知"（WPF 默认），
    /// Windows 会把非主屏的 rcMonitor 按 sysDpi/monDpi 虚拟化后再报给进程：
    /// 主屏 125%、副屏 150% 的 3840×2160 会被报成 3200×1800。所以必须拿这块屏自己的 DPI 换算回物理像素。
    /// </summary>
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    /// <summary>
    /// DEVMODEW（固定排版，别改顺序）。只用到 dmPelsWidth/dmPelsHeight/dmDisplayFrequency，
    /// 但整个结构必须按 Windows 的定义摆齐，否则 EnumDisplaySettingsW 会读错位置。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    private const int ENUM_CURRENT_SETTINGS = -1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFOEX info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref DEVMODEW devMode);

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

    /// <summary>帧率下拉下面那行实话：这块屏能给到多少、选了超上限的档位会发生什么。</summary>
    private readonly TextBlock _fpsHint;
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
    private readonly Button _exportDiagButton;
    private readonly Border? _reconnectOverlay;
    private readonly TextBlock? _reconnectText;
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

    /// <summary>虚拟音量：只缩放控制端本地播放电平，不碰被控端系统音量。</summary>
    private readonly Slider _audioVolumeSlider;
    private readonly TextBlock _audioVolumeText;
    private long _lastVolumeSaveTicks;

    /// <summary>
    /// 用户在这一路连接里按下的静音意图。断链重连时会按它重新发 MuteOn，
    /// 开关才不会自己弹回"关"、被控端也不会莫名其妙又出声。
    /// 只有用户主动连接（换目标/重新连）才清零。
    /// </summary>
    private bool _muteOn;
    private readonly ToggleButton _relativeSwitch;
    private TextBlock? _relativeHintText;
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
    /// <summary>真彩 4:4:4 下"帧率塌陷"的连续秒数——与延迟看门狗独立计数。</summary>
    private int _trueColorFpsSlowTicks;
    private int _pipelineSlowTicks;
    private long _lastPipelineHealTicks;
    /// <summary>本机侧视频自愈（丢积压+重开解码器）的上次时刻：10 秒内最多一次，别把好画面反复打断。</summary>
    private long _lastLocalHealTicks;
    private long _lastDisplayModeTicks;

    /// <summary>
    /// 本机解码预算（像素数）。约 4K：实测 3840×2160 能跑满 60fps，8K（33MP）解码端直接 0 fps。
    /// 超过这个预算的档位在发指令前按比例截断，并在界面上如实说一句。
    /// </summary>
    private const long MaxDecodePixels = 8_300_000;

    /// <summary>切档看门狗：发出新分辨率后若这么久还没出画面，就退回被控端原生。</summary>
    private long _modeSwitchDeadline;
    private int _modeSwitchWantW;
    private int _modeSwitchWantH;
    private long _modeSwitchBaseFrames;

    /// <summary>
    /// 当前这块虚拟屏是不是"为了帧率才开的"（面板 Hz 做不到所选帧率）。
    /// 是的话：目标帧率回落到面板能力内时要复位显示模式，别把用户一直挂在虚拟屏上。
    /// </summary>
    private bool _virtualForFps;

    /// <summary>握手后补开"帧率虚拟屏"的一次性定时器（见 ScheduleFpsVirtualScreen）。</summary>
    private DispatcherTimer? _fpsVirtualTimer;

    /// <summary>上次打过换算日志的那块屏 DPI，避免每次算尺寸都刷一行。</summary>
    private uint _lastClientScreenFixLogDpi;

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
    private readonly TextBlock _ovE2e;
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

    /// <summary>诊断采样节拍：每 200ms 一条采样行（仅会话存活期间跑）。</summary>
    private DispatcherTimer? _diagSampleTimer;

    // ── 会话状态 ──
    private ClientSession? _session;
    private VideoPipeline? _pipeline;
    private FileClient? _fileClient;

    /// <summary>握手能力位协商通过：对端支持 e2e 帧戳（bit14 序号 + bit15 时刻）。未协商不读新字段。</summary>
    private bool _e2eNegotiated;
    private GamepadPoller? _gamepad;
    private WriteableBitmap? _bitmap;

    private int _nativeWidth;
    private int _nativeHeight;

    /// <summary>被控端那块屏的<b>实际刷新率</b>（EnumDisplaySettings 实测，随 DisplayInfo 回传）。0 = 未知。</summary>
    private int _remoteHz;

    /// <summary>被控端那块屏的<b>实读系统缩放</b>（被控端 GetDpiForMonitor/注册表读出来的，这里只显示，不回写）。</summary>
    private int _remoteScale;

    /// <summary>程序内改缩放下拉时抑制 SelectionChanged，避免"显示实读值"被当成用户改选。</summary>
    private bool _syncingScale;
    private int _encodeWidth;
    private int _encodeHeight;
    private int _renderWidth;
    private int _renderHeight;
    private int _sentOutputW;
    private int _sentOutputH;
    private int _videoWidth;
    private int _videoHeight;
    /// <summary>画面在画面区域里的物理像素落点（整数偏移 + 偶数宽高），见 RenderSizePolicy.FitDisplay。</summary>
    private LanRemote.Shared.Video.RenderSizePolicy.DisplayRect _displayRect;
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

    /// <summary>命令行种子：输出模式（null=走 UI 默认，不持久化、不改界面路径）。</summary>
    private OutputMode? _seedMode;

    /// <summary>命令行种子：自定义分辨率（&gt;0 生效，配 Custom 档；null=走 UI 默认）。</summary>
    private int _seedResW;
    private int _seedResH;

    /// <summary>种子建屏指令是否已在本会话发出（一次会话只发一次；重连/新建连接复位）。</summary>
    private bool _seedDisplaySent;

    /// <summary>上一次已采纳的握手拓扑快照；二次 Ack 与之比较，未变则不重建管线/不重复强制关键帧。</summary>
    private HandshakeKey? _handshakeKey;

    /// <summary>正在程序内部重排分辨率档位，别把 SelectedIndex 的变化当成用户操作。</summary>
    private bool _syncingCustomRes;

    /// <summary>程序自己改帧率下拉时置真，避免 OnFpsChanged 再下发一次。</summary>
    private bool _syncingFps;
    private int _targetFps = 60;
    private int _currentFps = 60;
    private int _rescaleCount;
    /// <summary>握手早于布局时"延后启动解码器"的轮数，防止布局永远不结果就拖着不起解码器。</summary>
    private int _sizeDeferCount;
    /// <summary>启动静默期截止时刻（TickCount64）：期内只变渲染尺寸不重建解码器，先让首帧上屏。</summary>
    private long _videoSettleUntil;
    /// <summary>本次会话第一帧到达的时刻（TickCount64）；0 表示还没出过画面。</summary>
    private long _firstFrameTicks;
    /// <summary>"首帧未到/刚到，先别重建解码器"的复查预算，用完就照旧按尺寸重建，绝不卡死。</summary>
    private int _sizeRecheckBudget;
    private int _sizeRecheckPending;

    /// <summary>排队一次"延后复查画面尺寸"，同一时刻只排一个。</summary>
    private void ScheduleSizeRecheck(int delayMs)
    {
        if (Interlocked.Exchange(ref _sizeRecheckPending, 1) == 1) return;
        _ = Task.Delay(Math.Clamp(delayMs, 80, 8000)).ContinueWith(_ =>
        {
            Interlocked.Exchange(ref _sizeRecheckPending, 0);
            Dispatcher.BeginInvoke(new Action(() => ApplyVideoSize(true)));
        });
    }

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

    /// <summary>两端时钟是否已对齐；null = 旧端未回传对齐标记，按已对齐的旧口径处理（与 D0 一致）。</summary>
    private bool? _clockAligned;

    /// <summary>上次清积压（<see cref="ResetVideoBacklog"/>）的时钟刻度；&lt;=0 表示尚未清过。</summary>
    private long _lastBacklogFlushTicks;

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
    private readonly Queue<(byte[] Buffer, int Length, int X, int Y, int W, int H, uint Pts, long ArriveQpc, uint Seq, uint CaptureMs, uint EncodeOutMs, long ArriveTicks)> _pendingFrames = new();

    /// <summary>待绘队列里因帧龄超限被丢的帧数（drop-to-latest 的第二道闸，与按帧数挤掉分开记账）。</summary>
    private long _paintDroppedStale;

    /// <summary>帧龄（出包→上屏，µs）环形统计：滞后是一等公民，必须能被量出来。</summary>
    private readonly PerfRing _perfAge = new();

    private const int MaxPendingPaints = 6;
    /// <summary>累计被渲染待绘队列覆盖（强制丢最老帧）的帧数；重连时归零。只读快照供主统计行与 [显示] 诊断行常态观测。</summary>
    private long _paintDropped;
    private bool _renderHooked;          // CompositionTarget.Rendering 兜底节拍已挂上
    private int _renderScheduled;        // 已有一帧在 UI 线程排队上屏（新帧到达时合并调度）

    // 分段打点：帧到本机（收到解码结果）→ 真正画进窗口，中间这段是 UI 排队
    private long _frameArriveTicks;
    private int _paintWaitMs = -1;
    private long _lastStatsLog;           // 上一次落"画面统计"的时间，默认 5 秒一条
    /// <summary>画面统计落盘间隔。默认 5000ms；验收切档要 1s/3s/5s 粒度时用 <c>LR_STATS_MS=1000</c> 临时压细（只影响日志密度）。</summary>
    private readonly int _statsIntervalMs = ReadStatsInterval();
    private int _renderCostMs = -1;       // 单帧写屏耗时：这个数大说明是 WPF 写图太慢，不是网络

    // 分段埋点（LR_PERF_TRACE=1 才启用）：S5a 排队等待、S5b 写位图，单位 µs
    private readonly PerfRing _perfS5a = new();
    private readonly PerfRing _perfS5b = new();

    /// <summary>最近一次窗口聚合的真 e2e（P50/P95/P99/Max，µs）；无样本 Count=0，HUD 显示 —。</summary>
    private PerfRing.Stat _e2eStat;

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
    private bool _rawFallbackLogged;      // fallback 差分通道是否已落过一条标注日志（只记一次）
    private double _rawDx, _rawDy;        // 还没发出去的累计位移（浮点累加，取整误差留到下一拍）
    private double _rawSensitivity = 1.0; // 1 个设备计数 = 1 个屏幕像素；和游戏内灵敏度相乘用

    // ── 相对模式指针锁定（ClipCursor）状态 ──
    private bool _cursorClipped;          // 指针是否被 ClipCursor 钉在画面区域内
    private bool _cursorHidden;           // 系统光标是否已被本程序隐藏（避免 ShowCursor 计数配对失衡）

    // ── 全屏渲染节拍日志（5 秒一条）：证明帧耗时 ≤16ms、GC2 不增长 ──
    private long _lastFsPerfLogTicks;

    // ── 自绘远端光标 ──
    private bool _selfDrawnCursor;        // 被控端已把系统光标从画面里拿掉，轮到我们画
    private double _curX, _curY;          // 远端光标位置（画面流像素）
    private bool _fullscreen;
    private bool _sidebarVisible = true;

    // 画面宿主底色：非全屏用接近黑的深灰（XAML 原值 #05070A），全屏一律纯黑 #000000——
    // 等比缩放后多出来的那一维必须是对称黑边，绝不允许露出容器底色形成白/灰空条。
    private static readonly SolidColorBrush StageBorderDefaultBrush =
        new(Color.FromRgb(0x05, 0x07, 0x0A));
    private static readonly SolidColorBrush FullscreenBlackBrush =
        new(Color.FromRgb(0x00, 0x00, 0x00));

    private List<FileEntry> _fileEntries = new();
    private readonly List<string> _transfers = new();
    private bool _agentSupportsQuit = true;
    private bool _agentSupportsSleep = true;
    private bool _agentSupportsNormalizedMouse;   // 被控端认"0..65535 比例坐标"，坐标从此与尺寸无关
    private byte _agentInputBackend = InputBackendKind.Msg;  // 被控端实际输入后端（0=MSG，1=VHID），握手尾段带回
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
        new("Ctrl+Alt+Q（默认）", 0x0003, 0x51),
        new("Ctrl+Alt+Shift+X", 0x0007, 0x58),
        new("Ctrl+Alt+Shift+Q", 0x0007, 0x51),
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
    // 前台判定日志限频：状态一变立刻写，稳定期每 5 秒一条（键盘、鼠标各一条计时）
    private bool _kbFgLastForeground;
    private long _kbFgLastLogTicks;
    private long _mouseFgLastLogTicks;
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
        _fpsHint = Find<TextBlock>("FpsHint");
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
        _exportDiagButton = Find<Button>("ExportDiagButton");
        _reconnectOverlay = Find<Border>("ReconnectOverlay");
        _reconnectText = Find<TextBlock>("ReconnectText");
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
        _audioVolumeSlider = Find<Slider>("AudioVolumeSlider");
        _audioVolumeText = Find<TextBlock>("AudioVolumeText");
        _relativeSwitch = Find<ToggleButton>("RelativeSwitch");
        _relativeHintText = Find<TextBlock>("RelativeHintText");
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
        _ovE2e = Find<TextBlock>("OvE2e");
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
            // 回前台带节流清一次积压：距上次清积压不足 3s 不重复催 IDR；不重开解码器子进程。
            bool shouldRecover = BacklogRecovery.ShouldRecoverOnForeground(
                _lastBacklogFlushTicks, Environment.TickCount64, 3000,
                _session is { IsConnected: true }, _inputReleased);
            if (shouldRecover) ResetVideoBacklog("回前台恢复");
        };

        SourceInitialized += (_, _) => { ApplyBorderlessStyles(); ApplyDarkTitleBar(); InitHotkey(); };

        // 进程级兜底钩子：崩溃 / 正常退出 / Ctrl+C 等窗口事件到不了的路径，
        // 让还活着的会话把按着的键和鼠标三键补 up。钩子随进程终点回收，不反注册。
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SessionPanicRegistry.PanicReleaseAll();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => SessionPanicRegistry.PanicReleaseAll();
        Console.CancelKeyPress += (_, _) => SessionPanicRegistry.PanicReleaseAll();

        // 窗口一失焦就把"按着没抬"的键全部补齐：用户切出去时不会有 key-up 事件，
        // 远端与本机都会留下幽灵按住状态。相对模式的指针锁定也一并解除：
        // 失焦后指针不能再被钉在本窗口里，下次点舞台时 EnterRelativeLock 会重新钉住。
        Deactivated += (_, _) => { ReleaseRemoteKeys(); ReleaseLocalModifiers(); ExitRelativeLock(); };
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
            // 关窗兜底解除相对模式的指针锁定：ClipCursor(null)，别把用户指针留在钉住状态
            try { ExitRelativeLock(); } catch { }
            RestoreRemoteScreenBeforeExit();
            Shutdown();
            ReleaseHotkey();
            UninstallKeyboardHook();
        };
    }



    private void BuildSelectors()
    {
        foreach (var fps in FpsLadder)
        {
            // Tag 存数字，Content 存给人看的文案：超过被控端屏刷新率的档位要标出来，
            // 否则用户选 120 → 被控端压回 60 → 下拉框跳回去，看起来像"切了没反应"。
            _fpsBox.Items.Add(new ComboBoxItem { Content = $"{fps} fps", Tag = fps });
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
        RefreshFpsLabels();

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

    /// <summary>
    /// 系统缩放（DPI）在这个客户端里是<b>只读</b>：只显示被控端实读出来的那一档，
    /// 不许由控制端去"设置"它（用户硬口径：不要默认把被控端拉成 200%，要读、不要强制改）。
    /// 列表里保留历史档位仅作参考，实际选中项永远是实读值，改选会立刻弹回并提示。
    /// </summary>
    private void BuildScaleItems()
    {
        _scaleBox.Items.Clear();
        foreach (int p in new[] { 100, 125, 150, 175, 200 })
        {
            _scaleBox.Items.Add(new ComboBoxItem
            {
                Content = $"{p}%",
                Tag = p.ToString(),
            });
        }

        SelectScaleItem(_remoteScale > 0 ? _remoteScale : 100, silent: true);
    }

    /// <summary>把下拉选到"实读值"那一档；没有同档就先临时插一条。</summary>
    private void SelectScaleItem(int percent, bool silent)
    {
        _syncingScale = true;
        try
        {
            int idx = -1;
            for (int i = 0; i < _scaleBox.Items.Count; i++)
            {
                if (_scaleBox.Items[i] is ComboBoxItem it && it.Tag?.ToString() == percent.ToString())
                {
                    idx = i;
                    break;
                }
            }

            if (idx < 0)
            {
                _scaleBox.Items.Insert(0, new ComboBoxItem
                {
                    Content = $"{percent}%（系统缩放·实读·只读）",
                    Tag = percent.ToString(),
                });
                idx = 0;
            }

            _scaleBox.SelectedIndex = idx;
        }
        finally
        {
            _syncingScale = false;
        }

        _ = silent;
    }

    /// <summary>
    /// 缩放 = 被控端 Windows 的「缩放与布局 → 更改文本、应用等项目的大小」。
    /// 改的是被控端 DPI（界面真的变大），不是把画面缩小编码——
    /// 编码缩放会让文字发虚、二次缩放再糊一遍，正是之前"灰蒙蒙"的来源之一。
    ///
    /// 2026-12-13 硬口径改为<b>只读</b>：这个下拉只显示被控端实读值，不再下发 DisplayScale 指令。
    /// 用户原话：「你不要默认被控端200缩放，你读取被控端的信息，不是强制改她。」
    /// </summary>
    private void OnScaleChanged()
    {
        if (_syncingScale) return;
        if (_scaleBox.SelectedItem is not ComboBoxItem item) return;
        if (!int.TryParse(item.Tag?.ToString(), out int pct)) return;

        // 2026-12-21：虚拟屏（超级屏）是我们自己的屏，它的缩放允许改（用户原话「要改也是改虚拟屏的参数」）；
        // 物理屏仍然只读。以前这里一刀切弹回，用户在虚拟屏里怎么点都改不了，就是「改缩放不生效」。
        bool superScreen = _displayOffSwitch.IsChecked == true || _outputMode != OutputMode.Native;
        if (superScreen && _session is { IsConnected: true })
        {
            Log.Info($"[缩放] 虚拟屏内改缩放 → 请求 {pct}%（物理屏不动）");
            _session.SendControl(ControlAction.DisplayScale, pct);
            SelectScaleItem(pct, silent: true);
            ShowToast($"已请求把虚拟屏缩放改为 {pct}%（只动虚拟屏；物理屏仍只读）");
            return;
        }

        // 物理屏：改选一律弹回实读值，并说清为什么（不偷偷改被控端）
        SelectScaleItem(_remoteScale > 0 ? _remoteScale : 100, silent: true);
        ShowToast($"系统缩放只读：被控端实读 {(_remoteScale > 0 ? _remoteScale + "%" : "未知")}，"
                  + "要改请在被控端「设置 → 显示 → 缩放与布局」自己改");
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

        // 虚拟音量：只缩放这边听到的音频，不碰被控端系统音量（调大小声不会把被控端弄出声）
        _audioVolumeSlider.Value = Math.Clamp(_settings.AudioVolume, 0, 200);
        _audioVolumeText.Text = $"{(int)Math.Round(_audioVolumeSlider.Value)}%";
        ClientAudioReceiver.SetMasterVolume((int)Math.Round(_audioVolumeSlider.Value));
        _audioVolumeSlider.ValueChanged += (_, _) =>
        {
            int pct = (int)Math.Round(_audioVolumeSlider.Value);
            _audioVolumeText.Text = pct + "%";
            ClientAudioReceiver.SetMasterVolume(pct);

            // 拖动时别每一跳都写盘：最多 800ms 落一次，松手（ValueChanged 停止）后自然落最后一次
            long nowTicks = Environment.TickCount64;
            if (nowTicks - _lastVolumeSaveTicks > 800)
            {
                _lastVolumeSaveTicks = nowTicks;
                if (Math.Abs(_settings.AudioVolume - pct) > 0.1)
                {
                    _settings.AudioVolume = pct;
                    DeviceStore.Save(_settings);
                }
            }
        };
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
        Find<Button>("DiagTargetButton").Click += (_, _) =>
        {
            if (_session is not { IsConnected: true })
            {
                ShowToast("未连接");
                return;
            }
            _session.SendControl(ControlAction.LaunchDiagnostic, 20);
            ShowToast("已请求启动判层靶子（采样 20 秒）");
        };
        _exportDiagButton.Click += (_, _) => ExportDiagnostics();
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


    // ─────────────────────────── 连接管理 ───────────────────────────

    public void Prefill(string host, int port, string? token, int fps = 0, string? modeSeed = null, string? resSeed = null)
    {
        ApplyCliSeed(modeSeed, resSeed);
        _hostBox.Text = host;
        _portBox.Text = port.ToString();

        if (fps > 0)
        {
            for (int i = 0; i < _fpsBox.Items.Count; i++)
            {
                if (_fpsBox.Items[i] is ComboBoxItem item && item.Tag is int v && v == fps)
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

    /// <summary>
    /// 命令行可选种子：仅在参数给出时覆盖 UI 默认输出模式 / 自定义分辨率。
    /// 不写设置持久化、不改既有界面路径；参数非法只记 Warn 并忽略。
    /// </summary>
    private void ApplyCliSeed(string? modeSeed, string? resSeed)
    {
        if (!string.IsNullOrWhiteSpace(modeSeed))
        {
            // 命令行短别名 → 枚举名：client 对应 ClientScreen（枚举名不等于短别名，
            // 直接 Enum.TryParse("client") 会失败，导致 client 种子被忽略、回退 Native）。
            var alias = modeSeed.Trim().ToLowerInvariant() switch
            {
                "native" => OutputMode.Native,
                "client" => OutputMode.ClientScreen,
                "custom" => OutputMode.Custom,
                _ => (OutputMode?)null,
            };
            if (alias.HasValue)
            {
                _seedMode = alias.Value;
            }
            else if (Enum.TryParse(modeSeed, true, out OutputMode seededMode))
            {
                _seedMode = seededMode;
            }
            else
            {
                Log.Warn($"命令行 --mode={modeSeed} 无法识别（可选 native/client/custom），忽略");
            }
        }

        if (!string.IsNullOrWhiteSpace(resSeed))
        {
            var (rw, rh) = ParseResolution(resSeed);
            if (rw > 0 && rh > 0)
            {
                _seedResW = rw;
                _seedResH = rh;
            }
            else
            {
                Log.Warn($"命令行 --res={resSeed} 无法解析（格式 WxH，如 1920x1080），忽略");
            }
        }

        if (!_seedMode.HasValue) return;

        // 落到下拉与内部状态：此刻会话尚未建立，OnOutputModeChanged 里的 SendQuality /
        // SendDisplayMode 分支对空会话是空操作；真正的建屏/还原指令在握手成功后补发一次。
        // 先选下拉触发事件（空会话空操作），再补自定义分辨率，避免事件把种子尺寸覆盖成档位默认。
        _outputMode = _seedMode.Value;
        _outputBox.SelectedIndex = (int)_outputMode;
        if (_outputMode == OutputMode.Custom)
        {
            if (_seedResW > 0)
            {
                _customResW = _seedResW;
                _customResH = _seedResH;
            }
            RebuildCustomResItems();
        }
    }

    /// <summary>解析 WxH / W*H / W×H 分辨率；非法返回 (0,0)。</summary>
    private static (int W, int H) ParseResolution(string text)
    {
        var parts = text.Trim().Split(new[] { 'x', 'X', '*', '×' });
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h) && w > 0 && h > 0)
        {
            return (w, h);
        }
        return (0, 0);
    }

    /// <summary>握手成功后补发命令行种子对应的显示模式指令（建超级屏 / 还原物理屏）。</summary>
    private void SendSeededDisplayMode()
    {
        if (_seedMode is not { } mode) return;

        if (mode == OutputMode.Custom)
        {
            Log.Info($"[跟随] 命令行种子：其他分辨率（{_customResW}×{_customResH}）→ 请求超级屏（物理屏保持无信号）");
            SendDisplayMode(_customResW, _customResH, follow: 2);
        }
        else if (mode == OutputMode.ClientScreen)
        {
            var (cw, ch) = ClientScreenSize();
            Log.Info($"[跟随] 命令行种子：跟随当前显示屏（{cw}×{ch}）→ 按本机屏尺寸建超级屏");
            SendDisplayMode(cw, ch, follow: 1);
        }
        else
        {
            Log.Info($"[跟随] 命令行种子：跟随被控端（{_nativeWidth}×{_nativeHeight}）→ 退出超级屏，物理屏接回");
            SendDisplayMode(0, 0, follow: 0);
        }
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

    /// <summary>
    /// 把"被控端这块屏能给到多少"写进下拉选项和提示行。
    ///
    /// 为什么必须写：被控端 2560×1600@60Hz 时，选 120 会被如实压回 60 并把下拉框改回 60。
    /// 用户看到的是"我选了 120，它自己跳回 60，等于没切成功"。档位本身是好用的
    /// （切换不断链，实测 30~60 逐档都达标），缺的只是一句实话。
    /// </summary>
    private static int ReadStatsInterval()
    {
        var raw = Environment.GetEnvironmentVariable("LR_STATS_MS");
        if (int.TryParse(raw, out int ms) && ms >= 200 && ms <= 60_000) return ms;
        return 5000;
    }

    private void RefreshFpsLabels()
    {
        int cap = _remoteHz > 0 ? _remoteHz : 0;

        foreach (object obj in _fpsBox.Items)
        {
            if (obj is not ComboBoxItem item || item.Tag is not int v) continue;
            bool over = cap > 0 && v > cap;
            // 2026-12-18 口径：面板 Hz 做不到的档位不再置灰。
            // 用户的诉求是"我要 120 就给 120"：被控端本来就有虚拟屏，把它按 120Hz 建起来就行。
            // 置灰只会让人以为软件坏了，实际是把唯一能做到的手段藏起来了。
            string text = over ? $"{v} fps（开虚拟屏 {v}Hz）" : $"{v} fps";
            if (!Equals(item.Content?.ToString(), text)) item.Content = text;
            if (!item.IsEnabled) item.IsEnabled = true;
            item.ToolTip = over
                ? $"被控端面板只有 {cap}Hz：选它会按当前分辨率 + {v}Hz 建虚拟屏（物理屏断开，画面由虚拟屏输出），" +
                  "帧率与所选一致"
                : $"目标 {v} fps（被控端屏 {cap}Hz）";
        }

        _fpsHint.Text = cap > 0
            ? $"被控端这块屏刷新 {cap}Hz：{cap} fps 以内直接抓物理屏；更高的档（90/120/144…）会按当前分辨率开虚拟屏，" +
              "虚拟屏按所选帧率建刷新率，画面与帧率都按你选的来"
            : "上限取决于被控端屏幕刷新率，连接后自动读取";

        RefreshCcFpsItems();
    }

    private int CurrentFpsSelection()
    {
        if (_fpsBox.SelectedItem is ComboBoxItem item && item.Tag is int parsed && parsed > 0)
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

        // 新连接：种子建屏指令与握手拓扑快照复位，首份 Ack 才算首次握手。
        _seedDisplaySent = false;
        _handshakeKey = null;

        // 用户主动连的这一路默认不静音；上一路的静音意图不继承。
        // （断链自动重连不走这里，所以重连时能保持用户按下的静音。）
        _muteOn = false;

        var ffmpeg = FfmpegLocator.Locate(null);
        if (ffmpeg == null)
        {
            ShowToast("未找到 ffmpeg，可能无法解码画面");
        }

        var session = new ClientSession();
        var pipeline = new VideoPipeline(this, ffmpeg);
        // 在途帧上限要按目标帧率换算成时间（120 档 8 帧只有 66ms，会把健康管线判成积压）。
        pipeline.TargetFps = _targetFps;
        // 能力位协商结果套到新管线：未协商不读 e2e 新字段。
        pipeline.E2e.Enabled = _e2eNegotiated;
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
        session.Reconnecting += (attempt, max) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            OnReconnecting(attempt, max);
        }));
        session.Reconnected += () => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _sessionGeneration) != generation) return;
            OnReconnected();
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
        // 被控端自查出的音频状况（单声道音频等）：直接提示一句，别让用户以为是我们链路坏了
        session.AudioNotice += text => Dispatcher.BeginInvoke(new Action(() => ShowToast(text)));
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
        ApplyHandshake(ack);

        // 连接从干净状态起步：用户主动连的这一路默认不静音。
        // 但如果是断链自动重连，就按用户已经按下的意图恢复——否则开关会自己弹回，声音也会突然回来。
        if ((ack.Capabilities & AgentCapabilities.AudioMute) != 0)
        {
            _muteSwitch.IsChecked = _muteOn;
            _session?.SendControl(_muteOn ? ControlAction.MuteOn : ControlAction.MuteOff);
        }
    }

    /// <summary>
    /// 握手回填（能力位 / 显示器清单 / 缩放 / 尺寸 / 最近连接 / 版本闸门）。
    /// 首次握手与重连兜底（<see cref="OnReconnected"/> 按 <see cref="ClientSession.LastAck"/> 重放）
    /// 共用这一份实现，不复制两套逻辑。
    /// </summary>
    private void ApplyHandshake(HelloAckMessage ack)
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

        // 缩放下拉框只显示被控端<b>实读</b>的系统缩放（只读，永不回写）。
        // 以前固定选 100% 让人以为"缩放没生效"，后来改成"能改"又变成强制把被控端拉成 200%——
        // 现在只读：显示实读值，改选会被弹回。
        int ackScale = ack.ScalePercent >= 100
            ? ack.ScalePercent
            : (ack.Monitors.Count > 0 ? ack.Monitors[_remoteActiveMonitor].ScalePercent : 0);
        if (ackScale > 0)
        {
            _remoteScale = ackScale;
            SelectScaleItem(ackScale, silent: true);
        }
        _videoCodec = ack.Codec;
        // 对齐标记：旧端未回传（HasClockAlignment=false）时置 null，按已对齐的旧口径处理，不判 Unknown。
        _clockAligned = ack.HasClockAlignment ? ack.ClockAligned : (bool?)null;
        int agentFps = ack.Fps > 0 ? ack.Fps : _targetFps;
        // 只有第一次握手才按被控端实跑值校正下拉；后续 Ack 是切档/重建管线后的回执，
        // 拿它改用户刚选的档就是"我选了 120，界面自己跳回 60"（现场 04:23~04:25 的脱节）。
        bool firstAckForFps = !(_session?.HandshakeCompletedOnce ?? false);
        if (firstAckForFps && agentFps > 0 && agentFps < _targetFps && _remoteHz > 0 && _targetFps > _remoteHz)
        {
            // 目标帧率高于被控端面板：不把界面改回面板值，稍后按"同分辨率 + 所选帧率"把虚拟屏开起来。
            Log.Warn($"[帧率] 握手：目标 {_targetFps}fps 高于被控端面板 {_remoteHz}Hz → 保持目标，"
                     + $"稍后按 {_targetFps}Hz 开虚拟屏（被控端当前实跑 {agentFps}fps）");
            ScheduleFpsVirtualScreen();
        }
        else if (firstAckForFps && agentFps > 0 && agentFps < _targetFps)
        {
            // 被控端只能给出它真实能跑的帧率（屏刷新/抓屏通道不够时会压下来）：
            // 握手这一刻就把下拉改成真实值，别让界面从连上开始就标着一个跑不到的目标。
            Log.Warn($"握手：请求 {_targetFps}fps → 被控端实际 {agentFps}fps，界面按实际值显示");
            SelectFpsItem(agentFps);
            _targetFps = agentFps;
        }
        _currentFps = _targetFps;
        if (_pipeline != null) _pipeline.TargetFps = _targetFps;

        _agentSupportsQuit = (ack.Capabilities & AgentCapabilities.RemoteQuit) != 0;
        _agentSupportsSleep = (ack.Capabilities & AgentCapabilities.MonitorPower) != 0;
        _agentSupportsMute = (ack.Capabilities & AgentCapabilities.AudioMute) != 0;
        _selfDrawnCursor = (ack.Capabilities & AgentCapabilities.SelfDrawnCursor) != 0;
        _agentSupportsSelfUpdate = (ack.Capabilities & AgentCapabilities.SelfUpdate) != 0;
        _agentBuildTicksUtc = ack.BuildTicksUtc;
        _agentSupportsNormalizedMouse = (ack.Capabilities & AgentCapabilities.NormalizedMouse) != 0;
        _agentInputBackend = ack.InputBackend;
        Log.Info(_agentInputBackend == InputBackendKind.Vhid
            ? "[鼠标] 输入后端=虚拟 HID（VHID），游戏内相对移动可进 Raw Input"
            : "[鼠标] 输入后端=消息注入（MSG），合成事件可能被 Raw Input/DirectInput/反作弊过滤，游戏内视角可能不动");
        Log.Info(_agentSupportsNormalizedMouse
            ? "[鼠标] 坐标系=画面比例（0..65535），与远端分辨率/编码尺寸/窗口大小无关"
            : "[鼠标] 坐标系=像素（被控端较旧，升级后自动变成与尺寸无关的比例坐标）");
        UpdateRelativeHint();
        _agentSupportsTrueColor = (ack.Capabilities & AgentCapabilities.TrueColor444) != 0;
        _e2eNegotiated = (ack.Capabilities & AgentCapabilities.E2eFrameSeq) != 0
                      && (ack.Capabilities & AgentCapabilities.E2eFrameStamp) != 0;
        if (_pipeline != null) _pipeline.E2e.Enabled = _e2eNegotiated;
        _trueColorSwitch.IsEnabled = _agentSupportsTrueColor;
        _trueColorSwitch.ToolTip = _agentSupportsTrueColor ? null : "被控端版本较旧，不支持真彩 4:4:4";
        _trueColorSwitch.IsChecked = _trueColor && _agentSupportsTrueColor;

        // 握手字段摘要落主日志：版本/设备 id/能力位/清单/缩放缺省时如实记 0/空，不省略字段。
        int ackHz = active?.Hz ?? 0;
        Log.Info($"[握手] HostName={ack.HostName} DeviceId={ack.DeviceId} AppVersion={ack.AppVersion} " +
                 $"BuildTicksUtc={ack.BuildTicksUtc} Capabilities=0x{(ushort)ack.Capabilities:X4} " +
                 $"Monitors={ack.Monitors.Count} Hz={ackHz} ScalePercent={ack.ScalePercent}");

        // 刷新率封顶必须在这里就落地：以前只有"切换显示器/拓扑变更"那条路会写 _remoteHz，
        // 首次握手拿到的 Hz=60 根本没进状态，下拉框里 90/120/144… 一直是可点的，
        // 点了被控端只能压回 60 —— 用户看到的就是"切了没反应"。
        if (ackHz > 0 && _remoteHz != ackHz)
        {
            _remoteHz = ackHz;
            RefreshFpsLabels();
            Log.Info($"[帧率上限] 被控端屏刷新 {ackHz}Hz → 高于 {ackHz} fps 的档位已置灰");
        }

        ApplyCapabilities();

        // 拓扑判定：二次补发的 HelloAck 若屏数/原生尺寸/编码/真彩都没变，只回写元数据，
        // 不清零尺寸基线、不 force 重建解码器、不重复强制关键帧，避免「Ack→重发建屏→被控端重建→再回 Ack」乒乓。
        bool trueColorOn = _trueColor && _agentSupportsTrueColor;
        var currentKey = new HandshakeKey(ack.Monitors.Count, _nativeWidth, _nativeHeight, ack.Codec, trueColorOn);
        bool firstAck = !(_session?.HandshakeCompletedOnce ?? false);
        bool topologyChanged = firstAck || !_handshakeKey.HasValue
            || HandshakeSyncPolicy.TopologyChanged(_handshakeKey.Value, currentKey);

        if (topologyChanged)
        {
            _encodeWidth = 0;
            _encodeHeight = 0;
            _renderWidth = 0;
            _renderHeight = 0;
            _sentOutputW = 0;
            _sentOutputH = 0;
            _rescaleCount = 0;
            ApplyVideoSize(force: true);
            _handshakeKey = currentKey;
        }
        else
        {
            Log.Info("[握手] 二次 Ack 拓扑未变：跳过尺寸基线清零与解码器重建");
        }

        // 命令行种子指定的建超级屏 / 还原物理屏指令，一个会话只发一次；二次 Ack 不再重发。
        if (HandshakeSyncPolicy.ShouldSendSeededDisplay(_seedMode.HasValue, _seedDisplaySent))
        {
            _seedDisplaySent = true;
            SendSeededDisplayMode();
        }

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

        // 帧率/真彩同步只在拓扑真变（或首次握手）时随强制关键帧一次性下发；二次 Ack 未变不重复发强制关键帧。
        if (HandshakeSyncPolicy.ShouldSyncQuality(topologyChanged, _targetFps < agentFps || trueColorOn))
        {
            _session?.SendQuality(_targetFps, 0, forceKeyframe: true,
                trueColor: trueColorOn);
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

        // 会话诊断：握手完成开一份会话日志；重连不重复开，同一份排障档案贯穿到断线。
        if (ClientDiag.Path == null) ClientDiag.Start();
        ClientDiag.Cut($"会话建立：{_connectedName} 原生 {_nativeWidth}×{_nativeHeight} 编码 {_videoCodec}");
        StartDiagSampling();
    }


    // ─────────────────────────── 画面尺寸 ───────────────────────────

    private void ApplyVideoSize(bool force = false)
    {
        var pipeline = _pipeline;
        if (pipeline == null || _nativeWidth <= 0) return;
        // force 只用于绕过重缩放次数节流（首次握手/拓扑真变）；尺寸同一性判断永远生效，
        // 尺寸没变就不重建解码器——这是二次 Ack 误触发解码器反复重建的最后一道闸。
        if (!force && _rescaleCount > 500) return;

        // 握手比窗口布局早到：此时画面区域还是 0×0，ResolveVideoSize 会退回 1:1 全分辨率，
        // 解码器就先按 2560×1600 起一次；布局一稳（约 1.4 秒后）又按实际尺寸重建一次。
        // 两次 ffmpeg 启动叠起来就是"连接要等 5~7 秒才出第一帧"。
        // 这里先不起解码器，等布局完成（Dispatcher Loaded 优先级）再一次成型。
        // 最多让两轮：万一布局迟迟没有结果，第三轮照旧按原逻辑启动，绝不留下黑屏。
        var (areaW, areaH) = VideoAreaPixels();
        if ((areaW <= 0 || areaH <= 0) && _sizeDeferCount < 2)
        {
            _sizeDeferCount++;
            Log.Info($"[尺寸] 画面区域尚未布局完成（{areaW}×{areaH}），延后启动解码器，避免启动期重建两次");
            Dispatcher.BeginInvoke(new Action(() => ApplyVideoSize(true)),
                System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }
        _sizeDeferCount = 0;

        var (encW, encH, renW, renH) = ResolveVideoSize();
        bool same = encW == _encodeWidth && encH == _encodeHeight
                    && renW == _renderWidth && renH == _renderHeight;
        if (same)
        {
            // 尺寸没变但画面区域变了（窗口挪动/侧栏收起/换屏）：落点要跟着重算，
            // 否则画面会停在旧偏移上，边缘露出半截或被裁掉一条。
            ApplyImageGeometry(_renderWidth, _renderHeight);
            return;
        }

        // 启动静默期：会话刚起来这会儿，窗口布局还没定型（先 0×0、再 1448×904），
        // 渲染尺寸会跟着变一次。编码尺寸没变就只是"本机画多大"的问题，没必要为了它
        // 把解码器推倒重建——重建要重新等关键帧，用户看到的就是"连接要等五六秒"。
        // 静默期内先沿用当前解码面（界面按比例拉伸显示，画面照样能看），
        // 等静默期结束再一次性按最终尺寸重对齐（那时画面已在，旧画面保留到新帧）。
        long nowTicks = Environment.TickCount64;
        bool encSame = encW == _encodeWidth && encH == _encodeHeight && _encodeWidth > 0;
        if (encSame && nowTicks < _videoSettleUntil)
        {
            int waitMs = (int)Math.Min(_videoSettleUntil - nowTicks, 8000);
            Log.Info($"[尺寸] 启动静默期内渲染尺寸 {_renderWidth}×{_renderHeight} → {renW}×{renH}："
                     + $"先不重建解码器（{waitMs}ms 后按最终尺寸重对齐，期间界面拉伸显示）");
            ScheduleSizeRecheck(waitMs);
            return;
        }

        // 真机教训：画面区域是在"第一帧到了、渲染面建出来"之后才被布局算出来的，
        // 所以帧还没上屏时切尺寸，必然要重新等一次关键帧——用户看到就是"连接要等五六秒"。
        // 首帧还没到就一律不动解码器；首帧刚到（1.2 秒内）也先按住，等画面稳住再切。
        if (encSame && _encodeWidth > 0 && _sizeRecheckBudget > 0)
        {
            long first = Interlocked.Read(ref _firstFrameTicks);
            long sinceFirst = first == 0 ? -1 : nowTicks - first;
            if (first == 0 || sinceFirst < 1200)
            {
                _sizeRecheckBudget--;
                int waitMs = first == 0 ? 400 : (int)Math.Max(200, 1200 - sinceFirst);
                Log.Info(first == 0
                    ? $"[尺寸] 首帧未到，渲染尺寸 {renW}×{renH} 暂不重建解码器（{waitMs}ms 后复查）"
                    : $"[尺寸] 首帧刚到 {sinceFirst}ms，渲染尺寸 {renW}×{renH} 暂不重建（{waitMs}ms 后复查）");
                ScheduleSizeRecheck(waitMs);
                return;
            }
        }

        // 第一次给这个会话起解码器，就是"连接开始"。从这里往后 4.5 秒算启动静默期：
        // 比布局定型（约 1.4 秒）+ 首帧（约 2.2 秒）都长，足够让第一帧先上屏。
        if (_encodeWidth == 0)
        {
            _videoSettleUntil = nowTicks + 4500;
            Interlocked.Exchange(ref _firstFrameTicks, 0);
            _sizeRecheckBudget = 20;
        }
        _encodeWidth = encW;
        _encodeHeight = encH;
        _renderWidth = renW;
        _renderHeight = renH;
        if (!force) _rescaleCount++;

        // 解码端必须按“实际到达的帧尺寸”出图：原始分辨率下由本机缩放，端侧缩放时两者一致
        pipeline.Start(encW, encH, _videoCodec, renW, renH, _trueColor);
        // 画面控件按"整数物理像素"摆位：解码面尺寸 = 屏幕上真实占的像素，
        // 合成器只做 1:1 贴图，不再二次重采样（窗口全屏/最大化/拖拽/跨 DPI 都同一套算法）。
        ApplyImageGeometry(renW, renH);
        // 解码管线重建骨架行：已喂帧/出帧/argv 管线未对外暴露，记 N/A，不编数字。
        ClientDiag.Cut($"解码重建：原因=画面尺寸变更/会话建立 已喂帧=N/A 出帧=N/A argv=N/A 渲染={renW}×{renH}");

        // 用户显式选了分辨率档时，编码尺寸已经由被控端按虚拟屏实际像素决定（_nativeWidth/_nativeHeight
        // 就是 DisplayInfo 回传的实测值）。客户端这里只发一次 0×0 把可能残留的缩放锁解开，
        // 之后一律不再下发"更小的目标尺寸"——这是"界面标 A 实际传 B"的源头。
        if (_sentOutputW != 0 || _sentOutputH != 0)
        {
            _sentOutputW = 0;
            _sentOutputH = 0;
            _session?.SendOutputSize(0, 0);
            _session?.RequestKeyframe();
            Log.Info("[尺寸] 客户端不再下发缩放尺寸：编码尺寸只认被控端屏实际像素");
        }

        Log.Info($"画面 编码 {encW}×{encH} / 渲染 {renW}×{renH}" +
                 $"（远端 {_nativeWidth}×{_nativeHeight}，模式 {_outputMode}）");

        // 侧栏那行"→ W × H"取的就是这套尺寸，改完必须立刻跟着刷，
        // 否则会出现"下拉写着 1920×1080、旁边还写着 2560×1600"的自相矛盾
        UpdateOutputModeText();
    }

    /// <summary>用户显式选档时请求的超级屏尺寸；跟随被控端（Native）返回 (0,0)。</summary>
    private (int W, int H) RequestedOutputSize()
    {
        switch (_outputMode)
        {
            case OutputMode.Custom: return (_customResW, _customResH);
            case OutputMode.ClientScreen: return ClientScreenSize();
            default: return (0, 0);
        }
    }

    /// <summary>
    /// 编码尺寸（远端要传多少像素）与渲染尺寸（本机画多少像素）分开算。
    /// 编码尺寸取被控端当前屏实际像素；渲染面 = FitInto(enc, 画面区域) 等比 contain + 黑边。
    /// </summary>
    private (int EncW, int EncH, int RenW, int RenH) ResolveVideoSize()
    {
        // 尺寸策略已抽到 Shared/Video/RenderSizePolicy（纯函数、有单测）：这里只负责取输入。
        // 注意（P1-7）：Resolve 返回的 RenW/RenH（pct 缩放 + 渲染上限收小）在当前主路径被旁路——
        // 策略层 pct/像素预算收小暂未启用（Hold，缺高帧率档真机实测证据），渲染面统一由下面的
        // FitInto(enc, 区域) 决定。这里只取它算出的编码尺寸，渲染结果丢弃。
        // LR_MAX_RENDER 渲染上限环境变量仍透传给策略层；收小策略恢复前它不影响最终渲染面。
        int maxRender = LanRemote.Shared.Video.RenderSizePolicy.DefaultMaxRenderWidth;
        if (int.TryParse(Environment.GetEnvironmentVariable("LR_MAX_RENDER"), out int mr) && mr >= 640)
        {
            maxRender = mr;
        }

        var (encW, encH, _, _) = LanRemote.Shared.Video.RenderSizePolicy.Resolve(
            _nativeWidth, _nativeHeight, LanRemote.Shared.Video.OutputSizeMode.Native,
            _outputScale, 0, 0, maxRender);

        // 渲染面必须严格等于"编码帧的宽高比"：装不下就等比缩到能装下的最大尺寸，差出来的那一维
        // 留黑边（letterbox），绝不允许宽高各自独立夹取。
        // 旧写法 `renW = Math.Min(renW, vw); renH = Math.Min(renH, vh);` 是"改分辨率变成拉宽高比"
        // 的根（现场 16:9 的帧被塞进 16:10 画面盒，比例当场被改掉）。这里先按 1:1 兜底，
        // 再用 FitInto 按同一个 k 等比收；收小结果不超过画面区域实际像素。
        int renW = encW;
        int renH = encH;
        var (vw, vh) = VideoAreaPixels();
        // FitDisplay 同时给出"画面在区域里的整数像素落点"：宽高偶数、居中偏移取整。
        // 客户端拿这套数字把 Image 摆到整数物理像素上（ApplyImageGeometry），
        // 合成器就不再对整幅画面做一次半像素重采样——这是"像素对齐"的唯一实现点。
        var rect = LanRemote.Shared.Video.RenderSizePolicy.FitDisplay(encW, encH, vw, vh);
        if (!rect.IsEmpty)
        {
            renW = rect.W;
            renH = rect.H;
            _displayRect = rect;
        }
        else
        {
            _displayRect = new LanRemote.Shared.Video.RenderSizePolicy.DisplayRect(0, 0, renW, renH);
        }

        // 硬约束（2026-12-18）：渲染面永不许大于帧尺寸。
        // 渲染面每大一圈，ffmpeg 就要为每帧多拷一份更大尺寸的缓冲（4K 一帧 BGRA ≈33MB），
        // 在"放大显示"的窗口里这就是"越大越卡"的来源。装得下就 1:1、只做居中，
        // 这条不依赖 FitDisplay 的实现细节，任何上游（百分比缩放/渲染上限/未来新路径）改出
        // 大于帧尺寸的结果，都在这里被夹回并按 1:1 居中。
        if (renW > encW || renH > encH)
        {
            int cw = Math.Min(renW, encW) & ~1;
            int ch = Math.Min(renH, encH) & ~1;
            int cx = Math.Max(0, (vw - cw) / 2);
            int cy = Math.Max(0, (vh - ch) / 2);
            Log.Warn($"[渲染面] 渲染面 {renW}×{renH} 超过帧尺寸 {encW}×{encH}（画面区域 {vw}×{vh}）"
                     + $" → 按 1:1 显示 {cw}×{ch} 居中 ({cx},{cy})，不做放大拷贝");
            renW = cw;
            renH = ch;
            _displayRect = new LanRemote.Shared.Video.RenderSizePolicy.DisplayRect(cx, cy, cw, ch);
        }

        Log.Info($"[渲染面] 编码 {encW}×{encH} → 渲染 {renW}×{renH}"
                 + $"（比例 {(double)renW / renH:F4} / 编码 {(double)encW / encH:F4}，画面区域 {vw}×{vh}，"
                 + $"落点 ({_displayRect.X},{_displayRect.Y})，"
                 + $"{(renW == encW && renH == encH ? "1:1 不缩放" : "等比缩放 + 黑边")}）");

        return (encW, encH, renW, renH);
    }

    /// <summary>画面区域（不是窗口）的实际像素尺寸，已按 DPI 折算成物理像素。</summary>
    private (int W, int H) VideoAreaPixels()
    {
        // 必须量"容纳画面的舞台"而不是画面控件本身：画面控件自 2026-12-18 起按 1:1 像素对齐
        // 摆放（Stretch=None + 显式宽高），它的尺寸就是当前显示尺寸，拿它当区域会把自己锁死，
        // 窗口变大后永远算不出新的可用区域。
        var host = (FrameworkElement?)_stage ?? _image;
        if (host == null) return (0, 0);

        double sx = 1, sy = 1;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(host);
            sx = dpi.DpiScaleX;
            sy = dpi.DpiScaleY;
        }
        catch
        {
            // 还没进视觉树，按 100% 算
        }

        int w = (int)(host.ActualWidth * sx) & ~1;
        int h = (int)(host.ActualHeight * sy) & ~1;
        return (w, h);
    }

    /// <summary>
    /// 协商编码尺寸的<b>唯一事实源</b>：取 <see cref="_encodeWidth"/>/<see cref="_encodeHeight"/>
    /// （握手/分辨率协商出的编码尺寸，以及管线回抛的流尺寸）。注意：当前没有 SPS/帧头回传路径，
    /// 这里不是"实测到达帧尺寸"；解码输出的渲染面尺寸在 <see cref="_videoWidth"/>/<see cref="_videoHeight"/>，
    /// 界面标「渲染/画面」时不要从这里取。状态栏 / 侧栏 / 诊断包凡标「编码」的行一律从这里取。
    /// </summary>
    private (int W, int H) ActualEncodeSize()
    {
        return (_encodeWidth, _encodeHeight);
    }

    /// <summary>
    /// 窗口所在显示器的真实物理像素（不是 DIP）。跨不同分辨率/DPI 显示器时取当前窗口所在那块，
    /// 而不是写死主屏——否则把窗口拖到副屏后「跟随当前显示屏」和全屏比例都会按主屏算错。
    ///
    /// 2026-12-18 修正：以前只用 GetMonitorInfo 的 rcMonitor，本进程（系统 DPI 感知）拿到的
    /// 是 Windows **虚拟化**后的尺寸（按 系统DPI/该屏DPI 缩放）：3440×1440 报成 2752×1152、
    /// 3840×2160@150% 报成 3200×1800，然后真的按错尺寸去建虚拟屏。
    /// 现在第一优先按<b>设备名读当前显示模式</b>（EnumDisplaySettingsW 是物理像素，与进程 DPI 无关），
    /// 读不到才退回"rcMonitor × 该屏 DPI / 系统 DPI"的换算。
    /// </summary>
    private (int W, int H) ClientScreenSize()
    {
        try
        {
            IntPtr hwnd = _hwndSource?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero) hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                IntPtr monitor = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
                if (monitor != IntPtr.Zero)
                {
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    bool haveInfo = GetMonitorInfo(monitor, ref mi);
                    int vw = haveInfo ? mi.rcMonitor.Right - mi.rcMonitor.Left : 0;
                    int vh = haveInfo ? mi.rcMonitor.Bottom - mi.rcMonitor.Top : 0;

                    // 一、按设备名读当前模式：物理像素 + 该屏真实刷新率，不经 DPI 虚拟化
                    if (TryMonitorModeByDevice(monitor, out int pw, out int ph, out int phz, out string device)
                        && pw >= 320 && ph >= 200)
                    {
                        if (_lastClientScreenFixLogDpi != (uint)(pw * 100000 + ph))
                        {
                            _lastClientScreenFixLogDpi = (uint)(pw * 100000 + ph);
                            Log.Info($"[跟随] 显示器物理尺寸：{device} {pw}×{ph}@{phz}Hz"
                                     + (haveInfo && (vw != pw || vh != ph) ? $"（rcMonitor 虚拟化后报的是 {vw}×{vh}，已按设备模式纠正）" : ""));
                        }
                        return (pw & ~1, ph & ~1);
                    }

                    if (haveInfo)
                    {
                        int mw = vw, mh = vh;

                        // 二、退回 DPI 换算：虚拟化系数 = 该屏 DPI / 系统 DPI
                        double k = MonitorPhysicalScale(monitor, out uint monDpi, out uint sysDpi);
                        if (k > 0 && Math.Abs(k - 1.0) > 0.001)
                        {
                            mw = (int)Math.Round(mw * k);
                            mh = (int)Math.Round(mh * k);
                            if (_lastClientScreenFixLogDpi != monDpi)
                            {
                                _lastClientScreenFixLogDpi = monDpi;
                                Log.Info($"[跟随] 显示器物理尺寸换算：虚拟化后 {vw}×{vh}"
                                         + $" × {k:F4}（本屏 {monDpi / 100.0:F2}× / 系统 {sysDpi / 100.0:F2}×）→ 物理 {mw}×{mh}");
                            }
                        }

                        if (mw >= 320 && mh >= 200) return (mw & ~1, mh & ~1);
                    }
                }
            }
        }
        catch
        {
            // 还没建 HWND/正在关闭：退回系统指标
        }

        int w = GetSystemMetrics(0);
        int h = GetSystemMetrics(1);
        if (w <= 0 || h <= 0) return (1920, 1080);
        return (w & ~1, h & ~1);
    }

    /// <summary>
    /// 读某块显示器的当前显示模式（物理像素 + Hz）。走「显示器 → 设备名 → EnumDisplaySettingsW」，
    /// 这条路不看进程 DPI 感知级别，系统 DPI 感知/不感知进程拿到的都是物理像素。
    /// </summary>
    private static bool TryMonitorModeByDevice(IntPtr monitor, out int width, out int height, out int hz, out string device)
    {
        width = 0;
        height = 0;
        hz = 0;
        device = string.Empty;
        try
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfoW(monitor, ref info)) return false;
            if (string.IsNullOrWhiteSpace(info.szDevice)) return false;

            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (!EnumDisplaySettingsW(info.szDevice, ENUM_CURRENT_SETTINGS, ref dm)) return false;

            device = info.szDevice;
            width = (int)dm.dmPelsWidth;
            height = (int)dm.dmPelsHeight;
            hz = (int)dm.dmDisplayFrequency;
            return width > 0 && height > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>虚拟化尺寸 → 物理尺寸的换算系数 = 该屏 DPI / 系统 DPI。取不到时返回 1（表示"无需换算"）。</summary>
    private static double MonitorPhysicalScale(IntPtr monitor, out uint monitorDpi, out uint systemDpi)
    {
        monitorDpi = 0;
        systemDpi = 0;
        try
        {
            if (GetDpiForMonitor(monitor, 0, out uint dx, out _) == 0 && dx > 0) monitorDpi = dx;
        }
        catch
        {
            // shcore 不可用（Win7 等）：下面按 1 处理
        }
        try { systemDpi = GetDpiForSystem(); } catch { systemDpi = 0; }

        if (monitorDpi == 0 || systemDpi == 0) return 1.0;
        return (double)monitorDpi / systemDpi;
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

        // 原生比例的小档留两档：同一块屏想省带宽时用（比例严格不变）。
        // 取整必须 AwayFromZero：默认的银行家舍入会把 3440×0.75=2580（322.5×8）舍成 2576，
        // 落到一个 16:10 屏上根本没这条模式的怪尺寸上（2026-12-21 用户就点到过这一档）。
        foreach (double k in new[] { 0.75, 0.5 })
        {
            int w = Math.Max(640, (int)Math.Round(nw * k / 8.0, MidpointRounding.AwayFromZero) * 8);
            int h = Math.Max(400, (int)Math.Round(nh * k / 8.0, MidpointRounding.AwayFromZero) * 8);
            if (!list.Contains((w, h))) list.Add((w, h));
        }

        return list;
    }

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 全屏/最大化/还原/拖拽缩放/跨 DPI 屏幕移动都会改变画面区域；统一交给去抖对齐
        // （最小化期间不重建解码器，恢复后再按最终区域重排）。
        NoteLayoutChanged("stage");
    }

    // ─────────────────────────── 渲染 ───────────────────────────

    public void OnVideoSize(int streamW, int streamH, int renderW, int renderH)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnVideoSize(streamW, streamH, renderW, renderH)));
            return;
        }

        // 流（协商编码）尺寸：管线 _width/_height，不是实测到达帧尺寸（无 SPS 回传路径）。
        _encodeWidth = streamW;
        _encodeHeight = streamH;
        // 渲染面尺寸：解码输出尺寸，画面绘制与坐标映射都走这套（渲染空间）。
        _videoWidth = renderW;
        _videoHeight = renderH;

        ResetCursorForNewSize();

        // P0-A 保帧：这里**不再**立刻换一张空白 WriteableBitmap。
        // 以前的做法是"尺寸一变就换图"——用户在新管道吐出第一帧之前，看到的就是一张纯黑的图，
        // 看起来和断链一模一样。现在只记下目标尺寸，真正的换图放到 RenderPending 里
        // （"换图 + 写帧"在同一个 UI 节拍内完成，中间没有空白期，旧画面一直挂到新尺寸的第一帧到达）。
    }

    /// <summary>
    /// 把画面控件摆到"整数物理像素"上：宽高按 DPI 折成 DIP，居中偏移取整后再折成 DIP，
    /// 并关掉 WPF 的等比拉伸（Stretch=None）——解码面尺寸已经等于屏幕上真实占的像素，
    /// 多拉伸一次只会引入一次重采样，表现为文字发虚、细线变灰、动态画面有轻微抖动。
    /// 全屏 / 最大化还原 / 最小化恢复 / 拖拽改大小 / 跨不同分辨率与 DPI 的显示器，全部走这一条。
    /// </summary>
    private void ApplyImageGeometry(int dispW, int dispH)
    {
        var image = _image;
        if (image == null) return;

        double sx = 1, sy = 1;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(image);
            sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
        }
        catch
        {
            // 还没进视觉树：按 100%
        }

        // 几何只由"当前这一帧多大 + 舞台多大"决定，不认任何缓存的旧尺寸。
        // 之前按 _displayRect 复用的写法在最大化/还原/换分辨率连发时会用到过期矩形：
        // 舞台已经缩回去、画面还按大尺寸摆，右侧与底部被裁掉一条。
        var (areaW, areaH) = VideoAreaPixels();
        var bmp = _bitmap;
        int frameW = bmp?.PixelWidth ?? dispW;
        int frameH = bmp?.PixelHeight ?? dispH;
        if (frameW <= 0 || frameH <= 0) return;

        var rect = LanRemote.Shared.Video.RenderSizePolicy.FitDisplay(frameW, frameH, areaW, areaH);
        if (rect.IsEmpty) return;

        bool oneToOne = rect.W == frameW && rect.H == frameH;
        // 帧尺寸正好等于画框：合成器完全不用重采样（画框 px == 帧 px，Fill 就是 1:1 拷贝）。
        // 这里刻意不用 Stretch=None：实测 Stretch=None 时 WPF 会把 Image 的 RenderSize 摆回
        // "源位图自然尺寸"（2026-12-18：Arrange 进去 1158.4 DIP，RenderSize 出来 1448 DIP），
        // 显式宽高被无视，画面比舞台大 25%、右边和下边被裁；改 Fill 后宽高才真正生效。
        if (image.Stretch != Stretch.Fill) image.Stretch = Stretch.Fill;
        image.HorizontalAlignment = HorizontalAlignment.Left;
        image.VerticalAlignment = VerticalAlignment.Top;
        // 1:1 贴图：最近邻就是逐像素拷贝，任何滤波都会把边缘糊掉半个像素。
        if (RenderOptions.GetBitmapScalingMode(image) != BitmapScalingMode.NearestNeighbor)
        {
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        }

        double w = rect.W / sx;
        double h = rect.H / sy;
        double mx = rect.X / sx;
        double my = rect.Y / sy;
        double beforeW = image.Width, beforeH = image.Height;
        if (double.IsNaN(image.Width) || Math.Abs(image.Width - w) > 0.01) image.Width = w;
        if (double.IsNaN(image.Height) || Math.Abs(image.Height - h) > 0.01) image.Height = h;

        var margin = image.Margin;
        if (Math.Abs(margin.Left - mx) > 0.01 || Math.Abs(margin.Top - my) > 0.01)
        {
            image.Margin = new Thickness(mx, my, 0, 0);
        }

        // 不再手工 measure/arrange：2026-12-18 试过一次同步 Arrange，结果把布局状态打乱
        // （RenderSize 直接变 0，画面消失）。宽高一写进去，WPF 自己那一趟布局就摆正了，
        // 真正需要兜的是"DPI 读到的比实际小一档"，那条由像素自检 + 重摆自愈负责。
        Log.Info($"[几何] 帧 {frameW}×{frameH} + 舞台 {areaW}×{areaH} → 画框 {rect.W}×{rect.H}@({rect.X},{rect.Y})，"
                 + $"DPI {sx:F2}×{sy:F2}，Width {beforeW:F2}→{w:F2} Height {beforeH:F2}→{h:F2} 偏移 {mx:F2},{my:F2}，"
                 + $"{(oneToOne ? "1:1" : $"过渡 {(double)rect.W / frameW:F4}×")}");

        _displayRect = rect;
        _placedTargetW = frameW;
        _placedTargetH = frameH;
        _placedRect = rect;

        // 布局已经在上面同步落过一次；这里只排检查，不再动尺寸。
        QueuePixelCheck(rect.W, rect.H);
    }

    private int _placedTargetW;
    private int _placedTargetH;
    private LanRemote.Shared.Video.RenderSizePolicy.DisplayRect _placedRect;

    /// <summary>
    /// 真机像素自检：布局跑完后回头量"这次到底占了多少设备像素、落点是不是整数"。
    /// 上面所有算术都会过一遍 DIP→设备像素的换算，只有量出来的 ActualWidth×DPI 才作数；
    /// 每次几何变化记一条，最大/全屏/还原/拖动/换屏都能在日志里对上号。
    /// </summary>
    private void QueuePixelCheck(int dispW, int dispH)
    {
        // 只记"待测"，真正量在 250ms 之后：改 Width 要等下一趟布局才生效，
        // 窗口在最大化/全屏的过渡里还会连着触发几次几何变化，防抖后只量最终态一次。
        _pendingCheckW = dispW;
        _pendingCheckH = dispH;
        if (_pixelCheckTimer == null)
        {
            _pixelCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _pixelCheckTimer.Tick += (_, _) =>
            {
                _pixelCheckTimer!.Stop();
                if (_pendingCheckW > 0) VerifyImageGeometry(_pendingCheckW, _pendingCheckH);
            };
        }
        _pixelCheckTimer.Stop();
        _pixelCheckTimer.Start();
    }

    private DispatcherTimer? _pixelCheckTimer;
    private int _pendingCheckW;
    private int _pendingCheckH;
    private bool _frameSizeMismatchLogged;

    private void VerifyImageGeometry(int dispW, int dispH)
    {
        var image = _image;
        var stage = _stage;
        if (image == null || stage == null || dispW <= 0 || dispH <= 0) return;

        double sx = 1, sy = 1;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(image);
            sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
        }
        catch
        {
            // 还没进视觉树，按 100%
        }

        double devW = image.ActualWidth * sx;
        double devH = image.ActualHeight * sy;

        double offX = double.NaN, offY = double.NaN;
        try
        {
            var dip = image.TransformToAncestor(stage).Transform(new Point(0, 0));
            offX = dip.X * sx;
            offY = dip.Y * sy;
        }
        catch
        {
            // 祖先链还没建好，下面按"无法测量"记
        }

        var (areaW, areaH) = VideoAreaPixels();
        bool sizeOk = Math.Abs(devW - dispW) <= 0.51 && Math.Abs(devH - dispH) <= 0.51;
        bool offsetOk = !double.IsNaN(offX)
            && Math.Abs(offX - _placedRect.X) <= 0.51
            && Math.Abs(offY - _placedRect.Y) <= 0.51;
        // 落点必须落在整像素上：0.5 像素的偏差就等于整幅画面被插值糊了一遍
        bool integralOk = !double.IsNaN(offX)
            && Math.Abs(offX - Math.Round(offX)) <= 0.02
            && Math.Abs(offY - Math.Round(offY)) <= 0.02;

        // 解码面还没切到新尺寸时（最大化/全屏/换分辨率刚发生），画的是旧帧居中 1:1，
        // 尺寸对不上是预期的，标注"过渡"而不是记成偏差。
        bool transient = _placedTargetW > 0 && (dispW != _placedTargetW || dispH != _placedTargetH || _bitmap == null);

        string verdict = sizeOk && offsetOk && integralOk ? "通过" : (transient ? "过渡" : "偏差");
        string detail = (sizeOk ? "尺寸吻合" : $"尺寸差 {devW - dispW:F2}×{devH - dispH:F2}")
                        + " / " + (offsetOk ? "落点吻合" : $"落点差 {offX - _placedRect.X:F2},{offY - _placedRect.Y:F2}")
                        + " / " + (integralOk ? "整数落点" : $"非整落点 {offX - Math.Round(offX):F3},{offY - Math.Round(offY):F3}");

        int frameW = _bitmap?.PixelWidth ?? Math.Max(1, dispW);
        int frameH = _bitmap?.PixelHeight ?? Math.Max(1, dispH);
        Log.Info($"[像素自检] 帧 {frameW}×{frameH} → 画框 {dispW}×{dispH} px，实占 {devW:F2}×{devH:F2} px，"
                 + $"落点实测 ({offX:F2},{offY:F2}) 期望 ({_placedRect.X},{_placedRect.Y})，舞台 {areaW}×{areaH} px，"
                 + $"DPI {sx:F2}×{sy:F2}，缩放 {devW / frameW:F4}×，目标 {_placedTargetW}×{_placedTargetH} → {verdict}（{detail}）"
                 + $"［诊断 W={image.Width:F2} H={image.Height:F2} Render={image.RenderSize.Width:F2}×{image.RenderSize.Height:F2}"
                 + $" Desired={image.DesiredSize.Width:F2}×{image.DesiredSize.Height:F2}"
                 + $" Stage={stage.ActualWidth:F2}×{stage.ActualHeight:F2}"
                 + $" Win={ActualWidth:F2}×{ActualHeight:F2}］");

        // 自愈：确认是"偏差"（不是过渡）就说明 Width/Height 是按一个过期的 DPI 写下去的。
        // 2026-12-18 现场：窗口首次成型在 125% 屏上，GetDpi 那一刻还返回 1.00，Width 按 1448 DIP 写，
        // 实占 1810 设备像素 → 画面放大 1.25 倍、右边和下边被裁。这里按现在的 DPI 立刻重摆并复查。
        if ((sizeOk && offsetOk && integralOk))
        {
            _geometryRepairAttempts = 0;
        }
        else if (!transient && _geometryRepairAttempts < 2)
        {
            _geometryRepairAttempts++;
            Log.Info($"[像素自检] 按当前 DPI {sx:F2}×{sy:F2} 重摆一次（第 {_geometryRepairAttempts} 次）");
            ApplyImageGeometry(frameW, frameH);
        }
    }

    private int _geometryRepairAttempts;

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

    public void OnFrame(byte[] bgra, int length, int x, int y, int width, int height, uint ptsMs,
        uint frameSeq, uint captureMs, uint encodeOutMs, long arriveTicks)
    {
        Interlocked.Increment(ref _framesReceived);
        if (Interlocked.Read(ref _firstFrameTicks) == 0) Interlocked.Exchange(ref _firstFrameTicks, Environment.TickCount64);
        Interlocked.Exchange(ref _frameArriveTicks, Environment.TickCount64);
        long arriveQpc = PerfTrace.Enabled ? Stopwatch.GetTimestamp() : 0L;

        lock (_frameLock)
        {
            if (_pendingFrames.Count >= MaxPendingPaints)
            {
                var stale = _pendingFrames.Dequeue();
                ArrayPool<byte>.Shared.Return(stale.Buffer);
                Interlocked.Increment(ref _paintDropped);
            }

            _pendingFrames.Enqueue((bgra, length, x, y, width, height, ptsMs, arriveQpc, frameSeq, captureMs, encodeOutMs, arriveTicks));
        }

        // 不能只等 CompositionTarget.Rendering：WPF 在窗口无动画/未激活/副屏等场景会把
        // Rendering 节拍降到约 30Hz，解码 60fps 却只能每两帧上一帧，肉眼就是“一跳一跳”。
        // 帧一到就合并调度一次高优先级上屏；Rendering 仍保留为兜底（光标刷新与残留帧）。
        ScheduleRender();
    }

    /// <summary>画面渲染由帧到达合并调度，Rendering 只做兜底节拍（光标刷新与残留帧）。</summary>
    private void HookRenderLoop()
    {
        if (_renderHooked) return;
        _renderHooked = true;
        System.Windows.Media.CompositionTarget.Rendering += (_, _) => RenderPending();

        // 跨不同 DPI 的显示器拖动时，系统会在窗口落到新屏那一刻改 DPI：
        // 这里必须跟着重摆一次，否则 Width 仍是按旧 DPI 折算的 DIP，画面会放大/缩小到被裁。
        DpiChanged += (_, _) => ApplyImageGeometry(_videoWidth, _videoHeight);

        // 窗口拉伸/全屏/跨屏/最小化恢复后的渲染面对齐统一在 MainWindow.LayoutAlignment.cs
        // 里做去抖处理：拖拽过程不反复重建解码器，停稳/恢复后再按画面区域精确对齐一次。
        HookLayoutAlignment();
    }

    private void RenderPending()
    {
        Interlocked.Increment(ref _renderTicks);

        // 远端光标的绘制跟着刷新节拍走（发送在线程池，绘制必须在 UI 线程）
        PumpCursorVisual();

        // 全屏节拍日志：每 5 秒一条。帧耗时取最近一帧写图实测值（_renderCostMs），
        // GC2 次数前后对比即可看有没有每帧新建大对象；非全屏不打，免得刷日常日志。
        if (_fullscreen && Environment.TickCount64 - _lastFsPerfLogTicks > 5000)
        {
            _lastFsPerfLogTicks = Environment.TickCount64;
            Log.Info($"全屏：渲染 {_videoWidth}×{_videoHeight}，帧耗时 {_renderCostMs} ms，GC2 {GC.CollectionCount(2)}");
        }

        byte[]? buffer = null;
        int x = 0, y = 0, w = 0, h = 0;
        uint pts = 0;
        long arriveQpc = 0;
        uint seq = 0, captureMs = 0, encodeOutMs = 0;
        long arriveTicks = 0;

        lock (_frameLock)
        {
            if (_pendingFrames.Count == 0)
            {
                return;
            }

            // 积压到 2 帧以上才算“落后”，这时只留最新一帧、其余当场还池。
            // 2026-12-13 现场：解码稳定 59.4fps，但帧是成批到达（一次读进来 2 帧），
            // 只要队列 >1 就跳帧，等于每批丢一帧 → 实际只上屏 44~46fps，肉眼就是"不顺"。
            // 留 2 帧缓冲（最多 33ms）既保住顺滑，又不会像以前排 6 帧那样把延迟堆到 100ms。

            // 只按帧数兜底，不再按帧龄丢帧。
            // 试过"队头帧龄超过 2.5 个帧间隔就丢"：60fps 时阈值 25ms，而 WPF 节拍本身就 90~110/s，
            // 正常抖动就能撞上阈值 → 显示帧率从 59 掉到 44，比延迟那点收益糟糕得多，已回退。
            // 延迟仍由这条兜住：最多排 2 帧，超出就丢最老的。
            // drop-to-latest 第二道闸：待绘队列也按帧龄丢。帧龄 >300ms 的帧画出来就是"旧画面"，
            // 无论队列长短都直接还池，直到队头回到 300ms 内（或只剩 1 帧）。
            // ⚠ 帧龄只用本地 arriveTicks 算：EncodeOutMs 是被控端时刻轴，跨机器相减等于对比两台机器的
            // 开机时刻，只要差几百毫秒就会把每一帧都判超龄、一秒钟丢一百多帧。
            // 2026-12-16 的"显示 46~78 fps / 帧龄超限丢 1000+"就是这一条。
            while (_pendingFrames.Count > 1)
            {
                var head = _pendingFrames.Peek();
                long headAgeMs = head.ArriveTicks == 0 ? -1 : Environment.TickCount64 - head.ArriveTicks;
                if (headAgeMs <= 300) break;
                var staleAge = _pendingFrames.Dequeue();
                ArrayPool<byte>.Shared.Return(staleAge.Buffer);
                Interlocked.Increment(ref _paintDropped);
                Interlocked.Increment(ref _paintDroppedStale);
            }

            // 每拍只画"最新的那一帧"，队列里更老的当场还池。
            // 2026-12-16 现场：解码已经 120.0 fps，但显示只有 92~95，且每秒还在丢 25 帧——
            // 因为合成节拍实测只有 115~117/s，而画的是队头：只要一次读进来两帧，队头永远慢一帧，
            // 既多背 16ms 延迟，又把"这一拍本该显示的那帧"挤成丢弃。
            // 画最新一帧：显示上限=节拍频率（115→可达 115），延迟降到 16ms 一档，丢的都是真正被超越的旧帧。
            // 平滑性由 WPF 自身承接上一帧保证（没有新帧时这一拍什么都不画，画面保持不动，不会闪）。
            while (_pendingFrames.Count > 1)
            {
                var superseded = _pendingFrames.Dequeue();
                ArrayPool<byte>.Shared.Return(superseded.Buffer);
                Interlocked.Increment(ref _paintDropped);
            }

            (buffer, _, x, y, w, h, pts, arriveQpc, seq, captureMs, encodeOutMs, arriveTicks) = _pendingFrames.Dequeue();
        }

        try
        {
            // P0-A 保帧：尺寸变了才换图，而且换图与写帧在同一个 UI 节拍里完成。
            int needW = _videoWidth > 0 ? _videoWidth : w;
            int needH = _videoHeight > 0 ? _videoHeight : h;
            // 2026-12-18 切 1080P 档现场：协商渲染面已经报出 1158×650，但 _videoWidth 仍停在旧的 1158×724，
            // 而解码器早就以 1158×650 出帧——结果 650 行内容被写进 724 行的旧图，底部留一条旧画面、
            // 画面整体上移 37px。真到这一步就该以"这一帧的实际尺寸"为准：
            // 全幅帧（x=y=0）与渲染面不一致时直接按帧尺寸换图，并顺手记一条告警标记来源。
            if (x == 0 && y == 0 && w > 0 && h > 0 && (w != needW || h != needH))
            {
                if (!_frameSizeMismatchLogged)
                {
                    _frameSizeMismatchLogged = true;
                    Log.Warn($"[渲染面] 到帧 {w}×{h} 与协商渲染面 {needW}×{needH} 不一致：以帧为准换图（后续同类不再记）");
                }
                needW = w;
                needH = h;
            }
            else if (x == 0 && y == 0 && w == needW && h == needH)
            {
                _frameSizeMismatchLogged = false;
            }
            var bitmap = _bitmap;
            if (needW > 0 && needH > 0
                && (bitmap == null || bitmap.PixelWidth != needW || bitmap.PixelHeight != needH))
            {
                var previous = bitmap;
                bitmap = EnsureBitmap(needW, needH);
                // 换了张新尺寸的图：几何按"新帧 + 当前舞台"重算一次，
                // 否则画面会停在旧尺寸上（最大化/切换分辨率后只剩中间一小块）。
                if (!ReferenceEquals(previous, bitmap)) ApplyImageGeometry(needW, needH);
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

                // 交付延迟只认"本机收到→画上屏"这一段。
                // 以前用的是 pts（被控端把采集时刻搬到控制端时间轴上，靠握手/心跳估偏移）：
                // 偏移一旦漂移，HUD 就报 1.2 秒的假延迟，自愈逻辑跟着每 12 秒重开一次解码器，
                // 解码器每次重开又要等关键帧 → 实测把 120 档生生拖到 68 fps（2026-12-16）。
                // 网络段+采集段的真实耗时由 RTT 与 e2e 分段另算，这里只报我们能负责的那一段。
                if (arriveTicks > 0)
                {
                    int felt = (int)(Environment.TickCount64 - arriveTicks);
                    if (felt >= 0 && felt < 10_000) { _videoLatencyMs = felt; _perfAge.Add(felt * 1000L); }
                }

                // e2e 分段：收到→上屏 + 真 e2e 在这一帧闭合；CaptureMs=0 时聚合内部按 N/A，不给 0 读数。
                long paintTicks = Environment.TickCount64;
                _pipeline?.E2e.OnPaint(captureMs, arriveTicks, paintTicks);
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
                    // 本机解码器卡住/出僵属于撕裂/花屏类重建：记一次 Tear，再记一条解码重建骨架行
                    ClientDiag.Tear($"本机解码器卡住，{idleMs}ms 无新帧，重开解码器");
                    ClientDiag.Cut("解码重建：原因=本机自愈重开解码器 已喂帧=N/A 出帧=N/A argv=N/A");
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
            ClientDiag.Cut($"解码重建：原因=被控端管线重建（{idleMs}ms 无新帧） 已喂帧=N/A 出帧=N/A argv=N/A");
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

            // 帧率塌陷（与延迟那条独立）：4:4:4 的代价不只是延迟，更常见的是"延迟很好、帧率没了"。
            // 现场实测（被控端 MENGYAN 同时全屏运行 GF2_Exilium，nvidia-smi：SM 95%、
            // encoder 仅 23%、功耗 123.1W/130W 顶墙）：同一台机器同一个游戏，
            //   4:2:0 GPU 直通（ddagrab→NVENC 零回读）  编码出帧 52fps
            //   4:4:4 CPU 回读（hwdownload+yuv444p）    编码出帧 36fps
            // 而两种情况下"画面延迟"都只有 16ms、RTT 0ms —— 上面那条 >300ms 的判据
            // 全程不触发，用户只会觉得"卡"，软件却认为一切正常。
            // 所以帧率也要单独盯：连续 3 秒低于目标的 80% 就收回开关。
            // 0.8 这个阈值的依据：4:2:0 实测 52/60=87% 不该误判；4:4:4 实测 36/60=60% 必须判出。
            bool fpsStarved = _targetFps > 0 && _fpsShow > 0 && _fpsShow < _targetFps * 0.8;
            if (fpsStarved) _trueColorFpsSlowTicks++;
            else _trueColorFpsSlowTicks = 0;

            if (_trueColorSlowTicks >= 3 || _trueColorFpsSlowTicks >= 3)
            {
                bool byLatency = _trueColorSlowTicks >= 3;
                string why = byLatency
                    ? "延迟超过 300ms"
                    : $"显示只有 {_fpsShow:F0}fps（目标 {_targetFps}fps）";
                _trueColorSlowTicks = 0;
                _trueColorFpsSlowTicks = 0;
                _trueColor = false;
                _trueColorSwitch.IsChecked = false;
                _settings.TrueColor = false;
                DeviceStore.Save(_settings);
                trueColorSession.SendQuality(_targetFps, 0, forceKeyframe: true, trueColor: false);
                ShowToast($"真彩 4:4:4 {why}，已自动关掉（这台被控端跑不动 4:4:4，回到 4:2:0 省一半码率）");
                UpdateStats();
            }
        }
        else
        {
            _trueColorFpsSlowTicks = 0;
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
                    ClientDiag.Tear($"延迟积压 {_videoLatencyMs}ms，本地丢弃积压并重开解码器");
                    ClientDiag.Cut("解码重建：原因=积压自愈重开解码器 已喂帧=N/A 出帧=N/A argv=N/A");
                }
                else
                {
                    healSession.SendControl(ControlAction.RestartVideo);
                    ClientDiag.Cut("解码重建：原因=被控端管线重建（积压自愈） 已喂帧=N/A 出帧=N/A argv=N/A");
                }
            }
        }

        var session = _session;
        if (session is not { IsConnected: true }) return;
        // 诊断开关：LR_NOADAPT=1 时冻结自适应，用来单独量"解码端到底能跑多少帧"。
        if (Environment.GetEnvironmentVariable("LR_NOADAPT") == "1") return;
        if (_autoQualitySwitch.IsChecked != true) return;
        if (Environment.TickCount64 - _lastQualityChange < 6000) return;

        // 改分辨率后的头十几秒画面本来就会抖（被控端重建编码器 + 补关键帧 + 本机重建解码器），
        // 这段延迟峰值不能算"链路变差"。实测 1080p 一进去就被从 60 降到 50，
        // 然后要再等 15 秒兜底自愈才爬回来，用户看到的就是"切个分辨率帧率莫名掉了"。
        if (Environment.TickCount64 - _lastDisplayModeTicks < 12_000) return;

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
    private void UpdateOverlay(int rttMs, int videoLatency, int netLatency, int kbps, long presented, int resolutionP, bool videoStale = false)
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
        _ovFrame.Text = videoLatency < 0
            ? "— ms"
            : videoStale ? $"{videoLatency} ms（陈旧）" : $"{videoLatency} ms";

        double loss = _inputEchoSeq > 0 ? _inputDropped * 100.0 / _inputEchoSeq : 0;
        _ovLoss.Text = $"{loss:F1}%";

        _ovResolution.Text = resolutionP > 0 ? $"{resolutionP}P" : "—";
        double ovMbPerMin = kbps / 8.0 / 1024.0 * 60.0;
        _ovTraffic.Text = ovMbPerMin < 0.1 ? "— MB/分" : $"{ovMbPerMin:F0} MB/分";

        // e2e 一行：无样本显示 —，不显示 0；有样本给 p50/p95（ms）。
        _ovE2e.Text = _e2eStat.Count == 0
            ? "—"
            : $"e2e p{_e2eStat.P50 / 1000.0:F1} / p{_e2eStat.P95 / 1000.0:F1} ms";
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
        long kfReq = _pipeline?.KeyframeRequested ?? 0;
        long kfRcv = _pipeline?.KeyframeReceived ?? 0;

        // 状态栏尺寸：原生尺寸 + 协商编码尺寸（编码取唯一事实源 ActualEncodeSize()；
        // 该值为协商编码尺寸，无 SPS 实测回传，渲染面在 _videoWidth/_videoHeight）。
        var (actualW, actualH) = ActualEncodeSize();
        string resolution = $"原生 {_nativeWidth}×{_nativeHeight}";
        if (actualW > 0 && (actualW != _nativeWidth || actualH != _nativeHeight))
        {
            resolution += $" → {actualW}×{actualH}";
        }

        _resolutionText.Text = resolution;

        // 切档看门狗：发了新分辨率 6 秒还出不来画面（解码吃不下/被控端拒绝了这一档），
        // 就退回被控端原生。宁可让用户看到"这一档没成、回到原样"，也不能把他冻在一块旧画面上。
        if (_modeSwitchDeadline > 0)
        {
            long gotFrames = frames - _modeSwitchBaseFrames;
            bool sizeMatched = actualW == _modeSwitchWantW && actualH == _modeSwitchWantH;
            if ((sizeMatched && gotFrames >= 3) || gotFrames >= 15)
            {
                _modeSwitchDeadline = 0;
                Log.Info($"切档确认：{actualW}×{actualH} 已出画面（{gotFrames} 帧）");
            }
            else if (nowTicks > _modeSwitchDeadline)
            {
                _modeSwitchDeadline = 0;
                // 2026-12-21 现场：用户选了「其他分辨率」里按原生等比派生的一档（2576×1080），
                // 被控端建不出这个精确模式，这里一退「跟随被控端」就把虚拟屏摘掉了，
                // 用户感受是「切个分辨率就退出虚拟屏、没办法进行下一步」。
                // 修正：当前处在超级屏（虚拟屏）档位时，这一档没出画面只提示、不退回物理屏，
                // 虚拟屏原样保留，用户可以直接改选其它分辨率继续操作。
                bool superScreen = _displayOffSwitch.IsChecked == true || _outputMode != OutputMode.Native;
                if (superScreen)
                {
                    Log.Warn($"切档没出画面：请求 {_modeSwitchWantW}×{_modeSwitchWantH}，实际编码 {actualW}×{actualH}，"
                             + $"10 秒只解出 {gotFrames} 帧 → 保留当前虚拟屏，不退回物理屏");
                    ShowToast("这一档没出画面；虚拟屏保留，请改选其它分辨率");
                }
                else
                {
                    Log.Warn($"切档没出画面：请求 {_modeSwitchWantW}×{_modeSwitchWantH}，实际编码 {actualW}×{actualH}，"
                             + $"10 秒只解出 {gotFrames} 帧 → 退回被控端原生");
                    ShowToast("这一档没出画面，已退回被控端原生");
                    if (_outputBox.Items.Count > 1) _outputBox.SelectedIndex = 1;
                }
            }
        }
        // 延迟显示判定走纯策略 LatencyDisplay：Unknown 无可信值（→ -1，文案「— ms」）；Stale 保留旧值并标陈旧；Live 正常显示。
        // 注意：自适应/看门狗那条 liveLatency 截断口径在 :4667 一带，保持原样，不复用这里的判定。
        long frameAge = Environment.TickCount64 - Interlocked.Read(ref _frameArriveTicks);
        var latencyDecision = LatencyDisplay.Decide(
            _videoLatencyMs, (int)Math.Clamp(frameAge, 0, int.MaxValue), _clockAligned);
        int videoLatency = latencyDecision.Value ?? -1;
        bool videoStale = latencyDecision.State == LatencyState.Stale;

        // 每 5 秒落一条常规统计：帧率、写图耗时一次看全，省得来回猜是网络慢还是本机画不动
        if (Environment.TickCount64 - _lastStatsLog > _statsIntervalMs)
        {
            _lastStatsLog = Environment.TickCount64;
            // 收包与解码/显示同为速率口径（个/s）；被控采集/编码 μs 在不可测路径上为 0（见被控端心跳标注）。
            var ageStat = _perfAge.TakeWindow();   // 5s 窗口帧龄（出包→上屏）
            // 未初始化/溢出值一律打 N/A。2026-12-16 现场出现过 RTT 682210303538092048 ms、
            // 在途 51585/65007 帧、被控采集 -1781168070 μs —— 这种数进报告等于污染证据。
            static string UsTxt(long v) => v is > 0 and < 10_000_000 ? $"{v} μs" : "N/A";
            static string Qtxt(long v) => v is >= 0 and < 1000 ? $"{v}" : "N/A";
            static string MsTxt(long v) => v is >= 0 and < 5000 ? $"{v} ms" : "N/A";
            Log.Info($"画面统计：收包 {_packetRate:F0} 个/s，解码 {_fpsRecv:F1} fps，显示 {_fpsShow:F1} fps，节拍 {_tickRate:F0}/s，目标 {_targetFps} fps，" +
                     $"写图 {_renderCostMs} ms，上屏排队 {_paintWaitMs} ms，画面 {videoLatency} ms({latencyDecision.State})，RTT {MsTxt(latency)}，" +
                     $"编码 {actualW}×{actualH}，原生 {_nativeWidth}×{_nativeHeight}，" +
                     $"被控采集 {UsTxt(_remoteCaptureUs)}，被控编码 {UsTxt(_remoteEncodeUs)}，在途 {Qtxt(_remoteQueued)} 帧，" +
                     $"丢帧 {session.TakeDroppedOldest()}+{session.TakeDroppedResync()}(挤/等) 重同步 {_pipeline?.TakeDroppedLate() ?? 0}，" +
                     // 重复pts 现在只说明"同毫秒两帧"（TickCount64 分辨率只有 ~15.6ms），
                     // 这类帧以前被丢掉导致花屏，现在照常送解码，计数留着做证据。
                     $"重复pts={_pipeline?.DroppedDupPtsSnapshot ?? 0}，" +
                     $"POC={_pipeline?.MissingRefSnapshot ?? 0}，" +
                     $"DTS={_pipeline?.DtsSnapshot ?? 0}，" +
                     $"关键帧=请求{kfReq}/收到{kfRcv}，" +
                     // 两类此前无出口的真实丢弃：解码 stdin 溢出整队清空、渲染待绘队列覆盖最老帧。
                     // 均为累计快照（不 Drain，口径同 POC/DTS），不开 LR_PERF_TRACE 也能在本常态行看到。
                     $"解码溢出 {_pipeline?.DecoderDroppedPacketsSnapshot ?? 0}，渲染覆盖 {Interlocked.Read(ref _paintDropped)}，" +
                     // 帧龄（出包→上屏）与两处 drop-to-latest 丢弃：滞后必须能直接从常态行读出来，
                     // 不能只靠"画面 X ms"——2026-12-16 现场就是因为滞后不可见，分钟级回放被当成"能看到画面"。
                     $"帧龄={ageStat.TextMs}ms(样本{ageStat.Count}) 帧龄超限丢={Interlocked.Read(ref _paintDroppedStale)}+{_pipeline?.TakeDroppedStale() ?? 0}(绘/解码)，" +
                     $"GC2 {GC.CollectionCount(2)} / 暂停 {GC.GetTotalPauseDuration().TotalMilliseconds:N0}ms");

            // 分段行单独一条：不改上面这条的字段顺序，run-bench 的既有正则不受影响。
            if (PerfTrace.Enabled)
            {
                var s5a = _perfS5a.TakeWindow();
                var s5b = _perfS5b.TakeWindow();
                var s3 = _pipeline?.PerfS3.TakeWindow() ?? default(PerfRing.Stat);
                var s4 = _pipeline?.PerfS4.TakeWindow() ?? default(PerfRing.Stat);
                // e2e 四段：采集→出帧 / 出帧→收到 / 收到→上屏 / 真 e2e；CaptureMs=0 的帧在聚合里整段 N/A。
                var e2e = _pipeline?.E2e.TakeE2e() ?? default(PerfRing.Stat);
                var capToEncode = _pipeline?.E2e.TakeCapToEncode() ?? default(PerfRing.Stat);
                var encodeToArrive = _pipeline?.E2e.TakeEncodeToArrive() ?? default(PerfRing.Stat);
                var arriveToPaint = _pipeline?.E2e.TakeArriveToPaint() ?? default(PerfRing.Stat);
                _e2eStat = e2e;
                Log.Info($"[分段] 端=控制端 窗口=5s " +
                         $"环路={s3.TextMs}ms 样本={s3.Count} 解码={s4.TextMs}ms 样本={s4.Count} " +
                         $"上屏排队={s5a.TextMs}ms 样本={s5a.Count} 写位图={s5b.TextMs}ms 样本={s5b.Count} " +
                         $"e2e={e2e.TextMs}ms 样本={e2e.Count} 采集→出帧={capToEncode.TextMs}ms " +
                         $"出帧→收到={encodeToArrive.TextMs}ms 收到→上屏={arriveToPaint.TextMs}ms " +
                         $"待绘={_pendingFrames.Count} 挤掉={Interlocked.Read(ref _paintDropped)}");
            }
        }
        int netLatency = _netLatencyMs;
        string latencyText = latency < 0 ? "RTT —" : $"RTT {latency} ms";
        if (videoLatency >= 0)
            latencyText += videoStale ? $" · 画面 {videoLatency} ms（陈旧）" : $" · 画面 {videoLatency} ms";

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
        // 这里以前打的是累计收帧数（frames），单位缺失、和右边"60 fps"并排看起来像"解码 2338 fps"，
        // 2026-12-21 巡检实测就出现过"解码 2338 · 显示 60 fps"。改成平滑后的解码帧率 _fpsRecv（同一事实源同日志）。
        _fpsText.Text = $"解码 {_fpsRecv:F0} fps · 显示 {presented} fps";
        _fpsText.ToolTip = $"解码 {_fpsRecv:F1} fps，显示 {presented} fps，累计收到 {frames} 帧，目标 {_targetFps} fps";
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
            ? $"{actualW}×{actualH} · {_targetFps} fps · {CodecLabel()}" +
              (EffectiveTrueColor() ? " 4:4:4" : " 4:2:0") +
              "｜局域网内不计费，走公网/热点时按这个数估算"
            : "按当前画质与分辨率实测：一分钟大约吃掉多少流量";
        _keyText.Text = _kbHook == IntPtr.Zero
            ? "键盘 钩子未装载"
            : $"键盘 {_kbLastState}·{_kbSeen}→{_kbForwarded}";
        _keyText.ToolTip = _kbLastState == "本机输入"
            ? "当前焦点在本机输入框，按键不会发给远端（点一下画面即可接管）"
            : $"上一次按键状态：{_kbLastState}";

        // 分辨率药丸（xxxP）由协商编码尺寸的高度派生，与状态栏/侧栏/流量提示同一个事实源
        int overlayHeight = actualH > 0 ? actualH : _nativeHeight;
        UpdateOverlay((int)latency, videoLatency, netLatency, kbps, presented, overlayHeight, videoStale);

        _latencyText.Foreground = videoLatency > 220 || latency > 180
            ? new SolidColorBrush(Color.FromRgb(255, 93, 93))
            : videoLatency > 120 || latency > 100
                ? new SolidColorBrush(Color.FromRgb(240, 180, 41))
                : new SolidColorBrush(Color.FromRgb(183, 194, 212));

        // 帧率显示"实际"：目标档 / 被控端屏实际刷新率 / 我们真跑出来的值，三者分开列出来，
        // 不再用"目标 120"冒充"正在跑 120"。「实际」取实测上屏帧率 _fpsShow（未连接/无帧时为 0），
        // 档位变量 _currentFps 只保留给自适应升降档，展示侧不再读它。
        var hzText = _remoteHz > 0 ? $"屏刷新 {_remoteHz}Hz" : "屏刷新 未知";
        _qualityText.Text = $"目标 {_targetFps} fps · {hzText} · 实际 {Math.Round(_fpsShow)} fps · " +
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


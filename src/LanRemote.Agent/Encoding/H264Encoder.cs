using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LanRemote.Shared;
using LanRemote.Shared.Diag;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.Encoding;

/// <summary>
/// 通过 ffmpeg 子进程做硬件编码（H.264 或 H.265），输出 Annex-B 码流后再按访问单元（一帧）切分。
/// 编码器候选顺序：NVENC → QSV → AMF → libx*（软件兜底）。
/// 真彩 4:4:4 打开时改用 yuv444p/high444，文字与彩色细边不再被色度抽样糊掉。
/// </summary>
public sealed unsafe class H264Encoder : IVideoEncoder
{
    private static readonly string[] H264Candidates = { "h264_nvenc", "h264_qsv", "h264_amf", "libx264" };
    private static readonly string[] HevcCandidates = { "hevc_nvenc", "hevc_qsv", "hevc_amf", "libx265" };

    private readonly string _ffmpegPath;
    private readonly object _gate = new();
    private readonly AnnexBSplitter _splitter = new();
    private Action<EncodedPacket>? _onPacket;
    private Process? _proc;
    private IntPtr _job;
    private Stream? _stdin;
    private Thread? _stdoutThread;
    private Thread? _stderrThread;
    private volatile bool _running;
    private string _encoderName = "h264";
    private int _width;
    private int _height;
    private int _fps;
    private int _bitrateKbps;

    /// <summary>≥0 表示由 ffmpeg 用 DXGI 输出该序号自行抓屏；-1 表示从管道收 BGRA。</summary>
    private int _grabOutputIndex = -1;

    /// <summary>true = 用 gdigrab 按矩形抓屏（虚拟屏专用，规避 ddagrab 的行跨距错位）。</summary>
    private bool _gdi;
    private int _gdiX;
    private int _gdiY;
    private int _outWidth;
    private int _outHeight;
    private bool _nv12Input;
    private long _lastStartTicks;
    private readonly StringBuilder _stderrTail = new();

    // -progress pipe:2 机器可读进度块的数值解析（fps=/frame=）。
    private static readonly Regex ProgressFpsRegex = new("^fps=\\s*([0-9]+(?:\\.[0-9]+)?)", RegexOptions.Compiled);
    private static readonly Regex ProgressFrameRegex = new("^frame=\\s*([0-9]+)", RegexOptions.Compiled);

    // 进度块里允许出现的 key 白名单：不在表里的行（哪怕是小写开头）仍按错误/告警进 _stderrTail。
    private static readonly HashSet<string> ProgressKeys = new(StringComparer.Ordinal)
    {
        "fps", "frame", "bitrate", "size", "total_size", "out_time", "out_time_ms", "out_time_us",
        "dup_frames", "drop_frames", "speed", "progress", "total_bitrate",
    };

    // ── 像素吞吐预算（单位：百万像素/秒，统一定义在 Shared\Video\PixelBudget，带单测）──
    // 超预算就会出现"帧被丢掉/截断"，画面上就是撕裂、横条、配对失败爆表。
    private const double BudgetGpuScale = PixelBudget.GpuScaleMps;
    private const double BudgetCpuNv12 = PixelBudget.CpuNv12Mps;
    private const double BudgetCpu444 = PixelBudget.Cpu444Mps;
    private const double BudgetGdiNv12 = PixelBudget.GdiNv12Mps;
    private const double BudgetGdi444 = PixelBudget.Gdi444Mps;

    /// <summary>物理屏刷新率（0 = 未知）。ddagrab 的可持续帧率不会超过它。</summary>
    private int _captureCapHz;

    /// <summary>按预算封顶后真正起流用的帧率（可能小于请求值，见 ReportBudget）。</summary>
    private int _effFps;

    /// <summary>真正起流用的帧率（控制端要能知道"目标 120 实际按 60 起流"）。</summary>
    public int EffectiveFps => _effFps;

    /// <summary>本次实际走的缩放/色度通道，例如「GPU（ddagrab → scale_cuda → NVENC，无 CPU 回读）」。</summary>
    public string ScalePath { get; private set; } = string.Empty;

    /// <summary>GPU 路径起不来的说明（非空时写进回执，别静默降级）。</summary>
    public string? ScaleNote { get; private set; }

    /// <summary>色度降级的说明（真彩 4:4:4 因吞吐不足降成 nv12 时非空）。</summary>
    public string? ChromaNote { get; private set; }

    public H264Encoder(string ffmpegPath)
    {
        _ffmpegPath = ffmpegPath;
        ReadEnvDecision();
    }

    /// <summary>
    /// 读环境决策——**只读缓存，绝不阻塞、绝不探测**。
    ///
    /// 缺陷背景（2026-12-15 真机）：首次探测 391ms，原先是在"按下连接、正在起流"那一刻同步跑的。
    /// 现在探测改成 Agent 进程启动时的后台预取（<see cref="EnvAdaptation.StartPrefetch"/>），
    /// 这里只取一次缓存字段；预取没就绪就立刻拿"未就绪"兜底决策，建流路径上零等待、不重探。
    /// </summary>
    private void ReadEnvDecision()
    {
        try
        {
            var decision = EnvAdaptation.Active.TryGetDecision();
            bool changed = !ReferenceEquals(decision, _envDecision);
            _envDecision = decision;
            if (!changed) return;

            if (decision.PrefetchPending)
            {
                Log.Info("[环境] 预取未就绪 → 本次按原链路建流（建流路径不等待探测）");
            }
            else
            {
                Log.Info($"[环境] 用缓存决策接线：{decision.ChainSummary}");
            }
        }
        catch (Exception ex)
        {
            _envDecision = null;
            Log.Warn($"[环境] 接线层异常，按原链路继续：{ex.Message}");
        }
    }

    public VideoCodec Codec => Hevc ? VideoCodec.H265 : VideoCodec.H264;

    /// <summary>用 H.265 编码（需要 ffmpeg 带 hevc_nvenc / libx265）。</summary>
    public bool Hevc { get; init; }

    /// <summary>真彩 4:4:4：色度不抽样，文字边缘不发虚（码率约翻倍）。</summary>
    public bool TrueColor { get; init; }

    /// <summary>实际生效的 4:4:4（显卡不支持时会回退成 false）。</summary>
    public bool EffectiveTrueColor => _effectiveTrueColor;

    private bool _effectiveTrueColor;

    public string Name => _encoderName;

    /// <summary>当前真正生效的编码器是不是软件编码（libx264/libx265）。</summary>
    public bool IsSoftwareEncoder => _encoderName.StartsWith("lib", StringComparison.Ordinal);

    private static readonly Dictionary<string, bool> TrueColorProbe = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ProbeGate = new();

    /// <summary>
    /// 这台机器的硬件编码器到底能不能出 4:4:4。只探测一次并缓存：
    /// 用 320×240 的黑帧走一遍真实编码器，能 exit 0 才算支持。
    /// GeForce 的 NVENC 不支持 HEVC 4:4:4 是常态，这种机器上如果硬上 4:4:4，
    /// 就会掉到 libx265 软编、帧率腰斩到 30fps 并且延迟越滚越大——所以宁可提前说不支持。
    /// </summary>
    public static bool HardwareSupportsTrueColor(string? ffmpegPath, bool hevc)
    {
        if (string.IsNullOrEmpty(ffmpegPath)) return false;

        string key = hevc ? "hevc" : "h264";
        lock (ProbeGate)
        {
            if (TrueColorProbe.TryGetValue(key, out bool cached)) return cached;
        }

        string[] hardware = hevc
            ? new[] { "hevc_nvenc", "hevc_qsv", "hevc_amf" }
            : new[] { "h264_nvenc", "h264_qsv", "h264_amf" };

        bool ok = false;
        foreach (string encoder in hardware)
        {
            if (ProbeEncoder(ffmpegPath, encoder)) { ok = true; break; }
        }

        lock (ProbeGate) { TrueColorProbe[key] = ok; }
        Log.Info($"真彩 4:4:4 {(ok ? "可用" : "不可用")}：{(hevc ? "HEVC" : "H.264")} 硬件编码器{(ok ? "支持" : "不支持")} yuv444p");
        return ok;
    }

    private static bool ProbeEncoder(string ffmpegPath, string encoder)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (string a in new[]
                     {
                         "-hide_banner", "-loglevel", "error", "-nostdin",
                         "-f", "lavfi", "-i", "color=c=black:s=320x240:r=30:d=0.1",
                         "-c:v", encoder, "-pix_fmt", "yuv444p", "-f", "null", "-",
                     })
            {
                psi.ArgumentList.Add(a);
            }

            using var p = Process.Start(psi);
            if (p == null) return false;
            p.StandardError.ReadToEnd();
            p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(8000))
            {
                try { p.Kill(true); } catch { /* 忽略 */ }
                return false;
            }

            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>控制端时钟 − 本机时钟（毫秒），用于给每帧打采集时刻；0 表示未对齐。</summary>
    public long ClockOffsetMs { get; init; }

    /// <summary>控制端是否带了时钟（同机偏移 0 也算对齐）。</summary>
    public bool ClockAligned { get; init; }

    /// <summary>实时时钟偏移来源：心跳会不断校准它，写帧时每帧现取，避免用到握手时的旧值。</summary>
    public Func<(long OffsetMs, bool Aligned)>? ClockSource { get; init; }

    /// <summary>是否由 ffmpeg 自己抓屏（DXGI Desktop Duplication），此时 PushFrame 无效。</summary>
    public bool IsGrabMode => _grabOutputIndex >= 0;

    public bool IsAlive => _running && ProcAlive(_proc);

    /// <summary>
    /// 读 Process 的存活状态，但**绝不让句柄异常外泄**。
    ///
    /// 为什么要有这层：Process 对象一旦被 Dispose（看门狗点杀、双管道体检、预热切档都会收进程），
    /// 连 `HasExited` 都会抛 InvalidOperationException("No process is associated with this object.")。
    /// 这类调用以前散落在 IsAlive/等待/清理三处，任一处抛出去都能顺着 ReceiveLoop 把会话打死
    /// （2026-12-12 22:09:07 现场就是这条链）。句柄失效一律按"进程已不在"处理——这是安全方向：
    /// 不会再去碰那个句柄，上层看到"不存活"会走重建。
    /// </summary>
    private static bool ProcAlive(Process? p)
    {
        if (p == null) return false;
        try { return !p.HasExited; }
        catch { return false; }
    }

    /// <summary>当前抓屏方式：true=gdigrab（虚拟屏），false=ddagrab（DXGI）或管道喂帧。</summary>
    public bool IsGdi => _gdi;

    /// <summary>DXGI 输出序号（-1 表示不是抓屏模式）。</summary>
    public int GrabOutputIndex => _grabOutputIndex;

    /// <summary>gdigrab 的抓屏原点（预热切换时新管道要用同一个位置）。</summary>
    public (int X, int Y) GdiOrigin => (_gdiX, _gdiY);

    /// <summary>当前生效的编码参数（预热切换时用来判断"参数真的变了"）。</summary>
    public (int Width, int Height, int Fps, int BitrateKbps) Params => (_width, _height, _fps, _bitrateKbps);

    // ── 管道台账：本进程里所有还活着的编码管道（pid → 实例） ──
    //
    // 为什么必须有台账：预热切档、关键帧连催重启、切分辨率重建这几条路都可能各自持有
    // 一个 ffmpeg。以前只在"每条路径都记得 Dispose"上赌，赌输一次就是两条流同时往同一个
    // 会话里塞——控制端收包≈目标×2、两路参考帧交错，画面成块花屏。有了台账，会话层
    // 随时能回答"现在到底几条"，并把多余的那条精确点掉（只点自家管道，不碰别的进程）。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, H264Encoder> LivePipes = new();

    private int _pid;

    /// <summary>本管道当前 ffmpeg 的 pid（0 = 还没有进程）。</summary>
    public int ProcessId => Volatile.Read(ref _pid);

    /// <summary>本进程里还活着的编码管道有几条、分别是哪些 pid。</summary>
    public static (int Count, int[] Pids) LivePipelines
    {
        get
        {
            var pids = LivePipes.Keys.ToArray();
            return (pids.Length, pids);
        }
    }

    /// <summary>收掉所有"不是 <paramref name="keep"/>"的管道，返回被点掉的 pid 集合。</summary>
    public static int[] KillAllExcept(H264Encoder? keep)
    {
        var killed = new List<int>();
        foreach (var kv in LivePipes)
        {
            if (ReferenceEquals(kv.Value, keep) && kv.Value.IsAlive) continue;
            try { kv.Value.DisposeImmediate(); } catch { /* 忽略 */ }
            LivePipes.TryRemove(kv.Key, out _);
            killed.Add(kv.Key);
        }

        return killed.ToArray();
    }

    private long _packetsOut;

    /// <summary>
    /// 本管道（且只是本管道）已经吐出多少包。
    ///
    /// 为什么要有这个计数：切档期间新旧两条管道并存，会话层的 `_framesSent` 是两边合计的，
    /// 拿它判断"新管道出帧了没有"会被旧管道自己的帧骗过去（上一版就是这么误判的）。
    /// 出帧判定必须落到具体那条管道上。
    /// </summary>
    public long PacketsOut => Interlocked.Read(ref _packetsOut);

    /// <summary>等本管道吐出到 <paramref name="target"/> 包为止；管道死了立刻返回 false。</summary>
    public bool WaitPackets(long target, int timeoutMs)
    {
        long start = Environment.TickCount64;
        while (Environment.TickCount64 - start < timeoutMs)
        {
            if (Interlocked.Read(ref _packetsOut) >= target) return true;
            if (!ProcAlive(_proc)) return false;
            Thread.Sleep(20);
        }

        return Interlocked.Read(ref _packetsOut) >= target;
    }

    /// <summary>
    /// ffmpeg 子进程会继承"调用线程"所在的窗口站桌面。
    /// 安全桌面（UAC / 登录）期间先把这个线程切到 Winlogon，再 Start，
    /// ddagrab 复制的就是安全桌面本身，而不是已经不可见的 Default。
    /// </summary>
    public static Action? PrepareDesktop;

    /// <summary>rawvideo 管道输入格式是否为 NV12（WGC GPU 转色后只回读 1.5B/像素，替代 BGRA 4B/像素）。</summary>
    public bool InputNv12 { get; set; }

    public void Start(int width, int height, int fps, int bitrateKbps, Action<EncodedPacket> onPacket)
    {
        InputNv12 = false;
        StartWithOutput(width, height, fps, bitrateKbps, onPacket, 0, 0);
    }

    public void StartWithOutput(int width, int height, int fps, int bitrateKbps, Action<EncodedPacket> onPacket,
        int outWidth, int outHeight)
    {
        lock (_gate)
        {
            _grabOutputIndex = -1;
            _gdi = false;
            _width = width;
            _height = height;
            _fps = Math.Clamp(fps, 5, 240);
            _bitrateKbps = Math.Clamp(bitrateKbps, 500, 200_000);
            _onPacket = onPacket;
            _outWidth = outWidth > 0 && outWidth != width ? outWidth & ~1 : 0;
            _outHeight = _outWidth > 0 && outHeight > 0 ? outHeight & ~1 : 0;
            _nv12Input = InputNv12;
            StartProcessLocked();
        }
    }

    /// <summary>
    /// 由 ffmpeg 用 DXGI Desktop Duplication 直接抓屏并编码。
    /// 跳过了 CPU 抓屏与 20MB/帧的管道拷贝，是跑满高刷的唯一现实路径。
    /// outWidth/outHeight 交给 ffmpeg 缩放输出（虚拟分辨率），带宽与显示分辨率解耦。
    /// </summary>
    public void StartGrab(int outputIndex, int width, int height, int fps, int bitrateKbps,
        Action<EncodedPacket> onPacket, int outWidth = 0, int outHeight = 0, int captureCapHz = 0)
    {
        lock (_gate)
        {
            _gdi = false;
            _grabOutputIndex = Math.Max(0, outputIndex);
            _width = width;
            _height = height;
            _fps = Math.Clamp(fps, 5, 240);
            // 物理屏刷新率：ddagrab 只能在屏刷新时拿到新帧，请求比它更高的档就是"凭空补帧"，
            // 现场 120fps 档配 60Hz 屏 = 每秒一半是重复帧，还会把配对/关键帧时机搅乱。
            _captureCapHz = Math.Clamp(captureCapHz, 0, 240);
            _bitrateKbps = Math.Clamp(bitrateKbps, 500, 200_000);
            _onPacket = onPacket;
            _outWidth = outWidth > 0 && outWidth != width ? outWidth & ~1 : 0;
            _outHeight = _outWidth > 0 && outHeight > 0 ? outHeight & ~1 : 0;
            StartProcessLocked();
        }
    }

    /// <summary>
    /// 用 ffmpeg 自带的 gdigrab 抓屏并编码，专给虚拟屏（IddCx）用。
    ///
    /// 2026-12-11 实测：桌面搬到 VDD 虚拟屏后继续用 ddagrab 抓 \\.\DISPLAY86，
    /// 抓出来是横向斜切条纹 + 扫描线错乱（用户截图那种"画面坏了"）——
    /// ddagrab 按驱动上报的宽度算行跨距，实际 pitch 却是驱动合成面的 pitch，两者不一致，
    /// 每一行都错开一段，越往下越偏，看起来就是斜纹。换 gdigrab 走 GDI BitBlt，
    /// 拿的是 DWM 已经合成好的桌面位图，行跨距由系统负责，不会再错位。
    /// 代价是帧要过一次内存（1080p 级别完全扛得住），换来的是虚拟屏上画面正确。
    /// </summary>
    public void StartGdi(int x, int y, int width, int height, int fps, int bitrateKbps,
        Action<EncodedPacket> onPacket, int outWidth = 0, int outHeight = 0)
    {
        lock (_gate)
        {
            _gdi = true;
            _gdiX = x;
            _gdiY = y;
            _grabOutputIndex = 0; // 让 IsGrabMode/PushFrame 走"ffmpeg 自己抓"的分支
            _width = width;
            _height = height;
            _fps = Math.Clamp(fps, 5, 240);
            _bitrateKbps = Math.Clamp(bitrateKbps, 500, 200_000);
            _onPacket = onPacket;
            _outWidth = outWidth > 0 && outWidth != width ? outWidth & ~1 : 0;
            _outHeight = _outWidth > 0 && outHeight > 0 ? outHeight & ~1 : 0;
            StartProcessLocked();
        }
    }

    /// <summary>动态改帧率/码率：只在参数真的变化时重启，避免无谓断流。</summary>
    public bool TryUpdateQuality(int fps, int bitrateKbps)
    {
        lock (_gate)
        {
            if (!_running) return false;

            int newFps = Math.Clamp(fps, 5, 240);
            int newBitrate = Math.Clamp(bitrateKbps, 500, 200_000);
            if (newFps == _fps && Math.Abs(newBitrate - _bitrateKbps) < 200) return false;

            _fps = newFps;
            _bitrateKbps = newBitrate;
            // 这里是顺序切换（预热没成时的兜底）：新旧不能并存，旧的一下就要收掉，
            // 所以跳过 1.5 秒优雅等待，直接收进程再起新的，少让控制端保帧干等。
            StopProcessLocked(force: true);
            StartProcessLocked();
            Log.Info($"画质已调整：{_fps}fps / {_bitrateKbps}kbps");
            return true;
        }
    }

    /// <summary>
    /// 控制端要求一个新关键帧。
    ///
    /// 这里**不再**重启 ffmpeg：重启一次要 0.8 秒、画面冻结，而且 NVENC 的码率控制是从零
    /// 重新爬坡的——控制端那边正好在等 IDR，两边一叠加就是"掉到个位数帧率、再花一分钟爬回来"。
    /// 常规 GOP 按"≤1 秒、≤60 帧"自适应（见 BuildArguments 里的 gop；2026-12-16 由 2 秒收紧），自然 IDR 最坏一个
    /// GOP 周期就到，等它就够了；拿不准时下面会切应急 GOP（200ms/IDR）兜底。
    /// 只有在"连续被催"（说明自然 IDR 根本没出来，编码器假活）时才交给看门狗重建。
    /// </summary>
    public void RequestKeyframe()
    {
        lock (_gate)
        {
            if (!_running) return;

            // 已经被静音的管道 = 正在被换下的旧管道（Mute 只发生在预热切流那一刻）。
            // 这时候再去"重启编码管道"，等于给一条马上要被收掉的流凭空多起一个 ffmpeg：
            // 双管道就是这么来的。静音管道一律不重启。
            if (_onPacket == null) return;

            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _lastKeyframeOutTicks);

            // 每一次请求都记下"想要 IDR 的时刻"：真 IDR 落流时由 EmitPacket 打一条
            // [关键帧] 请求→IDR 已下发（t=…ms）。以前这条完全没有证据，
            // 22:24 黑屏现场只能靠客户端"解码 0.0"反推"码流里没有 IDR"，谁也坐实不了。
            Interlocked.Exchange(ref _idrWantTicks, now);

            // 先看 IDR 到底有没有在流里。新鲜度判据随 GOP 周期缩放：自然 IDR 最坏一个 GOP
            // 周期就到，判据取 max(2500ms, GOP周期ms + 1000ms)。
            // 周期必须按**实测出帧率**反算（_encoderFps 来自 -progress 解析），未就绪才回落目标
            // 帧率 StreamFps：按目标帧率算会在掉帧时把周期估短，窗口反而不够宽——这个误判只在
            // "掉帧"时发作，而掉帧正是我们要修的场景。1000ms 余量给低档位留足富余（50 档掉帧
            // 时 500ms 余量只剩两百多毫秒，太薄）。
            // 只要窗口内确实吐过关键帧，控制端这次请求就是**冗余**的（客户端不管有没有都会发），
            // 直接忽略。以前按"请求次数"判定，结果每被催 3 次就重建一次管道，真机表现为
            // 每 3 秒掉一次帧（60 → 36），而画面本身根本没坏。
            int gopFrames = CurrentGop;
            double measuredFps = Volatile.Read(ref _encoderFps);
            bool fpsMeasured = measuredFps > 0;
            if (!fpsMeasured) measuredFps = StreamFps;
            // 分母用 Max(1.0,…)：起流初期实测与目标帧率都可能为 0，除零会把周期算成无穷。
            // 原先的 `: 2000` 兜底分支走不到（StreamFps 恒被 Math.Clamp(fps,5,240) 夹住），已删。
            int gopPeriodMs = (int)(gopFrames * 1000.0 / Math.Max(1.0, measuredFps));
            int freshnessWindow = Math.Max(2500, gopPeriodMs + 1000);
            if (last != 0 && now - last < freshnessWindow)
            {
                Log.Info($"[关键帧] 请求已收到（距上次真IDR {now - last}ms，gop={gopFrames}，{(fpsMeasured ? "实测" : "预算")} {measuredFps:0.#}fps，窗口 {freshnessWindow}ms，自然 IDR 会覆盖这次请求）");
                return;
            }

            // 真催到了（上次 IDR 已经过去 ≥200ms 或压根没出过）：这时候常规 GOP 最坏要等一个
            // 周期（60fps=2s），兑现不了"≤200ms 出 IDR"。切应急 GOP（fps/5，60fps→12），下次重建生效；
            // 之后每次请求都落在 200ms 内的自然 IDR 上，不需要再重建一次。
            if (!_fastGop)
            {
                _fastGop = true; EmergencyGop = true;
                Interlocked.Exchange(ref _fastGopEnteredTicks, now);
                Interlocked.Exchange(ref _lastStarvationTicks, now);
                Log.Warn($"[关键帧] 应急 GOP {Math.Max(8, StreamFps / 5)} 已生效（gop={CurrentGop}，目标：请求 ≤200ms 出 IDR；下次重建应用）");
                Interlocked.Exchange(ref _keyframeStarvedTicks, now);   // 交给看门狗做一次受控重建
                _keyframeRequestBurst = 0;
                return;
            }

            if (now - _lastKeyframeRequestTicks > 6000) _keyframeRequestBurst = 0;
            _lastKeyframeRequestTicks = now;
            _keyframeRequestBurst++;

            // 6 秒内被催到第 3 次才算"编码器可能真的不出 IDR"，但也**只留档、不重启**。
            //
            // 为什么这条路径必须一进程不发（2026-12-12 22:09:07 现场打断）：
            // 这里原本是 StopProcessLocked() + StartProcessLocked() 就地重启，而 RequestKeyframe
            // 是被收包线程直接调用的。旧 Process 对象一旦被别的路径收掉（看门狗点杀 / 双管道体检 /
            // 预热切档），CleanupProcess 里取 proc.Id 就抛 InvalidOperationException
            // "No process is associated with this object."，异常顺着 ReceiveLoop 冒到 Run，
            // 整个会话直接死掉——客户端只剩 5 包/s、解码 0.2fps。
            // 现在只打一个"饿 IDR"时间戳，由会话层看门狗在管道门外做一次受控重建（失败如实记 FAIL）。
            // 常规 GOP 自然 IDR 最坏一个周期就到，绝大多数情况根本不需要重建。
            if (_keyframeRequestBurst < 3)
            {
                Log.Warn($"[关键帧] {freshnessWindow}ms 内无真 IDR，已催 {_keyframeRequestBurst}/3（gop={CurrentGop}）");
                return;
            }

            _keyframeRequestBurst = 0;
            Interlocked.Exchange(ref _keyframeStarvedTicks, now);
            Interlocked.Exchange(ref _lastStarvationTicks, now);
            Log.Warn("控制端连续请求关键帧仍无 IDR：只留档交给看门狗做受控重建（不再在收包线程里重启编码管道）");
        }
    }

    /// <summary>最近一次"连催关键帧仍无 IDR"的时刻（0 = 没有）；会话层看门狗据此决定是否受控重建。</summary>
    public long KeyframeStarvedTicks => Interlocked.Read(ref _keyframeStarvedTicks);

    /// <summary>看门狗拿走这次重建任务后清标记，避免同一次饿 IDR 被反复重建。</summary>
    public void ClearKeyframeStarved() => Interlocked.Exchange(ref _keyframeStarvedTicks, 0);

    private long _keyframeStarvedTicks;

    /// <summary>最近一次真关键帧（IDR）交给控制端的时刻（0 = 还没出过）。</summary>
    private long _lastKeyframeOutTicks;

    /// <summary>这条编码管道被拉起的时刻（日志里算"启动后多久出 IDR"）。</summary>
    private long _pipeStartTicks;

    /// <summary>这条管道第一个出包的时刻（用来判"首个出包不是 IDR"）。</summary>
    private long _firstPacketTicks;

    /// <summary>控制端最近一次要 IDR 的时刻（EmitPacket 用它算"请求 → 真 IDR"的实测延迟）。</summary>
    private long _idrWantTicks;

    /// <summary>应急 GOP：被真催到"要 IDR 却没有"之后切到 200ms/IDR，兑现"请求 ≤200ms 出 IDR"。</summary>
    private bool _fastGop;

    /// <summary>
    /// 会话级应急 GOP 开关：切档/重建会 new 一条 H264Encoder，实例字段会丢，
    /// 所以"本次会话已经判定需要 200ms/IDR"这件事必须记在会话级（单会话铁律下安全）。
    /// </summary>
    public static bool EmergencyGop { get; set; }

    private bool FastGopActive => _fastGop || EmergencyGop;

    // ── 应急 GOP 回退（P0-1）─────────────────────────────────────────────
    // 触发应急档后不是"一次触发、整场会话不恢复"：连续一段安静期没再被催 IDR、且真 IDR
    // 一直正常下发，就回退常规 GOP（≤1s、≤60 帧/IDR），由看门狗门外做一次受控重建把新 -g 生效。
    // 安静期取 90s（任务区间 60~120s 的中位偏保守）：太短会在一次短暂抖动后立刻退回常规 GOP
    // 再被催；太长则整场会话都背着 200ms/IDR 的码率代价（离线实测同样画面码率约翻倍）。
    private const long GopRollbackQuietMs = 90_000;
    // 判定"真 IDR 正常下发"的新鲜度：超过 3s 没出过 IDR 不算健康，继续留在应急档。
    private const long GopRollbackIdrFreshMs = 3_000;

    /// <summary>本实例进入应急档的时刻（0 = 本实例没进过）。回退计时用。</summary>
    private long _fastGopEnteredTicks;

    /// <summary>最近一次"真被催到 IDR"的时刻（0 = 从没被催过）。回退判定用。</summary>
    private long _lastStarvationTicks;

    /// <summary>申请从应急 GOP 回退常规 GOP 的时刻（0 = 不需要）；看门狗据此做一次受控重建。</summary>
    private long _gopRollbackTicks;

    /// <summary>ffmpeg 进度行解析出的真实出帧率（fps，0 = 尚无样本）。</summary>
    private double _encoderFps;

    /// <summary>ffmpeg 进度行解析出的已编码帧数（0 = 尚无样本）。</summary>
    private long _encoderFrames;

    /// <summary>
    /// 看门狗周期调用（管道门外，不在收包/编码线程里）：应急档下若连续安静期内没再被催 IDR、
    /// 且真 IDR 一直在正常下发，就申请回退常规 GOP。回退由看门狗做一次受控重建，新管道按常规
    /// -g 起流；判定不满足时原样返回，不动任何状态。
    /// </summary>
    public void CheckGopRollback()
    {
        if (!FastGopActive) return;

        long now = Environment.TickCount64;
        long entered = Interlocked.Read(ref _fastGopEnteredTicks);
        if (entered == 0)
        {
            // static EmergencyGop 亮着但本实例没有进入记录（例如静态标记来自接管前的旧会话，
            // 已由 TakeoverPreviousSession 复位；或本实例刚继承静态档还没补种时间戳）。
            // 这里不替别的会话/别的管道判回退，更不清它的 static 标记。
            return;
        }

        long lastStarve = Interlocked.Read(ref _lastStarvationTicks);
        long lastIdr = Interlocked.Read(ref _lastKeyframeOutTicks);

        // 期间还被催过：继续应急档，重新观察。
        if (lastStarve != 0 && now - lastStarve < GopRollbackQuietMs) return;
        // 真 IDR 不新鲜：编码器可能又假活了，回退会把 200ms/IDR 这层保护撤掉。
        if (lastIdr == 0 || now - lastIdr > GopRollbackIdrFreshMs) return;
        // 应急档持续时间还不够：再观察。
        if (now - entered < GopRollbackQuietMs) return;

        // 摘两个状态：实例 _fastGop 与 static EmergencyGop。新管道是新实例（_fastGop 本就 false），
        // static 必须由本会话自己在这里清掉，不能带进下一条管道；单会话铁律下不会碰到别的会话的标记。
        _fastGop = false;
        EmergencyGop = false;
        Interlocked.Exchange(ref _gopRollbackTicks, now);
        Log.Warn($"[关键帧] 应急 GOP 已稳定 {GopRollbackQuietMs / 1000}s 无催促且 IDR 正常 → 申请回退常规 GOP（受控重建一次）");
    }

    /// <summary>回退重建请求时刻（0 = 不需要）；看门狗拿走后用 <see cref="ClearGopRollback"/> 清标记。</summary>
    public long GopRollbackTicks => Interlocked.Read(ref _gopRollbackTicks);

    /// <summary>看门狗拿走这次回退重建任务后清标记，避免同一次回退被反复重建。</summary>
    public void ClearGopRollback() => Interlocked.Exchange(ref _gopRollbackTicks, 0);

    /// <summary>ffmpeg 进度上报的真实出帧率（fps，0 = 尚无样本）。心跳行用它区分"编码慢 vs 发不出去"。</summary>
    public double EncoderFps => Volatile.Read(ref _encoderFps);

    /// <summary>ffmpeg 进度上报的已编码帧数。</summary>
    public long EncoderFrames => Interlocked.Read(ref _encoderFrames);

    /// <summary>
    /// 真正在跑的帧率：预算封顶后可能小于请求值（见 StartProcessLocked / ReportBudget）。
    /// 应急档 GOP 必须按它算，否则降档后 IDR 间隔会被拉长。
    /// </summary>
    private int StreamFps => _effFps > 0 ? _effFps : _fps;

    /// <summary>GOP 档位：auto = ≤1 秒、≤60 帧（默认，2026-12-16 由 2 秒收紧）；legacy = 改动前的 fps 帧（1 秒一个 IDR）。</summary>
    private enum GopMode { Auto, Legacy }

    private static readonly object GopModeGate = new();
    private static GopMode? _gopMode;

    /// <summary>
    /// 解析 GOP 档位（环境变量 <c>LANREMOTE_GOP_MODE</c>：auto / legacy，大小写不敏感）。
    /// 默认 auto；非法值回落 auto 并记 Warn。进程内解析一次并缓存，绝不抛异常。
    /// </summary>
    private static GopMode ResolveGopMode()
    {
        lock (GopModeGate)
        {
            if (_gopMode.HasValue) return _gopMode.Value;

            var mode = GopMode.Auto;
            bool fromEnv = false;
            string? gopEnv = Environment.GetEnvironmentVariable("LANREMOTE_GOP_MODE");
            if (!string.IsNullOrWhiteSpace(gopEnv))
            {
                switch (gopEnv.Trim().ToLowerInvariant())
                {
                    case "auto":
                        mode = GopMode.Auto;
                        fromEnv = true;
                        break;
                    case "legacy":
                        mode = GopMode.Legacy;
                        fromEnv = true;
                        break;
                    default:
                        Log.Warn($"[编码] LANREMOTE_GOP_MODE='{gopEnv}' 非法（应为 auto/legacy），回落默认 auto");
                        break;
                }
            }

            _gopMode = mode;
            Log.Info($"[编码] gop-mode={mode.ToString().ToLowerInvariant()}（来源={(fromEnv ? "环境变量" : "默认")}）");
            return mode;
        }
    }

    /// <summary>
    /// 常规稳态 GOP（帧）。auto：不超过 1 秒、不超过 60 帧（2026-12-16 延迟攻坚后收紧：
    /// 60fps→60、50→50、30→30、90 夹到 60）；legacy：改动前的 fps 帧（同 1 秒，仅 fps&gt;60 时不同）。
    ///
    /// 为什么从 2 秒/120 帧收紧到 1 秒/60 帧（真机实测 + 代码事实）：
    /// 编码器**没有任何运行时强制 IDR 的手段**（喂帧模式 stdin 被裸流占用、抓屏模式 -nostdin、
    /// 无第二控制通道），控制端请求关键帧时只能等自然 GOP 边界 ⇒ 最坏等待 = GOP 周期。
    /// 2 秒 GOP 把每一次"解码积压 → 跳到下一个关键帧重新同步"放大成最长 2 秒的冻结
    /// （实测 02:09~02:18：显示 53.9→50.0→37.5→15.8 fps、画面 375/391/672ms）。
    /// 代价是 IDR 频次翻倍。离线 A/B（2026-12-16，本机 2560×1440 近静态桌面、hevc_nvenc cq24、3 秒、
    /// 只换 -g）：gop120=1.71MB / gop60=2.11MB（+23%）/ gop12=7.37MB（4.0×）。
    /// 也就是说"1 秒 GOP"只多花两成带宽，而"200ms GOP"要花 4 倍——后者只在应急档短暂用。
    /// 硬 SLA 按"最坏 1.0 秒"记账，**不承诺 ≤200ms**（要 ≤200ms 只能走 NVENC 直连那条路，另行立项）。
    /// </summary>
    private static int GopFor(int fps, GopMode mode)
    {
        fps = Math.Max(1, fps);
        return mode == GopMode.Legacy ? Math.Max(8, fps) : Math.Max(8, Math.Min(60, fps));
    }

    /// <summary>
    /// 当前生效的 GOP（帧）。与 BuildArguments 同口径：常规档 <see cref="GopFor"/>；
    /// 应急档 fps/5（200ms 一个 IDR），且不得大于常规档，保持"更密 IDR"的语义。
    /// </summary>
    private int CurrentGop => FastGopActive
        ? Math.Min(GopFor(StreamFps, ResolveGopMode()), Math.Max(8, StreamFps / 5))
        : GopFor(StreamFps, ResolveGopMode());

    /// <summary>
    /// "请求→IDR"判慢的阈值（ms）。2026-12-16 起可用 <c>LANREMOTE_IDR_SLOW_MS</c> 覆盖，
    /// 默认仍是 200（沿用现场既有判读口径）。非法值告警一次后回落默认，不猜。
    /// 注意：这是**判读阈值**，不是 SLA——常规档收紧到 1 秒 GOP 后，最坏等待仍可能 1 秒。
    /// </summary>
    private static readonly int IdrSlowThresholdMs = ReadIdrSlowThreshold();

    private static int ReadIdrSlowThreshold()
    {
        string? raw = Environment.GetEnvironmentVariable("LANREMOTE_IDR_SLOW_MS");
        if (string.IsNullOrWhiteSpace(raw)) return 200;
        if (int.TryParse(raw.Trim(), out int v) && v > 0 && v <= 5000) return v;
        Log.Warn($"[编码] LANREMOTE_IDR_SLOW_MS='{raw}' 非法（应为 1~5000 的整数），回落默认 200ms");
        return 200;
    }

    /// <summary>当前 GOP 档位名（常规/应急），写进 [关键帧] 证据行，让"t=172ms 是撞运气还是撞应急档"能自证。</summary>
    private string GopTierName => FastGopActive ? "应急" : "常规";

    /// <summary>
    /// 静音：此后这条管道的包不再交给回调（预热切换时用）。
    ///
    /// 为什么必须静音：预热式切档期间新旧两条管道并存，两条流的 SPS/PPS、GOP 序号、
    /// 参考帧链各算各的。要是把两边的包交替喂给控制端，解码器会在 A 流的参考帧上解 B 流的 P 帧，
    /// 结果就是花屏/卡住到下一个 IDR——比"黑一下"更糟。所以切流那一刻先把旧的静音，
    /// 再把新管道从首包（IDR）起的缓存按序补发。
    /// </summary>
    public void Mute() => _onPacket = null;

    private long _lastKeyframeRequestTicks;
    private int _keyframeRequestBurst;

    /// <summary>
    /// 最近一次启动失败的原因（成功时清空）。
    /// 会话层要如实报 FAIL 时直接引用它，不再靠从日志里捞字符串。
    /// </summary>
    public string? LastStartError { get; private set; }

    /// <summary>
    /// 本次进程的环境接线结果（探测→决策→兜底）。开关关掉、探测超时或已回退时这里只有日志，
    /// 链路行为与接入前完全一致。便于会话侧/工具侧把决策链一起打出来。
    /// </summary>
    public EnvDecision? EnvDecision => _envDecision;

    private EnvDecision? _envDecision;

    private void StartProcessLocked()
    {
        LastStartError = null;
        ChromaNote = null;
        ScalePath = "CPU 回读（hwdownload + CPU scale）";
        _effectiveTrueColor = false;

        // ── 环境接线（第一层探测 / 第二层决策 / 第三层兜底）：进程内只算一次，切档重建不重探 ──
        // 决策已由 Agent 启动时的后台预取算好；这里只读缓存（微秒级），预取未就绪就拿"未就绪"兜底。
        // 注意：绝不能在这里换成 EnsureDecision()，否则起流又会同步等 391ms 的探测。
        if (_envDecision == null || _envDecision.PrefetchPending) ReadEnvDecision();

        // ddagrab：ffmpeg 自己在显存里抓屏；gdi：gdigrab 走 CPU BitBlt（虚拟屏那条路）。
        bool ddagrab = _grabOutputIndex >= 0 && !_gdi;

        // ── ① GPU 优先：缩放与色度转换都在显存里（scale_cuda），一帧都不回读 CPU ──
        // 现场（2026-12-13 00:23）4K/带鱼屏切档后整屏横条 + `配对失败=122/s`。
        // 本机实测把这口锅从 CPU 上摘了下来：同样尺寸 CPU bicubic 3440×1440→2000×1250
        // + yuv444p + hevc_nvenc 实测 266fps（1316 MP/s），而 ddagrab 真实抓屏只有 63~65fps
        // —— 瓶颈是抓屏/屏刷新，不是 CPU 缩放。真正的错位来源是"帧率档被采纳成 120 但抓屏
        // 只能喂 64"造成的重复/丢帧，以及 ddagrab 在非原生 pitch 上抓屏（见 StartGdi 注释里
        // 已经验证过的"横向斜切条纹"）。这里仍然优先尝试纯 GPU 路径，但在本机 ffmpeg 上
        // `hwmap=derive_device=cuda` 返回 -40（D3D11→CUDA 派生未实现），所以先探测再尝试，
        // 免得每次都白起一条失败的 ffmpeg。
        if (ddagrab)
        {
            if (Ffmpeg.CanDeriveCudaFromD3d11())
            {
                _effFps = CapFps(_fps, BudgetGpuScale);
                if (TryStartCandidates(TrueColor, gpuScale: true))
                {
                    _effectiveTrueColor = TrueColor;
                    ScalePath = "GPU（ddagrab → scale_cuda → NVENC，无 CPU 回读）";
                    ReportBudget("GPU scale_cuda");
                    return;
                }

                ScaleNote = "GPU scale_cuda 路径起不来（scale_cuda 不支持该色度或驱动拒绝）→ 改走 CPU 回读";
                Log.Warn($"[缩放] FAIL：{ScaleNote}");
                SessionDiag.Current?.Cut("[缩放] FAIL：" + ScaleNote);
            }
            else
            {
                ScaleNote = "本机 ffmpeg 不支持 d3d11→cuda 派生（hwmap=derive_device=cuda 返回 -40），"
                            + "GPU 内缩放/色度转换不可用 → 走 CPU 回读并按实测吞吐封顶（不是无限硬跑）";
                Log.Warn("[缩放] " + ScaleNote);
                SessionDiag.Current?.Cut("[缩放] " + ScaleNote);
            }
        }
        else
        {
            // gdigrab 本来就是 CPU 抓屏，没有"显存缩放"这一说；色度按 4:4:4 的数据量另算预算。
            _effFps = CapFps(_fps, TrueColor ? BudgetGdi444 : BudgetGdiNv12);
        }

        // ── ② 真彩 4:4:4：只有像素吞吐预算装得下才允许（否则如实降到 nv12，不硬撑） ──
        if (TrueColor)
        {
            // CPU 回读 + 缩放（ddagrab 路径）比纯 gdigrab 更贵，预算分开算。
            double budget444 = ddagrab ? BudgetCpu444 : BudgetGdi444;
            double budgetNv12 = ddagrab ? BudgetCpuNv12 : BudgetGdiNv12;

            if (WorthTrueColor(_width, _height, _fps, budget444, budgetNv12))
            {
                _effFps = CapFps(_fps, budget444);
                if (TryStartCandidates(trueColor: true, gpuScale: false))
                {
                    _effectiveTrueColor = true;
                    ScalePath = ddagrab ? "CPU 回读（GPU 路径不可用，仅低像素吞吐）" : "gdigrab 直采（CPU 转 yuv444p）";
                    ReportBudget(ddagrab ? "CPU 回读 4:4:4" : "gdigrab 4:4:4");
                    return;
                }
            }
            else
            {
                double fps444 = FpsForBudget(_width, _height, budget444);
                double fpsNv12 = FpsForBudget(_width, _height, budgetNv12);
                ChromaNote = $"真彩 4:4:4 在 {_width}×{_height}@{_fps}fps 下无法持续"
                             + $"（预算只够 {fps444:F0}fps，nv12 能到 {fpsNv12:F0}fps）→ 本次按 nv12 传输，"
                             + "界面上的「真彩 4:4:4」会被收回";
                Log.Warn("[色度] FAIL：" + ChromaNote);
                SessionDiag.Current?.Cut("[色度] FAIL：" + ChromaNote);
            }
        }

        // ── ③ 兜底：4:2:0（GUI/CPU 都可能顶不住真彩时的唯一诚实选择） ──
        _effFps = CapFps(_fps, ddagrab ? BudgetCpuNv12 : BudgetGdiNv12);

        // 进程内抓屏（WGC 不可用时的 DXGI 复制 + GPU 转 NV12）走裸流管道时，帧率上限必须按
        // "每帧字节数"算，而不是按像素/秒：这条路的成本是显存→内存复制 + 写 stdin，与字节数成正比。
        // 旧口径用 600MP/s 的 GdiNv12 预算，4K 算出 72fps，但实测只能产 38~50fps，
        // 结果就是被控端 S2 编码延迟从 100ms 线性涨到 700ms（积压），客户端看到"每几秒卡一次"。
        if (!ddagrab && !_gdi)
        {
            int byBytes = PixelBudget.SustainableByBytes(_width, _height, _effFps, PixelBudget.PipeNv12MBps);
            if (byBytes < _effFps)
            {
                long perFrame = (long)_width * _height * 3 / 2;
                string line = $"[帧率] {_width}×{_height} 走裸流管道（每帧 {perFrame / 1024 / 1024.0:F1}MB，"
                              + $"目标 {_effFps}fps = {perFrame * (long)_effFps / 1024.0 / 1024.0:F0}MB/s 超出管道实测上限 "
                              + $"{PixelBudget.PipeNv12MBps:F0}MB/s）→ 按 {byBytes}fps 起流";
                Log.Warn(line);
                SessionDiag.Current?.Cut(line);
                _effFps = byBytes;
            }
        }
        if (TryStartCandidates(trueColor: false, gpuScale: false))
        {
            _effectiveTrueColor = false;
            ScalePath = ddagrab ? "CPU 回读（nv12）" : "gdigrab 直采（nv12）";
            ReportBudget(ddagrab ? "CPU 回读 nv12" : "gdigrab nv12");
            return;
        }

        throw new InvalidOperationException($"所有 {(Hevc ? "H.265" : "H.264")} 编码器均启动失败，请检查 ffmpeg 安装");
    }

    /// <summary>按像素吞吐预算封顶帧率：不许把"目标 120"当真跑不动的档。</summary>
    private int CapFps(int want, double budgetMps)
    {
        int cap = PixelBudget.Sustainable(Math.Max(1, _width), Math.Max(1, _height), want, budgetMps);

        // ddagrab 拿帧的节奏跟着屏刷新走：屏只有 60Hz 时请求 120fps 只是"每秒补一半重复帧"，
        // 现场那种整屏横条 + 配对失败 122/s 就是在这种"目标与有效帧率脱节"的状态下出现的。
        bool ddagrab = _grabOutputIndex >= 0 && !_gdi;
        if (ddagrab && _captureCapHz > 0 && cap > _captureCapHz)
        {
            Log.Warn($"[帧率] FAIL：物理屏实测 {_captureCapHz}Hz，{want}fps 抓不上来"
                     + $"（ddagrab 只能按屏刷新出帧）→ 按 {_captureCapHz}fps 起流，界面按实际 fps 显示");
            SessionDiag.Current?.Cut($"[帧率] FAIL：屏 {_captureCapHz}Hz < 请求 {want}fps → 起流 {_captureCapHz}fps");
            cap = Math.Max(15, _captureCapHz);
        }

        return cap;
    }

    /// <summary>真彩 4:4:4 值不值得保留（纯函数在 Shared\Video\PixelBudget，带单测）。</summary>
    public static bool WorthTrueColor(int w, int h, int want, double budget444, double budgetNv12) =>
        PixelBudget.WorthTrueColor(w, h, want, budget444, budgetNv12);

    private static double FpsForBudget(int w, int h, double budgetMps) => PixelBudget.FpsFor(w, h, budgetMps);

    /// <summary>把"预算封顶"这件事同时写进主日志和会话诊断：用户要能一眼看到"目标 vs 实测起流"。</summary>
    private void ReportBudget(string path)
    {
        if (_effFps < _fps)
        {
            string line = $"[帧率] FAIL：请求 {_fps}fps 超过像素吞吐预算（{path}，{_width}×{_height}）"
                          + $" → 按 {_effFps}fps 起流（这是可持续值，不是把目标当真）";
            Log.Warn(line);
            SessionDiag.Current?.Cut(line);
        }
        else
        {
            SessionDiag.Current?.Note($"[帧率] 请求 {_fps}fps 在预算内（{path}，{_width}×{_height}）");
        }
    }


    private bool TryStartCandidates(bool trueColor, bool gpuScale = false)
    {
        var available = Ffmpeg.GetEncoders(_ffmpegPath);
        var candidates = Hevc ? HevcCandidates : H264Candidates;
        var order = candidates.Where(c => available.Count == 0 || available.Contains(c)).ToList();
        if (order.Count == 0) order.Add(Hevc ? "libx265" : "libx264");

        // GPU 缩放（scale_cuda）只有 NVENC 能直接吃显存帧，别的编码器一律降回 CPU 路径。
        if (gpuScale && !order.Any(IsNvenc))
        {
            Log.Warn("[缩放] 没有可用的 NVENC，GPU scale_cuda 路径不成立 → 改走 CPU 回读");
            gpuScale = false;
        }

        // 环境接线：计划后端前置。未生效 / 已回退 / 本机 ffmpeg 根本没这个编码器 → 原样返回。
        // 只是"排序建议"，起不起得来仍由下面真起一次进程来裁决，起不来就回退原顺序。
        var shaped = EnvAdaptation.Active.ShapeOrder(order, Hevc);
        if (shaped.Count != order.Count || !shaped.SequenceEqual(order, StringComparer.Ordinal))
        {
            order = shaped.ToList();
        }

        string? planFirst = _envDecision is { Applied: true, Plan: not null } envApplied
            ? EncodingPlanBuilder.FfmpegName(envApplied.Plan.Encoder, Hevc)
            : null;

        foreach (var encoder in order)
        {
            // 软编的 4:4:4 在 1440p 以上跑不动 60fps：2560×1600 实测只有 ~30fps，
            // 而且管道积压会让"画面"延迟一路涨到 2 秒。这种情况不叫"能真彩"，直接判不支持。
            if (trueColor && encoder.StartsWith("lib", StringComparison.Ordinal))
            {
                Log.Warn($"真彩 4:4:4 跳过软件编码器 {encoder}（跑不动 60fps，会把画面拖成幻灯片）");
                continue;
            }

            // 只有 NVENC 认 scale_cuda；QSV/AMF/软编走 CPU 回读分支。
            bool useGpu = gpuScale && IsNvenc(encoder);

            if (TryStartProcess(encoder, trueColor, useGpu, out string error))
            {
                _encoderName = encoder;
                // P1-1 显式化通道：ddagrab 出的 d3d11 帧被 NVENC 直接接收（本构建 nvenc 支持 d3d11
                // 像素格式；lavfi 探针 d3d11→nvenc 无滤镜退出 0），既不回读 CPU 也不加滤镜。
                // 4:4:4（trueColor）与需要缩放（scaledNow）仍走 hwdownload/CPU scale，两条路不受影响；
                // gdigrab 与非 NVENC 编码器也不进这个标签。
                bool scaledNow = _outWidth > 0 && _outHeight > 0;
                if (!trueColor && IsNvenc(encoder) && !useGpu && !scaledNow && !_gdi && _grabOutputIndex >= 0)
                {
                    ScalePath = "GPU 直通（ddagrab d3d11 → NVENC，无 CPU 回读/无滤镜）";
                }
                _lastStartTicks = Environment.TickCount64;
                string family = Hevc ? "H.265" : "H.264";
                string color = trueColor ? " 4:4:4" : string.Empty;
                if (_gdi)
                {
                    Log.Ok($"{family}{color} 编码器已启动：{encoder} · gdigrab {_width}×{_height} "
                           + $"采集{Math.Min(_effFps, 60)}Hz → 输出 {_effFps}fps {_bitrateKbps}kbps pid={ProcessId}");
                    if (_effFps > 60)
                    {
                        Log.Warn($"[帧率] gdigrab 采集上限 60Hz，{_effFps}fps 档按目标帧率补帧输出（真实运动信息 60Hz，非静默降级）");
                    }
                }
                else if (_grabOutputIndex >= 0)
                {
                    Log.Ok($"{family}{color} 编码器已启动：{encoder} · DXGI 输出 #{_grabOutputIndex} @ {_effFps}fps {_bitrateKbps}kbps pid={ProcessId}"
                           + $" · 缩放通道={ScalePath}");
                }
                else
                {
                    Log.Ok($"{family}{color} 编码器已启动：{encoder} @ {_width}x{_height} {_effFps}fps {_bitrateKbps}kbps pid={ProcessId}"
                           + (encoder.Equals("h264_nvenc", StringComparison.OrdinalIgnoreCase)
                               ? $" · preset={H264PresetFor(_width, _height)}（4K 及以上 h264 用 p5，实测比 p1 快 2~2.5 倍）"
                               : string.Empty));
                }
                return true;
            }

            Log.Warn($"编码器 {encoder} 启动失败：{error}");
            LastStartError = $"{encoder} 启动失败：{error}";

            // 计划预置的首选起不来 → 就地回退（锁存"本次进程不再干预链路"），后续按原顺序继续。
            if (planFirst != null && encoder.Equals(planFirst, StringComparison.OrdinalIgnoreCase))
            {
                EnvAdaptation.Active.Rollback($"{encoder} 启动失败");
            }
        }

        return false;
    }

    private static bool IsNvenc(string encoder) =>
        encoder.Equals("h264_nvenc", StringComparison.OrdinalIgnoreCase)
        || encoder.Equals("hevc_nvenc", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 这个尺寸下 h264_nvenc 会用的 preset（写进日志，便于"4K 是不是被推到慢档"一眼自证）。
    /// 4K 及以上 h264 用 p5（实测比 p1 快 2~2.5 倍），其它尺寸仍用 p1（低时延）。
    /// </summary>
    public static string H264PresetFor(int width, int height) =>
        (long)width * height >= 7_000_000 ? "p5" : "p1";

    private bool TryStartProcess(string encoder, bool trueColor, bool gpuScale, out string error)
    {
        error = string.Empty;
        var args = BuildArguments(encoder, Hevc, trueColor, _width, _height, _effFps, _bitrateKbps, _grabOutputIndex, _outWidth, _outHeight,
            _gdi, _gdiX, _gdiY, FastGopActive, gpuScale, _nv12Input);

        var psi = new ProcessStartInfo(_ffmpegPath, args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };

        Process? proc = null;
        try
        {
            // 让 ffmpeg 落到"当前输入桌面"上（安全桌面期间即 Winlogon）
            try { PrepareDesktop?.Invoke(); } catch (Exception ex) { Log.Warn($"切换 ffmpeg 启动桌面失败：{ex.Message}"); }

            proc = Process.Start(psi);
            if (proc == null)
            {
                error = "无法创建进程";
                return false;
            }

            _proc = proc;
            Volatile.Write(ref _pid, proc.Id);
            LivePipes[proc.Id] = this;

            // 被控端同时跑游戏时，ffmpeg 的管道读线程、抓屏提交和 NVENC 驱动回调都要和
            // 游戏线程抢 CPU 时间片。提一档到 High 不改吞吐，只压"最坏情况调度延迟"——
            // 掉帧往往不是平均算力不够，而是偶尔被饿上十几毫秒。
            // 失败不影响编码（个别受限环境不允许改子进程优先级），只记降级日志继续跑。
            try { proc.PriorityClass = ProcessPriorityClass.High; }
            catch (Exception ex) { Log.Warn($"设置 ffmpeg 进程优先级失败（不影响编码）：{ex.Message}"); }

            // P0-B：子进程一出生就进 Job Object。之后无论是正常 Dispose、服务停止，
            // 还是本进程被强杀（句柄随进程关闭），内核都会把 ffmpeg 一起收掉——
            // 不再依赖"每条退出路径都记得 Kill"。
            _job = ChildProcessJob.Attach(proc);

            _stdin = proc.StandardInput.BaseStream;
            proc.StandardInput.AutoFlush = true;
            _stderrTail.Clear();
            _splitter.Reset();
            // 新管道不许继承上一条管道的"IDR 还在流"证据：否则新管道假活时，
            // 冗余请求会被这张旧时间戳骗过去，没人去重建。
            Interlocked.Exchange(ref _lastKeyframeOutTicks, 0);
            Interlocked.Exchange(ref _keyframeStarvedTicks, 0);
            // 应急档是会话级 static：重建出来的新管道继承它。把进入时刻补种到本实例，
            // 否则回退看门狗拿不到"应急档持续了多久"的证据，永远不会回退。
            if (EmergencyGop && Interlocked.Read(ref _fastGopEnteredTicks) == 0)
                Interlocked.Exchange(ref _fastGopEnteredTicks, Environment.TickCount64);
            Volatile.Write(ref _encoderFps, 0);
            Interlocked.Exchange(ref _encoderFrames, 0);
            _splitter.ClockOffsetMs = ClockOffsetMs;
            _splitter.ClockAligned = ClockAligned;
            _splitter.Clock = ClockSource;
            _splitter.Hevc = Hevc;
            _running = true;
            // 证据行：编码命令行完整落在日志里。ffmpeg 由服务宿主（SYSTEM）拉起时
            // Win32_Process 读不到 CommandLine，现场只能靠这行证明 GOP/forced-idr 到底在不在。
            Interlocked.Exchange(ref _pipeStartTicks, Environment.TickCount64);
            Interlocked.Exchange(ref _firstPacketTicks, 0);
            Interlocked.Exchange(ref _idrWantTicks, 0);
            Log.Info($"[编码] argv：{args}");
            // ④ 排障日志要"原样带 hwdownload/scale/-g"的命令行：一行看懂本次到底走了哪条通道。
            SessionDiag.Current?.Note($"[编码] argv（原样）：{args}");
            SessionDiag.Current?.Note($"[编码] 通道={ScalePath} 起流={_effFps}fps（请求 {_fps}fps）"
                                      + $" 色度={(trueColor ? "4:4:4" : "nv12/4:2:0")}"
                                      + $" 编码器={encoder}");

            _stderrThread = new Thread(() => DrainStderr(proc))
            {
                IsBackground = true,
                Name = "h264-stderr",
            };
            _stderrThread.Start();

            _stdoutThread = new Thread(() => ReadLoop(proc))
            {
                IsBackground = true,
                Name = "h264-stdout",
            };
            _stdoutThread.Start();

            // 给编码器一点时间暴露初始化错误（例如显卡不支持该配置）
            // 原来是 700ms：成功时这 700ms 白等，而"切关闭屏幕 / 切分辨率"每次都要重启编码器，
            // 用户看到的"切一下卡一秒多"里就有这 700ms。失败一般 100ms 内就退出，所以压到 300ms。
            //
            // 这段等待必须自己吞掉句柄异常：新管道刚注册进台账的 300ms 内，看门狗/双管道体检
            // 完全可能把它点掉并 Dispose 掉这个 Process 对象，那时候 WaitForExit 抛的就是
            // "No process is associated with this object."——以前这句会被当成启动失败原因报上去，
            // 让人以为是建屏坏了。句柄失效 = 这条管道已不归我们管，直接按启动失败收场即可。
            bool exitedEarly;
            try { exitedEarly = proc.WaitForExit(300); }
            catch { exitedEarly = true; }
            if (exitedEarly)
            {
                _running = false;
                error = _stderrTail.Length > 0 ? _stderrTail.ToString() : "进程提前退出（或被其他路径收掉）";
                CleanupProcess(proc);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            if (proc != null) CleanupProcess(proc);
            return false;
        }
    }

    // ── 空间自适应量化（AQ）环境变量开关（B2，供现场 A/B）─────────────────────
    // 优先级：环境变量 > 内置默认。AgentOptions 目前没有承载 AQ 的字段，故这里只读环境变量：
    //   LANREMOTE_SPATIAL_AQ  : 0/1，默认 1（是否开空间 AQ）
    //   LANREMOTE_AQ_STRENGTH : 1..15，默认 4（AQ 强度）
    // 解析失败/越界：回落默认值并记一条 Warn，不许抛异常、不许让编码器起不来。
    private const int DefaultSpatialAq = 1;
    private const int DefaultAqStrength = 4;
    private static readonly object AqConfigGate = new();
    private static (int SpatialAq, int Strength, string Source)? _aqConfig;

    private static (int SpatialAq, int Strength) ResolveAqConfig()
    {
        lock (AqConfigGate)
        {
            if (_aqConfig is { } cached) return (cached.SpatialAq, cached.Strength);

            int spatialAq = DefaultSpatialAq;
            int strength = DefaultAqStrength;
            bool fromEnv = false;

            string? aqEnv = Environment.GetEnvironmentVariable("LANREMOTE_SPATIAL_AQ");
            if (!string.IsNullOrWhiteSpace(aqEnv))
            {
                if (int.TryParse(aqEnv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v is 0 or 1)
                {
                    spatialAq = v;
                    fromEnv = true;
                }
                else
                {
                    Log.Warn($"[编码] LANREMOTE_SPATIAL_AQ='{aqEnv}' 非法（应为 0/1），回落默认 {DefaultSpatialAq}");
                }
            }

            string? strengthEnv = Environment.GetEnvironmentVariable("LANREMOTE_AQ_STRENGTH");
            if (!string.IsNullOrWhiteSpace(strengthEnv))
            {
                if (int.TryParse(strengthEnv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v is >= 1 and <= 15)
                {
                    strength = v;
                    fromEnv = true;
                }
                else
                {
                    Log.Warn($"[编码] LANREMOTE_AQ_STRENGTH='{strengthEnv}' 非法/越界（应为 1..15），回落默认 {DefaultAqStrength}");
                }
            }

            string source = fromEnv ? "环境变量" : "默认";
            _aqConfig = (spatialAq, strength, source);
            Log.Info($"[编码] spatial_aq={spatialAq} aq-strength={strength}（来源={source}）");
            return (spatialAq, strength);
        }
    }

    // ── 多趟码率控制（P-C，对标 Sunshine quarter_res）─────────────────────────
    // 作用：多趟分析让码率控制更严格遵守码率上限——码率超发会直接表现为网卡丢包。
    // 【默认值改动 · P2】默认 disabled(0)，不再默认 qres：本机探针 2560×1600 同参下
    // disabled 75.07fps / 4.102ms / 3.61Mbps，qres 65.86fps / 5.394ms / 2.94Mbps——
    // 码率只降约 19%，帧率掉约 12%。现场瓶颈是整卡争抢（GPU 95%、功耗墙、encoder 占用低），
    // 不是千兆带宽，在功耗墙上多跑一趟分析是纯增负载。需要对照时用 LANREMOTE_MULTIPASS=1 开 qres、
    // =2 开 fullres。
    // 选项形式（实测 ffmpeg 7.0 nvenc）：-multipass 是 int 型（0..2），**整数是规范形式**；
    // 字符串 disabled/qres/fullres 也能被接受（实测退出码 0，且不会产生警告），生产 argv 仍输出整数；
    // 唯一会报错起不来的字面量是 "off"（Unable to parse option value，-22）。
    // 环境变量 LANREMOTE_MULTIPASS 同时接受数字与语义名（大小写不敏感）：
    //   0/disabled（默认）、1/qres、2/fullres；非法值回落默认 0 并记 Warn。
    // 配置进程内解析一次并缓存；绝不抛异常、不让编码器起不来。
    private const int DefaultMultipass = 0;
    private static readonly object MultipassConfigGate = new();
    private static (int Value, string Name, string Source)? _multipassConfig;

    private static (int Value, string Name) ResolveMultipassConfig()
    {
        lock (MultipassConfigGate)
        {
            if (_multipassConfig is { } cached) return (cached.Value, cached.Name);

            int value = DefaultMultipass;
            string name = "disabled";
            bool fromEnv = false;

            string? mpEnv = Environment.GetEnvironmentVariable("LANREMOTE_MULTIPASS");
            if (!string.IsNullOrWhiteSpace(mpEnv))
            {
                switch (mpEnv.Trim().ToLowerInvariant())
                {
                    case "0":
                    case "disabled":
                        value = 0; name = "disabled"; fromEnv = true;
                        break;
                    case "1":
                    case "qres":
                        value = 1; name = "qres"; fromEnv = true;
                        break;
                    case "2":
                    case "fullres":
                        value = 2; name = "fullres"; fromEnv = true;
                        break;
                    default:
                        Log.Warn($"[编码] LANREMOTE_MULTIPASS='{mpEnv}' 非法（应为 0/1/2 或 disabled/qres/fullres），回落默认 {DefaultMultipass}(disabled)");
                        break;
                }
            }

            string source = fromEnv ? "环境变量" : "默认";
            _multipassConfig = (value, name, source);
            Log.Info($"[编码] multipass={value}({name})（来源={source}）");
            return (value, name);
        }
    }

    private static string BuildArguments(string encoder, bool hevc, bool trueColor, int width, int height, int fps, int kbps,
        int grabIndex = -1, int outWidth = 0, int outHeight = 0, bool gdi = false, int gdiX = 0, int gdiY = 0,
        bool fastGop = false, bool gpuScale = false, bool nv12Input = false)
    {
        // 常规 GOP：auto（默认）= 不超过 1 秒、不超过 60 帧（60fps→60、50→50、30→30、
        // 90 夹到 60）；legacy = 改动前的 fps 帧（1 秒一个 IDR），一条 LANREMOTE_GOP_MODE
        // 即可退回旧行为。GOP 周期直接等于"请求关键帧的最坏等待"，2026-12-16 从 2 秒收紧到 1 秒；局域网链路 +
        // -forced-idr 1 兜底，控制端真要 IDR 时还有应急通道与看门狗受控重建。
        // 应急 GOP = 200ms（fps/5，60fps → 12）：控制端一旦"要 IDR 但要不到"，就切到这一档，
        // 这样后续任何一次请求最坏 200ms 就能等到真 IDR。ffmpeg 的 nvenc 没有运行时"立刻塞一个
        // IDR"的接口（-forced-idr 只在管道启动那一帧生效），把 GOP 压到 200ms 是唯一能确定兑现
        // "≤200ms 出 IDR"的做法；代价是码率上抬（离线实测 3s 样本 3.17MB → 6.52MB）。
        // 应急档 GOP 不得大于常规档，保持"更密 IDR"的语义。
        int normalGop = GopFor(fps, ResolveGopMode());
        int gop = fastGop ? Math.Min(normalGop, Math.Max(8, fps / 5)) : normalGop;
        // 空间自适应量化（A/B 对照用）：默认 spatial_aq=1 / aq-strength=4，可被环境变量覆盖。
        // 解析失败或越界一律回落默认并记 Warn，绝不抛异常把编码器起不来。
        var (aqSpatial, aqStrength) = ResolveAqConfig();
        // 多趟码率控制（P-C）：默认 0(disabled)，紧接 -rc vbr 之后；仅 NVENC 分支使用。
        var (multipass, _) = ResolveMultipassConfig();
        // gdigrab 采集上限 60：更高档只能"抓 60 + 按目标帧率补帧输出"
        int grabFps = Math.Min(fps, 60);
        bool paceToFps = gdi && fps > grabFps;
        // VBV 缓冲：原来 1/4 秒（kbps/4）偏紧，IDR/瞬动尖峰容易把 VBV 顶到欠流，码控被迫把
        // P 帧压糊。放宽到 1/3 秒（kbps/3）：仍是亚秒级短缓冲，配合 -delay 0 / -rc-lookahead 0 /
        // -zerolatency 1，编码器不攒帧，端到端延迟增量在 10ms 量级以内；代价是码控平滑空间略大。
        int bufsize = Math.Max(96, kbps / 3);
        // maxrate：**它就是这条路真正的码率天花板**，不是"允许偶尔超一点"的软限制。
        // 2026-12-18 实测（2560×1600@60 满屏噪声，hevc_nvenc -rc vbr -cq 24）：
        //   maxrate 1.5×(29490k) → 实测 30895 kbps（还能顶过 maxrate）
        //   maxrate 1.1×(21626k) → 实测 23062 kbps；再改 bufsize、再把 cq 提到 28 都是同一个数
        // 也就是说 vbr+cq 下码率完全由 maxrate 定，cq/bufsize 只在 cap 以下起作用。
        // 原来给 1.5× 的后果：60fps 档（目标 19660）实测冲到 28298 kbps，
        // 反而比 120fps 档（目标 22609）还高——"帧率越低码率越高"的倒挂就是这么来的，
        // 顺带把客户端解码管道顶到积压。改成 1.1×：60 档上限 21.6M、120 档上限 24.9M，
        // 单调关系恢复，额定画质由 cq 兜住（静止画面照样只花几百 kbps）。
        int maxrate = kbps * 11 / 10;
        bool scaled = outWidth > 0 && outHeight > 0;
        // 4:4:4 时色度全采样；硬件编码器的 GPU 直通路径只吃 4:2:0，所以真彩一律走下载+滤镜
        string pixFmt = trueColor ? (hevc ? "yuv444p" : "yuv444p") : "nv12";
        string swPixFmt = trueColor ? "yuv444p" : "yuv420p";
        // P1-1 直通判定：nv12（非 4:4:4）+ NVENC + ddagrab 已在显存的 d3d11 帧，NVENC 可直接接收，
        // 不加任何 -vf（无 hwdownload 回读、无格式转换）。已 lavfi 探针核实本构建 nvenc 支持 d3d11
        // 像素格式、d3d11→nvenc 无滤镜退出 0；4:4:4 与需要缩放时 gpuPassthrough 为 false，
        // 分别走下面的 hwdownload CPU 回读 / CPU scale，两条路保持不变。
        bool gpuPassthrough = !trueColor && encoder is "h264_nvenc" or "hevc_nvenc";
        var sb = new StringBuilder(360);
        // -progress pipe:2：机器可读进度块（key=value：fps=/frame=…）走 stderr，供 DrainStderr
        // 解析真实出帧率。lavfi 探针实测：与 -loglevel error 不冲突（error 级别仍吐进度块）；
        // 进度行在 DrainStderr 里只解析数值、不进错误尾巴，不会拖慢 stderr 读取线程。
        sb.Append("-hide_banner -loglevel error -nostdin -progress pipe:2 ");

        if (gdi)
        {
            // gdigrab 的 -framerate 只认 ≤60：给 90/120 它直接以 EINVAL 退出
            // （"Invalid framerate value"）——这就是以前"选 90/120 档不被采纳、悄悄掉回 60"的原因。
            // 现在把采集钉在 60，再用 fps 滤镜按目标帧率补齐输出，让整条链路（收包/解码/显示）
            // 真的跑在目标节拍上；真实运动信息仍然是 60Hz，这一条会写进日志与回执，不静默降级。
            sb.Append($"-f gdigrab -framerate {grabFps} -draw_mouse 0 -offset_x {gdiX} -offset_y {gdiY} -video_size {width}x{height} -i desktop ");
        }
        else if (grabIndex >= 0)
        {
            // ffmpeg 内部用 DXGI Desktop Duplication 抓屏，帧始终留在显存里
            // draw_mouse=0：光标不再编进画面。编进画面的话它只能跟着帧率走（60 次/秒），
            // 快速甩动时看到的是一串"瞬移"的点、没有轨迹；而且光标每动一下都要重新编码一块区域，
            // 白白吃掉码率和帧耗时。现在由控制端按输入事件自绘（AgentCapabilities.SelfDrawnCursor），
            // 光标是 250Hz + 零网络延迟，画面只管内容。
            sb.Append($"-f lavfi -i ddagrab=framerate={fps}:output_idx={grabIndex}:draw_mouse=0 ");
        }
        else
        {
            sb.Append($"-f rawvideo -pix_fmt {(nv12Input ? "nv12" : "bgra")} -s {width}x{height} -r {fps} -i pipe:0 ");
        }

        sb.Append("-an ");

        // ddagrab 出来的是 d3d11 硬件帧：NVENC 可以直接吃；需要缩放时先下载到内存，
        // 用 fast_bilinear 换速度（这一层是"虚拟分辨率"的实现点）。
        if (grabIndex >= 0 && !gdi)
        {
            int sw = scaled ? outWidth : width;
            int sh = scaled ? outHeight : height;
            if (gpuScale)
            {
                // ① 现场根因就在这一行：高分辨率 + 120fps 下 hwdownload+bicubic 是 CPU 回读，
                // 2560×1600@120 的 4:4:4 直接把吞吐打穿（配对失败 122/s、整屏横条）。
                // GPU 路径：d3d11 帧 → hwmap 到 CUDA → scale_cuda 做缩放+色度转换 → NVENC，
                // 全程显存，一帧都不回读 CPU，4:4:4 也就不再依赖 CPU 的 bicubic。
                sb.Append($"-vf hwmap=derive_device=cuda,scale_cuda={sw}:{sh}:interp_algo=bicubic:format={pixFmt} ");
            }
            else if (scaled)
            {
                // fast_bilinear 缩出来的画面发虚、细字边发灰（两段缩放里这是最糊的一段），
                // 改成 bicubic：同尺寸下 CPU 只多几个点，清晰度明显高一档。
                // 注意：这条是 CPU 回读路径，只允许在像素吞吐预算内使用（见 StartProcessLocked）。
                sb.Append($"-vf hwdownload,format=bgra,scale={outWidth}:{outHeight}:flags=bicubic,format={pixFmt} ");
            }
            else if (!gpuPassthrough)
            {
                // 非直通（QSV/AMF/软编，或 4:4:4 已在上面分支）：下载到 CPU 再转色度。
                sb.Append($"-vf hwdownload,format=bgra,format={pixFmt} ");
            }
            // gpuPassthrough 命中时这条分支什么都不加：d3d11 帧直送 NVENC，无滤镜（见上面判定注释）。
        }
        else
        {
            string pace = paceToFps ? $"fps={fps}," : string.Empty;
            if (nv12Input && !scaled && string.IsNullOrEmpty(pace))
            {
                // NV12 rawvideo 直送 NVENC（已由 WGC 计算着色器在 GPU 转色），不挂任何滤镜。
            }
            else if (scaled)
            {
                sb.Append($"-vf {pace}scale={outWidth}:{outHeight}:flags=bicubic,format={(nv12Input ? "nv12" : swPixFmt)} ");
            }
            else
            {
                sb.Append($"-vf {pace}format={(nv12Input ? "nv12" : swPixFmt)} ");
            }
        }

        switch (encoder)
        {
            case "h264_nvenc":
                // VBR + CQ：静止画面几乎不占带宽，动起来又能吃满上限。
                // 恒定 CBR 会让静态桌面白白烧掉 40Mbps，这是"低能耗"最大的浪费点。
                // p1 保时延（p4 同类画面会多 10+ ms）；清晰度靠 cq 与空间自适应量化顶住细笔画
                // cq 19 与 hevc 的 cq 20 同源问题：cq 模式下 -b:v/-maxrate 不生效，码率只认 cq。
                // 提到 23 与 hevc 的 24 对齐（H.264 同码率画质低于 HEVC，故档位差 1），aq 同样降到 4。
                //
                // 按分辨率换 preset（2026-12-18 实测，RTX 5070，3840×2160，同一时段 GPU 被占 99%）：
                //   4K h264_nvenc p1 = 39/41/85 fps（25.6/24.4/11.8ms 单帧）
                //   4K h264_nvenc p5 = 105 fps（9.5ms）
                //   4K hevc_nvenc p1 = 48~164 fps（受 GPU 占用影响大）
                // 也就是 4K 下 h264 的 p1 是"慢档"、p5 反而快 2~2.5 倍；1440p 两档都很快（226fps），
                // 低延迟的 p1 继续用。这条只按像素数切换，不改变其它尺寸的行为。
                bool bigFrame = (long)width * height >= 7_000_000;   // ≈4K 及以上
                string h264Preset = H264PresetFor(width, height);
                sb.Append($"-c:v h264_nvenc -preset {h264Preset} -tune ll -rc vbr -multipass {multipass} -cq 23 -spatial_aq {aqSpatial} -aq-strength {aqStrength} ");
                sb.Append($"-b:v {kbps}k -maxrate {maxrate}k -bufsize {bufsize}k ");
                sb.Append($"-g {gop} -bf 0 -delay 0 -forced-idr 1 -profile:v {(trueColor ? "high444p" : "high")} ");
                // rc-lookahead=0：NVENC 默认会往前看几帧再决定码率，等于先把画面扣在显存里
                sb.Append("-rc-lookahead 0 -zerolatency 1 ");
                // 一帧切成 4 片：控制端才能用切片级并行解码（-thread_type slice），
                // 既不多等技术多核，也不像帧级并行那样先攒几帧再出图
                sb.Append("-slices 4 ");
                break;

            case "hevc_nvenc":
                // 同画质比 H.264 省 30~40% 带宽；调优项与 H.264 一致，profile 交给 ffmpeg 按 pix_fmt 选
                // cq 20 在 2560×1600 高动态（游戏）画面实测顶到 53Mbps：cq 模式下 -b:v/-maxrate
                // 被 NVENC 架空，码率完全由 cq 决定（网卡实测 53.15Mbps vs 设定 19.6Mbps）。
                // 提到 24：码率约降到一半量级，单帧变小后 NVENC 输入队列与 WiFi 空口压力同步回落；
                // aq-strength 8→4：空间自适应量化越激进，编码器内部逐块分析越重，GPU 被其他应用
                // 占满时这部分开销会和抓屏抢同一份前端资源，降到 4 是低风险的减负。
                sb.Append($"-c:v hevc_nvenc -preset p1 -tune ll -rc vbr -multipass {multipass} -cq 24 -spatial_aq {aqSpatial} -aq-strength {aqStrength} ");
                sb.Append($"-b:v {kbps}k -maxrate {maxrate}k -bufsize {bufsize}k ");
                sb.Append($"-g {gop} -bf 0 -delay 0 -forced-idr 1 ");
                sb.Append("-rc-lookahead 0 -zerolatency 1 -slices 4 ");
                break;

            case "hevc_qsv":
                sb.Append($"-c:v hevc_qsv -preset veryfast -b:v {kbps}k -maxrate {maxrate}k -bufsize {bufsize}k ");
                sb.Append($"-g {gop} -bf 0 -low_power 0 ");
                break;

            case "hevc_amf":
                sb.Append($"-c:v hevc_amf -quality speed -rc vbr_peak -b:v {kbps}k -maxrate {maxrate}k -bufsize {bufsize}k ");
                sb.Append($"-g {gop} -bf 0 ");
                break;

            case "h264_qsv":
                sb.Append($"-c:v h264_qsv -preset veryfast -b:v {kbps}k -maxrate {maxrate}k -bufsize {bufsize}k ");
                sb.Append($"-g {gop} -bf 0 -look_ahead 0 -async_depth 1 ");
                break;

            case "h264_amf":
                sb.Append($"-c:v h264_amf -quality speed -rc vbr_peak -b:v {kbps}k -maxrate {maxrate}k -bufsize {bufsize}k ");
                sb.Append($"-g {gop} -bf 0 ");
                break;

            case "libx265":
                sb.Append("-c:v libx265 -preset ultrafast -tune zerolatency -pix_fmt " + swPixFmt + " ");
                sb.Append($"-b:v {kbps}k -maxrate {maxrate}k -bufsize {bufsize}k ");
                sb.Append($"-x265-params log-level=error:bframes=0:rc-lookahead=0:sync-lookahead=0:scenecut=0:slices=4:keyint={gop} ");
                break;

            default:
                sb.Append("-c:v libx264 -preset superfast -tune zerolatency ");
                sb.Append($"-profile:v {(trueColor ? "high444" : "high")} ");
                sb.Append($"-bf 0 -g {gop} -b:v {kbps}k -maxrate {maxrate}k -bufsize {bufsize}k ");
                sb.Append("-x264-params sync-lookahead=0:rc-lookahead=0:scenecut=0:slices=4 ");
                break;
        }

        sb.Append(hevc ? "-f hevc -flush_packets 1 pipe:1" : "-f h264 -flush_packets 1 pipe:1");
        return sb.ToString();
    }

    private void ReadLoop(Process proc)
    {
        var stream = proc.StandardOutput.BaseStream;
        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);

        try
        {
            while (_running)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                _splitter.Feed(buffer.AsSpan(0, read), EmitPacket);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 进程被关闭，正常退出
        }
        catch (Exception ex)
        {
            Log.Error($"H.264 读取线程异常：{ex.Message}");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void EmitPacket(byte[] buffer, int length, bool keyframe)
    {
        var callback = _onPacket;
        if (callback == null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            return;
        }

        long now = Environment.TickCount64;
        bool isFirstPacket = Interlocked.CompareExchange(ref _firstPacketTicks, now, 0) == 0;

        var packet = new EncodedPacket(buffer, length, keyframe, VideoCodec.H264);
        Interlocked.Increment(ref _packetsOut);
        if (keyframe)
        {
            long previousKeyframe = Interlocked.Exchange(ref _lastKeyframeOutTicks, now);
            long pipeStart = Interlocked.Read(ref _pipeStartTicks);
            long want = Interlocked.Exchange(ref _idrWantTicks, 0);
            int gop = CurrentGop;

            // 证据行 1：每条管道的第一帧必须是 IDR。以前这里全程静默，现场只能靠"客户端解码 0"
            // 反推"码流里没有 IDR"，而真正的问题在两处（被控端参数 / 控制端解码器），谁也坐实不了。
            if (previousKeyframe == 0)
            {
                Log.Ok($"[关键帧] 首帧=IDR（gop={gop} 管道启动后 {now - pipeStart}ms pid={ProcessId}）");
            }

            // 证据行 2：控制端请求 → 真 IDR 落流的实测延迟。
            if (want != 0)
            {
                long t = now - want;
                string way = pipeStart != 0 && want - pipeStart < 800 ? "重建" : "自然GOP";
                // 档位（常规/应急）必须写进证据行：常规档 gop=60（1s）随机命中 172ms 的概率是 17%，
                // 应急档 gop=12（200ms）是 86%。只写 gop 数值不够，现场还得倒推档位，这条把歧义消掉。
                string tier = GopTierName;
                if (t <= IdrSlowThresholdMs)
                {
                    Log.Ok($"[关键帧] 请求→IDR 已下发（gop={gop} 档位={tier} t={t}ms 方式={way} 阈值={IdrSlowThresholdMs}ms）");
                    SessionDiag.Current?.Note($"[关键帧] 请求→IDR 已下发 gop={gop} 档位={tier} t={t}ms 方式={way}");
                }
                else
                {
                    // 自然 IDR 最坏一个 GOP 周期才到，这条如实记慢，不再谎报"已下发"。
                    Log.Warn($"[关键帧] 请求→IDR 慢（gop={gop} 档位={tier} t={t}ms > {IdrSlowThresholdMs}ms 方式={way}）");
                    SessionDiag.Current?.Note($"[关键帧] 请求→IDR 慢 gop={gop} 档位={tier} t={t}ms 方式={way}");
                }
            }
        }
        else if (isFirstPacket)
        {
            Log.Error($"[关键帧] FAIL：管道首个出包不是 IDR（gop={CurrentGop} 首包 {length}B）");
        }
        try
        {
            callback(packet);
        }
        finally
        {
            packet.Dispose();
        }
    }

    private void DrainStderr(Process proc)
    {
        try
        {
            var reader = proc.StandardError;
            while (true)
            {
                string? line = reader.ReadLine();
                if (line == null) break;
                if (line.Length == 0) continue;

                // -progress pipe:2 的机器可读进度块（key 白名单见 IsProgressLine）：只解析出帧率/帧数，
                // 整段不进 _stderrTail——否则每秒几行进度会把 4KB 错误尾巴刷爆，把真正的错误挤掉。
                // 解析是纯字符串匹配，不做 IO、不抢长锁，不会拖慢这条独立的 stderr 读取线程。
                if (IsProgressLine(line))
                {
                    ParseProgress(line);
                    continue;
                }

                lock (_stderrTail)
                {
                    if (_stderrTail.Length > 4096) _stderrTail.Remove(0, _stderrTail.Length - 2048);
                    _stderrTail.AppendLine(line);
                }
            }
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>机器可读进度块：key 在白名单内的 key=value 行；流级参数（stream_0_0_q 等）按前缀放行。</summary>
    private static bool IsProgressLine(string line)
    {
        int eq = line.IndexOf('=');
        if (eq <= 0) return false;
        string key = line[..eq];
        return ProgressKeys.Contains(key) || key.StartsWith("stream_", StringComparison.Ordinal);
    }

    private void ParseProgress(string line)
    {
        var fpsM = ProgressFpsRegex.Match(line);
        if (fpsM.Success
            && double.TryParse(fpsM.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fps))
        {
            Volatile.Write(ref _encoderFps, fps);
            return;
        }

        var frameM = ProgressFrameRegex.Match(line);
        if (frameM.Success
            && long.TryParse(frameM.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long frames))
        {
            Interlocked.Exchange(ref _encoderFrames, frames);
        }
    }

    public void PushFrame(IntPtr bits, int stride, int width, int height)
    {
        if (_grabOutputIndex >= 0) return; // ffmpeg 自己抓屏，不需要外部喂帧

        var stdin = _stdin;
        if (stdin == null || !_running) return;

        int length = _nv12Input ? width * height * 3 / 2 : stride * height;
        var span = new ReadOnlySpan<byte>((void*)bits, length);

        try
        {
            stdin.Write(span);
            stdin.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 编码进程已崩溃：标记不存活，由会话层决定是否重启
            _running = false;
            Log.Warn("H.264 编码进程写入失败，可能已退出");
        }
    }

    /// <summary>
    /// 记录上一帧采集完成时刻（GDI 采集点）。QPC tick 只用于本机采集→出包差值，
    /// 绝不跨机传递；未对齐/不可测时传 0，出包头对应字段写 0 并在聚合里标 N/A。
    /// </summary>
    public void CaptureStamp(uint captureMs, long captureQpcTicks) =>
        _splitter.StampCapture(captureMs, captureQpcTicks);

    private void DrainStderrIfAny()
    {
        lock (_stderrTail)
        {
            if (_stderrTail.Length > 0)
            {
                Log.Error($"ffmpeg: {_stderrTail.ToString().Trim()}");
                _stderrTail.Clear();
            }
        }
    }

    private void CleanupProcess(Process proc, bool force = false)
    {
        // pid 必须在碰任何可能失效的句柄之前先落到 int 上。
        //
        // 2026-12-12 22:09:07 现场：RequestKeyframe → StopProcessLocked → CleanupProcess 在
        // proc.Dispose() 之后又读 proc.Id，System.Diagnostics.Process.get_Id() 抛
        // InvalidOperationException("No process is associated with this object.")，
        // 异常一路冒到 ReceiveLoop → 会话异常 → Run 退出，客户端只剩 5 包/s、解码 0.2fps。
        // 台账键只认这个存下来的 int；句柄失效就拿不到 pid 也无所谓，Job Object 会收尸。
        int pid = 0;
        bool mine = ReferenceEquals(_proc, proc);
        if (mine) pid = Volatile.Read(ref _pid);
        if (pid == 0)
        {
            try { pid = proc.Id; } catch { /* 句柄已失效：当作没有 pid */ }
        }

        try
        {
            try
            {
                if (!proc.HasExited)
                {
                    // 1) 先体面：关 stdin，ffmpeg 读到 EOF 会把缓冲刷完自己退出
                    try { proc.StandardInput.BaseStream.Close(); } catch { /* 忽略 */ }

                    // 2) 1.5 秒还赖着就强杀；force=true 时跳过这 1.5 秒（见 CleanupProcess 的调用方注释）
                    if (force || !proc.WaitForExit(force ? 150 : 1500))
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { /* 忽略 */ }

                        // 3) 杀完必须等它真的死透：Kill 只是发信号，DXGI 桌面复制的句柄要等
                        //    进程对象回收才释放。不等就立刻起下一个抓屏者，新进程会拿不到干净的句柄。
                        if (!proc.WaitForExit(2500))
                        {
                            Log.Warn($"ffmpeg pid={pid} 强杀后 2.5 秒仍未退出，交给 Job Object 收尸");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // 收尸过程中的任何异常都不许外泄：会话活着比"这条管道收得漂亮"重要得多。
                Log.Warn($"收编码管道 pid={pid} 时遇到异常（已忽略，Job Object 兜底）：{ex.GetType().Name}: {ex.Message}");
            }

            try { proc.Dispose(); } catch { /* 忽略 */ }
            if (pid != 0) LivePipes.TryRemove(pid, out _);

            if (mine)
            {
                _proc = null;
                Volatile.Write(ref _pid, 0);

                // P0-B 第四道防线：关掉 Job 句柄。上面任何一步失败（权限、句柄、卡死），
                // 关 Job 都会让内核把这条管道里所有进程一起收掉，不会留下孤儿。
                if (_job != IntPtr.Zero)
                {
                    ChildProcessJob.Release(_job);
                    _job = IntPtr.Zero;
                }
            }

            _stdin = null;
        }
        catch (Exception ex)
        {
            Log.Warn($"收编码管道 pid={pid} 后段异常（已忽略）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void StopProcessLocked(bool force = false)
    {
        _running = false;
        var proc = _proc;
        var stdin = _stdin;
        _stdin = null;

        try { stdin?.Close(); } catch { /* 忽略 */ }
        if (proc != null) CleanupProcess(proc, force);

        _stdoutThread?.Join(300);
        _stderrThread?.Join(300);
        _stdoutThread = null;
        _stderrThread = null;

        DrainStderrIfAny();
    }

    /// <summary>
    /// 不等体面退出、直接收掉编码进程。只用在"这条管道马上要被替换掉、最后一帧没人再等"的场景
    /// （切档拆旧管道、切完收旧管道）：ddagrab 在抓屏时不理会 stdin EOF，默认的 1.5 秒优雅等待
    /// 每档白等 1.5 秒，凑成了用户看到的"切一下卡三秒"。画面由控制端保帧兜住，丢下的半帧不影响。
    /// </summary>
    public void DisposeImmediate()
    {
        lock (_gate)
        {
            StopProcessLocked(force: true);

            if (_job != IntPtr.Zero)
            {
                ChildProcessJob.Release(_job);
                _job = IntPtr.Zero;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            StopProcessLocked();

            // 兜底：StopProcessLocked 没走成（例如 _proc 已被别处换掉）时，
            // 只要 Job 句柄还在就关掉它，子进程一定跟着死。
            if (_job != IntPtr.Zero)
            {
                ChildProcessJob.Release(_job);
                _job = IntPtr.Zero;
            }
        }
    }
}

/// <summary>
/// Annex-B 码流解析：把 NAL 序列组装成“访问单元”（= 一帧）。
/// 判断新帧开始：AUD、SPS（在已有 slice 之后）、或 first_mb_in_slice == 0 的 slice。
/// </summary>
internal sealed class AnnexBSplitter
{
    private byte[] _pending = new byte[128 * 1024];
    private int _pendingLength;
    private byte[] _accessUnit = new byte[512 * 1024];
    private int _accessUnitLength;
    private bool _hasSlice;
    private bool _keyframe;

    // ── e2e 帧戳：上一帧采集完成时刻（GDI 采集点传入；DXGI/gdigrab 路径为 0，按不可测 N/A）──
    private uint _stampCaptureMs;
    private long _stampCaptureQpc;
    private uint _frameSeq;

    /// <summary>记录采集完成时刻（对齐轴 ms + 本机 QPC tick）；QPC 只用于同机差值。</summary>
    public void StampCapture(uint captureMs, long captureQpcTicks)
    {
        _stampCaptureMs = captureMs;
        _stampCaptureQpc = captureQpcTicks;
    }

    /// <summary>当前是否按 HEVC 解析 NAL（H.265 的 NAL 头与关键帧判定都不同）。</summary>
    public bool Hevc { get; set; }

    /// <summary>控制端时钟 − 本机时钟（毫秒）；由编码器在启动时写入，用于给每帧打采集时刻。</summary>
    public long ClockOffsetMs { get; set; }

    /// <summary>时钟是否已对齐（同机时偏移为 0，仍然算对齐）。</summary>
    public bool ClockAligned { get; set; }

    /// <summary>实时时钟来源（见 H264Encoder.ClockSource），为 null 时用上面的静态值。</summary>
    public Func<(long OffsetMs, bool Aligned)>? Clock { get; set; }

    public void Reset()
    {
        _pendingLength = 0;
        _accessUnitLength = 0;
        _hasSlice = false;
        _keyframe = false;
    }

    public void Feed(ReadOnlySpan<byte> data, Action<byte[], int, bool> emit)
    {
        EnsurePending(_pendingLength + data.Length);
        data.CopyTo(_pending.AsSpan(_pendingLength));
        _pendingLength += data.Length;

        int position = FindStartCode(_pending, 0, _pendingLength);
        while (position >= 0)
        {
            // 从 "00 00 01" 的末尾起算，前缀多出的 0 会被当作上一 NAL 的尾部零字节裁掉
            const int scLength = 3;
            int next = FindStartCode(_pending, position + scLength, _pendingLength);
            if (next < 0) break;

            HandleNal(_pending.AsSpan(position + scLength, next - position - scLength), emit);
            position = next;
        }

        if (position > 0)
        {
            int remaining = _pendingLength - position;
            Buffer.BlockCopy(_pending, position, _pending, 0, remaining);
            _pendingLength = remaining;
        }
        else if (position < 0)
        {
            // 完全没有起始码：保留末尾 3 字节（可能是被截断的起始码），其余丢弃
            int keep = Math.Min(_pendingLength, 3);
            Buffer.BlockCopy(_pending, _pendingLength - keep, _pending, 0, keep);
            _pendingLength = keep;
        }
    }

    private void HandleNal(ReadOnlySpan<byte> nal, Action<byte[], int, bool> emit)
    {
        int length = nal.Length;
        while (length > 0 && nal[length - 1] == 0) length--;
        if (length <= 0) return;

        // HEVC 的 NAL 头是 2 字节（type 在第一个字节的 1~6 位），H.264 是 1 字节（低 5 位）
        int type = Hevc ? (nal[0] >> 1) & 0x3F : nal[0] & 0x1F;
        bool isSlice = Hevc ? type <= 31 : type is 1 or 2 or 5;

        bool startsNewAccessUnit = false;
        if (Hevc)
        {
            // AUD(35) 开新帧；VPS(32)/SPS(33)/PPS(34) 出现在已有 slice 之后也说明新帧开始
            if (type == 35 || ((type is 32 or 33 or 34) && _hasSlice))
            {
                startsNewAccessUnit = true;
            }
            else if (isSlice && length > 2 && (nal[2] & 0x80) != 0 && _hasSlice)
            {
                // first_slice_segment_in_pic_flag
                startsNewAccessUnit = true;
            }
        }
        else if (type == 9)
        {
            startsNewAccessUnit = true;
        }
        else if (type == 7 && _hasSlice)
        {
            startsNewAccessUnit = true;
        }
        else if (isSlice && length > 1 && (nal[1] & 0x80) != 0 && _hasSlice)
        {
            startsNewAccessUnit = true;
        }

        if (startsNewAccessUnit && _accessUnitLength > 0)
        {
            Emit(emit);
        }

        EnsureAccessUnit(_accessUnitLength + length + 4);
        _accessUnit[_accessUnitLength++] = 0;
        _accessUnit[_accessUnitLength++] = 0;
        _accessUnit[_accessUnitLength++] = 0;
        _accessUnit[_accessUnitLength++] = 1;
        nal[..length].CopyTo(_accessUnit.AsSpan(_accessUnitLength));
        _accessUnitLength += length;

        // IRAP（16~23）是 HEVC 的关键帧；H.264 是 IDR(5)
        if (Hevc ? type is >= 16 and <= 23 : type == 5) _keyframe = true;
        if (isSlice) _hasSlice = true;
    }

    private void Emit(Action<byte[], int, bool> emit)
    {
        if (_accessUnitLength == 0) return;

        // 只有 SPS/PPS 而没有图像数据的访问单元直接丢弃，避免解码器报 "missing picture"
        if (!_hasSlice)
        {
            _accessUnitLength = 0;
            _keyframe = false;
            return;
        }

        int total = VideoPayload.H264HeaderSize + _accessUnitLength;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            // pts 写成"控制端时间轴上的采集时刻"，控制端收到后一减就是真实端到端延迟。
            // 没对齐时钟（旧控制端）时写 0，控制端就只显示 RTT。
            // 注意：同机测试时偏差正好是 0，不能拿"偏移非 0"当对齐标志。
            long offset = ClockOffsetMs;
            bool aligned = ClockAligned;
            if (Clock != null)
            {
                var live = Clock();
                offset = live.OffsetMs;
                aligned = live.Aligned;
            }

            uint pts = aligned
                ? unchecked((uint)(Environment.TickCount64 + offset))
                : 0u;

            // e2e 帧戳：EncodeOutMs 与旧 PtsMs 同源同值；CaptureMs 来自 GDI 采集完成点；
            // CaptureToEncodeUs 用本机 QPC 差值折算 µs。DXGI/gdigrab 路径采集在 ffmpeg 进程内，
            // _stampCaptureMs/Qpc 为 0，对应字段写 0，聚合整段标 N/A，不拿 0 冒充实测均值。
            uint captureMs = _stampCaptureMs;
            uint captureToEncodeUs = 0;
            if (_stampCaptureQpc != 0)
            {
                long captureUs = PerfTrace.Us(Stopwatch.GetTimestamp() - _stampCaptureQpc);
                captureToEncodeUs = captureUs <= 0 ? 0u : (uint)Math.Min(captureUs, uint.MaxValue);
            }
            VideoPayload.WriteH264Header(buffer, _keyframe, pts, _frameSeq++, captureMs, pts, captureToEncodeUs);
            _accessUnit.AsSpan(0, _accessUnitLength).CopyTo(buffer.AsSpan(VideoPayload.H264HeaderSize));
            emit(buffer, total, _keyframe);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }

        _accessUnitLength = 0;
        _hasSlice = false;
        _keyframe = false;
    }

    private void EnsurePending(int size)
    {
        if (_pending.Length >= size) return;
        int next = _pending.Length;
        while (next < size) next *= 2;
        Array.Resize(ref _pending, next);
    }

    private void EnsureAccessUnit(int size)
    {
        if (_accessUnit.Length >= size) return;
        int next = _accessUnit.Length;
        while (next < size) next *= 2;
        Array.Resize(ref _accessUnit, next);
    }

    private static int FindStartCode(byte[] buffer, int from, int end)
    {
        for (int i = from; i + 2 < end; i++)
        {
            if (buffer[i] == 0 && buffer[i + 1] == 0 && buffer[i + 2] == 1) return i;
        }
        return -1;
    }
}

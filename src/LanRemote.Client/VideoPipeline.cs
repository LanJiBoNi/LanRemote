using System.Buffers;
using System.Diagnostics;
using LanRemote.Client.Decoding;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Client;

/// <summary>接收解码后的 BGRA 帧（缓冲区由调用方移交，实现方负责归还 ArrayPool）。</summary>
public interface IVideoSurface
{
    /// <summary>
    /// 尺寸双上报。
    /// <para>streamW/streamH：协商编码尺寸（管线 _width/_height，握手/档位协商得到，不是实测到达帧尺寸）；</para>
    /// <para>renderW/renderH：解码输出的渲染面尺寸（管线 _outWidth/_outHeight，画面绘制与坐标映射用）。</para>
    /// </summary>
    void OnVideoSize(int streamW, int streamH, int renderW, int renderH);

    /// <summary>一帧 BGRA。ptsMs 是被控端出包时刻（已对齐到本机时钟），0 表示没有时间戳。宽高沿用渲染面尺寸（画面绘制用）。</summary>
    /// <param name="frameSeq">被控端单调序号；0 = 旧端未带序号。</param>
    /// <param name="captureMs">抓屏完成时刻（对齐轴 ms）；0 = 未对齐/不可测，e2e 整段 N/A。</param>
    /// <param name="encodeOutMs">AU 出包时刻（对齐轴 ms），与 ptsMs 同源同值。</param>
    /// <param name="arriveTicks">本机收包时刻（对齐轴 TickCount64 ms）。</param>
    void OnFrame(byte[] bgra, int length, int x, int y, int width, int height, uint ptsMs,
        uint frameSeq, uint captureMs, uint encodeOutMs, long arriveTicks);

    /// <summary>端到端画面延迟（毫秒）：被控端采集 → 本机收到。旧被控端不打时间戳，不会调用。</summary>
    void OnVideoLatency(int milliseconds);
}

/// <summary>
/// 视频管线：按被控端协商的编码格式选择解码方式，并把帧交给 UI 呈现。
/// H.264 交给 ffmpeg 解码子进程；RawBgra 直接当位图绘制。
/// </summary>
public sealed class VideoPipeline : IDisposable
{
    private readonly IVideoSurface _surface;
    private readonly string? _ffmpegPath;
    private H264Decoder? _decoder;
    private VideoCodec _codec;
    private int _width;
    private int _height;
    private int _outWidth;
    private int _outHeight;
    /// <summary>编码流是真彩 4:4:4（决定 GPU 缩放后 hwdownload 用哪种像素格式）。</summary>
    private bool _fullChroma;

    /// <summary>
    /// S4 配对：每送一帧记一个 QPC 时刻，解码回调 FIFO 取最旧一条求"投喂 → 出 BGRA"。
    /// 与 <see cref="_ptsQueue"/> 同进同出、同清，任何一个清空点都必须一起清，否则配对会错位。
    /// </summary>
    private readonly Queue<long> _feedQpc = new();

    /// <summary>已送进解码器、但还没吐出来的帧时间戳与 e2e 帧戳（FIFO，用来把时刻配到解码后的帧上）。</summary>
    private readonly Queue<(uint Pts, uint Seq, uint CaptureMs, uint EncodeOutMs, long ArriveTicks)> _ptsQueue = new();
    private readonly object _ptsLock = new();

    /// <summary>
    /// e2e 分段聚合（采集→出帧 / 出帧→收到 / 收到→上屏 / 真 e2e）。
    /// 分位复用 <see cref="PerfRing"/>；收包/渲染线程只做槽位读写，TakeWindow 只在统计线程调。
    /// </summary>
    public readonly E2eLatencyAggregator E2e = new();

    /// <summary>S3 环路（pts → 本机拿到包，含被控端待发队列、网络与时钟对齐误差），单位 µs。</summary>
    public readonly PerfRing PerfS3 = new();

    /// <summary>S4 解码（投喂解码器 → 出可呈现帧，含码流队列等待），单位 µs。</summary>
    public readonly PerfRing PerfS4 = new();

    /// <summary>迟到被丢的帧数（超过 150ms 才到，解出来只会是"旧画面"）。</summary>
    private long _droppedLate;

    /// <summary>上一条被接受的已对齐 pts（单调基线；0=本会话还没有基线）。</summary>
    private uint _lastAcceptedPts;

    /// <summary>被单调 pts 保护挡下的帧数（重复并列 / 回退陈旧）。</summary>
    private long _droppedDupPts;

    /// <summary>已向被控端请求关键帧（IDR）的次数（矩阵观测用）。</summary>
    private long _keyframeRequested;

    /// <summary>已收到的关键帧（IDR）包数（矩阵观测用）。</summary>
    private long _keyframeReceived;

    /// <summary>缺参考帧突发策略：窗口内 POC 告警密集时主动催 IDR。</summary>
    private readonly RefBurstPolicy _refBurst = new();

    /// <summary>
    /// 解码管道里允许压着的帧数。压着 = 固定延迟，所以这个数要小；
    /// 太小又会因为正常抖动频繁重同步（每次都要等一帧关键帧），8 帧是实测的平衡点。
    /// </summary>
    private const int MaxInFlightFrames = 8;

    /// <summary>正在等关键帧重新对齐码流（这期间非关键帧一律不送）。</summary>
    private bool _resync;

    /// <summary>收包线程与"换尺寸/换解码器"互斥用的锁，见 Start 的注释。</summary>
    private readonly object _gate = new();

    /// <summary>色度候选档位（与 H264Decoder.Start 的候选表同序）。配置失败一次就换下一档。</summary>
    private static readonly string[] Chromas444 = { "yuv444p", "nv12", "yuv420p" };
    private static readonly string[] Chromas420 = { "nv12", "yuv420p", "yuv444p" };

    /// <summary>下一次重建优先试的色度档。</summary>
    private int _chromaIdx;

    /// <summary>解码器最近一次建起来的时刻（用来判"喂了半天还一帧不出"的僵尸）。</summary>
    private long _decoderStartTicks;

    /// <summary>最近一次自动重建的时刻（防抖：两次重建至少隔 500ms）。</summary>
    private long _lastAutoRebuildTicks;

    /// <summary>解码器建起→第一帧出图的毫秒数，-1=还没出过帧（每次 Start 重置）。</summary>
    private long _firstFrameLatencyMs = -1;

    /// <summary>当前解码器实例的戳（换解码器就 +1），老实例晚到的首帧不许改写指标。</summary>
    private long _decoderStamp;

    /// <summary>解码器失活/僵尸监视线程。</summary>
    private Thread? _watchdog;
    private volatile bool _watchdogRun;

    /// <summary>需要一帧关键帧时回调（由 MainWindow 接到会话的 RequestKeyframe）。</summary>
    public Action? NeedKeyframe { get; set; }

    /// <summary>取出并清零"管线本地积压/等 IDR 丢弃"计数（窗口口径，调用方 Drain 后用于统计行）。</summary>
    public long TakeDroppedLate() => Interlocked.Exchange(ref _droppedLate, 0);

    /// <summary>取出并清零"重复/回退 pts 被单调保护挡下"的计数（矩阵观测用）。</summary>
    public long TakeDroppedDupPts() => Interlocked.Exchange(ref _droppedDupPts, 0);

    /// <summary>只读快照：被单调保护挡下的累计帧数（不清零，供主统计行观测）。</summary>
    public long DroppedDupPtsSnapshot => Interlocked.Read(ref _droppedDupPts);

    /// <summary>解码器建起→第一帧出图的毫秒数（-1=本次 Start 后还没出帧）。现场验收首帧看这个。</summary>
    public int FirstFrameLatencyMs => (int)Interlocked.Read(ref _firstFrameLatencyMs);

    /// <summary>协商编码流尺寸（管线 _width/_height，握手/档位协商得到，非实测到达帧尺寸）。</summary>
    public int StreamWidth => _width;
    public int StreamHeight => _height;

    /// <summary>解码输出渲染面尺寸（_outWidth/_outHeight，画面绘制与坐标映射用）。</summary>
    public int RenderWidth => _outWidth;
    public int RenderHeight => _outHeight;

    /// <summary>是否处于等关键帧重新对齐状态。</summary>
    public bool Resyncing => _resync;

    /// <summary>已请求关键帧次数。</summary>
    public long KeyframeRequested => Interlocked.Read(ref _keyframeRequested);

    /// <summary>已收到关键帧包数。</summary>
    public long KeyframeReceived => Interlocked.Read(ref _keyframeReceived);

    /// <summary>管线 pts 待配对队列长度（在途水位之一）。</summary>
    public int PipelineQueued { get { lock (_ptsLock) return _ptsQueue.Count; } }

    /// <summary>解码器输入在途帧数（pushed - decoded）。</summary>
    public long DecoderInFlight => _decoder?.InFlight ?? 0;

    /// <summary>只读快照：当前解码器 stdin 队列溢出（整队清空）累计次数（不清零；解码器实例被看门狗重建后随新实例起算）。</summary>
    public long DecoderDroppedPacketsSnapshot => _decoder?.DroppedPackets ?? 0;

    /// <summary>只读快照：解码器累计缺参考帧（POC）告警数（不清零，供主统计行观测）。</summary>
    public long MissingRefSnapshot => _decoder?.MissingRefCount ?? 0;

    /// <summary>只读快照：解码器累计 DTS 非单调告警数（不清零，仅观测）。</summary>
    public long DtsSnapshot => _decoder?.DtsCount ?? 0;

    /// <summary>请求一帧关键帧：计数 + 回调（会话可能已断，回调异常吞掉）。</summary>
    private void RaiseNeedKeyframe()
    {
        Interlocked.Increment(ref _keyframeRequested);
        try { NeedKeyframe?.Invoke(); } catch { /* 会话可能正好断了 */ }
    }

    public VideoPipeline(IVideoSurface surface, string? ffmpegPath)
    {
        _surface = surface;
        _ffmpegPath = ffmpegPath;
    }

    public string CodecName => _codec switch
    {
        VideoCodec.H264 => "H.264",
        VideoCodec.H265 => "H.265",
        _ => "RAW",
    };

    public void Start(int width, int height, VideoCodec codec, int renderWidth = 0, int renderHeight = 0, bool fullChroma = false)
    {
        // 换尺寸会重建解码器，而收包线程可能正抱着旧解码器往里送帧。
        // 两边抢同一个 _decoder 的后果是 ObjectDisposedException 在收包线程上炸掉整个进程
        // （表现为"改一下分辨率/拉一下窗口，客户端直接消失"）。所有入口统一排同一把锁。
        lock (_gate)
        {
            StartCore(width, height, codec, renderWidth, renderHeight, fullChroma);
        }
    }

    private void StartCore(int width, int height, VideoCodec codec, int renderWidth, int renderHeight, bool fullChroma)
    {
        int outWidth = renderWidth > 0 ? renderWidth : width;
        int outHeight = renderHeight > 0 ? renderHeight : height;

        // O3 复用判定：编码尺寸 / codec / 真彩 / 输出渲染尺寸全都未变时，保留现有解码器子进程，
        // 只清输入队列并等下一关键帧刷新 SPS/PPS；任一项变化才 Stop + 重建解码器。
        bool canReuse = _decoder != null
            && _codec == codec
            && _width == width && _height == height
            && _fullChroma == fullChroma
            && _outWidth == outWidth && _outHeight == outHeight
            && codec is VideoCodec.H264 or VideoCodec.H265
            && _ffmpegPath != null;

        if (!canReuse)
        {
            Stop();
            _width = width;
            _height = height;
            _codec = codec;
            _fullChroma = fullChroma;
            // 换尺寸 = 新码流从头开始，必须等一张 IDR 起头。
            // 以前这里是 false：新解码器一上来就吃 P 帧，参考帧根本不存在，
            // 解出来就是成块的坏画面（用户说的"切完分辨率花屏"）。
            _resync = true;
            _outWidth = outWidth;
            _outHeight = outHeight;

            if (codec is VideoCodec.H264 or VideoCodec.H265 && _ffmpegPath != null)
            {
                CreateDecoder(outWidth, outHeight);
                if (_decoder == null)
                {
                    // 以前这里是静默退回 RawBgra：码流明明是 H.264/H.265，却按"原始 BGRA 差分矩形"
                    // 去解释，于是每一包都被当垃圾扔掉——画面永远黑，日志里一个字都没有，
                    // 现场只能看到"收包 60/s、解码 0.0fps、在途 0、迟到 0"。这条静默降级是黑屏的直接帮凶。
                    // 现在如实报 FAIL，保持 H.264/H.265 口径不动，由看门狗每 200ms 重试换档重建。
                    Log.Error($"[解码] FAIL：{CodecName} 解码器建不起来（out={outWidth}×{outHeight}，色度候选全失败）→ 交看门狗重试");
                }
            }
            else if (codec is VideoCodec.H264 or VideoCodec.H265)
            {
                // 客户端没有 ffmpeg：解不了压缩流，提示用户
                Log.Error("未找到 ffmpeg，无法解码视频画面。请安装 ffmpeg 或让被控端使用 --codec raw。");
                _codec = VideoCodec.RawBgra;
                outWidth = width;
                outHeight = height;
                _outWidth = outWidth;
                _outHeight = outHeight;
            }
        }
        else
        {
            // 复用路径：参数未变（典型是只改了帧率/码率），但被控端那条编码管道已经被重启，
            // 码流是从一张新 IDR 重新开始的。必须和重建一样等 IDR：继续吃旧 GOP 的 P 帧，
            // 参考帧属于上一条管道，解出来就是花屏。
            _width = width;
            _height = height;
            _codec = codec;
            _fullChroma = fullChroma;
            _outWidth = outWidth;
            _outHeight = outHeight;
            _resync = true;
            _decoder!.FlushInput();
        }

        StartWatchdog();
        // 流尺寸填协商编码尺寸 _width/_height（非实测到达帧尺寸）；渲染面填 outWidth/outHeight。
        _surface.OnVideoSize(_width, _height, outWidth, outHeight);

        // 新起/复用的解码器都在等 IDR：主动催一帧，别干等被控端那条 GOP 走到底（最多 1 秒空白）。
        if (_resync && _decoder != null) RaiseNeedKeyframe();
    }

    /// <summary>建一个解码器子进程；失败时 _decoder 保持 null。</summary>
    private void CreateDecoder(int outWidth, int outHeight)
    {
        if (_ffmpegPath == null) return;

        bool hevc = _codec == VideoCodec.H265;
        bool needScale = outWidth != _width || outHeight != _height;
        string[] chromas = _fullChroma ? Chromas444 : Chromas420;
        string? preferred = needScale ? chromas[Math.Min(_chromaIdx, chromas.Length - 1)] : null;
        // 每个解码器实例自带起算时刻与"我是当前那一个"的戳：老实例的回调晚到时
        // 绝不能拿新的起算时刻算首帧时延，否则日志里会冒出"首帧 1969ms"这种假数。
        long myStartTicks = Environment.TickCount64;
        long myStamp = Interlocked.Increment(ref _decoderStamp);

        var decoder = new H264Decoder(_width, _height, outWidth, outHeight, (buffer, length) =>
        {
            uint pts;
            uint seq = 0, captureMs = 0, encodeOutMs = 0;
            long arriveTicks = 0;
            long feedQpc = 0;
            lock (_ptsLock)
            {
                if (_ptsQueue.Count > 0)
                {
                    var entry = _ptsQueue.Dequeue();
                    pts = entry.Pts;
                    seq = entry.Seq;
                    captureMs = entry.CaptureMs;
                    encodeOutMs = entry.EncodeOutMs;
                    arriveTicks = entry.ArriveTicks;
                }
                else pts = 0u;
                if (_feedQpc.Count > 0) feedQpc = _feedQpc.Dequeue();
            }
            if (PerfTrace.Enabled && feedQpc != 0)
            {
                PerfS4.Add(PerfTrace.Us(Stopwatch.GetTimestamp() - feedQpc));
            }
            // 首帧时延（解码器启动→第一帧出图）：黑屏验收的硬指标，现场和工装都按这个数说话，
            // 不许再用"管线启动时刻"之类的近似去算（那会算出负数）。只由"当前那一个"解码器报。
            if (Interlocked.Read(ref _decoderStamp) == myStamp
                && Interlocked.CompareExchange(ref _firstFrameLatencyMs, (int)(Environment.TickCount64 - myStartTicks), -1) == -1)
            {
                Log.Info($"[解码] 出首帧 {_firstFrameLatencyMs}ms（判据 ≤3000ms）");
            }
            _surface.OnFrame(buffer, length, 0, 0, outWidth, outHeight, pts, seq, captureMs, encodeOutMs, arriveTicks);
        })
        {
            Hevc = hevc,
            FullChroma = _fullChroma,
            PreferredChroma = preferred,
        };

        // 解码器整队清空后，pts 表里的旧条目全对不上号了，一起清掉，
        // 否则"画面延迟"会永久偏掉几百毫秒，看着像管线坏了。
        // 同时必须重对齐：队列是被"丢掉一半"才清空的，参考帧链已经断了，
        // 后面那些 P 帧照样喂进去只会出一片子块（花屏），必须等下一张 IDR。
        decoder.QueueFlushed += () =>
        {
            _resync = true;
            lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); _lastAcceptedPts = 0; }
            E2e.Clear();
        };

        // 失活（僵尸/退出）必须立刻被管线看见：以前这个信号只有 Start 的 1.5 秒窗口会读，
        // 之后没有任何人管，解码器可以"吃码流、零出帧"活一辈子，画面永远黑。
        decoder.Broken += OnDecoderBroken;

        Interlocked.Exchange(ref _firstFrameLatencyMs, -1);
        if (decoder.Start(_ffmpegPath))
        {
            _decoder = decoder;
            // 起算点必须在"真正能喂帧"的那一刻：decoder.Start 里要等进程起得来（实测 0.25~1.7s），
            // 记在 Start 之前会把预热期算成"解码器存活 1672ms 却 0 帧"，误报成积压/僵尸。
            _decoderStartTicks = Environment.TickCount64;
        }
        else
        {
            decoder.Broken -= OnDecoderBroken;
            Log.Error($"[解码] FAIL：解码器启动失败（{CodecName} out={outWidth}×{outHeight} 优先色度={preferred ?? "无缩放"}）");
            decoder.Dispose();
        }
    }

    /// <summary>
    /// 只换解码器子进程，不换画面尺寸、不动窗口。
    /// 解码跟不上时压缩包会在管道里堆着，延迟就固定在一秒上下——清掉重开比
    /// 让被控端重建整条视频管线便宜得多：不动编码器、不断连接、不影响键鼠。
    /// </summary>
    public bool RestartDecoder()
    {
        lock (_gate)
        {
            if (_codec is not (VideoCodec.H264 or VideoCodec.H265) || _ffmpegPath == null) return false;

            _decoder?.Dispose();
            _decoder = null;
                        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); _lastAcceptedPts = 0; }
            E2e.Clear();

            CreateDecoder(_outWidth, _outHeight);
            if (_decoder == null)
            {
                Log.Warn("解码器重启失败，保持当前画面");
                return false;
            }

            _refBurst.Reset();
            _resync = false;
            return true;
        }
    }

    /// <summary>
    /// 分辨率/拓扑刚变过：旧帧已经没意义，立刻丢掉管道里的积压并等下一个关键帧。
    /// 以前要等"在途帧数 > 8"才触发，中间那 1 秒多的旧尺寸画面就是用户说的"切分辨率卡一下"。
    /// </summary>
    public void ForceResync()
    {
        lock (_gate)
        {
            if (_codec is not (VideoCodec.H264 or VideoCodec.H265)) return;
            if (_decoder == null) return;

            _resync = true;
            _decoder.FlushInput();
                        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); _lastAcceptedPts = 0; }
            E2e.Clear();
            RaiseNeedKeyframe();
        }
    }

    /// <summary>解码器自己报告失活：只标一个"要重建"，真正动手放在看门狗线程（不占收包线程）。</summary>
    private void OnDecoderBroken(H264Decoder decoder)
    {
        if (!ReferenceEquals(Volatile.Read(ref _decoder), decoder)) return;   // 已经被换掉的老解码器，不用管
        Interlocked.Exchange(ref _lastAutoRebuildTicks, 0);                    // 允许立刻重建
    }

    private void StartWatchdog()
    {
        if (_watchdogRun) return;
        _watchdogRun = true;
        _watchdog = new Thread(WatchdogLoop)
        {
            IsBackground = true,
            Name = "video-watchdog",
        };
        _watchdog.Start();
    }

    /// <summary>
    /// 解码器看门狗：每 200ms 看一眼"这条解码器还活着吗、还在出帧吗"。
    ///
    /// 为什么必须独立于收包线程：僵尸解码器的识别要读 ffmpeg 进程状态 + 帧计数，
    /// 重建要起一个 ffmpeg 子进程（最多 1.5s × 3 档色度）。在收包线程里做，等于把 TCP 读停掉，
    /// 编码端会被反压顶住——那正是"越修越卡"的老路。这里拿不到 _gate 就跳过这一拍。
    /// </summary>
    private void WatchdogLoop()
    {
        while (_watchdogRun)
        {
            Thread.Sleep(200);
            if (!_watchdogRun) break;
            if (_codec is not (VideoCodec.H264 or VideoCodec.H265) || _ffmpegPath == null) continue;
            if (!Monitor.TryEnter(_gate, 500)) continue;

            try
            {
                H264Decoder? cur = _decoder;
                long now = Environment.TickCount64;

                // 缺参考帧突发：独立于僵尸/失活判定。窗口内 POC 告警密集说明当前 GOP 已被打断，
                // 靠后续 P 帧救不回来，主动催一帧 IDR 重新起头；零散告警不触发（策略内有阈值+冷却）。
                if (cur != null && _refBurst.ShouldRequestIdr(cur.MissingRefCount, now))
                {
                    Log.Warn($"[解码] 缺参考帧突发（累计 POC={cur.MissingRefCount}），主动请求关键帧");
                    RaiseNeedKeyframe();
                }

                // 僵尸判据：喂进去 30 帧以上、一帧没吐出来、而且已经过了 1.2 秒。
                // 2 分钟黑屏现场就是这个形状：ffmpeg 活着、读码流、滤镜链死在配置阶段、
                // 客户端只看到"积压 9 帧 → 跳关键帧 → 再来一次"，解码始终 0。
                bool zombie = cur != null
                    && cur.Pushed > 30
                    && cur.Decoded == 0
                    && now - _decoderStartTicks > 1200;
                bool broken = cur != null && !cur.Healthy;
                bool missing = cur == null;

                if (!zombie && !broken && !missing) continue;
                if (now - Interlocked.Read(ref _lastAutoRebuildTicks) < 500) continue;
                Interlocked.Exchange(ref _lastAutoRebuildTicks, now);

                if (broken && cur!.ConfigFailed) _chromaIdx = (_chromaIdx + 1) % Chromas444.Length;

                string reason = broken
                    ? (cur!.ConfigFailed ? "色度/滤镜配置失败" : "ffmpeg 已退出")
                    : zombie ? $"喂了 {cur!.Pushed} 帧仍 0 帧输出" : "解码器不存在";

                Log.Warn($"[解码] 触发重建：{reason}（旧 chroma={cur?.Chroma ?? "-"}，优先下一档 {(_fullChroma ? Chromas444 : Chromas420)[Math.Min(_chromaIdx, 2)]}）");

                try { cur?.Dispose(); } catch { /* 已经死了 */ }
                _decoder = null;
                lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); _lastAcceptedPts = 0; }
            E2e.Clear();

                CreateDecoder(_outWidth, _outHeight);
                if (_decoder != null)
                {
                    _resync = true;                 // 新解码器必须从一张 IDR 起头
                    RaiseNeedKeyframe();
                    Log.Info($"[解码] 重建完成：chroma={_decoder.Chroma} out={_outWidth}×{_outHeight}");
                }
                else
                {
                    Log.Error("[解码] FAIL：重建后解码器仍建不起来（继续每 200ms 重试）");
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[解码] 看门狗异常：{ex.Message}");
            }
            finally
            {
                Monitor.Exit(_gate);
            }
        }
    }

    /// <summary>处理一条视频消息（在收包线程同步调用）。</summary>
    public void Feed(ReadOnlySpan<byte> payload)
    {
        lock (_gate)
        {
            FeedCore(payload);
        }
    }

    private void FeedCore(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 6) return;

        var header = VideoPacketHeader.Parse(payload);

        long tArrive = Environment.TickCount64;
        // e2e 分段：序号断裂检测 + 采集→出帧 / 出帧→收到两段在收包线程落槽位；
        // 分位排序只在统计线程 TakeWindow 时做。
        E2e.OnArrival(header.FrameSeq, header.CaptureMs, header.EncodeOutMs, tArrive);

        if (header.PtsMs != 0)
        {
            // 延迟差按 pts 与本机时钟相减；对齐状态由 ack 带回（HasClockAlignment），未回传时按旧口径处理。
            // 量程保护：负值/超 10000ms 不当可信样本，交给上层 _videoLatencyMs 汇总与显示判定。
            int latency = unchecked((int)((uint)Environment.TickCount64 - header.PtsMs));
            if (latency >= 0 && latency < 10_000)
            {
                _surface.OnVideoLatency(latency);
                // S3 口径：pts 是分离器出包时写的，所以这里量的是"出包 → 本机拿到"，
                // 含被控端待发队列 + 网络 + 时钟对齐误差；不是纯净的发出→收到配对（那要第 2 版协议字段）。
                if (PerfTrace.Enabled) PerfS3.Add(latency * 1000L);
            }
        }

        if (header.Codec == VideoCodec.H264)
        {
            if (header.Keyframe) Interlocked.Increment(ref _keyframeReceived);

            // 码流尺寸自检（每张 IDR 一次）：解码器是按固定帧字节数读 stdout 的，
            // 真实分辨率变了却不重建 = 读指针永久错位 = 持续花屏。这里不依赖 DisplayInfo 是否到达。
            if (header.Keyframe) TryAdoptStreamSize(payload[header.DataOffset..]);

            // 迟到帧**不再**按 pts 年龄丢弃。理由（2026-12-13 现场）：
            // 1) 丢一个 P 帧，后面整段 GOP 的参考链就断了，解出来是成块的坏画面——花屏就是这么来的；
            // 2) pts 是两边时钟对齐后的差，MENGYAN 这条链路一旦对齐基差偏了百来毫秒，
            //    175% 的帧会被判"迟到"全扔掉，画面只剩每秒一张 IDR，看起来就是"卡成幻灯片 + 花屏"。
            // 延迟控制改由下面"在途帧数"那条本地判据负责（那个数不依赖任何时钟），
            // 触发时是整段重对齐等 IDR，不会留下半条参考链。
            if (_decoder != null)
            {
                // ★ 核心：管道里压着几帧，画面就固定慢几帧。
                // 实测被控端一开机就补发一批、或某一档解码跟不上时，帧会静静堆在
                // ffmpeg 的输入管道里，延迟读数 800~900ms，而"解码 fps / 显示 fps"看起来完全正常。
                // 这里直接按"在途帧数"掐：超过 8 帧（120fps 下 66ms）就清掉管道、
                // 跳到下一个关键帧重新起头，延迟立刻回正。
                long inFlight = _decoder.InFlight;
                // 只在"已经出过帧"之后才按在途帧数掐：解码器还没吐出第一帧时堆着的，是被控端
                // 开场的补发突发 + ffmpeg 初始化（实测一次能到 19 包），那时清管道只会白等一个
                // 关键帧，还会把预热误报成"积压"。真·僵尸（喂了半天 0 帧）由看门狗负责。
                if (!_resync && inFlight > MaxInFlightFrames && _decoder.Decoded > 0)
                {
                    _resync = true;
                    _decoder.FlushInput();
                    Interlocked.Increment(ref _droppedLate);
                    // 开场 1.5s 内的第一次丢包是被控端"补发突发"（实测一次能到 19 包），
                    // 处理方式不变（丢+催关键帧），但别用 WRN 吓现场：那不是故障，是预热。
                    long age = Environment.TickCount64 - Interlocked.Read(ref _decoderStartTicks);
                    if (age < 1500 && _decoder.Decoded <= 1)
                    {
                        Log.Info($"[解码] 开场补发突发 {inFlight} 帧（解码器起 {age}ms），丢弃并等下一个关键帧（预热，不计积压）");
                    }
                    else
                    {
                        Log.Warn($"解码管道积压 {inFlight} 帧（上限 {MaxInFlightFrames}），跳到下一个关键帧重新同步"
                                 + $"（已解码 {_decoder.Decoded} 帧、解码器存活 {age}ms）");
                    }
                    RaiseNeedKeyframe();
                }

                if (_resync)
                {
                    if (!header.Keyframe)
                    {
                        Interlocked.Increment(ref _droppedLate);
                        return;
                    }

                    _resync = false;
                    // 重同步后旧时间戳映射全废，单调基线随配对队列一起清零，由这张 IDR 重新立住
                    _lastAcceptedPts = 0;
                    lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); }
                    E2e.Clear();
                }

                // 单调 pts 只用于观测，**不再拦帧**。
                // 2026-12-13 现场：被控端 pts 取自 Environment.TickCount64，Windows 上这个时钟
                // 只有 ~15.6ms 的分辨率，60fps 帧间隔 16.7ms，一半以上的相邻帧会落在同一个刻度里。
                // 以前这里判"并列=重复"就 return，等于把每一对里的后一帧丢掉——参考链当场断，
                // 画面成块花屏、帧率显示 60 实际只解一半。裸 Annex-B 码流没有 pts，
                // 解码器吃的是纯字节（H264Decoder.Push 里 ptsMs 根本没被用到），
                // 丢掉这一帧对 ffmpeg 毫无帮助，唯一的后果就是花屏。
                var ptsDec = PtsGuard.Check(_lastAcceptedPts, header.PtsMs, header.Keyframe);
                if (ptsDec.Reason is PtsRejectReason.Duplicate or PtsRejectReason.Backward)
                {
                    Interlocked.Increment(ref _droppedDupPts);   // 只记账，照常送解码
                }
                if (ptsDec.Accept) _lastAcceptedPts = ptsDec.Baseline;

                lock (_ptsLock)
                {
                    _ptsQueue.Enqueue((header.PtsMs, header.FrameSeq, header.CaptureMs, header.EncodeOutMs, tArrive));
                    // 解码器卡住时队列会一直长，超过就有帧丢了，留个上限避免无限膨胀
                    while (_ptsQueue.Count > 512) _ptsQueue.Dequeue();
                    // S4 的配对队列必须与 pts 队列同长，否则超上限后每一帧都会配到上一帧的时刻
                    while (_feedQpc.Count > 512) _feedQpc.Dequeue();
                }
            }

                if (_decoder != null && PerfTrace.Enabled)
                {
                    lock (_ptsLock) _feedQpc.Enqueue(Stopwatch.GetTimestamp());
                }

                _decoder?.Push(payload[header.DataOffset..], header.PtsMs, header.Keyframe);
            return;
        }

        // 原始 BGRA 差分矩形
        int size = header.Width * header.Height * 4;
        if (size <= 0) return;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
        var source = payload.Slice(header.DataOffset, Math.Min(size, payload.Length - header.DataOffset));
        source.CopyTo(buffer);

        _surface.OnFrame(buffer, size, header.X, header.Y, header.Width, header.Height, header.PtsMs,
            header.FrameSeq, header.CaptureMs, header.EncodeOutMs, tArrive);
    }

    /// <summary>
    /// 用 IDR 里自带的 SPS 核对真实编码尺寸；和当前解码器口径不一致就当场重建。
    /// 调用方已持有 _gate（只在 FeedCore 里调）。
    /// </summary>
    private void TryAdoptStreamSize(ReadOnlySpan<byte> accessUnit)
    {
        if (_decoder == null) return;

        var dims = SpsSize.Parse(accessUnit);
        if (dims == null) return;
        var (nw, nh) = dims.Value;
        if (nw == _width && nh == _height) return;
        if (nw < 16 || nh < 16) return;

        // 原来走端侧缩放（out != stream）就保持渲染面不变，让 scale 继续吃新尺寸；
        // 原来是 1:1 就跟着码流放大，否则渲染面会和码流比例打架。
        bool wasScaling = _width != _outWidth || _height != _outHeight;
        int newOutW = wasScaling ? _outWidth : nw;
        int newOutH = wasScaling ? _outHeight : nh;

        Log.Warn($"[尺寸] 码流实测 {_width}×{_height} → {nw}×{nh}（SPS 核对），重建解码器"
                 + $"（渲染面 {newOutW}×{newOutH}）");

        try { _decoder.Dispose(); } catch { /* 正在收就收掉 */ }
        _decoder = null;
        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); _lastAcceptedPts = 0; }
        E2e.Clear();

        _width = nw;
        _height = nh;
        _outWidth = newOutW;
        _outHeight = newOutH;
        CreateDecoder(newOutW, newOutH);
        _resync = true;
        _surface.OnVideoSize(_width, _height, _outWidth, _outHeight);

        if (_decoder == null) RaiseNeedKeyframe();
    }

    public void Stop()
    {
        lock (_gate)
        {
            _decoder?.Dispose();
            _decoder = null;
            _resync = false;
            _refBurst.Reset();

                        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); _lastAcceptedPts = 0; }
            E2e.Clear();
        }
    }

    /// <summary>画面掉队重同步时调用：旧的时间戳映射已经对不上了，直接丢弃。</summary>
    public void ClearPendingPts()
    {
        lock (_gate)
        {
                        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); _lastAcceptedPts = 0; }
            E2e.Clear();
        }
    }

    public void Dispose()
    {
        _watchdogRun = false;
        Stop();
    }
}
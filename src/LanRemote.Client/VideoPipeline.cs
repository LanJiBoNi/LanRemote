using System.Buffers;
using System.Diagnostics;
using LanRemote.Client.Decoding;
using LanRemote.Shared;

namespace LanRemote.Client;

/// <summary>接收解码后的 BGRA 帧（缓冲区由调用方移交，实现方负责归还 ArrayPool）。</summary>
public interface IVideoSurface
{
    void OnVideoSize(int width, int height);

    /// <summary>一帧 BGRA。ptsMs 是被控端采集时刻（已对齐到本机时钟），0 表示没有时间戳。</summary>
    void OnFrame(byte[] bgra, int length, int x, int y, int width, int height, uint ptsMs);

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

    /// <summary>已送进解码器、但还没吐出来的帧时间戳（FIFO，用来把 pts 配到解码后的帧上）。</summary>
    private readonly Queue<uint> _ptsQueue = new();
    private readonly object _ptsLock = new();

    /// <summary>
    /// S4 配对：每送一帧记一个 QPC 时刻，解码回调 FIFO 取最旧一条求"投喂 → 出 BGRA"。
    /// 与 <see cref="_ptsQueue"/> 同进同出、同清，任何一个清空点都必须一起清，否则配对会错位。
    /// </summary>
    private readonly Queue<long> _feedQpc = new();

    /// <summary>S3 环路（pts → 本机拿到包，含被控端待发队列、网络与时钟对齐误差），单位 µs。</summary>
    public readonly PerfRing PerfS3 = new();

    /// <summary>S4 解码（投喂解码器 → 出可呈现帧，含码流队列等待），单位 µs。</summary>
    public readonly PerfRing PerfS4 = new();

    /// <summary>迟到被丢的帧数（超过 150ms 才到，解出来只会是"旧画面"）。</summary>
    private long _droppedLate;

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

    /// <summary>取出并清零"迟到帧被丢"计数。</summary>
    public long TakeDroppedLate() => Interlocked.Exchange(ref _droppedLate, 0);

    /// <summary>解码器建起→第一帧出图的毫秒数（-1=本次 Start 后还没出帧）。现场验收首帧看这个。</summary>
    public int FirstFrameLatencyMs => (int)Interlocked.Read(ref _firstFrameLatencyMs);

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
            _resync = false;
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
            // 复用路径：参数未变，刷新 SPS/PPS 靠下一关键帧；先丢掉管道里的旧积压。
            // 回退条件：复用期间若出现尺寸错配（新 Start 带不同编码尺寸），会走上面的非复用分支重建；
            // 花屏 / 解码假活由 RestartDecoder 与积压 resync 兜底（见 FeedCore 的在途帧数判定）。
            _width = width;
            _height = height;
            _codec = codec;
            _fullChroma = fullChroma;
            _outWidth = outWidth;
            _outHeight = outHeight;
            _resync = false;
            _decoder!.FlushInput();
        }

        StartWatchdog();
        _surface.OnVideoSize(outWidth, outHeight);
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
            long feedQpc = 0;
            lock (_ptsLock)
            {
                pts = _ptsQueue.Count > 0 ? _ptsQueue.Dequeue() : 0u;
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
            _surface.OnFrame(buffer, length, 0, 0, outWidth, outHeight, pts);
        })
        {
            Hevc = hevc,
            FullChroma = _fullChroma,
            PreferredChroma = preferred,
        };

        // 解码器整队清空后，pts 表里的旧条目全对不上号了，一起清掉，
        // 否则"画面延迟"会永久偏掉几百毫秒，看着像管线坏了。
        decoder.QueueFlushed += () =>
        {
                        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); }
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
                        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); }

            CreateDecoder(_outWidth, _outHeight);
            if (_decoder == null)
            {
                Log.Warn("解码器重启失败，保持当前画面");
                return false;
            }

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
                        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); }
            try { NeedKeyframe?.Invoke(); } catch { /* 会话可能正好断了 */ }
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
                lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); }

                CreateDecoder(_outWidth, _outHeight);
                if (_decoder != null)
                {
                    _resync = true;                 // 新解码器必须从一张 IDR 起头
                    try { NeedKeyframe?.Invoke(); } catch { /* 会话可能正好断了 */ }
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

        if (header.PtsMs != 0)
        {
            // 两端的毫秒时钟已在握手时对齐，这里直接相减就是"采集→到达"的真实延迟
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
            // 迟到帧直接丢，连 pts 一起不登记：解码器里垫一套旧帧，等于给画面加固定延迟。
            // 实测 60fps 下只要堆满一次，之后画面就稳定慢 300~800ms（帧率数字却还是 60）。
            // 局域网正常 15~40ms，超过 150ms 就是积压，扔掉才是"实时"。
            if (!header.Keyframe && header.PtsMs != 0)
            {
                int age = unchecked((int)((uint)Environment.TickCount64 - header.PtsMs));
                if (age > 150)
                {
                    Interlocked.Increment(ref _droppedLate);
                    return;
                }
            }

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
                    try { NeedKeyframe?.Invoke(); } catch { /* 会话可能正好断了 */ }
                }

                if (_resync)
                {
                    if (!header.Keyframe)
                    {
                        Interlocked.Increment(ref _droppedLate);
                        return;
                    }

                    _resync = false;
                                lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); }
                }

                lock (_ptsLock)
                {
                    _ptsQueue.Enqueue(header.PtsMs);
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

        _surface.OnFrame(buffer, size, header.X, header.Y, header.Width, header.Height, header.PtsMs);
    }

    public void Stop()
    {
        lock (_gate)
        {
            _decoder?.Dispose();
            _decoder = null;
            _resync = false;

                        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); }
        }
    }

    /// <summary>画面掉队重同步时调用：旧的时间戳映射已经对不上了，直接丢弃。</summary>
    public void ClearPendingPts()
    {
        lock (_gate)
        {
                        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); }
        }
    }

    public void Dispose()
    {
        _watchdogRun = false;
        Stop();
    }
}
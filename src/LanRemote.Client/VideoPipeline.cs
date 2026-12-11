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

    /// <summary>需要一帧关键帧时回调（由 MainWindow 接到会话的 RequestKeyframe）。</summary>
    public Action? NeedKeyframe { get; set; }

    /// <summary>取出并清零"迟到帧被丢"计数。</summary>
    public long TakeDroppedLate() => Interlocked.Exchange(ref _droppedLate, 0);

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
                    _codec = VideoCodec.RawBgra;
                    outWidth = width;
                    outHeight = height;
                    _outWidth = outWidth;
                    _outHeight = outHeight;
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

        _surface.OnVideoSize(outWidth, outHeight);
    }

    /// <summary>建一个解码器子进程；失败时 _decoder 保持 null。</summary>
    private void CreateDecoder(int outWidth, int outHeight)
    {
        if (_ffmpegPath == null) return;

        bool hevc = _codec == VideoCodec.H265;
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
            _surface.OnFrame(buffer, length, 0, 0, outWidth, outHeight, pts);
        })
        {
            Hevc = hevc,
            FullChroma = _fullChroma,
        };

        // 解码器整队清空后，pts 表里的旧条目全对不上号了，一起清掉，
        // 否则"画面延迟"会永久偏掉几百毫秒，看着像管线坏了。
        decoder.QueueFlushed += () =>
        {
                        lock (_ptsLock) { _ptsQueue.Clear(); _feedQpc.Clear(); }
        };

        if (decoder.Start(_ffmpegPath)) _decoder = decoder;
        else decoder.Dispose();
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
                if (!_resync && inFlight > MaxInFlightFrames)
                {
                    _resync = true;
                    _decoder.FlushInput();
                    Interlocked.Increment(ref _droppedLate);
                    Log.Warn($"解码管道积压 {inFlight} 帧（上限 {MaxInFlightFrames}），跳到下一个关键帧重新同步");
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

    public void Dispose() => Stop();
}
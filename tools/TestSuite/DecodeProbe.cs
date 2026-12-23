using System.Diagnostics;

namespace LanRemote.TestSuite;

/// <summary>
/// 实时解码探针：把 <see cref="RawClient"/> 收到的码流按客户端的方式喂进 ffmpeg，
/// 统计"解码管道积压/重同步"次数与解码 fps。
///
/// 为什么要这个：现场"每几秒卡一次"的判据在客户端 GUI 进程里（VideoPipeline），
/// 而工装进程没法操作 GUI。这里用**同一套 ffmpeg 参数 + 同一套在途帧判据**跑一遍，
/// 就能把"卡"归到解码这一段，还是归到 GUI 的上屏/UI 线程那一段：
///   探针不积压、GUI 积压 → 问题在 GUI（WPF 上屏/调度），不在解码；
///   探针也积压         → 码率/关键帧策略或本机解码能力的问题，和 GUI 无关。
///
/// 刻意不复用 LanRemote.Client 的 H264Decoder：工装要能独立复现，不能让同一个 bug 互相掩盖。
/// 但参数与阈值必须和客户端一致（见 BuildArgs / MaxInFlightFrames），否则测出来的数不可比。
/// </summary>
public sealed class DecodeProbe : IDisposable
{
    private readonly Process _proc;
    private readonly Stream _stdin;
    private readonly Thread _writeThread;
    private readonly Thread _readThread;
    private readonly Queue<byte[]> _queue = new();
    private readonly object _lock = new();
    private readonly int _frameBytes;
    private volatile bool _running = true;

    private long _pushed;
    private long _decoded;
    private long _lastDecodeTicks = Environment.TickCount64;
    private long _lastResyncTicks;
    private int _maxInFlight;

    /// <summary>触发了多少次"积压→跳关键帧重同步"（与客户端同一判据）。</summary>
    public int Resyncs { get; private set; }

    /// <summary>在途帧峰值。</summary>
    public int MaxInFlight => Volatile.Read(ref _maxInFlight);

    /// <summary>解码器吐出来的帧数。</summary>
    public long DecodedFrames => Interlocked.Read(ref _decoded);

    /// <summary>本探针使用的在途上限（和客户端同一个公式：250ms 窗口、最少 12 帧）。</summary>
    public int MaxInFlightCap { get; }

    public string Args { get; }

    public DecodeProbe(string ffmpegPath, int width, int height, int outWidth, int outHeight, int fps, bool hevc)
    {
        MaxInFlightCap = Math.Max(12, (int)Math.Ceiling(Math.Max(fps, 30) * 0.25));
        _frameBytes = outWidth * outHeight * 4;

        // 与客户端 H264Decoder.StartCore 同一个形状：CUDA 硬解 + scale_cuda 缩放 + hwdownload 成 bgra
        bool scale = outWidth != width || outHeight != height;
        string codec = hevc ? "hevc" : "h264";
        string fmt = hevc ? "nv12" : "nv12";
        var sb = new System.Text.StringBuilder();
        sb.Append("-hide_banner -loglevel error -nostdin -hwaccel cuda ");
        if (scale) sb.Append("-hwaccel_output_format cuda ");
        sb.Append("-probesize 65536 -analyzeduration 0 -flags low_delay -threads 4 -thread_type slice ");
        sb.Append($"-f {codec} -i pipe:0 ");
        if (scale) sb.Append($"-vf scale_cuda={outWidth}:{outHeight}:interp_algo=bilinear,hwdownload,format={fmt} ");
        sb.Append("-fps_mode passthrough -f rawvideo -pix_fmt bgra pipe:1");
        Args = sb.ToString();

        var psi = new ProcessStartInfo(ffmpegPath, Args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        _proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg 起不来");
        _stdin = _proc.StandardInput.BaseStream;
        _proc.StandardInput.AutoFlush = true;
        _ = Task.Run(() => { try { while (_proc.StandardError.ReadLine() != null) { } } catch { } });

        _writeThread = new Thread(WriteLoop) { IsBackground = true, Name = "probe-write" };
        _writeThread.Start();
        _readThread = new Thread(ReadLoop) { IsBackground = true, Name = "probe-read" };
        _readThread.Start();
    }

    public void Push(byte[] au)
    {
        if (!_running || au.Length == 0) return;
        lock (_lock)
        {
            if (_queue.Count >= 240)   // 探针不参与流控，防内存暴涨：真追不上就丢新的（本机解码能力问题会直接反映在积压里）
            {
                return;
            }
            _queue.Enqueue(au);
            Interlocked.Increment(ref _pushed);
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>每 200ms 调一次：按客户端同一判据数"积压→重同步"。</summary>
    public void Tick()
    {
        long inFlight = Interlocked.Read(ref _pushed) - Interlocked.Read(ref _decoded);
        if (inFlight > Volatile.Read(ref _maxInFlight)) Volatile.Write(ref _maxInFlight, (int)inFlight);

        long now = Environment.TickCount64;
        if (inFlight <= MaxInFlightCap) return;
        if (now - _lastDecodeTicks < 120) return;                 // 解码器还在出帧，不算停
        if (now - _lastResyncTicks < 1500) return;                // 与客户端同一个冷却窗口
        _lastResyncTicks = now;
        Resyncs++;
        lock (_lock) { _queue.Clear(); }                          // 丢积压（客户端是 FlushInput，等价）
        Interlocked.Exchange(ref _pushed, Interlocked.Read(ref _decoded));
    }

    /// <summary>清掉累计计数（换档后重新量）。</summary>
    public void ResetCounters()
    {
        Resyncs = 0;
        Volatile.Write(ref _maxInFlight, 0);
        lock (_lock) _queue.Clear();
        Interlocked.Exchange(ref _pushed, Interlocked.Read(ref _decoded));
    }

    private void WriteLoop()
    {
        while (_running)
        {
            byte[]? buf;
            lock (_lock)
            {
                while (_running && _queue.Count == 0) Monitor.Wait(_lock, 200);
                if (!_running) return;
                if (_queue.Count == 0) continue;
                buf = _queue.Dequeue();
            }

            try
            {
                _stdin.Write(buf, 0, buf.Length);
                _stdin.Flush();
            }
            catch
            {
                _running = false;
            }
        }
    }

    private void ReadLoop()
    {
        var buf = new byte[_frameBytes];
        var stream = _proc.StandardOutput.BaseStream;
        while (_running)
        {
            int off = 0;
            try
            {
                while (off < _frameBytes)
                {
                    int n = stream.Read(buf, off, _frameBytes - off);
                    if (n <= 0) break;
                    off += n;
                }
            }
            catch { break; }

            if (off < _frameBytes) break;
            Interlocked.Increment(ref _decoded);
            Volatile.Write(ref _lastDecodeTicks, Environment.TickCount64);
        }
        _running = false;
    }

    public void Dispose()
    {
        _running = false;
        lock (_lock) { _queue.Clear(); Monitor.PulseAll(_lock); }
        try { if (!_proc.HasExited) _proc.Kill(true); } catch { }
        try { _stdin.Dispose(); } catch { }
        try { _proc.Dispose(); } catch { }
    }
}
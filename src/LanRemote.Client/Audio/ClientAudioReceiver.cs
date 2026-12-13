using LanRemote.Shared;
using LanRemote.Shared.Audio;

namespace LanRemote.Client.Audio;

/// <summary>
/// 控制端音频接收/播放：收包 → 抖动缓冲 → 独立播放线程出流。
/// 对方不支持音频时静默降级：不收帧、不打开播放设备、不抛异常、不卡住收包线程。
/// </summary>
public sealed class ClientAudioReceiver : IDisposable
{
    /// <summary>开播前先攒 60ms（3 帧）再出流：一上来说喂就喂会让设备缓冲反复饿死，听感是"滋滋"爆音。</summary>
    private const int PrerollMs = 60;

    /// <summary>抖动缓冲容量取 300ms，必须明显大于 preroll，否则永远攒不够、每帧都在丢。</summary>
    private const int CapacityMs = 300;

    private readonly JitterBuffer _jitter = new(Math.Max(1, CapacityMs / AudioFormat.FrameMs));

    /// <summary>设备饿死时补的静音帧（保持出流节奏，避免台阶式断点）。</summary>
    private static readonly byte[] SilenceFrame = new byte[AudioFormat.BytesPerFrame];
    private Thread? _playThread;
    private volatile bool _running;
    private bool _supported;
    private RenderPlayback? _player;
    private bool _playerFailed;

    private long _receivedFrames;
    private long _receivedMs;
    private long _playedFrames;
    private long _playedMs;
    private long _droppedLate;
    /// <summary>本统计窗口内实际送进播放设备的采样峰值（0..32767）：0% 说明收到的是静音。</summary>
    private long _peakThisWindow;
    private long _dcSumThisWindow;
    private long _sqSumThisWindow;
    private long _sampleCountThisWindow;
    private long _lastStatsTicks;
    private long _tickCount;

    private readonly List<long> _latencies = new(120);
    private readonly object _latLock = new();

    public void SetPeerSupported(bool supported)
    {
        if (_supported == supported) return;
        _supported = supported;
        if (supported) Log.Info("音频：对方支持音频，等待音频流");
        else Log.Info("音频：对方不支持音频（老被控端），静默降级");
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _playThread = new Thread(PlayLoop) { IsBackground = true, Name = "audio-play" };
        _playThread.Start();
    }

    public void HandleFrame(ReadOnlySpan<byte> payload)
    {
        if (!_supported || !_running) return;
        if (!AudioFramePacket.TryDecode(payload, out _, out ulong ticks, out ReadOnlySpan<byte> pcm)) return;
        if (pcm.Length != AudioFormat.BytesPerFrame) return;

        Interlocked.Increment(ref _receivedFrames);
        Interlocked.Add(ref _receivedMs, AudioFormat.FrameMs);
        _jitter.Enqueue(new AudioFrame { TicksMs = ticks, Pcm = pcm.ToArray() });
    }

    private void PlayLoop()
    {
        long nextDueMs = 0;
        long emptySinceMs = 0;
        bool prerolled = false;

        while (_running)
        {
            if (!_supported)
            {
                Thread.Sleep(100);
                continue;
            }

            EnsurePlayer();
            if (_player == null)
            {
                Thread.Sleep(200);
                continue;
            }

            // 攒够 preroll 再开播：设备拿到第一帧之前属于"未武装"状态
            if (!prerolled)
            {
                if (_jitter.BufferedMs < PrerollMs)
                {
                    Thread.Sleep(5);
                    MaybeLogStats();
                    continue;
                }

                prerolled = true;
                nextDueMs = Environment.TickCount64;
                emptySinceMs = 0;
            }

            // 固定 20ms 节拍出流：网络是突发的，设备是按时的，这里必须由时钟驱动
            long now = Environment.TickCount64;
            if (now < nextDueMs)
            {
                int wait = (int)Math.Min(5, nextDueMs - now);
                Thread.Sleep(wait > 0 ? wait : 1);
                MaybeLogStats();
                continue;
            }

            nextDueMs += AudioFormat.FrameMs;
            if (nextDueMs < now - 500)
            {
                // 线程被长时间挂起（休眠/调页/断线）后不要一次补一大串，直接从当前时间续上
                nextDueMs = now;
            }

            byte[] pcm = SilenceFrame;
            bool hasData = false;
            if (_jitter.TryDequeue(out var frame))
            {
                long age = now - (long)frame.TicksMs;
                if (age is > 150 or < -1000)
                {
                    Interlocked.Increment(ref _droppedLate);
                }
                else
                {
                    pcm = frame.Pcm;
                    hasData = true;
                    TrackPeak(frame.Pcm);
                    if (age >= 0 && age < 1000) RecordLatency(age);
                }
            }

            if (hasData)
            {
                emptySinceMs = 0;
                Interlocked.Increment(ref _playedFrames);
                Interlocked.Add(ref _playedMs, AudioFormat.FrameMs);
            }
            else
            {
                // 没数据也要按节拍补静音，否则设备缓冲出现断点 → 爆音/滋滋
                if (emptySinceMs == 0) emptySinceMs = now;
                if (now - emptySinceMs > 200)
                {
                    // 断流太久（静音/切设备/网络抖动）：重新走一次 preroll，避免半空缓冲一路跑
                    prerolled = false;
                    emptySinceMs = 0;
                }
            }

            _player.FeedFrame(pcm);

            MaybeLogStats();
        }
    }

    private void EnsurePlayer()
    {
        if (_player != null || _playerFailed) return;

        var player = new RenderPlayback();
        if (player.Open(out string error))
        {
            _player = player;
            Log.Ok($"音频：播放已打开（{player.SampleRate}Hz/{player.Channels}ch/{player.BitsPerSample}bit"
                   + $"{(player.IsFloatFormat ? " float" : string.Empty)}，端点={player.DeviceName}）");
        }
        else
        {
            _playerFailed = true;
            player.Dispose();
            Log.Warn($"音频：播放设备未打开：{error}");
        }
    }

    private void TrackPeak(byte[] pcm)
    {
        int peak = 0;
        long sum = 0;
        long sq = 0;
        int count = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            int s = (short)(pcm[i] | (pcm[i + 1] << 8));
            int abs = s == short.MinValue ? short.MaxValue : Math.Abs(s);
            if (abs > peak) peak = abs;
            sum += s;
            sq += (long)s * s;
            count++;
        }

        if (peak > Interlocked.Read(ref _peakThisWindow)) Interlocked.Exchange(ref _peakThisWindow, peak);
        Interlocked.Add(ref _dcSumThisWindow, sum);
        Interlocked.Add(ref _sqSumThisWindow, sq);
        Interlocked.Add(ref _sampleCountThisWindow, count);
    }

    private void RecordLatency(long ms)
    {
        lock (_latLock)
        {
            _latencies.Add(ms);
            if (_latencies.Count > 120) _latencies.RemoveAt(0);
        }
    }

    private void MaybeLogStats()
    {
        long now = Environment.TickCount64;
        if (_lastStatsTicks == 0)
        {
            _lastStatsTicks = now;
            return;
        }

        long elapsed = now - _lastStatsTicks;
        if (elapsed < 1000) return;

        // 用户中途把默认播放设备换掉（插耳机/切 HDMI）时跟着换，否则下一秒就听不见了
        if (++_tickCount % 5 == 0 && _player != null && _player.DefaultDeviceChanged())
        {
            Log.Info("音频：默认播放设备已变化，重新打开播放端点");
            try { _player.Dispose(); } catch { /* 忽略 */ }
            _player = null;
        }

        double seconds = elapsed / 1000.0;
        long received = Interlocked.Exchange(ref _receivedFrames, 0);
        long receivedMs = Interlocked.Exchange(ref _receivedMs, 0);
        long played = Interlocked.Exchange(ref _playedFrames, 0);
        long playedMs = Interlocked.Exchange(ref _playedMs, 0);
        long droppedLate = Interlocked.Exchange(ref _droppedLate, 0);
        int bufferedMs = _jitter.BufferedMs;
        _lastStatsTicks = now;

        long peakWindow = Interlocked.Exchange(ref _peakThisWindow, 0);
        long dcSum = Interlocked.Exchange(ref _dcSumThisWindow, 0);
        long sqSum = Interlocked.Exchange(ref _sqSumThisWindow, 0);
        long sampleCount = Interlocked.Exchange(ref _sampleCountThisWindow, 0);
        int dcPct = sampleCount == 0 ? 0 : (int)(Math.Abs(dcSum / (double)sampleCount) * 100 / 32768);
        int rmsPct = sampleCount == 0 ? 0 : (int)(Math.Sqrt(sqSum / (double)sampleCount) * 100 / 32768);

        Log.Info($"音频：采集 {Math.Round(receivedMs / seconds)} ms/s，发包 {Math.Round(received / seconds)}/s，"
               + $"播放 {Math.Round(playedMs / seconds)} ms/s，缓冲 {bufferedMs} ms，"
               + $"峰值 {peakWindow * 100 / 32768}%，直流 {dcPct}%，有效值 {rmsPct}%"
               + (droppedLate > 0 ? $"，迟到丢帧 {droppedLate}" : string.Empty));

        int p50 = Percentile(50);
        int p95 = Percentile(95);
        if (p50 >= 0)
        {
            Log.Info($"音频延迟 p50={p50} ms p95={p95} ms");
        }
    }

    private int Percentile(double percentile)
    {
        lock (_latLock)
        {
            if (_latencies.Count == 0) return -1;
            var arr = _latencies.ToArray();
            Array.Sort(arr);
            int idx = (int)Math.Ceiling(percentile / 100.0 * arr.Length) - 1;
            idx = Math.Clamp(idx, 0, arr.Length - 1);
            return (int)arr[idx];
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _playThread?.Join(500); } catch { /* 忽略退出路径异常 */ }
        _jitter.Clear();
        _player?.Dispose();
        _player = null;
    }
}

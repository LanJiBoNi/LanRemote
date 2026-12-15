using System.Runtime.InteropServices;
using LanRemote.Shared;
using LanRemote.Shared.Audio;

namespace LanRemote.Client.Audio;

/// <summary>
/// 控制端音频接收/播放：收包 → 抖动缓冲 → 独立播放线程出流。
/// 对方不支持音频时静默降级：不收帧、不打开播放设备、不抛异常、不卡住收包线程。
///
/// 2026-12-13 重写播放侧（用户反馈"断断续续""越修越坏"）：
///   1) 目标缓冲不再写死 60ms，改成自适应：出现欠载就加深，稳定一段时间再慢慢收回来；
///   2) 迟到判据改成"相对本会话最早到达的那一帧"来算，避免两边时钟有偏移时把正常帧全判成迟到；
///   3) 缓冲堆得太多时主动追赶（丢最旧的），而不是在出流那一刻才丢弃当前帧造成断点；
///   4) 欠载不再直接灌静音，先用上一帧做两拍衰减，听感是"糊一下"而不是"卡一下"；
///   5) 播放线程把系统定时器精度提到 1ms，20ms 节拍不再被 15.6ms 的默认粒度拖歪。
///
/// 2026-12-16 延迟攻坚（真机实测"越用越延迟"）：
///   旧参数的病根不是"缓冲设太深"，而是**深了就回不去**：
///     a) 成功帧把 stable 归零（本文件旧版 :233），下降分支 `now-stable&gt;8000` 恒不成立 = 死代码；
///     b) 追赶只在 `BufferedMs &gt; target+CatchUpMs`（220+100=320）时削峰，深度落进 [220,320] 就合法驻留。
///   实测同一会话：缓冲 40ms → p50=17ms；一次停顿（欠载 41）后缓冲 300ms → p50=298ms 且 20 分钟不回落；
///   同一秒视频侧也在"解码管道积压 9 帧 → 重同步"，说明是进程级停顿把两级缓冲一起顶起来的。
///   修法：<see cref="AudioLatencyProfile"/> 新增"低延迟(舵机)"档——超过 `target+SlackMs` 就每拍丢最旧、落回 target，
///   并修掉下降分支的死代码（只有欠载才重置"不稳定起点"）。开关 `LANREMOTE_AUDIO_LOWLAT` 默认开，
///   设 0 整体回到旧参数（<see cref="AudioLatencyProfile.Legacy"/>），便于同会话 A/B 与一键回退。
/// </summary>
public sealed class ClientAudioReceiver : IDisposable
{
    private readonly AudioLatencyProfile _p;

    private readonly JitterBuffer _jitter;

    /// <summary>设备饿死时补的静音帧（保持出流节奏，避免台阶式断点）。</summary>
    private static readonly byte[] SilenceFrame = new byte[AudioFormat.BytesPerFrame];

    /// <summary>
    /// 控制端虚拟音量（百分比，0–200）。只作用于"这边听到的音量"，完全不碰被控端的系统音量，
    /// 所以用户在控制端调大小声不会把被控端弄出声音、也不会触发被控端的静音状态。
    /// </summary>
    private static int _masterVolumePct = 100;

    public static int MasterVolumePct => Volatile.Read(ref _masterVolumePct);

    /// <summary>设置虚拟音量（0–200%）。100 = 原样，200 = 提升 6dB。</summary>
    public static void SetMasterVolume(int percent)
        => Volatile.Write(ref _masterVolumePct, Math.Clamp(percent, 0, 200));

    /// <summary>当前档位（日志与测试用）。</summary>
    public AudioLatencyProfile Profile => _p;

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
    private long _droppedCatchUp;
    private long _underflows;

    /// <summary>本窗口实际送进播放设备的电平（增益之后取）：0% 说明收到的是静音。</summary>
    private readonly PcmLevelMeter _meter = new();

    private long _lastStatsTicks;
    private long _tickCount;

    /// <summary>本会话"最早到达"的 now-ticks 差值：所有排队时长都以它为 0 点，抵消两端时钟偏移。</summary>
    private long _minDelta = long.MaxValue;

    /// <summary>上一帧 PCM，欠载时拿它做衰减填充（比直接灌静音柔和）。</summary>
    private readonly byte[] _lastPcm = new byte[AudioFormat.BytesPerFrame];
    private bool _haveLast;
    private int _concealLeft;

    private readonly List<long> _latencies = new(120);
    private readonly List<long> _rawDeltas = new(120);
    private readonly List<int> _depths = new(120);
    private readonly object _latLock = new();

    /// <summary>播放线程单次被挂起的最长时长（ms）：GC/调度停顿的直接证据。</summary>
    private long _maxStallMs;

    /// <summary>
    /// 构造。<paramref name="profile"/> 为空时按 <c>LANREMOTE_AUDIO_LOWLAT</c> 解析（默认低延迟档）。
    /// </summary>
    public ClientAudioReceiver(AudioLatencyProfile? profile = null)
    {
        _p = profile ?? AudioLatencySwitch.Resolve(warn: m => Log.Warn(m));
        _jitter = new JitterBuffer(Math.Max(1, _p.CapacityMs / AudioFormat.FrameMs));
    }

    public void SetPeerSupported(bool supported)
    {
        if (_supported == supported) return;
        _supported = supported;
        if (supported) Log.Info($"音频：对方支持音频，等待音频流（档位={_p.Name} 容量={_p.CapacityMs}ms "
                                + $"目标={_p.MinTargetMs}~{_p.MaxTargetMs}ms 舵机={(_p.Servo ? _p.SlackMs : -1)}ms "
                                + $"过期={_p.StaleMs}ms 开关={AudioLatencySwitch.Var})");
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
        bool armed = false;
        int targetMs = _p.MinTargetMs;
        long stableSince = 0;
        int goodFrames = 0;
        long lastPumpMs = 0;

        try { Winmm.TimeBeginPeriod(1); } catch { /* 拿不到高精度定时器也不致命 */ }

        // 音频线程绝不能跟解码/UI 抢同一档优先级：实测控制端一次 gen2 GC 就能挂住 170ms，
        // 默认优先级下这段时间设备缓冲直接饿死，听感就是"卡一下"。
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { /* 权限受限就算了 */ }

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

            // 攒够目标深度再开播：一上来说喂就喂会让设备缓冲反复饿死，听感是"滋滋"爆音
            if (!armed)
            {
                if (_jitter.BufferedMs < targetMs)
                {
                    Thread.Sleep(3);
                    MaybeLogStats(targetMs);
                    continue;
                }

                armed = true;
                nextDueMs = Environment.TickCount64;
                stableSince = nextDueMs;
                lastPumpMs = nextDueMs;
            }

            // 固定 20ms 节拍出流：网络是突发的，设备是按时的，这里必须由时钟驱动
            long now = Environment.TickCount64;
            if (now < nextDueMs)
            {
                int wait = (int)Math.Min(2, nextDueMs - now);
                Thread.Sleep(wait > 0 ? wait : 1);
                MaybeLogStats(targetMs);
                continue;
            }

            nextDueMs += AudioFormat.FrameMs;
            if (nextDueMs < now - 400)
            {
                // 线程被长时间挂起（休眠/调页/断线）后不要一次补一大串，直接从当前时间续上
                nextDueMs = now;
            }

            // 节拍间隔统计：>20ms 的部分就是线程被挂起的时间，这是"缓冲被顶高"的上游原因
            if (lastPumpMs != 0)
            {
                long gap = now - lastPumpMs;
                if (gap > _maxStallMs) _maxStallMs = gap;
            }
            lastPumpMs = now;

            // 出流一帧；如果设备缓冲已经见底，再多补一两帧垫底。
            // 这是"差一点"的最后一段：控制端线程被 GC 或调度挂起时（实测单次可达 170ms），
            // 设备里没有余量就直接断流成"咔"。留一帧垫底后，这类抖动被吸收掉。
            PumpOne(ref targetMs, ref stableSince, ref goodFrames, now);

            for (int extra = 0; extra < 2 && _running; extra++)
            {
                int queued = _player.QueuedMs;
                if (queued < 0 || queued >= _p.PrefillMs) break;    // 垫够了 / 读不到设备状态
                if (_jitter.BufferedMs <= targetMs) break;          // 抖动缓冲没富余，不预支
                PumpOne(ref targetMs, ref stableSince, ref goodFrames, Environment.TickCount64);
            }

            MaybeLogStats(targetMs);
        }

        try { Winmm.TimeEndPeriod(1); } catch { /* 忽略 */ }

        /// <summary>
        /// 从抖动缓冲取一帧送进设备。取不到就补音（上一帧衰减 / 静音），并加深目标缓冲。
        /// 单独抽成局部函数，是因为"正常节拍"和"垫底预充"必须走完全相同的取帧与记账逻辑。
        /// </summary>
        void PumpOne(ref int target, ref long stable, ref int good, long now)
        {
            // 削峰：低延迟档是"舵机"（超 target+Slack 就丢最旧，落点 target）；
            // 旧档位是"天花板"（超 target+CatchUpMs 才削，带宽内合法驻留）——开关关掉时行为与旧版逐字一致。
            if (_p.Servo)
            {
                int budget = _p.CatchUpMaxFrames;
                while (_jitter.BufferedMs > target + _p.SlackMs && budget-- > 0 && _jitter.TryDequeue(out _))
                {
                    Interlocked.Increment(ref _droppedCatchUp);
                }
            }
            else
            {
                int quick = 0;
                while (_jitter.BufferedMs > target + _p.CatchUpMs && quick < _p.CatchUpMaxFrames && _jitter.TryDequeue(out _))
                {
                    Interlocked.Increment(ref _droppedCatchUp);
                    quick++;
                }
            }

            byte[] pcm = SilenceFrame;
            bool hasData = false;
            if (_jitter.TryDequeue(out var frame))
            {
                long delta = now - (long)frame.TicksMs;
                if (delta < _minDelta) _minDelta = delta;
                long age = _minDelta == long.MaxValue ? 0 : delta - _minDelta;
                RecordRawDelta(delta);

                if (age > _p.StaleMs)
                {
                    Interlocked.Increment(ref _droppedLate);
                }
                else
                {
                    pcm = frame.Pcm;
                    hasData = true;
                    frame.Pcm.CopyTo(_lastPcm, 0);
                    _haveLast = true;
                    _concealLeft = 2;
                    if (age >= 0) RecordLatency(age);
                }
            }

            if (hasData)
            {
                Interlocked.Increment(ref _playedFrames);
                Interlocked.Add(ref _playedMs, AudioFormat.FrameMs);
                good++;
            }
            else
            {
                // 欠载：加深一点目标缓冲（下次不再饿），并用上一帧做短衰减填充，
                // 直接把静音灌进去会听成"咔"的一下断点。
                Interlocked.Increment(ref _underflows);
                if (target < _p.MaxTargetMs) target = Math.Min(_p.MaxTargetMs, target + 20);

                // 只有欠载才是"进入不稳定期"——这是 2026-12-16 修掉的死代码：
                // 旧版在成功帧里也把 stable 归零，导致 now-stable>8000 永远不成立、target 只涨不降。
                good = 0;
                stable = now;

                if (_haveLast && _concealLeft > 0)
                {
                    _concealLeft--;
                    double gain = _concealLeft >= 1 ? 0.6 : 0.3;
                    pcm = (byte[])_lastPcm.Clone();
                    PcmOps.ApplyGain(pcm, gain);
                }
                else
                {
                    pcm = SilenceFrame;
                }
            }

            RecordDepth(_jitter.BufferedMs);

            // 目标回归：
            //   低延迟档——连续 StableGoodFrames 个好帧且深度已跌到 target-20 以下，才降一档 20ms（有下界 MinTargetMs）；
            //   旧档位——沿用"安静 8 秒降一档"，但计时起点只在欠载时重置（修掉死代码后的正确语义）。
            if (_p.Servo)
            {
                if (good >= _p.StableGoodFrames && target > _p.MinTargetMs && _jitter.BufferedMs <= target - 20)
                {
                    target -= 20;
                    good = 0;
                }
            }
            else if (target > _p.MinTargetMs && now - stable > 8000)
            {
                target -= 20;
                stable = now;
            }

            // 虚拟音量：只改这一路播放的电平，不动被控端系统音量
            if (hasData || pcm != SilenceFrame)
            {
                int pct = MasterVolumePct;
                if (pct != 100) PcmOps.ApplyGain(pcm, pct / 100.0);
            }

            _meter.Add(pcm);
            _player.FeedFrame(pcm);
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

    private void RecordLatency(long ms)
    {
        lock (_latLock)
        {
            _latencies.Add(ms);
            if (_latencies.Count > 120) _latencies.RemoveAt(0);
        }
    }

    /// <summary>原始排队 `now - TicksMs`（不做 minDelta 归一化）：用来分离"真实深度"与"跨机时钟偏移"。</summary>
    private void RecordRawDelta(long ms)
    {
        lock (_latLock)
        {
            _rawDeltas.Add(ms);
            if (_rawDeltas.Count > 120) _rawDeltas.RemoveAt(0);
        }
    }

    /// <summary>抖动缓冲深度采样（每拍一个），用于给出"深度 p50 / 峰值"。</summary>
    private void RecordDepth(int ms)
    {
        lock (_latLock)
        {
            _depths.Add(ms);
            if (_depths.Count > 120) _depths.RemoveAt(0);
        }
    }

    private void MaybeLogStats(int targetMs)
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
        long droppedCatchUp = Interlocked.Exchange(ref _droppedCatchUp, 0);
        long underflows = Interlocked.Exchange(ref _underflows, 0);
        long stallMax = Interlocked.Exchange(ref _maxStallMs, 0);
        int bufferedMs = _jitter.BufferedMs;
        _lastStatsTicks = now;

        var level = _meter.TakeWindow();

        Log.Info($"音频：采集 {Math.Round(receivedMs / seconds)} ms/s，发包 {Math.Round(received / seconds)}/s，"
               + $"播放 {Math.Round(playedMs / seconds)} ms/s，缓冲 {bufferedMs}/{targetMs} ms，"
               + $"设备 {_player?.QueuedMs ?? -1} ms，"
               + $"峰值 {level.PeakPct}%，直流 {level.DcPct}%，有效值 {level.RmsPct}%，音量 {MasterVolumePct}%"
               + (droppedLate > 0 ? $"，迟到丢帧 {droppedLate}" : string.Empty)
               + (droppedCatchUp > 0 ? $"，追赶丢帧 {droppedCatchUp}" : string.Empty)
               + (underflows > 0 ? $"，欠载 {underflows}" : string.Empty)
               + $"，档位 {_p.Name}，拍最大挂起 {stallMax} ms");

        int p50 = Percentile(50);
        int p95 = Percentile(95);
        if (p50 >= 0)
        {
            int raw50 = Percentile(50, _rawDeltas);
            int depth50 = Percentile(50, _depths);
            int depthMax = _depths.Count == 0 ? -1 : _depths.Max();
            Log.Info($"音频排队延迟 p50={p50} ms p95={p95} ms（不含设备缓冲）"
                   + $"｜深度 p50={depth50}/{targetMs} ms 峰值={depthMax} ms"
                   + $"｜原始 p50={raw50} ms（含跨机偏移）｜档位={_p.Name}");
        }
    }

    private int Percentile(double percentile) => Percentile(percentile, _latencies);

    private int Percentile(double percentile, List<long> source)
    {
        lock (_latLock)
        {
            if (source.Count == 0) return -1;
            var arr = source.ToArray();
            Array.Sort(arr);
            int idx = (int)Math.Ceiling(percentile / 100.0 * arr.Length) - 1;
            idx = Math.Clamp(idx, 0, arr.Length - 1);
            return (int)arr[idx];
        }
    }

    private int Percentile(double percentile, List<int> source)
    {
        lock (_latLock)
        {
            if (source.Count == 0) return -1;
            var arr = source.ToArray();
            Array.Sort(arr);
            int idx = (int)Math.Ceiling(percentile / 100.0 * arr.Length) - 1;
            idx = Math.Clamp(idx, 0, arr.Length - 1);
            return arr[idx];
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

    private static class Winmm
    {
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        public static extern uint TimeBeginPeriod(uint ms);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        public static extern uint TimeEndPeriod(uint ms);
    }
}

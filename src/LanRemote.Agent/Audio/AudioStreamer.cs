using LanRemote.Shared;
using LanRemote.Shared.Audio;

namespace LanRemote.Agent.Audio;

/// <summary>
/// 被控端音频发送器：loopback 采集线程 → 重采样到 48k/16bit/2ch → 20ms 成帧 →
/// 有界环形缓冲 → 独立发送线程走 <see cref="FramedConnection.TryWrite"/>。
/// 采集与发送分两条线程，环形缓冲满了丢最旧帧并计数，绝不阻塞视频发送。
/// </summary>
public sealed class AudioStreamer : IDisposable
{
    private readonly Func<MessageType, byte[], bool> _write;
    private readonly Func<(long OffsetMs, bool Aligned)> _clock;

    private Thread? _captureThread;
    private Thread? _sendThread;
    private Thread? _statsThread;
    private volatile bool _running;
    private volatile bool _muted;

    /// <summary>虚拟音频路由：把默认输出切到虚拟设备，静音也能采到、音色不过音效链。仅作回退路径。</summary>
    private VirtualAudioRouter? _router;

    /// <summary>实际使用的采集器。首选进程回环（不动系统状态），失败才回退端点回环。</summary>
    private IAudioCapture? _capture;

    /// <summary>true = 采集源是虚拟音频设备（音色干净），控制端不做补偿均衡。</summary>
    private volatile bool _cleanSource;

    /// <summary>被控端本地回放：把同一份 PCM 渲染回切换前的物理端点，本机也能听见。</summary>
    private LocalAudioMonitor? _monitor;

    /// <summary>
    /// 本地回放闸门：用户主动静音/音量归零时本地不出声，但上行采集照旧。
    /// 每 250ms 读一次默认端点的静音与音量，避免每帧都打 COM。
    /// </summary>
    private long _localGateNextTicks;
    private volatile bool _localSilenced;

    /// <summary>true = 控制端静音时必须停发（采集源就是端点，静音后只能采到 0）。</summary>
    private bool _muteStopsUpload = true;

    /// <summary>发送环形缓冲：最多 12 帧（240ms），满了丢最旧。</summary>
    private readonly JitterBuffer _ring = new(12);
    private uint _seq;

    private long _capturedFrames;
    private long _sentFrames;
    private long _silenceFrames;
    private long _audioDroppedFrames;

    /// <summary>
    /// 采集侧最后一帧真正入队的时刻（TickCount64）。断流补帧只认这个信号。
    ///
    /// 上一版拿"发送队列空了"当断流依据，结果正常抖动时也在补：采集 1000 ms/s 的同时
    /// 还能补 100~180 ms/s，等于往时间轴里塞多余静音，比原问题更糟（已回滚 32cc1ce）。
    /// 现在的判据是"采集侧超过 <see cref="StallMs"/> 没产出"。
    /// </summary>
    private long _lastEnqueueTicks;

    /// <summary>采集真的断了多久算断流：低于这个值属于正常突发节奏，不能补。</summary>
    private const int StallMs = 60;

    /// <summary>补静音最多补到这里：断流太久说明采集器出了问题，交给控制端自己的陈旧判定。</summary>
    private const int SilenceMaxMs = 400;

    /// <summary>
    /// 本窗口电平：峰值用来一眼分辨"链路在跑但采到的是静音"，
    /// 直流≈峰值说明采到的是直流噪声而不是真实声音。
    /// 口径与控制端共用 <see cref="PcmLevelMeter"/>，两边日志可以直接对照。
    /// </summary>
    private readonly PcmLevelMeter _meter = new();

    private long _lastStatsTicks;

    public AudioStreamer(Func<MessageType, byte[], bool> write,
        Func<(long OffsetMs, bool Aligned)> clock)
    {
        _write = write ?? throw new ArgumentNullException(nameof(write));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public bool IsMuted => _muted;

    public void Start()
    {
        // 选哪条采集链、音色干不干净、静音要不要停发，全部由策略层一次性决定。
        // 这里只接收结果并起线程：AudioStreamer 不再关心"为什么用这条链"。
        var source = AudioSourceSelector.Select();
        _capture = source.Capture;
        _cleanSource = source.CleanSource;
        _router = source.Router;
        _monitor = source.Monitor;
        _muteStopsUpload = source.MuteStopsUpload;

        _running = true;
        _captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "audio-capture" };
        _sendThread = new Thread(SendLoop) { IsBackground = true, Name = "audio-send" };
        _statsThread = new Thread(StatsLoop) { IsBackground = true, Name = "audio-stats" };

        // 音频线程要比抓屏/编码线程更"凶"一点：编码线程一次跑满核心时，
        // 音频 20ms 一拍的发包会被推迟到 40~60ms，控制端听到的就是周期性一顿。
        try { _captureThread.Priority = ThreadPriority.AboveNormal; } catch { /* 权限受限就算了 */ }
        try { _sendThread.Priority = ThreadPriority.AboveNormal; } catch { /* 同上 */ }

        _captureThread.Start();
        _sendThread.Start();
        _statsThread.Start();
    }

    /// <summary>
    /// 控制端的"静音"按钮：语义是**让被控端本机不出声**，不是掐断上行。
    /// 端点静音本身由 AudioControl.SetMute 完成；这里只在旧路径（端点回环）下停发，
    /// 因为那时静音会把采集源一起变成 0，发上去就是一片静音。
    /// 进程回环采的是静音之前的数据，所以上行照常——用户要的"关掉被控端声音、控制端照样能听到"就是这个。
    /// </summary>
    public void SetMuted(bool muted)
    {
        if (_muted == muted) return;
        _muted = muted;

        string tail = _muteStopsUpload ? "（本例采集依赖端点，上行随之中断）" : "（进程回环，上行照常，控制端不受影响）";
        Log.Info((muted ? "音频：被控端本机静音 开" : "音频：被控端本机静音 关") + tail);
    }

    private ulong NowOnClientTimeline()
    {
        var (offset, aligned) = _clock();
        long t = Environment.TickCount64;
        if (aligned) t += offset;
        return t < 0 ? 0UL : (ulong)t;
    }

    private void CaptureLoop()
    {
        var capture = _capture ?? new LoopbackCapture();
        _capture ??= capture;

        if (!capture.IsOpen && !capture.Open(_router?.DeviceId, out string error))
        {
            Log.Warn($"音频：loopback 采集未启动：{error}");
            return;
        }

        Log.Ok($"音频：loopback 已启动（{capture.SampleRate}Hz/{capture.Channels}ch/"
               + $"{capture.BitsPerSample}bit{(capture.IsFloat ? " float" : string.Empty)}）"
               + $"端点={(string.IsNullOrEmpty(capture.DeviceName) ? "未知" : capture.DeviceName)}"
               + (capture.EndpointIndex == 0 ? "（默认播放设备）" : $"（候选#{capture.EndpointIndex}，非默认）"));

        var resampler = new PcmResampler(capture.SampleRate, capture.Channels);
        var rawBuf = new byte[32768];
        var shortBuf = new short[16384];
        var resampleBuf = new short[16384];
        var accumulator = new List<short>(AudioFormat.SamplesPerFrame * 2);

        while (_running)
        {
            int n = capture.CopyNextPacket(rawBuf, out _);
            if (n == 0)
            {
                Thread.Sleep(5);
                continue;
            }

            // 静音期间仍把设备缓冲读走（避免 loopback 缓冲溢出），只是不编码入队。
            // 只有"采集源就是端点"时才需要停发；进程回环照常上行。
            if (_muted && _muteStopsUpload)
            {
                // 静音也要记账：否则控制端看到"0ms/s"分不清是被控端静音还是采集坏了
                continue;
            }

            int shorts = SampleConverter.To16Bit(
                rawBuf.AsSpan(0, n), capture.Channels, capture.BitsPerSample, capture.IsFloat, shortBuf);
            if (shorts == 0) continue;

            _meter.Add(shortBuf.AsSpan(0, shorts));

            int outShorts = resampler.Process(shortBuf.AsSpan(0, shorts), resampleBuf);
            if (outShorts == 0) continue;

            Interlocked.Add(ref _capturedFrames, outShorts / AudioFormat.Channels);
            for (int i = 0; i < outShorts; i++) accumulator.Add(resampleBuf[i]);

            while (accumulator.Count >= AudioFormat.SamplesPerFrame)
            {
                var pcm = new byte[AudioFormat.BytesPerFrame];
                for (int i = 0; i < AudioFormat.SamplesPerFrame; i++)
                {
                    BitConverter.TryWriteBytes(pcm.AsSpan(i * 2), accumulator[i]);
                }

                accumulator.RemoveRange(0, AudioFormat.SamplesPerFrame);

                var frame = new AudioFrame
                {
                    Seq = unchecked(++_seq),
                    TicksMs = NowOnClientTimeline(),
                    Pcm = pcm,
                };
                _ring.Enqueue(frame);
                Volatile.Write(ref _lastEnqueueTicks, Environment.TickCount64);
                if (_monitor != null && !LocalPlaybackSilenced()) _monitor.Enqueue(pcm);
            }
        }
    }

    /// <summary>
    /// 本地回放是否应该静音：用户在系统里按了静音 / 把音量拖到 0 就算静音。
    /// 注意这里只影响"被控端本机放不放声"，上行采集不受影响——用户要求静音后控制端照常听到。
    /// 状态每 250ms 采样一次，只在跳变时打日志，不在采集循环里刷屏。
    /// </summary>
    private bool LocalPlaybackSilenced()
    {
        long now = Environment.TickCount64;
        if (now < _localGateNextTicks) return _localSilenced;
        _localGateNextTicks = now + 250;

        bool silenced = false;
        if (LanRemote.Agent.SystemTools.AudioControl.TryGetMuteAndVolume(out bool mute, out float vol))
        {
            silenced = mute || vol <= 0.005f;
        }
        else
        {
            // 读不到状态就按"不静音"走，宁可本机响，也不要无故把声音吞掉
            silenced = false;
        }

        if (silenced != _localSilenced)
        {
            _localSilenced = silenced;
            if (silenced) Log.Info("音频：被控端已静音，本地回放暂停（控制端照常收到声音）");
            else Log.Info("音频：被控端已取消静音，本地回放恢复");
        }
        return silenced;
    }

    private void SendLoop()
    {
        byte flags = (byte)(_cleanSource ? AudioCtlMessage.FlagCleanSource : 0);
        if (MonoMixProbe.IsEnabled())
        {
            flags |= AudioCtlMessage.FlagMonoMixDown;
            Log.Warn("音频：被控端开着「单声道音频」，左右声道会被系统合并成一路（不是链路问题）；" +
                     "关掉后需重启音频服务或重启电脑才生效");
        }

        // 建流先报一次参数，控制端据此建播放格式。
        var ctl = new AudioCtlMessage
        {
            SampleRate = (ushort)AudioFormat.SampleRate,
            Channels = AudioFormat.Channels,
            FrameMs = AudioFormat.FrameMs,
            Seq = _seq,
            Flags = flags,
        };
        if (!_write(MessageType.AudioCtl, ctl.Serialize())) return;

        long lastSendAt = Environment.TickCount64;
        byte[]? silence = null;

        while (_running)
        {
            if (!_ring.TryDequeue(out var frame))
            {
                // 队列空 ≠ 采集中断。只有"采集侧真的超过 StallMs 没吐帧"才补静音，
                // 否则正常突发节奏也会被补，时间轴被推快（就是上一版翻车的原因）。
                long now = Environment.TickCount64;
                long lastReal = Volatile.Read(ref _lastEnqueueTicks);
                bool stalled = lastReal != 0
                               && now - lastReal >= StallMs
                               && now - lastReal <= SilenceMaxMs
                               && !(_muted && _muteStopsUpload)
                               && now - lastSendAt >= AudioFormat.FrameMs;
                if (!stalled)
                {
                    Thread.Sleep(3);
                    continue;
                }

                // 补一帧全 0：时间戳按当前时刻走，正常帧一到就立刻接回去，
                // 控制端不必等到欠载逻辑用衰减补音（那一下听感就是"漏一声"）。
                silence ??= new byte[AudioFormat.BytesPerFrame];
                frame = new AudioFrame
                {
                    Seq = unchecked(++_seq),
                    TicksMs = NowOnClientTimeline(),
                    Pcm = silence,
                };
                Interlocked.Increment(ref _silenceFrames);
            }

            var payload = AudioFramePacket.Encode(frame.Seq, frame.TicksMs, frame.Pcm);
            if (!_write(MessageType.AudioFrame, payload))
            {
                // 音频帧走可丢流：false 只是这一帧被队列挤掉 / 排空超时，属于拥塞下的正常丢帧，
                // 继续发下一帧即可；不能因为单帧失败就整条退出声音。真断链由可靠通道
                // （AudioCtl / 心跳 / 输入回执）失败后整会话拆建，不在这里判死。
                Interlocked.Increment(ref _audioDroppedFrames);
                continue;
            }

            lastSendAt = Environment.TickCount64;
            Interlocked.Increment(ref _sentFrames);
        }
    }

    private void StatsLoop()
    {
        _lastStatsTicks = Environment.TickCount64;

        while (_running)
        {
            Thread.Sleep(1000);
            if (!_running) break;

            long now = Environment.TickCount64;
            long elapsed = now - _lastStatsTicks;
            if (elapsed < 500) continue;

            long captured = Interlocked.Exchange(ref _capturedFrames, 0);
            long sent = Interlocked.Exchange(ref _sentFrames, 0);
            long silenceFrames = Interlocked.Exchange(ref _silenceFrames, 0);
            long dropped = _ring.TakeDroppedOldest();
            long audioDropped = Interlocked.Exchange(ref _audioDroppedFrames, 0);
            _lastStatsTicks = now;

            double seconds = elapsed / 1000.0;
            int capturedMs = (int)Math.Round(captured / (double)AudioFormat.SampleRate * 1000 / seconds);
            int packetsPerSec = (int)Math.Round(sent / seconds);
            int silenceMs = (int)Math.Round(silenceFrames * AudioFormat.FrameMs / seconds);

            var level = _meter.TakeWindow();

            Log.Info($"音频：采集 {capturedMs} ms/s，发包 {packetsPerSec}/s，丢帧 {dropped}"
                     + $"，上行丢帧 {audioDropped}"
                     + $"，补静音 {silenceMs} ms/s"
                     + $"，峰值 {level.PeakPct}%，直流 {level.DcPct}%，有效值 {level.RmsPct}%");
        }
    }

    public void Dispose()
    {
        _running = false;
        TryJoin(_captureThread);
        TryJoin(_sendThread);
        TryJoin(_statsThread);
        _ring.Clear();

        // 会话收尾必须还原默认音频端点：用户规则是"每次退出，所有东西恢复原状"，
        // 不能把被控端的声音留在虚拟设备上（那样本地会一直没声音）。
        try
        {
            _monitor?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn($"音频：关闭本地回放异常：{ex.Message}");
        }
        finally
        {
            _monitor = null;
        }

        try
        {
            _router?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn($"音频：还原默认端点异常：{ex.Message}");
        }
        finally
        {
            _router = null;
            _cleanSource = false;
        }

        try
        {
            _capture?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn($"音频：关闭采集器异常：{ex.Message}");
        }
        finally
        {
            _capture = null;
        }
    }

    private static void TryJoin(Thread? thread)
    {
        try { thread?.Join(500); } catch { /* 忽略退出路径异常 */ }
    }
}

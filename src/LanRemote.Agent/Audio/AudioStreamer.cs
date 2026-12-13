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

    /// <summary>本统计窗口内的采样峰值（0..32767）。用来一眼分辨"链路在跑但采到的是静音"。</summary>
    private long _peakThisWindow;

    /// <summary>本窗口直流偏移与平方和：峰值恒定但直流≈峰值 → 采到的是直流噪声，不是真实声音。</summary>
    private long _dcSumThisWindow;
    private long _sqSumThisWindow;
    private long _sampleCountThisWindow;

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
        // 先确定采集源再开线程：AudioCtl 里的"音色干净"标志要在建流那一刻就定下来，
        // 否则控制端会先按补偿模式建播放器、后面再纠正，听起来就是"开头闷一下"。

        // 首选：进程回环。不切默认输出、不装虚拟声卡、不动任何系统状态，
        // 采集点在端点静音与音效链之前，所以"被控端静音照样传""音色不闷""立体声保留"三件事同时成立，
        // 被控端本机的声音也完全不受影响（我们只是旁听，不需要回放）。
        if (!string.Equals(Environment.GetEnvironmentVariable("LANREMOTE_AUDIO_PLB"), "0", StringComparison.Ordinal)
            && ProcessLoopbackCapture.IsSupported())
        {
            var plb = new ProcessLoopbackCapture();
            if (plb.Open(null, out string plbError))
            {
                _capture = plb;
                _cleanSource = true;
                Log.Ok("音频：进程回环采集已启动（48kHz/2ch/32bit float，立体声保留）"
                       + "；采集在端点静音与音效链之前，被控端静音不影响控制端，本机照常发声");
            }
            else
            {
                plb.Dispose();
                Log.Warn($"音频：进程回环不可用（{plbError}），回退端点 loopback");
            }
        }

        if (_capture == null && VirtualAudioRouter.Enabled)
        {
            var router = new VirtualAudioRouter();
            if (router.TryPrepare(out string routerError))
            {
                _router = router;
                _cleanSource = true;
                Log.Ok($"音频：默认输出已切到虚拟音频设备「{router.DeviceName}」"
                       + "（端点静音也照常采集；断开时自动还原）");

                // 本机也要出声：把同一份 PCM 渲染回切换前的物理端点。
                // 只有在虚拟路由生效时才开——否则采集源就是物理端点，回放会自激。
                if (LocalAudioMonitor.Enabled)
                {
                    var monitor = new LocalAudioMonitor();
                    if (monitor.Open(router.OriginalMultimediaId, out string monitorError))
                    {
                        _monitor = monitor;
                        Log.Ok($"音频：本地回放已挂到「{router.OriginalMultimediaName}」"
                               + "（被控端本机照常发声；静音/音量归零后本地同样不出声，控制端不受影响）");
                    }
                    else
                    {
                        monitor.Dispose();
                        Log.Warn($"音频：本地回放未启动（{monitorError}），被控端本机听不到声音");
                    }
                }
                else
                {
                    Log.Info("音频：本地回放被 LANREMOTE_AUDIO_MONITOR=0 关闭");
                }
            }
            else
            {
                router.Dispose();
                _cleanSource = false;
                Log.Info($"音频：虚拟音频未启用（{routerError}），沿用物理端点 loopback");
            }
        }

        // 采集源在静音之前（进程回环）时，控制端按静音只影响被控端本机，上行必须继续。
        _muteStopsUpload = _capture is not ProcessLoopbackCapture;

        _running = true;
        _captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "audio-capture" };
        _sendThread = new Thread(SendLoop) { IsBackground = true, Name = "audio-send" };
        _statsThread = new Thread(StatsLoop) { IsBackground = true, Name = "audio-stats" };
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

            int peak = 0;
            long sum = 0;
            long sq = 0;
            for (int i = 0; i < shorts; i++)
            {
                int v = shortBuf[i];
                long abs = v == short.MinValue ? short.MaxValue : Math.Abs((long)v);
                if (abs > peak) peak = (int)abs;
                sum += v;
                sq += (long)v * v;
            }

            if (peak > Interlocked.Read(ref _peakThisWindow)) Interlocked.Exchange(ref _peakThisWindow, peak);
            Interlocked.Add(ref _dcSumThisWindow, sum);
            Interlocked.Add(ref _sqSumThisWindow, sq);
            Interlocked.Add(ref _sampleCountThisWindow, shorts);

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

        while (_running)
        {
            if (!_ring.TryDequeue(out var frame))
            {
                Thread.Sleep(3);
                continue;
            }

            var payload = AudioFramePacket.Encode(frame.Seq, frame.TicksMs, frame.Pcm);
            if (!_write(MessageType.AudioFrame, payload))
            {
                _running = false;
                return;
            }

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
            long dropped = _ring.TakeDroppedOldest();
            _lastStatsTicks = now;

            double seconds = elapsed / 1000.0;
            int capturedMs = (int)Math.Round(captured / (double)AudioFormat.SampleRate * 1000 / seconds);
            int packetsPerSec = (int)Math.Round(sent / seconds);

            long peakWindow = Interlocked.Exchange(ref _peakThisWindow, 0);
            long dcSum = Interlocked.Exchange(ref _dcSumThisWindow, 0);
            long sqSum = Interlocked.Exchange(ref _sqSumThisWindow, 0);
            long count = Interlocked.Exchange(ref _sampleCountThisWindow, 0);
            int dcPct = count == 0 ? 0 : (int)(Math.Abs(dcSum / (double)count) * 100 / 32768);
            int rmsPct = count == 0 ? 0 : (int)(Math.Sqrt(sqSum / (double)count) * 100 / 32768);

            Log.Info($"音频：采集 {capturedMs} ms/s，发包 {packetsPerSec}/s，丢帧 {dropped}"
                     + $"，峰值 {peakWindow * 100 / 32768}%，直流 {dcPct}%，有效值 {rmsPct}%");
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

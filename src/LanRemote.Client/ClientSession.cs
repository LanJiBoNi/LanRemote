using System.Buffers;
using System.Diagnostics;
using System.Net.Sockets;
using LanRemote.Client.Audio;
using LanRemote.Client.Diag;
using LanRemote.Shared;
using LanRemote.Shared.Net;

namespace LanRemote.Client;

/// <summary>同步投递视频消息（读到即处理，不排队，避免额外延迟）。</summary>
public delegate void SpanAction(ReadOnlySpan<byte> data);

/// <summary>与控制端协议相关的一切：连接、握手、收发、心跳。</summary>
public sealed class ClientSession : IDisposable
{
    private TcpClient? _client;
    private FramedConnection? _conn;
    private Thread? _recvThread;
    private Thread? _pingThread;
    private Thread? _videoThread;

    /// <summary>音频接收/播放链路（方向 B）：收包分发挂在本类，不进 MainWindow。</summary>
    private ClientAudioReceiver? _audio;

    /// <summary>单声道音频的提醒每场会话只弹一次。</summary>
    private bool _monoWarned;
    private volatile bool _running;

    /// <summary>用户主动断开（点断开/关窗/切换连接）：置位后任何掉线都不再进入重连循环。</summary>
    private volatile bool _closingByUser;

    /// <summary>重连循环是否已在后台跑起来，避免读线程/看门狗重复拉起第二条。</summary>
    private volatile bool _reconnectLoopStarted;

    /// <summary>最近一次握手拿到的能力表，重连后据此重新武装音频。</summary>
    private HelloAckMessage? _lastAck;

    // 重连用的连接参数：首次 Connect 时存档，断线后原样重跑同一条握手路径。
    private string _savedHost = "";
    private int _savedPort;
    private string _savedToken = "";
    private int _savedMonitorIndex;
    private int _savedMaxFps = 30;
    private bool _savedClipboardSync = true;
    private bool _savedEncryption = true;

    // 诊断采样：本端自己维护的收包计数/字节，和 MainWindow 的 [显示] 行各算各的、互不清零。
    private long _diagFrames;
    private long _diagBytes;
    private long _diagSampleTicks;

    /// <summary>多久没收到被控端任何报文就判心跳超时（读缓冲上限 20s，这里留 5s 余量）。</summary>
    private const int HeartbeatTimeoutMs = 15_000;

    private readonly InputPressTracker _tracker = new();
    private long _latencyMs = -1;

    // 最近一次收到被控端任何报文的时刻。用来区分"链路真的断了"和"画面本来就静止"：
    // 静止画面时编码器不会发帧（差分去重），但 Stats/心跳照样每秒都在来。
    private long _lastServerTicks;

    public long LastServerTicks => Interlocked.Read(ref _lastServerTicks);

    /// <summary>解码队列里还压着几帧。持续 >0 说明本机解码跟不上，延迟会一直堆。</summary>
    public int BufferedVideoFrames
    {
        get { lock (_videoLock) return _videoQueue.Count; }
    }
    private long _lastBytes;
    private long _lastBytesTimestamp;

    /// <summary>取出并清零"等关键帧期间丢帧"计数（统计行用）。</summary>
    public long TakeDroppedResync() => Interlocked.Exchange(ref _droppedResync, 0);

    /// <summary>取出并清零"队列满挤掉最老帧"计数（统计行用）。</summary>
    public long TakeDroppedOldest() => Interlocked.Exchange(ref _droppedOldest, 0);

    // 视频单独走一条有界队列 + 独立线程：
    // 解码一慢，整条 TCP 流不会被卡住，Ping/输入不会排在几秒钟的画面后面。
    private readonly Queue<(byte[] Buffer, int Length)> _videoQueue = new();
    private readonly object _videoLock = new();
    private bool _videoNeedResync;
    private long _lastKeyframeRequest;       // 关键帧请求节流，被控端不要再为一次请求重启编码器
    private long _droppedResync;             // 等关键帧期间丢掉的帧
    private long _droppedOldest;             // 队列满时挤掉的最老帧
    // 队列上限 = 最多能压多少帧的延迟。8 帧在 60fps 下就是 133ms 的"排队债"，
    // 一旦解码端稍微跟不上，用户看到的就是"半天不动、然后一口气跳过去"。
    // 实测：队列放到 10 帧之后，60fps 下延迟会稳定挂在 330~800ms 下不来（帧数好看、手感很慢），
    // 因为队列里垫着的旧帧永远不会被消费掉。压到 3 帧（≈50ms）+ 迟到帧直接丢（见 EnqueueVideo），
    // 画面才能一直贴着"最新"走。
    private const int MaxQueuedVideo = 3;

    /// <summary>一帧允许"迟到"多久还值得解（当前不再按年龄丢帧，仅保留给统计口径说明）。</summary>
    private const int MaxFrameAgeMs = 150;

    public event Action<HelloAckMessage>? HandshakeCompleted;

    /// <summary>画面掉队、清空积压并等关键帧时触发：此时时间戳映射也失效了，要一起清。</summary>
    public event Action? VideoResynced;

    /// <summary>被控端回执了一个输入事件：序号 + 这一下的端到端往返耗时（毫秒）。</summary>
    public event Action<uint, int>? InputEchoed;

    private int _inputSeq;
    public event Action<StatsMessage>? StatsUpdated;
    public event Action<string>? ClipboardReceived;
    public event Action<string>? Disconnected;
    public event Action<ControlAckMessage>? ControlAckReceived;

    /// <summary>被控端自查出来的、需要让用户知道一句的音频状况（例如开了单声道音频）。每场会话只报一次。</summary>
    public event Action<string>? AudioNotice;

    /// <summary>被控端回报的当前显示器与分辨率（QueryDisplay 的回答）。</summary>
    public event Action<DisplayInfoMessage>? DisplayInfoReceived;

    /// <summary>文件传输消息（原始负载），交给 FileClient 解析。</summary>
    public event Action<byte[]>? FileXferReceived;

    public SpanAction? VideoHandler { get; set; }

    public bool IsConnected => _running && _conn != null;

    // ── 断链自动重连（用户要求：出问题要尝试重连，零日志说明现在是真的一点都没做）──
    /// <summary>正在重连：参数 = (第几次, 总次数)，界面拿它显示「重连中 3/8」。</summary>
    public event Action<int, int>? Reconnecting;

    /// <summary>重连成功且已重新握手：界面要立刻重调解码管线并请求关键帧（保帧已过期）。</summary>
    public event Action? Reconnected;

    /// <summary>重连进行中：视频管道处于"保帧"状态，这和"真的断了"要分开对待。</summary>
    public bool IsReconnecting { get; private set; }

    internal void RaiseReconnecting(int attempt, int max)
    {
        IsReconnecting = true;
        Reconnecting?.Invoke(attempt, max);
    }

    internal void RaiseReconnected()
    {
        IsReconnecting = false;
        Reconnected?.Invoke();
    }

    internal void ClearReconnecting() => IsReconnecting = false;

    public long LatencyMs => Interlocked.Read(ref _latencyMs);

    public string HostName { get; private set; } = string.Empty;

    /// <summary>最近一次握手收到的 HelloAck（含二次补发）；供界面在重连兜底时按同口径回填。</summary>
    public HelloAckMessage? LastAck => _lastAck;

    /// <summary>本会话是否已经完成过首次握手（首次 HandshakeCompleted 后置 true；二次补发 Ack 读到 true）。</summary>
    public bool HandshakeCompletedOnce { get; private set; }

    public bool Connect(string host, int port, string token, int monitorIndex, int maxFps, bool clipboardSync, bool requestEncryption)
    {
        _savedHost = host;
        _savedPort = port;
        _savedToken = token;
        _savedMonitorIndex = monitorIndex;
        _savedMaxFps = maxFps;
        _savedClipboardSync = clipboardSync;
        _savedEncryption = requestEncryption;
        _closingByUser = false;
        _reconnectLoopStarted = false;

        var (ok, reason) = TryConnectOnce();
        if (!ok) Log.Warn($"连接失败：{reason}");
        return ok;
    }

    /// <summary>
    /// 跑一次完整的 TCP + 握手 + 起收发线程。成功返回 (true, "")；失败返回 (false, 原因)，
    /// 不在这里触发 <see cref="Disconnected"/>——首次连接失败由调用方处理，断线后的重连循环自己判定。
    /// </summary>
    private (bool Ok, string Reason) TryConnectOnce()
    {
        try
        {
            var client = new TcpClient
            {
                NoDelay = true,
                // 收缓冲必须装得下一整个关键帧，否则每次 IDR 都会把链路顶住一次：
                // 2560×1600 的 HEVC IDR 在 CQ20 下常常 1~3MB，原来只给 128KB，
                // 发送端写到一半就阻塞、TCP 重传定时器一响，控制端表现就是
                // "帧率掉到个位数、过一会儿再慢慢爬回来"（一分钟一轮）。
                // RustDesk / Moonlight 都是靠几 MB 的缓冲 + 关键帧不阻塞来消除这种锯齿。
                ReceiveBufferSize = 2 * 1024 * 1024,
                SendBufferSize = 512 * 1024,
            };

            if (!client.ConnectAsync(_savedHost, _savedPort).Wait(5000))
            {
                client.Dispose();
                return (false, "连接超时：目标地址无响应");
            }

            client.ReceiveTimeout = 8000;
            var stream = client.GetStream();

            byte[] sessionKey;
            HelloAckMessage ack;

            using (var raw = new FramedConnection(stream, null, leaveOpen: true))
            {
                var buffer = new MessageBuffer();
                if (!raw.TryRead(buffer) || buffer.Type != MessageType.Challenge)
                {
                    client.Dispose();
                    return (false, "握手失败：未收到挑战包（对方可能不是本软件）");
                }

                var challenge = ChallengeMessage.Parse(buffer.Span);
                sessionKey = Auth.DeriveKey(NormalizeToken(_savedToken), challenge.Salt);
                var response = Auth.ComputeResponse(sessionKey, challenge.Nonce);

                var hello = new HelloMessage
                {
                    Version = ProtocolInfo.Version,
                    MonitorIndex = (byte)_savedMonitorIndex,
                    PreferredCodec = VideoCodec.H264,
                    MaxFps = (byte)Math.Clamp(_savedMaxFps, 5, 240),
                    Flags = (byte)(_savedClipboardSync ? 1 : 0),
                    Response = response,
                    ClientTicksMs = Environment.TickCount64,
                    AppVersion = VersionStamp.Version,
                };

                if (!raw.TryWrite(MessageType.Hello, hello.Serialize()))
                {
                    client.Dispose();
                    return (false, "握手失败：发送认证包中断");
                }

                if (!raw.TryRead(buffer) || buffer.Type != MessageType.HelloAck)
                {
                    client.Dispose();
                    return (false, "握手失败：等待认证结果超时");
                }

                try
                {
                    ack = HelloAckMessage.Parse(buffer.Span);
                }
                catch (Exception parseEx)
                {
                    // 保留失败原因与载荷长度（便于定位混连/解析越界）；不落原始 hex，避免 GUID/主机名长期进日志。
                    Log.Warn($"[握手] HelloAck 解析失败：{parseEx.Message}；payload.Length={buffer.Length}");
                    throw;
                }
                if (ack.Status != HelloStatus.Ok)
                {
                    client.Dispose();
                    return (false, ack.Message.Length > 0 ? ack.Message : $"被控端拒绝连接（{ack.Status}）");
                }
            }

            _client = client;
            _conn = new FramedConnection(stream, ack.Encrypted && _savedEncryption ? sessionKey : null);
            client.ReceiveTimeout = 20_000;
            _running = true;
            SessionPanicRegistry.Add(this);
            HostName = ack.HostName;
            _lastAck = ack;

            Interlocked.Exchange(ref _latencyMs, -1);
            _lastBytes = 0;
            _lastBytesTimestamp = Environment.TickCount64;
            Interlocked.Exchange(ref _lastServerTicks, Environment.TickCount64);
            Interlocked.Exchange(ref _diagFrames, 0);
            Interlocked.Exchange(ref _diagBytes, 0);
            _diagSampleTicks = 0;

            // 首次连接也必须武装音频：此前只有"二次 HelloAck / 重连"才建接收器，
            // 正常首连时 _audio 为 null，AudioFrame 全被丢弃 → 控制端全程无声。
            ArmAudio(ack);

            HandshakeCompleted?.Invoke(ack);
            HandshakeCompletedOnce = true;

            _recvThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "recv", Priority = ThreadPriority.AboveNormal };
            _recvThread.Start();

            _videoThread = new Thread(VideoPump) { IsBackground = true, Name = "video-pump", Priority = ThreadPriority.AboveNormal };
            _videoThread.Start();

            // 心跳低负载，保持 Normal，不与收包/解码热路径争调度。
            _pingThread = new Thread(PingLoop) { IsBackground = true, Name = "ping" };
            _pingThread.Start();

            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            Cleanup();
            // 保留异常类型与消息便于定位；不把完整堆栈写进失败原因/用户界面。
            return (false, $"连接失败：{ex.Message}｜{ex.GetType().Name}");
        }
    }

    private static string NormalizeToken(string token) => Auth.Normalize(token);

    private void EnqueueVideo(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 6) return;

        bool requestKeyframe = false;
        lock (_videoLock)
        {
            bool keyframe = payload[0] == (byte)VideoCodec.H264 && (payload[1] & 1) != 0;
            long now = Environment.TickCount64;

            // 掉队之后必须等一张 IDR 才能接上：中间那些 P 帧的参考帧已经不在解码器里了，
            // 喂下去就是成块的坏画面（花屏）。这里**没有**"等太久就先放行"的兜底了——
            // 那条兜底等于主动承诺花屏；等不到 IDR 说明被控端真出问题了，
            // 由 VideoPipeline 看门狗（0 帧/僵死）去重建，比放花屏给用户看强。
            if (_videoNeedResync)
            {
                if (keyframe)
                {
                    _videoNeedResync = false;
                }
                else
                {
                    Interlocked.Increment(ref _droppedResync);
                    return;
                }
            }

            if (_videoQueue.Count >= MaxQueuedVideo)
            {
                // 队列满 = 本端处理不过来。整队清空 + 只接下一张 IDR：
                // 绝不能"只丢最老一帧、其余照解"——留下的是半条参考链，画面必花。
                while (_videoQueue.Count > 0)
                {
                    ArrayPool<byte>.Shared.Return(_videoQueue.Dequeue().Buffer);
                    Interlocked.Increment(ref _droppedOldest);
                }

                _videoNeedResync = true;
                requestKeyframe = true;

                if (!keyframe)
                {
                    Interlocked.Increment(ref _droppedResync);
                    Monitor.Pulse(_videoLock);
                }
                else
                {
                    _videoNeedResync = false;   // 本帧就是 IDR：清完直接放行
                }
            }

            // 迟到帧不再按 pts 年龄丢弃：丢一个 P 帧就会断掉参考链，代价是整段 GOP 花屏；
            // 而且这个年龄依赖两端时钟对齐基差，一旦偏了就会把几乎所有帧判成"迟到"。
            if (!_videoNeedResync || keyframe)
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(payload.Length);
                payload.CopyTo(rented);
                _videoQueue.Enqueue((rented, payload.Length));
                Monitor.Pulse(_videoLock);
            }
            else
            {
                return;
            }
        }

        if (requestKeyframe && Environment.TickCount64 - _lastKeyframeRequest >= 800)
        {
            _lastKeyframeRequest = Environment.TickCount64;
            VideoResynced?.Invoke();
            RequestKeyframe();
        }
    }

    private void VideoPump()
    {
        while (_running)
        {
            byte[]? buffer = null;
            int length = 0;

            lock (_videoLock)
            {
                if (_videoQueue.Count == 0)
                {
                    Monitor.Wait(_videoLock, 5);
                }

                if (_videoQueue.Count > 0)
                {
                    (buffer, length) = _videoQueue.Dequeue();
                }
            }

            if (buffer == null || !_running)
            {
                if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
                if (!_running) break;
                continue;
            }

            try
            {
                VideoHandler?.Invoke(buffer.AsSpan(0, length));
            }
            catch (Exception ex)
            {
                Log.Debug($"视频投递异常：{ex.Message}");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        lock (_videoLock)
        {
            while (_videoQueue.Count > 0)
            {
                ArrayPool<byte>.Shared.Return(_videoQueue.Dequeue().Buffer);
            }
        }
    }

    private void ReceiveLoop()
    {
        var conn = _conn;
        if (conn == null) return;

        var buffer = new MessageBuffer();

        while (_running)
        {
            bool ok;
            try
            {
                ok = conn.TryRead(buffer);
            }
            catch (ProtocolException ex)
            {
                OnDropped($"协议错误：{ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                // 解密/底层在关闭过程中可能抛（实测出现过 BCrypt 在 socket 已关时抛异常），
                // 读线程不能因为这个把整个控制端带崩，按断线处理。
                if (_running) OnDropped($"读取中断：{ex.Message}");
                break;
            }

            if (!ok) break;

            Interlocked.Exchange(ref _lastServerTicks, Environment.TickCount64);
            Interlocked.Increment(ref _diagFrames);
            Interlocked.Add(ref _diagBytes, buffer.Span.Length);

            switch (buffer.Type)
            {
                case MessageType.Video:
                    EnqueueVideo(buffer.Span);
                    break;

                case MessageType.HelloAck:
                    {
                        var ack = HelloAckMessage.Parse(buffer.Span);
                        _lastAck = ack;
                        // 对齐首次握手（TryConnectOnce）口径：二次补发的设备名也要回写会话属性，
                        // 否则重连/重建后 session.HostName 会停在旧值。
                        if (!string.IsNullOrEmpty(ack.HostName))
                        {
                            HostName = ack.HostName;
                        }
                        Log.Info($"收到二次 HelloAck：设备 {(string.IsNullOrEmpty(ack.HostName) ? HostName : ack.HostName)}");
                        _audio ??= new ClientAudioReceiver();
                        _audio.SetPeerSupported((ack.Capabilities & AgentCapabilities.Audio) != 0);
                        _audio.Start();
                        HandshakeCompleted?.Invoke(ack);
                    }
                    break;

                case MessageType.AudioCtl:
                    // 建流参数协商包：格式固定 48k/16bit/2ch。顺手接一下音源标志 ——
                    // 被控端走虚拟音频设备时信号本来平坦，控制端必须关掉补偿均衡。
                    {
                        var audioCtl = AudioCtlMessage.Parse(buffer.Span);
                        bool clean = (audioCtl.Flags & AudioCtlMessage.FlagCleanSource) != 0;
                        if (clean != Audio.ToneEq.SourceIsClean)
                        {
                            Audio.ToneEq.SourceIsClean = clean;
                            Log.Info(clean
                                ? "音频：被控端音源取自音效链之前（进程回环），控制端不做音色补偿"
                                : "音频：被控端走物理端点，控制端启用音色补偿");
                        }

                        // 单声道音频：系统会把左右合并成一路。每场会话只提醒一次，
                        // 不然每次重连都弹一次会很烦。
                        if ((audioCtl.Flags & AudioCtlMessage.FlagMonoMixDown) != 0)
                        {
                            if (!_monoWarned)
                            {
                                _monoWarned = true;
                                Log.Warn("音频：被控端开着「单声道音频」，立体声被系统合并成一路");
                                AudioNotice?.Invoke("被控端开着「单声道音频」，立体声会被合并成单声道。在那边设置→辅助功能→音频里关掉，再重启一次电脑才彻底生效");
                            }
                        }
                        else
                        {
                            _monoWarned = false;
                        }
                    }
                    break;

                case MessageType.AudioFrame:
                    _audio?.HandleFrame(buffer.Span);
                    break;

                case MessageType.Stats:
                    StatsUpdated?.Invoke(StatsMessage.Parse(buffer.Span));
                    break;

                case MessageType.Pong:
                    {
                        var reader = new SpanReader(buffer.Span);
                        long sent = (long)reader.U64();
                        long now = Environment.TickCount64;
                        Interlocked.Exchange(ref _latencyMs, Math.Max(0, now - sent));
                        break;
                    }

                case MessageType.Clipboard:
                    ClipboardReceived?.Invoke(ClipboardPayload.Parse(buffer.Span));
                    break;

                case MessageType.ControlAck:
                    ControlAckReceived?.Invoke(ControlAckMessage.Parse(buffer.Span));
                    break;

                case MessageType.DisplayInfo:
                    DisplayInfoReceived?.Invoke(DisplayInfoMessage.Parse(buffer.Span));
                    break;

                case MessageType.InputEcho:
                    {
                        var er = new SpanReader(buffer.Span);
                        if (er.Remaining >= 12)
                        {
                            uint seq = er.U32();
                            long ticks = er.I64();
                            long lat = Environment.TickCount64 - ticks;
                            if (lat >= 0 && lat < 10_000)
                            {
                                InputEchoed?.Invoke(seq, (int)lat);
                            }
                        }
                    }

                    break;

                case MessageType.FileXfer:
                    FileXferReceived?.Invoke(buffer.Span.ToArray());
                    break;

                case MessageType.Bye:
                    // 被控端主动 Bye 也按掉线走重连（用户没点断开）；重连循环自己区分主动退出。
                    _running = false;
                    OnDropped("被控端已断开连接");
                    return;
            }
        }

        if (_running)
        {
            _running = false;
            OnDropped("连接已断开");
        }
    }

    private void PingLoop()
    {
        while (_running)
        {
            Thread.Sleep(1000);
            if (!_running) break;

            long last = Interlocked.Read(ref _lastServerTicks);
            if (last != 0 && Environment.TickCount64 - last > HeartbeatTimeoutMs)
            {
                OnDropped($"心跳超时：{HeartbeatTimeoutMs / 1000}s 未收到被控端报文");
                return;
            }

            var writer = new SpanWriter(8);
            writer.I64(Environment.TickCount64);
            bool pingSent = _conn?.TryWrite(MessageType.Ping, writer.Span) == true;
            if (!pingSent)
            {
                OnDropped("发送中断：写心跳失败");
                return;
            }

            SampleDiag();
        }
    }

    /// <summary>
    /// 掉线入口：用户主动断开则直接上报 <see cref="Disconnected"/>；否则在后台拉起一次重连循环。
    /// 读线程异常 / 发送中断 / 被控端 Bye / 心跳超时都从这里走，重复掉线不会起第二条循环。
    /// </summary>
    private void OnDropped(string reason)
    {
        if (_closingByUser)
        {
            Disconnected?.Invoke(reason);
            return;
        }

        if (_reconnectLoopStarted) return;
        _reconnectLoopStarted = true;

        var thread = new Thread(() => ReconnectLoop(reason)) { IsBackground = true, Name = "reconnect" };
        thread.Start();
    }

    /// <summary>后台重连循环：退避等待 → 原样重跑握手 → 成功就重建音频/关键帧，8 次全败才上报断线。</summary>
    private void ReconnectLoop(string initialReason)
    {
        string reason = initialReason;

        for (int attempt = 1; attempt <= ReconnectPolicy.MaxAttempts; attempt++)
        {
            if (_closingByUser) return;

            RaiseReconnecting(attempt, ReconnectPolicy.MaxAttempts);
            Cleanup();   // 拆旧连接：旧视频队列、旧音频帧全部丢掉，不能播断链前的残留

            var (ok, err) = TryConnectOnce();
            if (ok)
            {
                FlushVideoQueue();
                ReArmAudio();
                RequestKeyframe();
                ClearReconnecting();
                Log.Ok("重连成功：已重建音频与关键帧");
                ClientDiag.Cut("重连成功：已重建音频与关键帧");
                RaiseReconnected();
                _reconnectLoopStarted = false;
                return;
            }

            reason = err;

            if (!ReconnectPolicy.ShouldRetry(attempt)) break;

            int delay = ReconnectPolicy.DelayMs(attempt);
            Log.Warn($"重连 {attempt}/{ReconnectPolicy.MaxAttempts} 失败：{reason}，{delay}ms 后重试");
            ClientDiag.Cut($"重连 {attempt}/{ReconnectPolicy.MaxAttempts} 失败：{reason}（{delay}ms 后重试）");

            // 分段退避：用户中途断开能立刻停，不许在循环里整段 sleep 卡住。
            for (int waited = 0; waited < delay && !_closingByUser; waited += 200)
            {
                Thread.Sleep(Math.Min(200, delay - waited));
            }
        }

        ClearReconnecting();
        _reconnectLoopStarted = false;
        if (!_closingByUser)
        {
            Disconnected?.Invoke($"重连失败 {ReconnectPolicy.MaxAttempts}/{ReconnectPolicy.MaxAttempts}：{reason}");
        }
    }

    /// <summary>重连成功后重新武装音频：换一个新接收器（旧抖动缓冲里的残帧随实例一起丢弃）。</summary>
    private void ReArmAudio()
    {
        if (_lastAck != null) ArmAudio(_lastAck);
    }

    /// <summary>按握手回执武装音频接收器：首连、二次 Ack、重连三条路径统一走这里。</summary>
    private void ArmAudio(HelloAckMessage ack)
    {
        try { _audio?.Dispose(); } catch { /* 退出路径异常忽略 */ }
        _audio = null;

        _audio = new ClientAudioReceiver();
        _audio.SetPeerSupported((ack.Capabilities & AgentCapabilities.Audio) != 0);
        _audio.Start();
    }

    /// <summary>每秒一次会话诊断采样（连着时）：收包 fps / 字节每秒 / 在途视频帧 / 挤队与等 IDR 累计丢弃。</summary>
    private void SampleDiag()
    {
        try
        {
            long now = Environment.TickCount64;
            long frames = Interlocked.Exchange(ref _diagFrames, 0);
            long bytes = Interlocked.Exchange(ref _diagBytes, 0);
            long elapsed = _diagSampleTicks == 0 ? 1000 : now - _diagSampleTicks;
            _diagSampleTicks = now;
            if (elapsed < 200) return;

            double seconds = elapsed / 1000.0;
            int fps = (int)Math.Round(frames / seconds);
            long bytesPerSec = (long)Math.Round(bytes / seconds);
            // 挤队/等IDR 为会话累计快照（主统计行走 Take* Drain 的窗口值；此处只读不清零，两条口径互不干扰）。
            ClientDiag.Sample($"收包 fps={fps} 字节/s={bytesPerSec} 在途={BufferedVideoFrames} 挤队={Interlocked.Read(ref _droppedOldest)} 等IDR={Interlocked.Read(ref _droppedResync)}");
        }
        catch
        {
            // 采样失败绝不能反过来拖垮会话
        }
    }

    // ─────────────────────────── 发送 ───────────────────────────

    public void SendMouse(MouseEvent evt) => SendMouse(evt, echo: true);

    /// <summary>
    /// echo=false 时不带序号：鼠标移动量大（高回报率鼠标每秒上千个事件），
    /// 每个都让被控端回一条回执，等于把上行带宽和收包线程都塞满，
    /// 结果就是远端光标越拖越远。移动事件只发位置，不要回执。
    /// </summary>
    public void SendMouse(MouseEvent evt, bool echo)
    {
        var stamped = new MouseEvent
        {
            Action = evt.Action,
            Button = evt.Button,
            X = evt.X,
            Y = evt.Y,
            Delta = evt.Delta,
            Seq = echo ? unchecked((uint)Interlocked.Increment(ref _inputSeq)) : 0u,
            ClientTicksMs = Environment.TickCount64,
            Normalized = evt.Normalized,
        };
        bool sent = _conn?.TryWrite(MessageType.InputMouse, stamped.Serialize()) == true;
        if (sent && evt.Action is MouseAction.Down or MouseAction.Up)
        {
            _tracker.TrackMouse(evt.Button, evt.Action == MouseAction.Down);
        }
    }

    public void SendKey(KeyEvent evt)
    {
        var stamped = Stamp(evt);
        bool sent = _conn?.TryWrite(MessageType.InputKey, stamped.Serialize()) == true;
        if (sent) _tracker.TrackKey(evt.ScanCode, evt.Extended, evt.Down);
    }

    /// <summary>给输入事件配上序号和发送时刻，被控端注入后回执，用来自证"每一次都到了、且不慢"。</summary>
    public MouseEvent Stamp(MouseEvent evt) => new()
    {
        Action = evt.Action,
        Button = evt.Button,
        X = evt.X,
        Y = evt.Y,
        Delta = evt.Delta,
        Seq = unchecked((uint)Interlocked.Increment(ref _inputSeq)),
        ClientTicksMs = Environment.TickCount64,
        Normalized = evt.Normalized,
    };

    public KeyEvent Stamp(KeyEvent evt) => new()
    {
        Down = evt.Down,
        ScanCode = evt.ScanCode,
        Extended = evt.Extended,
        Seq = unchecked((uint)Interlocked.Increment(ref _inputSeq)),
        ClientTicksMs = Environment.TickCount64,
    };

    public void SendClipboard(string text) => _conn?.TryWrite(MessageType.Clipboard, ClipboardPayload.Serialize(text));

    public void RequestKeyframe() => _conn?.TryWrite(MessageType.RequestKeyframe, ReadOnlySpan<byte>.Empty);

    /// <summary>
    /// 丢掉本地已经排队的压缩包，并且只接下一个关键帧。
    /// 配合 VideoPipeline.RestartDecoder 用：画面掉队时丢积压，别让旧帧一直拖着画面。
    /// </summary>
    public void FlushVideoQueue()
    {
        lock (_videoLock)
        {
            while (_videoQueue.Count > 0)
            {
                ArrayPool<byte>.Shared.Return(_videoQueue.Dequeue().Buffer);
            }

            _videoNeedResync = true;
        }

        VideoResynced?.Invoke();
    }

    public void SelectMonitor(int index)
    {
        var writer = new SpanWriter(4);
        writer.I32(index);
        _conn?.TryWrite(MessageType.SelectMonitor, writer.Span);
    }

    /// <summary>请求被控端调整帧率/码率（自适应画质）。bitrateKbps 传 0 表示让被控端按分辨率自动算。</summary>
    public void SendQuality(int fps, int bitrateKbps, bool forceKeyframe = false, bool trueColor = false)
    {
        var message = new SetQualityMessage
        {
            Fps = (byte)Math.Clamp(fps, 5, 240),
            BitrateKbps = Math.Max(0, bitrateKbps),
            // forceKeyframe 是 bit0，真彩 4:4:4 是 bit1，必须叠在一起，谁都不能覆盖谁
            Flags = (byte)((forceKeyframe ? 1 : 0) | (trueColor ? 0b10 : 0)),
        };
        _conn?.TryWrite(MessageType.SetQuality, message.Serialize());
    }

    /// <summary>请求端侧缩放输出（虚拟分辨率）。0×0 表示回到原始分辨率。</summary>
    public void SendOutputSize(int width, int height)
    {
        var message = new SetOutputSizeMessage { Width = width, Height = height };
        _conn?.TryWrite(MessageType.SetOutputSize, message.Serialize());
    }

    /// <summary>问一次被控端当前显示器与分辨率（点开虚拟屏下拉时用，不做常驻轮询）。</summary>
    public void QueryDisplay()
    {
        _conn?.TryWrite(MessageType.QueryDisplay, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>
    /// 改被控端真实分辨率（0×0 = 还原成连接前的模式）。
    /// follow 只表示"控制端选的是哪一档"（0 跟随被控端 / 1 跟随当前显示屏 / 2 其他分辨率），
    /// 供被控端把两条跟随路径的判定分开记日志。
    /// </summary>
    public void SendDisplayMode(int width, int height, byte follow = 0, bool forceVirtual = false, int fps = 0)
    {
        var message = new DisplayModeMessage
        {
            Width = width,
            Height = height,
            Follow = follow,
            // 面板 Hz 做不到的帧率：要求被控端按同一分辨率 + 所选帧率建虚拟屏，而不是压回面板 Hz
            ForceVirtual = (byte)(forceVirtual ? 1 : 0),
            Fps = (byte)Math.Clamp(fps, 0, 240),
        };
        _conn?.TryWrite(MessageType.SetDisplayMode, message.Serialize());
    }

    public void SendControl(ControlAction action, int value = 0)
    {
        if (action is ControlAction.MuteOn or ControlAction.MuteOff)
        {
            Log.Info(action == ControlAction.MuteOn
                ? "音频：已请求被控端本机静音（控制端照常播放）"
                : "音频：已请求被控端本机取消静音");
        }

        var message = new ControlMessage { Action = action, Value = value };
        _conn?.TryWrite(MessageType.Control, message.Serialize());
    }

    public void SendGamepad(GamepadState state)
    {
        _conn?.TryWrite(MessageType.Gamepad, state.Serialize());
    }

    public void SendFilePayload(byte[] payload)
    {
        if (payload.Length == 0) return;
        _conn?.TryWrite(MessageType.FileXfer, payload);
    }

    /// <summary>当前下行码率（kbps）。</summary>
    public int SampleBitrateKbps()
    {
        var conn = _conn;
        if (conn == null) return 0;

        long now = Environment.TickCount64;
        long bytes = conn.BytesReceived;
        long elapsed = now - _lastBytesTimestamp;
        // 界面上这个数每秒被问好几次（状态栏定时器 + 被控端 Stats + 各种回调），
        // 原来"不足 500ms 就返回 0"，于是叠加层上一半时间是 0.0 Kbps——这也是用户说的"显示不对"。
        // 现在只有累计够 900ms 才更新一次读数，中间一律沿用上一次的值。
        if (elapsed < 900) return _lastKbps;

        int kbps = (int)((bytes - _lastBytes) * 8 / 1000.0 / (elapsed / 1000.0));
        _lastBytes = bytes;
        _lastBytesTimestamp = now;
        _lastKbps = kbps;
        return kbps;
    }

    private int _lastKbps;

    /// <summary>
    /// panic-release：关连接之前，把本端还按着的键、鼠标三键全部补一条 up 出去。
    /// 顺序硬规则：必须在 <see cref="Cleanup"/> / 关 socket 之前调用——
    /// 先关连接等于把释放消息扔进已关闭的管道，远端就会留粘键 / 粘鼠标。
    /// 键盘快照取走后只补一次；鼠标三键全量补 up（X/Y=-1 不动光标），被控端对冗余 up 幂等。
    /// </summary>
    public void PanicReleaseInputs()
    {
        var conn = _conn;
        if (conn == null) return;

        foreach (var (scan, ext) in _tracker.DrainKeys())
        {
            try
            {
                conn.TryWrite(MessageType.InputKey,
                    Stamp(new KeyEvent { Down = false, ScanCode = scan, Extended = ext }).Serialize());
            }
            catch { /* 释放路径：连接可能正在断，忽略 */ }
        }

        foreach (var button in new[] { MouseButton.Left, MouseButton.Right, MouseButton.Middle })
        {
            try
            {
                conn.TryWrite(MessageType.InputMouse, new MouseEvent
                {
                    Action = MouseAction.Up,
                    Button = button,
                    X = -1,
                    Y = -1,
                }.Serialize());
            }
            catch { /* 释放路径：连接可能正在断，忽略 */ }
        }

        _tracker.DrainMouse();
    }

    private void Cleanup()
    {
        SessionPanicRegistry.Remove(this);
        _running = false;

        // 旧视频队列里压着的残帧还回池，重连后从关键帧重新接，不许把旧帧画到新画面上。
        lock (_videoLock)
        {
            while (_videoQueue.Count > 0)
            {
                ArrayPool<byte>.Shared.Return(_videoQueue.Dequeue().Buffer);
            }
        }

        try { _audio?.Dispose(); } catch { /* 忽略退出路径异常 */ }
        _audio = null;

        try { _conn?.Dispose(); } catch { /* 忽略 */ }
        _conn = null;

        try { _client?.Close(); } catch { /* 忽略 */ }
        _client = null;

        // 等旧线程退出，避免重连后起两条 recv/video/ping。
        try { _recvThread?.Join(500); } catch { /* 忽略 */ }
        try { _videoThread?.Join(500); } catch { /* 忽略 */ }
        try { _pingThread?.Join(500); } catch { /* 忽略 */ }
        _recvThread = null;
        _videoThread = null;
        _pingThread = null;
    }

    public void Dispose()
    {
        // 用户主动断开：任何后续掉线都不再触发自动重连。
        _closingByUser = true;

        // 先把还按着的输入补 up 出去，再发 Bye、最后才拆连接。
        try { PanicReleaseInputs(); } catch { /* 忽略 */ }

        try
        {
            _conn?.TryWrite(MessageType.Bye, ReadOnlySpan<byte>.Empty);
        }
        catch
        {
            // 忽略
        }

        Cleanup();
        ClearReconnecting();
    }
}
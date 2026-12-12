using System.Buffers;
using System.Diagnostics;
using System.Net.Sockets;
using LanRemote.Shared;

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
    private volatile bool _running;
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
    private long _resyncUntilTicks;          // 等关键帧的截止时刻：到点就不再卡着，宁可先出花屏也别停
    private long _lastKeyframeRequest;       // 关键帧请求节流，被控端不要再为一次请求重启编码器
    private long _droppedResync;             // 等关键帧期间丢掉的帧
    private long _droppedOldest;             // 队列满时挤掉的最老帧
    // 队列上限 = 最多能压多少帧的延迟。8 帧在 60fps 下就是 133ms 的"排队债"，
    // 一旦解码端稍微跟不上，用户看到的就是"半天不动、然后一口气跳过去"。
    // 实测：队列放到 10 帧之后，60fps 下延迟会稳定挂在 330~800ms 下不来（帧数好看、手感很慢），
    // 因为队列里垫着的旧帧永远不会被消费掉。压到 3 帧（≈50ms）+ 迟到帧直接丢（见 EnqueueVideo），
    // 画面才能一直贴着"最新"走。
    private const int MaxQueuedVideo = 3;

    /// <summary>一帧允许"迟到"多久还值得解：超过就扔掉，画面只保证最新。局域网正常是 15~40ms。</summary>
    private const int MaxFrameAgeMs = 150;

    /// <summary>取出并清零"迟到帧被丢"计数（统计行用）。</summary>
    public long TakeDroppedLate() => Interlocked.Exchange(ref _droppedLate, 0);
    private long _droppedLate;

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

    /// <summary>被控端回报的当前显示器与分辨率（QueryDisplay 的回答）。</summary>
    public event Action<DisplayInfoMessage>? DisplayInfoReceived;

    /// <summary>文件传输消息（原始负载），交给 FileClient 解析。</summary>
    public event Action<byte[]>? FileXferReceived;

    public SpanAction? VideoHandler { get; set; }

    public bool IsConnected => _running && _conn != null;

    public long LatencyMs => Interlocked.Read(ref _latencyMs);

    public string HostName { get; private set; } = string.Empty;

    public bool Connect(string host, int port, string token, int monitorIndex, int maxFps, bool clipboardSync, bool requestEncryption)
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

            if (!client.ConnectAsync(host, port).Wait(5000))
            {
                client.Dispose();
                Disconnected?.Invoke("连接超时：目标地址无响应");
                return false;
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
                    Disconnected?.Invoke("握手失败：未收到挑战包（对方可能不是本软件）");
                    return false;
                }

                var challenge = ChallengeMessage.Parse(buffer.Span);
                sessionKey = Auth.DeriveKey(NormalizeToken(token), challenge.Salt);
                var response = Auth.ComputeResponse(sessionKey, challenge.Nonce);

                var hello = new HelloMessage
                {
                    Version = ProtocolInfo.Version,
                    MonitorIndex = (byte)monitorIndex,
                    PreferredCodec = VideoCodec.H264,
                    MaxFps = (byte)Math.Clamp(maxFps, 5, 240),
                    Flags = (byte)(clipboardSync ? 1 : 0),
                    Response = response,
                    ClientTicksMs = Environment.TickCount64,
                    AppVersion = VersionStamp.Version,
                };

                if (!raw.TryWrite(MessageType.Hello, hello.Serialize()))
                {
                    client.Dispose();
                    Disconnected?.Invoke("握手失败：发送认证包中断");
                    return false;
                }

                if (!raw.TryRead(buffer) || buffer.Type != MessageType.HelloAck)
                {
                    client.Dispose();
                    Disconnected?.Invoke("握手失败：等待认证结果超时");
                    return false;
                }

                ack = HelloAckMessage.Parse(buffer.Span);
                if (ack.Status != HelloStatus.Ok)
                {
                    client.Dispose();
                    Disconnected?.Invoke(ack.Message.Length > 0 ? ack.Message : $"被控端拒绝连接（{ack.Status}）");
                    return false;
                }
            }

            _client = client;
            _conn = new FramedConnection(stream, ack.Encrypted && requestEncryption ? sessionKey : null);
            client.ReceiveTimeout = 20_000;
            _running = true;
            SessionPanicRegistry.Add(this);
            HostName = ack.HostName;

            Interlocked.Exchange(ref _latencyMs, -1);
            _lastBytes = 0;
            _lastBytesTimestamp = Environment.TickCount64;

            HandshakeCompleted?.Invoke(ack);

            _recvThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "recv" };
            _recvThread.Start();

            _videoThread = new Thread(VideoPump) { IsBackground = true, Name = "video-pump" };
            _videoThread.Start();

            _pingThread = new Thread(PingLoop) { IsBackground = true, Name = "ping" };
            _pingThread.Start();

            return true;
        }
        catch (Exception ex)
        {
            Cleanup();
            Disconnected?.Invoke($"连接失败：{ex.Message}");
            return false;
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

            // 迟到帧直接扔：码流里带着被控端的采集时刻（pts），一眼就能看出这帧"老了多久"。
            // 队列没满、但帧已经积压了 150ms 以上时，继续解它只会把延迟越攒越多——
            // 实测这就是"明明 60 帧、画面却慢半拍"的元凶：帧数照跑 60，延迟固定挂在 300~800ms。
            // 只有关键帧不能扔（扔了解不出来），其余迟到帧一律丢掉，画面永远只画最新的。
            if (!keyframe && payload.Length >= VideoPayload.H264HeaderSize)
            {
                uint pts = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(2));
                if (pts != 0)
                {
                    int age = unchecked((int)((uint)now - pts));
                    if (age > MaxFrameAgeMs)
                    {
                        Interlocked.Increment(ref _droppedLate);
                        return;
                    }
                }
            }

            // 掉队之后等一个关键帧才能接上，否则解出来全是花屏。
            // 但"等"必须有上限：被控端 GOP 是 1 秒，正常情况下 1 秒内必有 IDR；
            // 超过 600ms 还没等到就说明那一路不靠谱（编码器假的活着 / 请求没被受理），
            // 这时继续丢帧只会把画面停死，不如先把帧送下去，让播放器自己扛过去。
            if (_videoNeedResync)
            {
                if (keyframe) _videoNeedResync = false;
                else if (now >= _resyncUntilTicks) _videoNeedResync = false;
                else
                {
                    Interlocked.Increment(ref _droppedResync);
                    return;
                }
            }

            if (_videoQueue.Count >= MaxQueuedVideo)
            {
                // 只丢最老的帧，保住"最新画面"这件事。
                // 原来这里是整队清空 + _videoNeedResync = true + 请求关键帧：
                // 被控端的 RequestKeyframe 会重启 ffmpeg 编码器（0.8 秒冻结 + 码控重新爬坡），
                // 控制端这边又在死等 IDR，两个加起来就是"一分钟一轮、掉到个位数帧率再慢慢爬"。
                while (_videoQueue.Count >= MaxQueuedVideo)
                {
                    ArrayPool<byte>.Shared.Return(_videoQueue.Dequeue().Buffer);
                    Interlocked.Increment(ref _droppedOldest);
                }
                requestKeyframe = true;
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(payload.Length);
            payload.CopyTo(rented);
            _videoQueue.Enqueue((rented, payload.Length));
            Monitor.Pulse(_videoLock);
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
                Disconnected?.Invoke($"协议错误：{ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                // 解密/底层在关闭过程中可能抛（实测出现过 BCrypt 在 socket 已关时抛异常），
                // 读线程不能因为这个把整个控制端带崩，按断线处理。
                if (_running) Disconnected?.Invoke($"读取中断：{ex.Message}");
                break;
            }

            if (!ok) break;

            Interlocked.Exchange(ref _lastServerTicks, Environment.TickCount64);

            switch (buffer.Type)
            {
                case MessageType.Video:
                    EnqueueVideo(buffer.Span);
                    break;

                case MessageType.HelloAck:
                    HandshakeCompleted?.Invoke(HelloAckMessage.Parse(buffer.Span));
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
                    _running = false;
                    Disconnected?.Invoke("被控端已断开连接");
                    return;
            }
        }

        if (_running)
        {
            _running = false;
            Disconnected?.Invoke("连接已断开");
        }
    }

    private void PingLoop()
    {
        while (_running)
        {
            Thread.Sleep(1000);
            if (!_running) break;

            var writer = new SpanWriter(8);
            writer.I64(Environment.TickCount64);
            _conn?.TryWrite(MessageType.Ping, writer.Span);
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
            _resyncUntilTicks = Environment.TickCount64 + 600;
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
    public void SendDisplayMode(int width, int height, byte follow = 0)
    {
        var message = new DisplayModeMessage { Width = width, Height = height, Follow = follow };
        _conn?.TryWrite(MessageType.SetDisplayMode, message.Serialize());
    }

    public void SendControl(ControlAction action, int value = 0)
    {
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
        try { _conn?.Dispose(); } catch { /* 忽略 */ }
        _conn = null;

        try { _client?.Close(); } catch { /* 忽略 */ }
        _client = null;
    }

    public void Dispose()
    {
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
        _recvThread?.Join(500);
        _pingThread?.Join(500);
        _videoThread?.Join(500);
    }
}
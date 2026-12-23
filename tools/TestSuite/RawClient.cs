using System.Net.Sockets;
using LanRemote.Shared;

namespace LanRemote.TestSuite;

/// <summary>握手被拒绝时抛出，带上被控端给的原因。</summary>
public sealed class RefusedException : Exception
{
    public RefusedException(string message) : base(message) { }
}

/// <summary>
/// 测试用的最小协议客户端：不做解码、不渲染，只统计视频包、解析 SPS、
/// 收发控制与文件消息。刻意不复用 LanRemote.Client 的代码，避免“同一个 bug 互相掩盖”。
/// </summary>
public sealed class RawClient : IDisposable
{
    private TcpClient? _tcp;
    private FramedConnection? _conn;
    private Thread? _reader;
    private Thread? _pinger;
    private volatile bool _running;
    private readonly MessageBuffer _buffer = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<MessageType, int> _tally = new();

    /// <summary>收到的各类消息计数，排障用。</summary>
    public IReadOnlyDictionary<MessageType, int> Tally => _tally;

    private long _videoCount;
    private long _keyCount;
    private long _bytes;
    private long _videoBytes;
    private long _audioFrames;
    private long _audioSamples;
    private long _audioSumSqMicro;

    public HelloAckMessage Ack { get; private set; } = new();
    public bool Connected => _running && _conn != null;
    public long LatencyMs { get; private set; } = -1;
    public long VideoMessages => Interlocked.Read(ref _videoCount);
    public long KeyFrames => Interlocked.Read(ref _keyCount);
    public long BytesReceived => Interlocked.Read(ref _bytes);

    /// <summary>只算视频消息的字节数（不含音频/控制），用来给"码率"一个干净口径。</summary>
    public long VideoBytes => Interlocked.Read(ref _videoBytes);

    /// <summary>
    /// 每个访问单元（关键帧与非关键帧都算）的旁路订阅：解码探针挂在这里，
    /// 与"帧数/关键帧"统计互不影响。参数是该包去掉 6 字节视频头之后的裸 Annex-B 码流。
    /// </summary>
    public Action<byte[]>? AuSink;

    /// <summary>收到并解码成功的音频帧数（含被控端本机静音期间）。</summary>
    public long AudioFrames => Interlocked.Read(ref _audioFrames);

    /// <summary>累计音频采样点数（左右声道各算一个）。</summary>
    public long AudioSamples => Interlocked.Read(ref _audioSamples);

    /// <summary>累计平方和（放大 1e6 存整数），配合 AudioSamples 算 RMS。</summary>
    public double AudioRms
    {
        get
        {
            long n = Interlocked.Read(ref _audioSamples);
            return n == 0 ? 0 : Math.Sqrt(Interlocked.Read(ref _audioSumSqMicro) / 1e6 / n);
        }
    }

    public void ResetAudioCounters()
    {
        Interlocked.Exchange(ref _audioFrames, 0);
        Interlocked.Exchange(ref _audioSamples, 0);
        Interlocked.Exchange(ref _audioSumSqMicro, 0);
    }

    /// <summary>最近一个关键帧的裸 NAL 数据（去掉 6 字节包头），用来解析 SPS。</summary>
    public byte[] LastKeyFrame { get; private set; } = Array.Empty<byte>();

    public event Action<ControlAckMessage>? ControlAck;
    public event Action<byte[]>? FileRaw;
    public event Action? HelloUpdated;
    public event Action<string>? Disconnected;

    public void Connect(string host, int port, string token, int fps = 60, int monitor = 0, int timeoutMs = 6000)
    {
        var tcp = new TcpClient
        {
            NoDelay = true,
            ReceiveBufferSize = 1 << 20,
            SendBufferSize = 1 << 20,
        };

        if (!tcp.ConnectAsync(host, port).Wait(timeoutMs))
        {
            tcp.Dispose();
            throw new TimeoutException($"连接 {host}:{port} 超时");
        }

        try
        {
            var stream = tcp.GetStream();
            byte[] key;
            HelloAckMessage ack;

            using (var raw = new FramedConnection(stream, null, leaveOpen: true))
            {
                var buffer = new MessageBuffer();
                if (!raw.TryRead(buffer)) throw new IOException("被控端未发送挑战包");
                if (buffer.Type != MessageType.Challenge)
                {
                    throw new IOException($"期望 Challenge，收到 {buffer.Type}");
                }

                var challenge = ChallengeMessage.Parse(buffer.Span);
                key = Auth.DeriveKey(Auth.Normalize(token), challenge.Salt);

                var hello = new HelloMessage
                {
                    Version = ProtocolInfo.Version,
                    MonitorIndex = (byte)monitor,
                    PreferredCodec = VideoCodec.H264,
                    MaxFps = (byte)Math.Clamp(fps, 5, 240),
                    Flags = 1,
                    Response = Auth.ComputeResponse(key, challenge.Nonce),
                    ClientTicksMs = Environment.TickCount64,
                };

                if (!raw.TryWrite(MessageType.Hello, hello.Serialize()))
                {
                    throw new IOException("发送 Hello 失败");
                }

                if (!raw.TryRead(buffer) || buffer.Type != MessageType.HelloAck)
                {
                    throw new IOException("等待 HelloAck 超时");
                }

                ack = HelloAckMessage.Parse(buffer.Span);
            }

            if (ack.Status != HelloStatus.Ok)
            {
                throw new RefusedException(string.IsNullOrEmpty(ack.Message) ? ack.Status.ToString() : ack.Message);
            }

            _tcp = tcp;
            _conn = new FramedConnection(stream, ack.Encrypted ? key : null);
            Ack = ack;
            _running = true;

            _reader = new Thread(ReadLoop) { IsBackground = true, Name = "test-recv" };
            _reader.Start();

            // 被控端 15s 收不到任何消息就会判定链路失效，测试客户端也必须像真客户端一样按时发心跳
            _pinger = new Thread(PingLoop) { IsBackground = true, Name = "test-ping" };
            _pinger.Start();
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private void ReadLoop()
    {
        var conn = _conn;
        if (conn == null) return;

        while (_running)
        {
            bool ok;
            try
            {
                ok = conn.TryRead(_buffer);
            }
            catch (ProtocolException ex)
            {
                Disconnected?.Invoke($"协议错误：{ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                if (_running) Disconnected?.Invoke($"读取中断：{ex.Message}");
                break;
            }

            if (!ok) break;

            _tally.AddOrUpdate(_buffer.Type, 1, (_, v) => v + 1);
            Interlocked.Add(ref _bytes, _buffer.Length);

            switch (_buffer.Type)
            {
                case MessageType.Video:
                    OnVideo(_buffer.Span);
                    break;

                case MessageType.Pong:
                    {
                        var r = new SpanReader(_buffer.Span);
                        long sent = (long)r.U64();
                        LatencyMs = Math.Max(0, Environment.TickCount64 - sent);
                        break;
                    }

                case MessageType.ControlAck:
                    try
                    {
                        ControlAck?.Invoke(ControlAckMessage.Parse(_buffer.Span));
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[WRN] ControlAck 解析失败（len={_buffer.Length}，已忽略本包）：{ex.Message}");
                    }
                    break;

                case MessageType.InputEcho:
                    {
                        var er = new SpanReader(_buffer.Span);
                        if (er.Remaining >= 12)
                        {
                            er.U32();
                            long ticks = er.I64();
                            int lat = unchecked((int)(Environment.TickCount64 - ticks));
                            if (lat >= 0 && lat < 10_000)
                            {
                                lock (_inputLock)
                                {
                                    InputLatencies.Add(lat);
                                    if (InputLatencies.Count > 5000) InputLatencies.RemoveAt(0);
                                }

                                Interlocked.Increment(ref _inputEchoCount);
                            }
                        }
                    }

                    break;

                case MessageType.FileXfer:
                    FileRaw?.Invoke(_buffer.Span.ToArray());
                    break;

                case MessageType.AudioFrame:
                    {
                        if (!AudioFramePacket.TryDecode(_buffer.Span, out _, out _, out ReadOnlySpan<byte> pcm)) break;
                        Interlocked.Increment(ref _audioFrames);

                        double sum = 0;
                        int count = pcm.Length / 2;
                        for (int i = 0; i < count; i++)
                        {
                            short s = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
                            double v = s / 32768.0;
                            sum += v * v;
                        }

                        Interlocked.Add(ref _audioSamples, count);
                        Interlocked.Add(ref _audioSumSqMicro, (long)(sum * 1e6));
                    }

                    break;

                case MessageType.HelloAck:
                    if (_buffer.Span.Length < 12)
                    {
                        Console.WriteLine($"[WARN] 收到异常短 HelloAck：{_buffer.Span.Length} 字节 {Convert.ToHexString(_buffer.Span)}");
                        break;
                    }
                    Ack = HelloAckMessage.Parse(_buffer.Span);
                    HelloUpdated?.Invoke();
                    break;

                case MessageType.Bye:
                    _running = false;
                    return;
            }
        }

        _running = false;
        Disconnected?.Invoke("连接已关闭");
    }

    private void PingLoop()
    {
        while (_running)
        {
            SendPing();
            Thread.Sleep(1000);
        }
    }

    private void OnVideo(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 6) return;

        Interlocked.Increment(ref _videoCount);
        Interlocked.Add(ref _videoBytes, payload.Length);

        // 解码探针：每个 AU 都要喂（非关键帧也喂），所以挂在关键帧判断之前
        if (AuSink is { } sink) sink(payload[6..].ToArray());

        // pts(3..6) 是被控端按控制端时间轴打的采集时刻，直接相减就是端到端画面延迟
        uint pts = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(2, 4));
        if (pts != 0)
        {
            int lat = unchecked((int)((uint)Environment.TickCount64 - pts));
            if (lat >= 0 && lat < 10_000)
            {
                LastVideoLatencyMs = lat;
                if (lat > MaxVideoLatencyMs) MaxVideoLatencyMs = lat;
            }
        }

        // 协议头 codec 字节历史上恒写 H264（HEVC 也带 H264 字节），工装按两种编码都认关键帧。
        bool keyframe = (payload[0] == (byte)VideoCodec.H264 || payload[0] == (byte)VideoCodec.H265)
            && (payload[1] & 1) != 0;
        if (!keyframe) return;

        Interlocked.Increment(ref _keyCount);
        var nal = payload[6..];
        LastKeyFrame = nal.Length > 16384 ? nal[..16384].ToArray() : nal.ToArray();
    }

    // ── 发送 ──

    public void SendPing()
    {
        var w = new SpanWriter(8);
        w.I64(Environment.TickCount64);
        _conn?.TryWrite(MessageType.Ping, w.Span);
    }

    public void SendQuality(int fps, int bitrateKbps = 0, bool keyframe = true)
    {
        var message = new SetQualityMessage
        {
            Fps = (byte)Math.Clamp(fps, 5, 240),
            BitrateKbps = Math.Max(0, bitrateKbps),
            Flags = (byte)(keyframe ? 1 : 0),
        };
        _conn?.TryWrite(MessageType.SetQuality, message.Serialize());
    }

    public void SendOutputSize(int width, int height)
    {
        var message = new SetOutputSizeMessage { Width = width, Height = height };
        _conn?.TryWrite(MessageType.SetOutputSize, message.Serialize());
    }

    /// <summary>真改显示模式（和界面里"其他分辨率…"同一条指令）。0,0 + follow=0 表示回到物理原生。</summary>
    public void SendDisplayMode(int width, int height, byte follow = 0, bool forceVirtual = false, int fps = 0)
    {
        var message = new DisplayModeMessage
        {
            Width = width,
            Height = height,
            Follow = follow,
            // 面板 Hz 做不到的帧率：要求被控端按「同一分辨率 + 所选帧率」开虚拟屏（与控制端同一口径）
            ForceVirtual = (byte)(forceVirtual ? 1 : 0),
            Fps = (byte)Math.Clamp(fps, 0, 240),
        };
        _conn?.TryWrite(MessageType.SetDisplayMode, message.Serialize());
    }

    public void SendControl(ControlAction action) => SendControl(action, 0);

    public void SendControl(ControlAction action, int value)
    {
        _conn?.TryWrite(MessageType.Control, new ControlMessage { Action = action, Value = value }.Serialize());
    }

    public void SendGamepad(GamepadState state)
    {
        _conn?.TryWrite(MessageType.Gamepad, state.Serialize());
    }

    public void SendFile(byte[] payload)
    {
        _conn?.TryWrite(MessageType.FileXfer, payload);
    }

    public void SendMouse(MouseEvent evt)
    {
        _conn?.TryWrite(MessageType.InputMouse, new MouseEvent
        {
            Action = evt.Action,
            Button = evt.Button,
            X = evt.X,
            Y = evt.Y,
            Delta = evt.Delta,
            Seq = unchecked((uint)Interlocked.Increment(ref _inputSeq)),
            ClientTicksMs = Environment.TickCount64,
        }.Serialize());
    }

    public void SendKey(KeyEvent evt)
    {
        _conn?.TryWrite(MessageType.InputKey, new KeyEvent
        {
            Down = evt.Down,
            ScanCode = evt.ScanCode,
            Extended = evt.Extended,
            Seq = unchecked((uint)Interlocked.Increment(ref _inputSeq)),
            ClientTicksMs = Environment.TickCount64,
        }.Serialize());
    }

    private int _inputSeq;

    /// <summary>已回执的输入事件数（被控端注入完成才算）。</summary>
    public int InputEchoCount => Volatile.Read(ref _inputEchoCount);

    private int _inputEchoCount;

    /// <summary>输入事件"发出 → 被控端注入完成"的往返耗时样本（毫秒）。</summary>
    public List<int> InputLatencies { get; } = new();

    private readonly object _inputLock = new();

    /// <summary>取走并清空当前的延迟样本。</summary>
    public List<int> TakeInputLatencies()
    {
        lock (_inputLock)
        {
            var copy = new List<int>(InputLatencies);
            InputLatencies.Clear();
            return copy;
        }
    }

    /// <summary>最近一帧的端到端延迟（采集→到达，毫秒）；被控端未打时间戳时为 -1。</summary>
    public int LastVideoLatencyMs { get; private set; } = -1;

    /// <summary>本轮统计到的最大画面延迟（毫秒）。</summary>
    public int MaxVideoLatencyMs { get; private set; } = -1;

    public void RequestKeyframe() => _conn?.TryWrite(MessageType.RequestKeyframe, ReadOnlySpan<byte>.Empty);

    public void SelectMonitor(int index)
    {
        var w = new SpanWriter(4);
        w.I32(index);
        _conn?.TryWrite(MessageType.SelectMonitor, w.Span);
    }

    public void SayGoodbye() => _conn?.TryWrite(MessageType.Bye, ReadOnlySpan<byte>.Empty);

    /// <summary>测量一段时间内收到的视频包数，换算成 fps。</summary>
    public double MeasureFps(double seconds)
    {
        long start = VideoMessages;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Thread.Sleep((int)(seconds * 1000));
        long delta = VideoMessages - start;
        sw.Stop();
        return delta / sw.Elapsed.TotalSeconds;
    }

    public void ResetCounters()
    {
        Interlocked.Exchange(ref _videoCount, 0);
        Interlocked.Exchange(ref _keyCount, 0);
        Interlocked.Exchange(ref _videoBytes, 0);
        LastKeyFrame = Array.Empty<byte>();
    }

    public void Dispose()
    {
        _running = false;
        try { _conn?.Dispose(); } catch { /* 忽略 */ }
        _conn = null;
        try { _tcp?.Close(); } catch { /* 忽略 */ }
        _tcp = null;
        try { _reader?.Join(400); } catch { /* 忽略 */ }
        try { _pinger?.Join(400); } catch { /* 忽略 */ }
    }
}
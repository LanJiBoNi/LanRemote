using System.Text;

namespace LanRemote.Shared;

/// <summary>单台显示器的几何信息。</summary>
public sealed class MonitorInfo
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Primary { get; init; }
    public string Name { get; init; } = string.Empty;

    public override string ToString()
    {
        return $"{Name} {Width}x{Height}{(Primary ? " (主)" : string.Empty)} @({X},{Y})";
    }

    public void Write(SpanWriter w)
    {
        w.I32(X);
        w.I32(Y);
        w.U16((ushort)Width);
        w.U16((ushort)Height);
        w.U8((byte)(Primary ? 1 : 0));
        w.Str(Name);
    }

    public static MonitorInfo Read(ref SpanReader r)
    {
        return new MonitorInfo
        {
            X = r.I32(),
            Y = r.I32(),
            Width = r.U16(),
            Height = r.U16(),
            Primary = r.U8() != 0,
            Name = r.Str(),
        };
    }
}

/// <summary>被控端 → 控制端：握手挑战。</summary>
public sealed class ChallengeMessage
{
    public byte[] Nonce { get; init; } = new byte[ProtocolInfo.ChallengeSize];
    public byte[] Salt { get; init; } = new byte[ProtocolInfo.ChallengeSize];

    public byte[] Serialize()
    {
        var w = new SpanWriter(40);
        w.Bytes(Nonce);
        w.Bytes(Salt);
        return w.ToArray();
    }

    public static ChallengeMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        return new ChallengeMessage
        {
            Nonce = r.Bytes(ProtocolInfo.ChallengeSize).ToArray(),
            Salt = r.Bytes(ProtocolInfo.ChallengeSize).ToArray(),
        };
    }
}

/// <summary>控制端 → 被控端：认证响应与会话参数。</summary>
public sealed class HelloMessage
{
    public ushort Version { get; set; } = ProtocolInfo.Version;
    public byte MonitorIndex { get; set; }
    public VideoCodec PreferredCodec { get; set; } = VideoCodec.H264;
    public byte MaxFps { get; set; } = 60;
    public byte Flags { get; set; } = 1; // bit0: 启用剪贴板同步
    public byte[] Response { get; set; } = new byte[ProtocolInfo.ResponseSize];

    /// <summary>控制端本地毫秒时钟（Environment.TickCount64）。被控端据此换算成同一条时间轴，
    /// 给每帧打上"采集时刻"，控制端就能算出真实的端到端画面延迟。旧版本为 0。</summary>
    public long ClientTicksMs { get; set; }

    /// <summary>控制端自己的版本号（见 <see cref="VersionStamp"/>）。发送方负责填；
    /// 老控制端发来的包里没有这一段，解析出来就是空串。</summary>
    public string AppVersion { get; set; } = string.Empty;

    public byte[] Serialize()
    {
        var w = new SpanWriter(56);
        w.U16(Version);
        w.U8(MonitorIndex);
        w.U8((byte)PreferredCodec);
        w.U8(MaxFps);
        w.U8(Flags);
        w.Bytes(Response);
        if (ClientTicksMs > 0) w.I64(ClientTicksMs);
        w.Str(AppVersion ?? string.Empty);
        return w.ToArray();
    }

    public static HelloMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        var hello = new HelloMessage
        {
            Version = r.U16(),
            MonitorIndex = r.U8(),
            PreferredCodec = (VideoCodec)r.U8(),
            MaxFps = r.U8(),
            Flags = r.U8(),
            Response = r.Bytes(ProtocolInfo.ResponseSize).ToArray(),
        };
        if (r.Remaining >= 8) hello.ClientTicksMs = r.I64();
        if (r.Remaining >= 2) hello.AppVersion = r.Str();
        return hello;
    }
}

public enum HelloStatus : byte
{
    Ok = 0,
    BadToken = 1,
    Busy = 2,
    VersionMismatch = 3,
    NoMonitor = 4,
}

/// <summary>被控端 → 控制端：握手结果与屏幕信息。</summary>
public sealed class HelloAckMessage
{
    public HelloStatus Status { get; set; }

    /// <summary>后续消息是否加密（调试模式可为 false）。</summary>
    public bool Encrypted { get; set; } = true;

    public string HostName { get; set; } = string.Empty;
    public VideoCodec Codec { get; set; }
    public int ActiveMonitor { get; set; }
    public int Fps { get; set; }
    public List<MonitorInfo> Monitors { get; set; } = new();
    public string Message { get; set; } = string.Empty;

    /// <summary>被控端支持的能力位（旧版本没有这一字段，解析时缺省为 0）。</summary>
    public AgentCapabilities Capabilities { get; set; }

    /// <summary>
    /// 被控端的稳定设备 id（旧版本没有，解析时为空）。
    /// 控制端用它把"这台电脑"和最近连接记录对齐，IP 变了也认得出来。
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// 被控端 exe 的生成时间（UTC ticks）。控制端拿自己那份更新包的时间跟它比，
    /// 手上有更新的包就自动推过去，不需要用户点任何按钮。旧版本没有这个字段，为 0。
    /// </summary>
    public long BuildTicksUtc { get; set; }

    /// <summary>被控端自己的版本号（见 <see cref="VersionStamp"/>）。旧版本没有这个字段，解析时为空。</summary>
    public string AppVersion { get; set; } = string.Empty;

    /// <summary>
    /// 被控端手边那份"控制端程序"的绝对路径（两端是同一个 exe，只是角色不同）。
    /// 控制端发现自己更旧时，就从这条路径把自己那份新包拉下来。没有就是空串。
    /// </summary>
    public string ClientPackagePath { get; set; } = string.Empty;

    /// <summary>上面那份包的大小，0 表示没有。</summary>
    public long ClientPackageSize { get; set; }

    /// <summary>
    /// 被控端当前系统缩放（100/125/150/175/200…）。控制端的"缩放"下拉框靠它显示真实档位，
    /// 而不是一上来就假装是 100%。旧版本没有这个字段，解析时为 0。
    /// </summary>
    public int ScalePercent { get; set; }

    public byte[] Serialize()
    {
        var w = new SpanWriter(160);
        w.U8((byte)Status);
        w.U8((byte)(Encrypted ? 1 : 0));
        w.Str(HostName);
        w.U8((byte)Codec);
        w.U8((byte)ActiveMonitor);
        w.U8((byte)Math.Clamp(Fps, 1, 240));
        w.U8((byte)Monitors.Count);
        foreach (var m in Monitors) m.Write(w);
        w.Str(Message);
        w.U16((ushort)Capabilities);
        w.Str(DeviceId ?? string.Empty);
        w.I64(BuildTicksUtc);
        w.Str(AppVersion ?? string.Empty);
        w.Str(ClientPackagePath ?? string.Empty);
        w.I64(ClientPackageSize);
        w.U16((ushort)Math.Clamp(ScalePercent, 0, 600));
        return w.ToArray();
    }

    public static HelloAckMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        var ack = new HelloAckMessage
        {
            Status = (HelloStatus)r.U8(),
            Encrypted = r.U8() != 0,
            HostName = r.Str(),
            Codec = (VideoCodec)r.U8(),
            ActiveMonitor = r.U8(),
            Fps = r.U8(),
        };
        int count = r.U8();
        for (int i = 0; i < count; i++) ack.Monitors.Add(MonitorInfo.Read(ref r));
        ack.Message = r.Str();
        if (r.Remaining >= 2) ack.Capabilities = (AgentCapabilities)r.U16();
        if (r.Remaining >= 2) ack.DeviceId = r.Str();
        if (r.Remaining >= 8) ack.BuildTicksUtc = r.I64();
        if (r.Remaining >= 2) ack.AppVersion = r.Str();
        if (r.Remaining >= 2) ack.ClientPackagePath = r.Str();
        if (r.Remaining >= 8) ack.ClientPackageSize = r.I64();
        if (r.Remaining >= 2) ack.ScalePercent = r.U16();
        return ack;
    }
}

/// <summary>视频消息头（payload 之后紧跟压缩或原始数据）。</summary>
public readonly struct VideoPacketHeader
{
    public VideoCodec Codec { get; init; }
    public bool Keyframe { get; init; }
    public uint PtsMs { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int DataOffset { get; init; }

    public static VideoPacketHeader Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        var codec = (VideoCodec)r.U8();
        byte flags = r.U8();
        uint pts = r.U32();
        if (codec == VideoCodec.RawBgra)
        {
            return new VideoPacketHeader
            {
                Codec = codec,
                Keyframe = (flags & 1) != 0,
                PtsMs = pts,
                X = r.I16(),
                Y = r.I16(),
                Width = r.U16(),
                Height = r.U16(),
                DataOffset = payload.Length - r.Remaining,
            };
        }

        return new VideoPacketHeader
        {
            Codec = codec,
            Keyframe = (flags & 1) != 0,
            PtsMs = pts,
            DataOffset = payload.Length - r.Remaining,
        };
    }
}

public static class VideoPayload
{
    /// <summary>H.264 消息头长度：codec(1) + flags(1) + pts(4)。</summary>
    public const int H264HeaderSize = 6;

    /// <summary>RawBgra 消息头长度：codec(1) + flags(1) + pts(4) + x(2) + y(2) + w(2) + h(2)。</summary>
    public const int RawHeaderSize = 14;

    public static void WriteH264Header(Span<byte> dst, bool keyframe, uint ptsMs)
    {
        dst[0] = (byte)VideoCodec.H264;
        dst[1] = (byte)(keyframe ? 1 : 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(2), ptsMs);
    }

    public static void WriteRawHeader(Span<byte> dst, bool keyframe, uint ptsMs, int x, int y, int w, int h)
    {
        dst[0] = (byte)VideoCodec.RawBgra;
        dst[1] = (byte)(keyframe ? 1 : 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(2), ptsMs);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(6), (short)x);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(8), (short)y);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(10), (ushort)w);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(12), (ushort)h);
    }
}

/// <summary>鼠标事件。</summary>
public readonly struct MouseEvent
{
    public MouseAction Action { get; init; }
    public MouseButton Button { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int Delta { get; init; }

    /// <summary>控制端递增序号（0 表示不带）；被控端注入后原样回执，用来核对"每一个事件都到了"。</summary>
    public uint Seq { get; init; }

    /// <summary>控制端发出该事件时的 TickCount64；回执回来一减就是这一下的真实输入延迟。</summary>
    public long ClientTicksMs { get; init; }

    /// <summary>
    /// X/Y 是"画面比例"（0..65535）而不是像素。
    /// 坐标从此与任何一端的尺寸无关：远端是 1080p 还是 4K、编码是原尺寸还是缩过、
    /// 控制端窗口拉多大，同一个比例都落在画面同一个点上。
    /// 老被控端不认识这个字节（解析时默认 false），所以只在对方声明 NormalizedMouse 能力时才带。
    /// </summary>
    public bool Normalized { get; init; }

    public byte[] Serialize()
    {
        var w = new SpanWriter(32);
        w.U8((byte)Action);
        w.U8((byte)Button);
        w.I32(X);
        w.I32(Y);
        w.I32(Delta);
        w.U32(Seq);
        w.I64(ClientTicksMs);
        w.U8(Normalized ? (byte)1 : (byte)0);
        return w.ToArray();
    }

    public static MouseEvent Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        var evt = new MouseEvent
        {
            Action = (MouseAction)r.U8(),
            Button = (MouseButton)r.U8(),
            X = r.I32(),
            Y = r.I32(),
            Delta = r.I32(),
        };

        if (r.Remaining >= 12)
        {
            evt = new MouseEvent
            {
                Action = evt.Action, Button = evt.Button, X = evt.X, Y = evt.Y, Delta = evt.Delta,
                Seq = r.U32(),
                ClientTicksMs = r.I64(),
            };
        }

        if (r.Remaining >= 1)
        {
            evt = new MouseEvent
            {
                Action = evt.Action, Button = evt.Button, X = evt.X, Y = evt.Y, Delta = evt.Delta,
                Seq = evt.Seq, ClientTicksMs = evt.ClientTicksMs,
                Normalized = r.U8() != 0,
            };
        }

        return evt;
    }
}

/// <summary>键盘事件：使用扫描码 + 扩展标志，兼容游戏与 DirectInput 程序。</summary>
public readonly struct KeyEvent
{
    public bool Down { get; init; }
    public int ScanCode { get; init; }
    public bool Extended { get; init; }

    /// <summary>控制端递增序号（0 表示不带）；用于输入回执与延迟测量。</summary>
    public uint Seq { get; init; }

    /// <summary>控制端发出该事件时的 TickCount64。</summary>
    public long ClientTicksMs { get; init; }

    public byte[] Serialize()
    {
        var w = new SpanWriter(16);
        w.U8((byte)(Down ? 1 : 0));
        w.U16((ushort)ScanCode);
        w.U8((byte)(Extended ? 1 : 0));
        w.U32(Seq);
        w.I64(ClientTicksMs);
        return w.ToArray();
    }

    public static KeyEvent Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        var evt = new KeyEvent
        {
            Down = r.U8() != 0,
            ScanCode = r.U16(),
            Extended = r.U8() != 0,
        };

        if (r.Remaining >= 12)
        {
            evt = new KeyEvent
            {
                Down = evt.Down, ScanCode = evt.ScanCode, Extended = evt.Extended,
                Seq = r.U32(),
                ClientTicksMs = r.I64(),
            };
        }

        return evt;
    }
}

/// <summary>剪贴板文本。</summary>
public static class ClipboardPayload
{
    public static byte[] Serialize(string text)
    {
        var w = new SpanWriter(64);
        w.U8(0);
        w.Blob(Encoding.UTF8.GetBytes(text));
        return w.ToArray();
    }

    public static string Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        r.U8();
        return Encoding.UTF8.GetString(r.Blob());
    }
}

/// <summary>被控端编码性能统计。</summary>
public readonly struct StatsMessage
{
    public int Fps { get; init; }
    public int BitrateKbps { get; init; }
    public int CaptureUs { get; init; }
    public int EncodeUs { get; init; }
    public int QueuedFrames { get; init; }

    public byte[] Serialize()
    {
        var w = new SpanWriter(24);
        w.U16((ushort)Math.Clamp(Fps, 0, 65535));
        w.U32((uint)Math.Max(0, BitrateKbps));
        w.U32((uint)Math.Max(0, CaptureUs));
        w.U32((uint)Math.Max(0, EncodeUs));
        w.U16((ushort)Math.Clamp(QueuedFrames, 0, 65535));
        return w.ToArray();
    }

    public static StatsMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        return new StatsMessage
        {
            Fps = r.U16(),
            BitrateKbps = (int)r.U32(),
            CaptureUs = (int)r.U32(),
            EncodeUs = (int)r.U32(),
            QueuedFrames = r.U16(),
        };
    }
}
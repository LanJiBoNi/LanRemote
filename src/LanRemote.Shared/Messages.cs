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

    /// <summary>这块屏当前的实际刷新率（被控端 EnumDisplaySettings 实测；0 = 没读到）。</summary>
    public int Hz { get; set; }

    /// <summary>这块屏的<b>实读</b>系统缩放百分比（如 150 = 150%；0 = 读不到）。只读上报，不作为任何"改成多少"的入参。</summary>
    public int ScalePercent { get; set; }

    /// <summary>这块屏的每显示器 DPI（96 = 100%；0 = 读不到）。只读上报，控制端不许据此去改它。</summary>
    public int Dpi { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>这块输出是不是虚拟屏驱动（MTT / OrayIdd / GameViewer / MuMu / IddCx …）。不上线路，仅被控端选屏用。</summary>
    public bool Virtual { get; init; }

    /// <summary>这块输出支持的最高刷新率（扫模式表取最大；0 = 未知）。不上线路，仅被控端选屏/日志用。</summary>
    public int MaxHz { get; init; }

    /// <summary>适配器描述（如 NVIDIA GeForce RTX 3060 Laptop GPU / MTT Virtual Display Driver）。不上线路。</summary>
    public string Adapter { get; init; } = string.Empty;

    public override string ToString()
    {
        return $"{Name} {Width}x{Height}{(Hz > 0 ? $"@{Hz}" : string.Empty)}"
               + $"{(ScalePercent > 0 ? $" 缩放{ScalePercent}%" : string.Empty)}"
               + $"{(Primary ? " (主)" : string.Empty)} @({X},{Y})";
    }

    // 记录前缀严格保持旧线顺序（旧被控端照此发送）：I32 X, I32 Y, U16 W, U16 H, U8 Primary, Str Name。
    // Hz/ScalePercent/Dpi 不插进单条记录中间，改由消息级并行尾段（WriteTail/ReadTail）按索引追加，
    // 旧短载荷解析时三字段缺省 0，不会把 Name 的长度前缀+名字字节误读成 U16。
    public void Write(SpanWriter w)
    {
        w.I32(X);
        w.I32(Y);
        w.U16((ushort)Width);
        w.U16((ushort)Height);
        w.U8((byte)(Primary ? 1 : 0));
        w.Str(Name);
    }

    /// <summary>并行尾段：紧跟在整条显示器列表之后，按同一索引写 Hz/ScalePercent/Dpi 三组 U16。</summary>
    public void WriteTail(SpanWriter w)
    {
        w.U16((ushort)Math.Clamp(Hz, 0, 1000));
        w.U16((ushort)Math.Clamp(ScalePercent, 0, 600));
        w.U16((ushort)Math.Clamp(Dpi, 0, 1000));
    }

    // 双布局兼容：线上未提交中间态曾在 Primary 与 Name 之间写过 2 字节记录内 Hz（口径 A=U16，B=U8+保留 U8）。
    // 先按新布局（Primary 后直读 Name）窥探判定，不推进、不抛异常；不满足再回退吃掉 2 字节读 Name。
    private const int NameMaxLen = 32;

    public static MonitorInfo Read(ref SpanReader r)
    {
        var m = new MonitorInfo
        {
            X = r.I32(),
            Y = r.I32(),
            Width = r.U16(),
            Height = r.U16(),
            Primary = r.U8() != 0,
        };

        // 新布局：Primary 后紧跟 Str Name。
        if (TryReadName(ref r, out var newName))
        {
            m.Name = newName;
            return m;
        }

        // 旧中间态：Primary 后有 2 字节记录内 Hz，再 Str Name。
        if (r.Remaining >= 2)
        {
            ushort hzWord = r.U16();
            // 候选 B：首字节 Hz、第二字节保留丢弃；候选 A：U16 Hz。刷新率 ≤240，两口径低字节一致，高字节按保留处理。
            m.Hz = hzWord & 0xFF;
            if (TryReadName(ref r, out var legacyName))
            {
                m.Name = legacyName;
                return m;
            }
        }

        throw new ProtocolException("消息体长度不足");
    }

    /// <summary>窥探并按合法设备名读 Str；不合法则不推进位置、返回 false。</summary>
    private static bool TryReadName(ref SpanReader r, out string name)
    {
        name = string.Empty;
        if (!r.TryPeekStrHeader(out var len, out var bytes)) return false;
        if (len > NameMaxLen) return false;
        if (!SpanReader.IsPrintableDeviceName(bytes)) return false;
        r.U16();
        name = Encoding.UTF8.GetString(r.Bytes(len));
        return true;
    }

    /// <summary>读取并行尾段三字段（调用方须先按 Remaining 兜底，确认有 count*6 字节）。</summary>
    public static void ReadTail(ref SpanReader r, MonitorInfo m)
    {
        m.Hz = r.U16();
        m.ScalePercent = r.U16();
        m.Dpi = r.U16();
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

    /// <summary>
    /// 两端毫秒时钟是否已对齐（由被控端在握手时根据 Hello 里的控制端时钟填写）。
    /// 新字段尾部追加；旧端缺省 <see cref="HasClockAlignment"/>=false，控制端按旧口径处理。
    /// </summary>
    public bool ClockAligned { get; set; } = false;

    /// <summary>控制端时钟 − 本机时钟（毫秒）；未对齐/旧端时为 0。</summary>
    public int ClockOffsetMs { get; set; } = 0;

    /// <summary>本份 ack 是否带回了对齐标记；false = 旧端未回传，控制端按已对齐的旧口径处理。</summary>
    public bool HasClockAlignment { get; set; } = false;

    /// <summary>
    /// 被控端实际生效的输入后端（<see cref="InputBackendKind"/>）。尾段追加：旧版本没有这个字节，
    /// 解析时缺省 <see cref="InputBackendKind.Msg"/>，控制端按消息注入口径提示。
    /// </summary>
    public byte InputBackend { get; set; } = InputBackendKind.Msg;

    public byte[] Serialize()
    {
        // 切显示器时工作线程会整体替换 _monitors 列表；这里必须只取一次快照，
        // 否则 count 来自旧表、循环来自新表，线上载荷会错位（控制端报“消息体长度不足”）。
        var monitors = Monitors;
        var w = new SpanWriter(160);
        w.U8((byte)Status);
        w.U8((byte)(Encrypted ? 1 : 0));
        w.Str(HostName);
        w.U8((byte)Codec);
        w.U8((byte)ActiveMonitor);
        w.U8((byte)Math.Clamp(Fps, 1, 240));
        w.U8((byte)monitors.Count);
        foreach (var m in monitors) m.Write(w);
        w.Str(Message);
        w.U16((ushort)Capabilities);
        w.Str(DeviceId ?? string.Empty);
        w.I64(BuildTicksUtc);
        w.Str(AppVersion ?? string.Empty);
        w.Str(ClientPackagePath ?? string.Empty);
        w.I64(ClientPackageSize);
        w.U16((ushort)Math.Clamp(ScalePercent, 0, 600));
        // 对齐字段尾部追加：旧版本短 payload 解析时缺省 HasClockAlignment=false（见 Parse）。
        w.U8((byte)(ClockAligned ? 1 : 0));
        w.I32(ClockOffsetMs);
        // 显示器 Hz/ScalePercent/Dpi 并行尾段：放在消息最末尾，按列表索引对齐；旧载荷没有这段，解析时缺省 0。
        foreach (var m in monitors) m.WriteTail(w);
        // 输入后端尾段字节：再往后追加新字段，旧载荷短 payload 走 Remaining 兜底（见 Parse）。
        w.U8(InputBackend);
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
        // 对齐字段尾部追加：旧版本短 payload 走 Remaining 兜底，缺省 HasClockAlignment=false，不抛异常。
        if (r.Remaining >= 1)
        {
            ack.ClockAligned = r.U8() != 0;
            ack.HasClockAlignment = true;
            if (r.Remaining >= 4) ack.ClockOffsetMs = r.I32();
        }
        // 显示器并行尾段：count 台 × 6 字节（Hz/Scale/Dpi 各 U16）；旧载荷没有这段，三字段缺省 0。
        if (r.Remaining >= ack.Monitors.Count * 6)
        {
            for (int i = 0; i < ack.Monitors.Count; i++)
                MonitorInfo.ReadTail(ref r, ack.Monitors[i]);
        }
        // 输入后端尾段字节：旧载荷没有这段，缺省 Msg，控制端按消息注入口径提示。
        if (r.Remaining >= 1) ack.InputBackend = r.U8();
        return ack;
    }
}

/// <summary>被控端输入后端取值（HelloAck 尾段 <see cref="HelloAckMessage.InputBackend"/>）。</summary>
public static class InputBackendKind
{
    /// <summary>消息注入：mouse_event/keybd_event，合成事件在 Raw Input 里 hDevice=0，游戏内可能被过滤。</summary>
    public const byte Msg = 0;

    /// <summary>内核虚拟 HID（VHID）：设备报文进 Raw Input 队列，游戏（Raw Input/DirectInput）才能收到相对移动。</summary>
    public const byte Vhid = 1;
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

    /// <summary>被控端单调递增序号；0 = 旧端未带序号。用于帧配对与序号断裂检测。</summary>
    public uint FrameSeq { get; init; }

    /// <summary>抓屏完成时刻（对齐轴 ms）；0 = 未对齐/不可测，聚合整段按 N/A，禁止把 0 当读数。</summary>
    public uint CaptureMs { get; init; }

    /// <summary>AU 出包时刻（对齐轴 ms）；与 <see cref="PtsMs"/> 同源同值；0 = 未对齐。</summary>
    public uint EncodeOutMs { get; init; }

    /// <summary>同机差值 µs：采集完成 → AU 出包；QPC 折算，0 = 不可测/未对齐。</summary>
    public uint CaptureToEncodeUs { get; init; }

    public static VideoPacketHeader Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        var codec = (VideoCodec)r.U8();
        byte flags = r.U8();
        uint pts = r.U32();
        if (codec == VideoCodec.RawBgra)
        {
            var h = new VideoPacketHeader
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
            // 尾部新字段：旧端短包 Remaining 不足时缺省 0/unknown，不抛异常（写法对照 HelloAck 对齐块）。
            if (r.Remaining >= 4) h = h with { FrameSeq = r.U32() };
            if (r.Remaining >= 4) h = h with { CaptureMs = r.U32() };
            if (r.Remaining >= 4) h = h with { EncodeOutMs = r.U32() };
            if (r.Remaining >= 4) h = h with { CaptureToEncodeUs = r.U32() };
            return h;
        }

        var header = new VideoPacketHeader
        {
            Codec = codec,
            Keyframe = (flags & 1) != 0,
            PtsMs = pts,
            DataOffset = payload.Length - r.Remaining,
        };
        if (r.Remaining >= 4) header = header with { FrameSeq = r.U32() };
        if (r.Remaining >= 4) header = header with { CaptureMs = r.U32() };
        if (r.Remaining >= 4) header = header with { EncodeOutMs = r.U32() };
        if (r.Remaining >= 4) header = header with { CaptureToEncodeUs = r.U32() };
        return header;
    }
}

public static class VideoPayload
{
    /// <summary>H.264 消息头长度：codec(1) + flags(1) + pts(4) + seq(4) + captureMs(4) + encodeOutMs(4) + captureToEncodeUs(4)。</summary>
    public const int H264HeaderSize = 22;

    /// <summary>RawBgra 消息头长度：codec(1) + flags(1) + pts(4) + x(2) + y(2) + w(2) + h(2) + 尾部四字段(16)。</summary>
    public const int RawHeaderSize = 30;

    public static void WriteH264Header(Span<byte> dst, bool keyframe, uint ptsMs,
        uint frameSeq = 0, uint captureMs = 0, uint encodeOutMs = 0, uint captureToEncodeUs = 0)
    {
        dst[0] = (byte)VideoCodec.H264;
        dst[1] = (byte)(keyframe ? 1 : 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(2), ptsMs);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(6), frameSeq);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(10), captureMs);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(14), encodeOutMs);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(18), captureToEncodeUs);
    }

    public static void WriteRawHeader(Span<byte> dst, bool keyframe, uint ptsMs, int x, int y, int w, int h,
        uint frameSeq = 0, uint captureMs = 0, uint encodeOutMs = 0, uint captureToEncodeUs = 0)
    {
        dst[0] = (byte)VideoCodec.RawBgra;
        dst[1] = (byte)(keyframe ? 1 : 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(2), ptsMs);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(6), (short)x);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(8), (short)y);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(10), (ushort)w);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(12), (ushort)h);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(14), frameSeq);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(18), captureMs);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(22), encodeOutMs);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(26), captureToEncodeUs);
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

// ─────────────────────────── 音频链路（方向 B） ───────────────────────────

/// <summary>
/// 音频流固定格式：48kHz / 16bit / 2ch / PCM 小端，每包 20ms。
/// 设备实际格式不同时由采集端重采样到该格式，播放端按此格式出流。
/// </summary>
public static class AudioFormat
{
    /// <summary>目标采样率（Hz）。</summary>
    public const int SampleRate = 48000;

    /// <summary>目标声道数（立体声）。</summary>
    public const int Channels = 2;

    /// <summary>位深（bit）。</summary>
    public const int BitsPerSample = 16;

    /// <summary>每帧时长（ms，协议协商标签）。</summary>
    public const int FrameMs = 20;

    /// <summary>每帧每声道采样数：由采样率 × 帧长推导（48000×20ms = 960），不要写死。</summary>
    public const int SamplesPerChannel = SampleRate * FrameMs / 1000;

    /// <summary>每帧总采样数（含双声道）：960×2 = 1920。</summary>
    public const int SamplesPerFrame = SamplesPerChannel * Channels;

    /// <summary>每帧 PCM 字节数：1920 × 16bit/8 = 3840。</summary>
    public const int BytesPerFrame = SamplesPerFrame * BitsPerSample / 8;
}

/// <summary>
/// 音频帧消息体：序号(U32) + 采样时刻(U64, ms，控制端时间轴) + 帧字节数(U16) + PCM 数据。
/// 纯编解码，不碰任何 Windows API，单测可以直接覆盖往返与越界判定。
/// </summary>
public static class AudioFramePacket
{
    /// <summary>固定头长：4 + 8 + 2。</summary>
    public const int HeaderSize = 4 + 8 + 2;

    public static byte[] Encode(uint seq, ulong ticksMs, ReadOnlySpan<byte> pcm)
    {
        var w = new SpanWriter(HeaderSize + pcm.Length);
        w.U32(seq);
        w.U64(ticksMs);
        w.U16((ushort)Math.Min(pcm.Length, ushort.MaxValue));
        w.Bytes(pcm);
        return w.ToArray();
    }

    /// <summary>解包；长度对不上、头不完整时返回 false，调用方按坏帧丢弃，绝不抛到收包线程。</summary>
    public static bool TryDecode(ReadOnlySpan<byte> payload, out uint seq, out ulong ticksMs, out ReadOnlySpan<byte> pcm)
    {
        seq = 0;
        ticksMs = 0;
        pcm = default;

        if (payload.Length < HeaderSize) return false;

        var r = new SpanReader(payload);
        seq = r.U32();
        ticksMs = r.U64();
        ushort len = r.U16();
        if (len != r.Remaining) return false;

        pcm = r.Bytes(len);
        return true;
    }
}

/// <summary>音频流参数协商包（建流时先发一条，之后所有帧都按这个格式）。</summary>
public sealed class AudioCtlMessage
{
    public ushort SampleRate { get; init; } = (ushort)AudioFormat.SampleRate;
    public byte Channels { get; init; } = AudioFormat.Channels;
    public byte FrameMs { get; init; } = AudioFormat.FrameMs;

    /// <summary>流内递增序号，控制端据此判断是不是新的一条音频流（重连后序号回绕也能对上）。</summary>
    public uint Seq { get; init; }

    /// <summary>
    /// 音频源标志。bit0=1 表示被控端走的是虚拟音频设备（不经系统音效处理链），
    /// 控制端必须按"原始音色"播放、不做任何补偿均衡。
    /// </summary>
    public byte Flags { get; init; }

    /// <summary>Flags 的 bit0：音色干净，控制端不要补偿。</summary>
    public const byte FlagCleanSource = 0x1;

    /// <summary>
    /// Flags 的 bit1：被控端开着 Windows「单声道音频」辅助功能。
    /// 这会把左右声道在系统层混成一个，控制端听到的就不再是真立体声——提示用户去关掉，
    /// 关掉后要重启音频服务/重启电脑才生效。
    /// </summary>
    public const byte FlagMonoMixDown = 0x2;

    public byte[] Serialize()
    {
        var w = new SpanWriter(11);
        w.U16(SampleRate);
        w.U8(Channels);
        w.U8(FrameMs);
        w.U32(Seq);
        w.U8(Flags);
        return w.ToArray();
    }

    public static AudioCtlMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        return new AudioCtlMessage
        {
            SampleRate = r.U16(),
            Channels = r.U8(),
            FrameMs = r.U8(),
            Seq = r.Remaining >= 4 ? r.U32() : 0,
            Flags = r.Remaining >= 1 ? r.U8() : (byte)0,
        };
    }
}
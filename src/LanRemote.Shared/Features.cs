using System.Text;

namespace LanRemote.Shared;

// ─────────────────────────────────────────────────────────────
// 这一组消息覆盖 V2 新增的能力：画质协商、系统控制、手柄、文件传输。
// 全部沿用既有编码约定：小端、字符串 2 字节长度前缀、二进制块 4 字节长度前缀。
// ─────────────────────────────────────────────────────────────

/// <summary>画质协商：控制端按链路状况动态调整被控端的帧率与码率。</summary>
public sealed class SetQualityMessage
{
    public byte Fps { get; init; }
    public int BitrateKbps { get; init; }

    /// <summary>bit0：立即请求一个关键帧；bit1：真彩 4:4:4（文字锐利，代价是码率）。</summary>
    public byte Flags { get; init; }

    /// <summary>bit1 的语义包装：控制端想要 4:4:4 而不是 4:2:0。</summary>
    public bool TrueColor
    {
        get => (Flags & 0b10) != 0;
        init => Flags = value ? (byte)(Flags | 0b10) : (byte)(Flags & ~0b10);
    }

    public byte[] Serialize()
    {
        var w = new SpanWriter(8);
        w.U8(Fps);
        w.U32((uint)Math.Max(0, BitrateKbps));
        w.U8(Flags);
        return w.ToArray();
    }

    public static SetQualityMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        return new SetQualityMessage
        {
            Fps = r.U8(),
            BitrateKbps = (int)r.U32(),
            Flags = r.U8(),
        };
    }
}

/// <summary>输出尺寸（虚拟分辨率）：被控端按这个尺寸缩放编码，带宽与分辨率解耦。</summary>
public sealed class SetOutputSizeMessage
{
    public int Width { get; init; }
    public int Height { get; init; }

    public byte[] Serialize()
    {
        var w = new SpanWriter(8);
        w.U16((ushort)Math.Clamp(Width, 0, 7680));
        w.U16((ushort)Math.Clamp(Height, 0, 4320));
        return w.ToArray();
    }

    public static SetOutputSizeMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        return new SetOutputSizeMessage { Width = r.U16(), Height = r.U16() };
    }
}

/// <summary>被控端系统控制动作。</summary>
public enum ControlAction : byte
{
    /// <summary>关闭显示器（息屏远控：画面继续传输）。</summary>
    MonitorOff = 1,

    /// <summary>点亮显示器。</summary>
    MonitorOn = 2,

    MuteOn = 3,
    MuteOff = 4,

    /// <summary>锁定 Windows 会话。</summary>
    LockSession = 5,

    /// <summary>结束被控端程序（远程紧急退出）。</summary>
    QuitAgent = 6,

    /// <summary>改被控端真实分辨率（回执用；改完还会补一条 DisplayInfo）。</summary>
    DisplayMode = 9,

    /// <summary>重建视频管线（换编码器/恢复卡死时用）。</summary>
    RestartVideo = 7,

    /// <summary>
    /// 自更新：被控端在自己收到的新版包里挑最新那个，原地替换自己并以原参数重启，
    /// 起不来就回滚。全程不需要控制端去敲任何命令。
    /// </summary>
    InstallUpdate = 8,

    /// <summary>
    /// Reserved: 隐私屏（隐私遮罩）已下线，编号 10 保留占位、禁止复用、禁止重排。
    /// 老包线上字节含义不变；新被控端 switch 已移除对应 case，落到 default。
    /// </summary>
    [System.Obsolete("隐私屏已下线，保留编号占位，禁止复用", false)]
    PrivacyMaskOn = 10,

    /// <summary>Reserved: 隐私屏已下线，编号 11 保留占位、禁止复用、禁止重排。</summary>
    [System.Obsolete("隐私屏已下线，保留编号占位，禁止复用", false)]
    PrivacyMaskOff = 11,

    /// <summary>只用于被控端 → 控制端的诊断回执（左键点击到底有没有被系统接受），控制端不会发。</summary>
    ClickDiag = 12,

    /// <summary>Reserved: 隐私屏保已下线，编号 13 保留占位、禁止复用、禁止重排。</summary>
    [System.Obsolete("隐私屏保已下线，保留编号占位，禁止复用", false)]
    PrivacyImage = 13,

    /// <summary>Reserved: 隐私屏保已下线，编号 14 保留占位、禁止复用、禁止重排。</summary>
    [System.Obsolete("隐私屏保已下线，保留编号占位，禁止复用", false)]
    PrivacyImageClear = 14,

    /// <summary>
    /// 改被控端 Windows 系统缩放（「缩放与布局 / 更改文本、应用等项目的大小」那一档）。
    /// 参数在 <see cref="ControlMessage.Value"/>：100/125/150/175/200。
    /// 注意这跟"编码缩放"完全是两件事：它真的改被控端桌面的 DPI，界面元素真的变大，分辨率不变。
    /// </summary>
    DisplayScale = 15,

    /// <summary>
    /// 受控诊断靶子：在被控端接收目录里启动固定名 RawInputTarget.exe（输入判层用）。
    /// 白名单固定路径与参数，不开放任意程序/命令行；<see cref="ControlMessage.Value"/> 传采样秒数（0=默认 20，钳制 5–60）。
    /// </summary>
    LaunchDiagnostic = 16,

    /// <summary>
    /// 以被控端服务身份对自有虚拟屏实例做完整重插（disable→enable），重建退化/禁用的 IddCx 会话。
    /// 只动自有 VDD 实例，不碰物理屏与旁支 Idd；需被控端服务具备管理员/ LocalSystem 身份。
    /// </summary>
    ReloadVirtualDisplay = 17,
}

public sealed class ControlMessage
{
    public ControlAction Action { get; init; }

    /// <summary>附带整数参数（DisplayScale 用百分比）。老版本只读 Action，多余字节会被忽略。</summary>
    public int Value { get; init; }

    public byte[] Serialize()
    {
        var w = new SpanWriter(8);
        w.U8((byte)Action);
        w.I32(Value);
        return w.ToArray();
    }

    public static ControlMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        var action = (ControlAction)r.U8();
        int value = 0;
        if (r.Remaining >= 4) value = r.I32();
        return new ControlMessage { Action = action, Value = value };
    }
}

/// <summary>被控端 → 控制端：系统控制结果回执。</summary>
public sealed class ControlAckMessage
{
    public ControlAction Action { get; init; }
    public bool Ok { get; init; }
    public string Detail { get; init; } = string.Empty;

    /// <summary>
    /// 被控端"实际起流"的帧率（0 = 本条回执不涉及帧率）。
    /// 被控端把请求帧率往下压时（屏刷新不够、gdigrab 通道只有 60Hz）必须带回真实值，
    /// 控制端才能把界面的数字改成真实的，而不是标着一个跑不到的目标。
    /// </summary>
    public int Fps { get; init; }

    public byte[] Serialize()
    {
        var w = new SpanWriter(64);
        w.U8((byte)Action);
        w.U8((byte)(Ok ? 1 : 0));
        w.Str(Detail);
        w.U8((byte)Math.Clamp(Fps, 0, 240));
        return w.ToArray();
    }

    public static ControlAckMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        return new ControlAckMessage
        {
            Action = (ControlAction)r.U8(),
            Ok = r.U8() != 0,
            Detail = r.Str(),
            Fps = r.Remaining >= 1 ? r.U8() : 0,
        };
    }
}

/// <summary>手柄按键位（与 XInput 的 wButtons 位布局一致）。</summary>
[Flags]
public enum GamepadButtons : ushort
{
    None = 0,
    DPadUp = 0x0001,
    DPadDown = 0x0002,
    DPadLeft = 0x0004,
    DPadRight = 0x0008,
    Start = 0x0010,
    Back = 0x0020,
    LeftThumb = 0x0040,
    RightThumb = 0x0080,
    LeftShoulder = 0x0100,
    RightShoulder = 0x0200,
    A = 0x1000,
    B = 0x2000,
    X = 0x4000,
    Y = 0x8000,
}

/// <summary>一帧手柄状态（12 字节，摇杆 -32768..32767，扳机 0..255）。</summary>
public readonly struct GamepadState
{
    public GamepadButtons Buttons { get; init; }
    public byte LeftTrigger { get; init; }
    public byte RightTrigger { get; init; }
    public short LeftX { get; init; }
    public short LeftY { get; init; }
    public short RightX { get; init; }
    public short RightY { get; init; }

    public byte[] Serialize()
    {
        var w = new SpanWriter(16);
        w.U16((ushort)Buttons);
        w.U8(LeftTrigger);
        w.U8(RightTrigger);
        w.I16(LeftX);
        w.I16(LeftY);
        w.I16(RightX);
        w.I16(RightY);
        return w.ToArray();
    }

    public static GamepadState Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        return new GamepadState
        {
            Buttons = (GamepadButtons)r.U16(),
            LeftTrigger = r.U8(),
            RightTrigger = r.U8(),
            LeftX = r.I16(),
            LeftY = r.I16(),
            RightX = r.I16(),
            RightY = r.I16(),
        };
    }
}

/// <summary>文件传输操作码。</summary>
public enum FileOp : byte
{
    ListRequest = 1,
    ListResult = 2,
    Offer = 3,
    Accept = 4,
    Reject = 5,
    Chunk = 6,
    Done = 7,
    Cancel = 8,
}

/// <summary>目录条目。</summary>
public sealed class FileEntry
{
    public string Name { get; init; } = string.Empty;
    public long Size { get; init; }
    public bool IsDirectory { get; init; }
}

/// <summary>传输方向。</summary>
public enum FileDirection : byte
{
    /// <summary>控制端 → 被控端（上传）。</summary>
    Upload = 0,

    /// <summary>被控端 → 控制端（下载）。</summary>
    Download = 1,
}

public sealed class FileOfferMessage
{
    public ushort Id { get; init; }
    public FileDirection Direction { get; init; }
    public string Name { get; init; } = string.Empty;
    public long Size { get; init; }

    public byte[] Serialize()
    {
        var w = new SpanWriter(64);
        w.U8((byte)FileOp.Offer);
        w.U16(Id);
        w.U8((byte)Direction);
        w.Str(Name);
        w.I64(Size);
        return w.ToArray();
    }
}

/// <summary>文件传输各消息的统一读写入口。</summary>
public static class FileXfer
{
    /// <summary>单个数据块大小：在 64MB 上限内取大块，减少消息数与锁竞争。</summary>
    public const int ChunkSize = 256 * 1024;

    public static FileOp PeekOp(ReadOnlySpan<byte> payload)
    {
        return payload.Length == 0 ? (FileOp)0 : (FileOp)payload[0];
    }

    public static byte[] ListRequest(string path)
    {
        var w = new SpanWriter(64);
        w.U8((byte)FileOp.ListRequest);
        w.Str(path ?? string.Empty);
        return w.ToArray();
    }

    public static (string Path, List<FileEntry> Entries) ParseListResult(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        r.U8();
        string path = r.Str();
        int count = r.U16();
        var list = new List<FileEntry>(count);
        for (int i = 0; i < count; i++)
        {
            string name = r.Str();
            long size = r.I64();
            bool isDir = r.U8() != 0;
            list.Add(new FileEntry { Name = name, Size = size, IsDirectory = isDir });
        }
        return (path, list);
    }

    public static byte[] ListResult(string path, IEnumerable<FileEntry> entries)
    {
        var w = new SpanWriter(256);
        w.U8((byte)FileOp.ListResult);
        w.Str(path ?? string.Empty);

        var items = entries.ToList();
        w.U16((ushort)Math.Min(items.Count, ushort.MaxValue));
        foreach (var e in items.Take(ushort.MaxValue))
        {
            w.Str(e.Name);
            w.I64(e.Size);
            w.U8((byte)(e.IsDirectory ? 1 : 0));
        }
        return w.ToArray();
    }

    public static string ParseListRequest(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        r.U8();
        return r.Str();
    }

    public static byte[] Offer(ushort id, FileDirection direction, string name, long size)
    {
        return new FileOfferMessage { Id = id, Direction = direction, Name = name, Size = size }.Serialize();
    }

    public static FileOfferMessage ParseOffer(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        r.U8();
        return new FileOfferMessage
        {
            Id = r.U16(),
            Direction = (FileDirection)r.U8(),
            Name = r.Str(),
            Size = r.I64(),
        };
    }

    public static byte[] Accept(ushort id)
    {
        var w = new SpanWriter(4);
        w.U8((byte)FileOp.Accept);
        w.U16(id);
        return w.ToArray();
    }

    public static byte[] Reject(ushort id, string reason)
    {
        var w = new SpanWriter(64);
        w.U8((byte)FileOp.Reject);
        w.U16(id);
        w.Str(reason);
        return w.ToArray();
    }

    public static byte[] Chunk(ushort id, ReadOnlySpan<byte> data)
    {
        var w = new SpanWriter(data.Length + 8);
        w.U8((byte)FileOp.Chunk);
        w.U16(id);
        w.Blob(data);
        return w.ToArray();
    }

    public static ushort ParseId(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        r.U8();
        return r.U16();
    }

    public static ReadOnlySpan<byte> ParseChunkData(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        r.U8();
        r.U16();
        return r.Blob();
    }

    public static string ParseRejectReason(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        r.U8();
        r.U16();
        return r.Str();
    }

    public static byte[] Done(ushort id, bool ok, string message)
    {
        var w = new SpanWriter(64);
        w.U8((byte)FileOp.Done);
        w.U16(id);
        w.U8((byte)(ok ? 1 : 0));
        w.Str(message ?? string.Empty);
        return w.ToArray();
    }

    public static (bool Ok, string Message) ParseDone(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        r.U8();
        r.U16();
        bool ok = r.U8() != 0;
        return (ok, r.Str());
    }

    public static byte[] Cancel(ushort id)
    {
        var w = new SpanWriter(4);
        w.U8((byte)FileOp.Cancel);
        w.U16(id);
        return w.ToArray();
    }

    /// <summary>把用户输入的文件名清洗成安全的裸文件名，阻止路径穿越。</summary>
    public static string SafeFileName(string name)
    {
        string bare = Path.GetFileName(name.Replace('\\', '/'));
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            bare = bare.Replace(c, '_');
        }
        if (bare is "" or "." or "..") bare = "unnamed";
        return bare;
    }

    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} {units[0]}" : $"{value:0.##} {units[unit]}";
    }

    /// <summary>UTF-8 字节数，用于限流判断。</summary>
    public static int Utf8Length(string text) => Encoding.UTF8.GetByteCount(text);
}

/// <summary>
/// 被控端 → 控制端：当前显示器与分辨率。
/// 只回答"点开下拉那一刻"的真实状态，控制端拿它覆盖握手时那份可能已经过期的信息。
/// </summary>
public sealed class DisplayInfoMessage
{
    public int ActiveMonitor { get; init; }
    public List<MonitorInfo> Monitors { get; init; } = new();

    public byte[] Serialize()
    {
        var w = new SpanWriter(64);
        w.U8((byte)Math.Clamp(ActiveMonitor, 0, 255));
        w.U8((byte)Math.Min(Monitors.Count, 16));
        foreach (var m in Monitors.Take(16)) m.Write(w);
        // 显示器 Hz/Scale/Dpi 并行尾段：紧跟列表之后按索引对齐；旧载荷没有这段，解析缺省 0。
        foreach (var m in Monitors.Take(16)) m.WriteTail(w);
        return w.ToArray();
    }

    public static DisplayInfoMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int active = r.U8();
        int count = r.U8();
        var list = new List<MonitorInfo>(count);
        for (int i = 0; i < count; i++) list.Add(MonitorInfo.Read(ref r));
        // 并行尾段：count 台 × 6 字节；旧短载荷 Remaining 不足则三字段缺省 0，不抛异常。
        if (r.Remaining >= list.Count * 6)
        {
            for (int i = 0; i < list.Count; i++)
                MonitorInfo.ReadTail(ref r, list[i]);
        }
        return new DisplayInfoMessage { ActiveMonitor = active, Monitors = list };
    }
}

/// <summary>
/// 改被控端真实分辨率。0×0 表示"还原成连接前的模式"。
/// 走 ChangeDisplaySettingsEx，应用会真的重新布局（不是缩放编码）。
/// </summary>
public sealed class DisplayModeMessage
{
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>
    /// 跟随语义（P1-E）：控制端到底选的是哪一档。只用于日志判定与回执，不参与套模式逻辑。
    /// 0=跟随被控端，1=跟随当前显示屏，2=其他分辨率（自定义）。旧控制端不带这个字段，按 0 处理。
    /// </summary>
    public byte Follow { get; init; }

    /// <summary>
    /// 强制走虚拟屏（2026-12-18 帧率口径）：用户选的帧率高于被控端面板刷新率时，
    /// 控制端要求"同分辨率 + 所选帧率"建虚拟屏，而不是把请求压回面板 Hz。
    /// 0=沿用原判定（宽高等于物理原生就走物理屏），1=即使等于物理原生也走虚拟屏。
    /// 旧被控端读不到这两个字节，按 0 处理，行为与升级前一致。
    /// </summary>
    public byte ForceVirtual { get; init; }

    /// <summary>随 ForceVirtual 一起下发的目标帧率（0=不指定）：被控端据此定虚拟屏刷新率与起流帧率。</summary>
    public byte Fps { get; init; }

    public byte[] Serialize()
    {
        // 字段只做尾部追加：老被控端按 4/5 字节读，多的字节它不读也不会崩（SpanReader 只读自己需要的）。
        var w = new SpanWriter(8);
        w.U16((ushort)Math.Clamp(Width, 0, 16384));
        w.U16((ushort)Math.Clamp(Height, 0, 16384));
        w.U8(Follow);
        w.U8(ForceVirtual);
        w.U8(Fps);
        return w.ToArray();
    }

    public static DisplayModeMessage Parse(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        int width = r.U16();
        int height = r.U16();
        byte follow = payload.Length >= 5 ? r.U8() : (byte)0;
        byte forceVirtual = payload.Length >= 6 ? r.U8() : (byte)0;
        byte fps = payload.Length >= 7 ? r.U8() : (byte)0;
        return new DisplayModeMessage
        {
            Width = width,
            Height = height,
            Follow = follow,
            ForceVirtual = forceVirtual,
            Fps = fps,
        };
    }
}

/// <summary>被控端能力位，握手时告知控制端哪些按钮该亮。</summary>
[Flags]
public enum AgentCapabilities : ushort
{
    None = 0,
    FileTransfer = 1 << 0,
    RemoteQuit = 1 << 1,
    MonitorPower = 1 << 2,
    AudioMute = 1 << 3,
    Gamepad = 1 << 4,
    OutputScaling = 1 << 5,

    /// <summary>被控端不再把系统光标编进视频，改由控制端按输入事件自绘（光标不再受帧率限制）。</summary>
    SelfDrawnCursor = 1 << 6,

    /// <summary>支持自更新：收到 InstallUpdate 就自己换自己，控制端不用再模拟键盘。</summary>
    SelfUpdate = 1 << 7,

    /// <summary>支持真彩 4:4:4（高色度采样，文字与彩色细边不发虚）。</summary>
    TrueColor444 = 1 << 8,

    /// <summary>支持 H.265 / HEVC 编码（同画质更省带宽）。</summary>
    Hevc = 1 << 9,

    /// <summary>Reserved: 隐私遮罩能力位已下线，1 &lt;&lt; 10 保留占位、禁止复用、禁止重排。</summary>
    [System.Obsolete("隐私屏已下线，保留能力位占位，禁止复用", false)]
    PrivacyMask = 1 << 10,

    /// <summary>
    /// 支持"归一化鼠标坐标"：控制端发的是 0..65535 的画面比例，不是像素。
    /// 有了它，远端分辨率、编码尺寸、控制端窗口大小怎么变都不会影响落点——
    /// 比例落在画面的同一个位置上，不用任何一端去猜对方是多少像素。
    /// </summary>
    NormalizedMouse = 1 << 11,

    /// <summary>
    /// 被控端手边有一份"控制端包"（两端是同一个 exe，只是角色不同），
    /// 控制端版本更旧时可以反向从它这里把自己那份新包拉下来。
    /// </summary>
    ClientUpdate = 1 << 12,

    /// <summary>
    /// 支持系统声音采集回传（WASAPI loopback → 48kHz/16bit/2ch PCM → 控制端播放）。
    /// 能力位只在尾部追加，禁止复用、禁止重排已有位。
    /// </summary>
    Audio = 1 << 13,

    /// <summary>
    /// 支持 e2e 帧戳·帧序号：视频头尾部携带 FrameSeq 单调序号，控制端据此做帧配对与断裂检测。
    /// 能力位只在尾部追加，禁止复用、禁止重排已有位。
    /// </summary>
    E2eFrameSeq = 1 << 14,

    /// <summary>
    /// 支持 e2e 帧戳·时刻：视频头尾部携带 CaptureMs/EncodeOutMs/CaptureToEncodeUs，
    /// 控制端按对齐轴计算采集→出帧→收到→上屏各段与真 e2e。
    /// 能力位只在尾部追加，禁止复用、禁止重排已有位。
    /// </summary>
    E2eFrameStamp = 1 << 15,
}
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LanRemote.Shared;

/// <summary>
/// 协议常量。所有整数一律小端序，字符串一律 UTF-8 + 长度前缀。
/// </summary>
public static class ProtocolInfo
{
    public const ushort Version = 1;

    /// <summary>单条消息最大长度（视频帧可能达数 MB）。</summary>
    public const int MaxMessage = 64 * 1024 * 1024;

    /// <summary>消息头：1 字节类型 + 4 字节长度。</summary>
    public const int HeaderSize = 5;

    /// <summary>握手挑战 nonce / salt 长度。</summary>
    public const int ChallengeSize = 16;

    /// <summary>认证响应长度（HMAC-SHA256）。</summary>
    public const int ResponseSize = 32;

    /// <summary>PBKDF2 迭代次数：控制端与被控端必须一致。</summary>
    public const int KdfIterations = 20000;
}

/// <summary>消息类型。</summary>
public enum MessageType : byte
{
    /// <summary>被控端 → 控制端：握手挑战（随机数 + 盐）。</summary>
    Challenge = 0x01,

    /// <summary>控制端 → 被控端：认证响应 + 会话参数。</summary>
    Hello = 0x02,

    /// <summary>被控端 → 控制端：认证结果 + 屏幕信息。</summary>
    HelloAck = 0x03,

    /// <summary>被控端 → 控制端：视频数据。</summary>
    Video = 0x10,

    /// <summary>控制端 → 被控端：请求关键帧（丢包/花屏后自愈）。</summary>
    RequestKeyframe = 0x11,

    /// <summary>控制端 → 被控端：切换显示器。</summary>
    SelectMonitor = 0x12,

    /// <summary>控制端 → 被控端：协商帧率与码率（自适应画质）。</summary>
    SetQuality = 0x13,

    /// <summary>控制端 → 被控端：输出尺寸（虚拟分辨率，端侧缩放编码）。</summary>
    SetOutputSize = 0x14,

    /// <summary>控制端 → 被控端：鼠标事件。</summary>
    InputMouse = 0x20,

    /// <summary>控制端 → 被控端：键盘事件。</summary>
    InputKey = 0x21,

    /// <summary>双向：剪贴板文本同步。</summary>
    Clipboard = 0x22,

    /// <summary>控制端 → 被控端：手柄状态。</summary>
    Gamepad = 0x23,

    /// <summary>被控端 → 控制端：输入事件已注入的回执（带控制端的序号与发送时刻，用来量输入延迟）。</summary>
    InputEcho = 0x24,

    /// <summary>被控端 → 控制端：系统控制结果回执（息屏/静音/退出等）。</summary>
    ControlAck = 0x33,

    /// <summary>控制端 → 被控端：往返时延探测。</summary>
    Ping = 0x30,

    /// <summary>被控端 → 控制端：时延探测回显。</summary>
    Pong = 0x31,

    /// <summary>被控端 → 控制端：编码端性能统计。</summary>
    Stats = 0x32,

    /// <summary>控制端 → 被控端：系统控制（息屏、静音、退出被控端…）。</summary>
    Control = 0x34,

    /// <summary>
    /// 控制端 → 被控端：问一次"你现在是几块屏、多少分辨率"。
    /// 只在用户点开虚拟屏下拉时发一条，不做常驻轮询。
    /// </summary>
    QueryDisplay = 0x35,

    /// <summary>被控端 → 控制端：当前显示器与分辨率（QueryDisplay 的回答）。</summary>
    DisplayInfo = 0x36,

    /// <summary>
    /// 控制端 → 被控端：改被控端那块屏的**真实分辨率**（0×0 = 还原成连接前的模式）。
    /// 不是缩放编码，是真的走 ChangeDisplaySettingsEx，应用会重新布局。
    /// </summary>
    SetDisplayMode = 0x37,

    /// <summary>双向：文件传输（目录浏览 / 上传 / 下载）。</summary>
    FileXfer = 0x40,

    /// <summary>双向：正常关闭。</summary>
    Bye = 0x7F,

    // ── 音频链路（方向 B）：消息号只在尾部追加，禁止复用、禁止重排已有编号 ──

    /// <summary>被控端 → 控制端：一帧 48kHz/16bit/2ch/20ms PCM（带序号与采集时刻）。</summary>
    AudioFrame = 0x50,

    /// <summary>被控端 → 控制端：音频流参数协商（采样率/声道/帧长/序号），建流时先发一条。</summary>
    AudioCtl = 0x51,
}

/// <summary>视频编码格式。</summary>
public enum VideoCodec : byte
{
    /// <summary>H.264 Annex-B（由 ffmpeg 硬件编码产生）。</summary>
    H264 = 1,

    /// <summary>原始 BGRA 差分矩形（无 ffmpeg 时的兜底通路）。</summary>
    RawBgra = 2,

    /// <summary>H.265 / HEVC Annex-B（同画质比 H.264 省 30~40% 带宽）。</summary>
    H265 = 3,
}

/// <summary>鼠标动作。</summary>
public enum MouseAction : byte
{
    Move = 0,
    Down = 1,
    Up = 2,
    Wheel = 3,
    HWheel = 4,

    /// <summary>相对移动（游戏视角），X/Y 为增量。</summary>
    MoveRelative = 5,
}

/// <summary>鼠标按键。</summary>
public enum MouseButton : byte
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 3,
    X1 = 4,
    X2 = 5,
}

public sealed class ProtocolException : Exception
{
    public ProtocolException(string message) : base(message) { }
}

/// <summary>
/// 可复用的读缓冲，避免每帧分配大数组。
/// </summary>
public sealed class MessageBuffer
{
    public byte[] Data = new byte[16 * 1024];
    public int Length;
    public MessageType Type;

    public ReadOnlySpan<byte> Span => Data.AsSpan(0, Length);

    public void EnsureCapacity(int size)
    {
        if (Data.Length < size)
        {
            Data = new byte[Math.Max(size, Data.Length * 2)];
        }
    }
}

/// <summary>
/// 带分帧与可选加密的双向消息通道。
/// 加密：AES-256-CTR，逐消息独立 nonce（= 递增序号），收发各用一个计数器，
/// 因此不存在跨消息的状态依赖，任一侧丢帧都不会污染后续解密。
///
/// 写出分两条通道：
/// <list type="bullet">
/// <item><see cref="TryWrite"/>：可靠通道。握手 / 输入 / 控制 / 回执 / 文件 / 心跳一律走这里，
/// 同步写、允许阻塞，保证送达；绝不进可丢队列。</item>
/// <item><see cref="TryWriteStream"/>：可丢流通道。视频 / 音频帧进每连接一条有界队列，
/// 由独立排空线程写出；队列满或写超时丢帧并分类计数，调用方（编码回调 / 读循环）绝不被顶住。</item>
/// </list>
/// 协议格式、消息布局、分片规则两条通道完全一致，只是"写出去"的调度方式不同。
/// </summary>
public sealed class FramedConnection : IDisposable
{
    private readonly Stream _stream;
    private readonly AesCtr? _enc;
    private readonly AesCtr? _dec;
    private readonly bool _leaveOpen;
    private readonly object _writeLock = new();

    // 正在排队/正在进行的可靠写条数（文件分片、控制回执、输入）。
    // 排空线程据此给可靠通道让路：lock 不保证公平，视频帧空转重取锁会把文件通道压到几百 KB/s。
    private int _reliablePending;
    private long _sendSeq;
    private long _recvSeq;
    private long _bytesSent;
    private long _bytesReceived;
    private bool _disposed;

    // ── 可丢流（视频/音频帧）有界队列：独立排空线程，出口拥塞不再反压编码器 / 读循环 ──
    private readonly int _streamCapacity;
    private readonly int _streamWriteTimeoutMs;
    private readonly List<StreamItem> _streamQueue = new();
    private readonly object _streamLock = new();
    private readonly Thread? _streamDrain;
    private volatile bool _streamRunning;
    private volatile bool _streamBroken;
    private long _brokenSinceTicks;

    // 丢帧分类计数：队列满 / 普通写超时(P 帧) / 关键帧写超时(IDR) / 入队前被拒绝(broken、已释放)。
    private long _droppedQueueFull;
    private long _droppedWriteTimeout;
    private long _droppedKeyframeTimeout;
    private long _droppedRejected;

    // 判死状态机：连续 N 次超时才判死；硬 IO 错误立即判死；任一帧成功写出即清零。
    private const int MaxConsecutiveFailures = 3;
    private int _consecutiveFailures;

    // 自适应带宽估算（字节/秒），用于按帧大小放宽大帧（IDR）的写超时阈值。
    private const long DefaultEstBps = 1_000_000;
    private long _estBps = DefaultEstBps;
    private long _lastThroughputTicks;
    private long _lastThroughputBytes;

    // ── 压测 / 验收钩子（默认全关，0 = 不注入）。只节流排空线程的写出节奏，不进协议格式。 ──
    private static volatile int _testInjectWriteDelayMs = ReadEnvInt("LR_INJECT_DELAY_MS", 0);
    private static long _testInjectRateLimitBps = ReadEnvLong("LR_INJECT_RATE_BPS", 0);
    private long _testBucketBytes;
    private long _testBucketTicks;

    /// <summary>测试闸门：排空线程在取到帧之后、进写锁之前回调一次；单测用来把排空线程钉住且不占写锁。</summary>
    internal Action? TestDrainGate { get; set; }

    public FramedConnection(Stream stream, byte[]? key, bool leaveOpen = false,
        int? streamQueueCapacity = null, int? streamWriteTimeoutMs = null)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _leaveOpen = leaveOpen;
        _streamCapacity = ResolveInt("LR_STREAM_QUEUE", streamQueueCapacity, 8, 1, 256);
        _streamWriteTimeoutMs = ResolveInt("LR_STREAM_WRITETIMEOUT_MS", streamWriteTimeoutMs, 30, 1, 10_000);
        if (key != null)
        {
            if (key.Length != 32) throw new ArgumentException("会话密钥必须为 32 字节", nameof(key));
            _enc = new AesCtr(key);
            _dec = new AesCtr(key);
        }

        Log.Info($"[通道] 可丢流队列容量={_streamCapacity} 写超时基线={_streamWriteTimeoutMs}ms"
                 + $" 注入延迟={_testInjectWriteDelayMs}ms 限速={_testInjectRateLimitBps}bps");

        _streamRunning = true;
        _streamDrain = new Thread(StreamDrainLoop) { IsBackground = true, Name = "stream-drain" };
        _streamDrain.Start();
    }

    /// <summary>环境变量优先，其次构造参数，最后取默认值；夹到 [min, max]。</summary>
    private static int ResolveInt(string envName, int? configured, int defaultValue, int min, int max)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable(envName), out int envValue))
        {
            return Math.Clamp(envValue, min, max);
        }
        return Math.Clamp(configured ?? defaultValue, min, max);
    }

    private static int ReadEnvInt(string envName, int defaultValue)
    {
        return int.TryParse(Environment.GetEnvironmentVariable(envName), out int v) && v >= 0 ? v : defaultValue;
    }

    private static long ReadEnvLong(string envName, long defaultValue)
    {
        return long.TryParse(Environment.GetEnvironmentVariable(envName), out long v) && v >= 0 ? v : defaultValue;
    }

    public bool IsEncrypted => _enc != null;

    public long BytesSent => Interlocked.Read(ref _bytesSent);

    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    /// <summary>队列里还压着多少条可丢流消息（排障 / 统计用）。</summary>
    public int StreamQueuedCount { get { lock (_streamLock) return _streamQueue.Count; } }

    /// <summary>队列里还压着多少条关键帧（IDR）；用于核对 IDR 未被满队策略挤掉。</summary>
    public int StreamQueuedKeyframes
    {
        get { lock (_streamLock) { int n = 0; foreach (var q in _streamQueue) if (q.Keyframe) n++; return n; } }
    }

    /// <summary>写出侧是否已被判死（连续超时达阈值或硬 IO 错误；判死后由会话层走重建 / 重连，不在通道内静默等死）。</summary>
    public bool IsStreamBroken => _streamBroken;

    /// <summary>写出侧已判死持续的秒数；未判死返回 0。</summary>
    public int StreamBrokenSeconds =>
        _streamBroken && _brokenSinceTicks != 0
            ? (int)Math.Max(0, (Environment.TickCount64 - _brokenSinceTicks) / 1000)
            : 0;

    /// <summary>取出并清零"队列满"丢弃计数（统计行用）。</summary>
    public long TakeDroppedQueueFull() => Interlocked.Exchange(ref _droppedQueueFull, 0);

    /// <summary>取出并清零"普通写超时 / P 帧失败"丢弃计数（统计行用）。</summary>
    public long TakeDroppedWriteTimeout() => Interlocked.Exchange(ref _droppedWriteTimeout, 0);

    /// <summary>取出并清零"关键帧（IDR）写超时"丢弃计数，与普通 P 帧超时分开看。</summary>
    public long TakeDroppedKeyframeTimeout() => Interlocked.Exchange(ref _droppedKeyframeTimeout, 0);

    /// <summary>取出并清零"入队前被拒绝（通道已判死 / 已释放）"丢弃计数，避免日志出现假 0。</summary>
    public long TakeDroppedRejected() => Interlocked.Exchange(ref _droppedRejected, 0);

    /// <summary>【压测钩子】排空线程每条消息写出前额外 sleep 的毫秒数；0 = 关闭。仅验收出口拥塞用。</summary>
    public static int TestInjectWriteDelayMs
    {
        get => _testInjectWriteDelayMs;
        set => _testInjectWriteDelayMs = Math.Max(0, value);
    }

    /// <summary>【压测钩子】排空出口限速字节/秒；0 = 不限。粗粒度令牌桶，仅验收出口拥塞用。</summary>
    public static long TestInjectRateLimitBps
    {
        get => Interlocked.Read(ref _testInjectRateLimitBps);
        set => Interlocked.Exchange(ref _testInjectRateLimitBps, Math.Max(0, value));
    }

    /// <summary>视频 / 音频帧属于可丢流；其余消息（握手 / 输入 / 控制 / 回执 / 文件 / 心跳）必须走可靠通道。</summary>
    public static bool IsStreamable(MessageType type) =>
        type is MessageType.Video or MessageType.AudioFrame;

    /// <summary>
    /// 可靠通道：同步发送一条消息，允许被出口阻塞（控制 / 输入 / 握手 / 文件消息必须送达，
    /// 绝不进可丢队列）。返回 false 表示对端已断开。
    /// </summary>
    public bool TryWrite(MessageType type, ReadOnlySpan<byte> payload)
    {
        if (_disposed) return false;

        // 可靠通道排队标记：排空线程据此给可靠写让路（见 StreamDrainLoop 里的让路循环）。
        // 现场依据（2026-12-18 MENGYAN）：推 92MB 单文件包时，文件分片每片都要抢 _writeLock，
        // 而排空线程是"写一帧→立刻重取锁"的空转，lock 不保证公平，文件通道被压到 ~200KB/s，
        // 300 秒都传不完（表现为"上传超时"）。先计数、进锁、出锁清零。
        Interlocked.Increment(ref _reliablePending);
        try
        {
            // 视频帧、心跳、统计来自不同线程，必须串行化，否则会出现交错的半包；
            // AesCtr 内部复用计数 / 密钥流缓冲，加密也必须在这把锁内完成。
            lock (_writeLock)
            {
                if (_disposed) return false;
                byte[]? buf = null;
                try
                {
                    buf = BuildEncryptedFrameLocked(type, payload, out int total);
                    WriteToStream(buf, total);
                    Interlocked.Add(ref _bytesSent, total);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
                {
                    return false;
                }
                finally
                {
                    // BuildEncryptedFrameLocked 在加密抛异常时已自行归还池缓冲，这里只在成功借到时还。
                    if (buf != null) ArrayPool<byte>.Shared.Return(buf);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _reliablePending);
        }
    }

    /// <summary>
    /// 可丢流通道：视频 / 音频帧入每连接一条有界队列，由独立排空线程写出，<b>绝不阻塞调用方</b>。
    /// 队列满时优先挤掉<b>最旧的非关键帧</b>；队列里只剩关键帧时宁丢新来的，也不把 IDR 丢穿。
    /// 写超时 / 写出失败分类计数。顺序保持 FIFO，不允许乱序。
    /// </summary>
    /// <param name="type">只允许 <see cref="MessageType.Video"/> / <see cref="MessageType.AudioFrame"/>。</param>
    /// <param name="payload">消息体（与 <see cref="TryWrite"/> 同一套布局）。</param>
    /// <param name="keyframe">是否关键帧（IDR）；关键帧不参与被挤。</param>
    /// <returns>true = 已入队；false = 本条被拒绝（已计数：队列满 / 通道拒绝）。</returns>
    public bool TryWriteStream(MessageType type, ReadOnlySpan<byte> payload, bool keyframe = false)
    {
        if (_disposed || _streamBroken)
        {
            Interlocked.Increment(ref _droppedRejected);
            return false;
        }

        // 流队列只存明文载荷；分帧与加密必须推迟到排空线程真正写出时、
        // 在 _writeLock 内完成。否则会出现：视频线程先拿到序号 N 但因排队未写出，
        // 可靠通道的控制回执拿到 N+1 立刻写出 → 对端按接收顺序用 N 解密回执，
        // 控制回执/输入回执随机变成乱码（表现为 ControlAck 消息体长度不足、
        // 关键帧请求丢失），并让后续所有帧的序号整体错位。
        byte[] buf = ArrayPool<byte>.Shared.Rent(Math.Max(1, payload.Length));
        payload.CopyTo(buf);

        lock (_streamLock)
        {
            if (_disposed || _streamBroken)
            {
                ArrayPool<byte>.Shared.Return(buf);
                Interlocked.Increment(ref _droppedRejected);
                return false;
            }

            if (_streamQueue.Count >= _streamCapacity)
            {
                // 优先从队头找最旧的非关键帧挤掉；找不到（队列里只剩 IDR）就丢新来的。
                int victim = -1;
                for (int i = 0; i < _streamQueue.Count; i++)
                {
                    if (!_streamQueue[i].Keyframe) { victim = i; break; }
                }

                if (victim < 0)
                {
                    ArrayPool<byte>.Shared.Return(buf);
                    Interlocked.Increment(ref _droppedQueueFull);
                    return false;
                }

                var old = _streamQueue[victim];
                _streamQueue.RemoveAt(victim);
                ArrayPool<byte>.Shared.Return(old.Payload);
                Interlocked.Increment(ref _droppedQueueFull);
            }

            _streamQueue.Add(new StreamItem { Type = type, Payload = buf, Length = payload.Length, Keyframe = keyframe });
            Monitor.Pulse(_streamLock);
            return true;
        }
    }

    private enum FailureKind { None, Timeout, Hard }

    /// <summary>
    /// 排空线程：逐条把可丢流消息写出去。
    /// 判死状态机：单次超时只丢当前帧并计数，通道继续跑；累计 <see cref="MaxConsecutiveFailures"/> 次超时，
    /// 或一次硬 IO 错误，才置 <see cref="_streamBroken"/> 交给会话层重建 / 重连；一帧成功写出即将连续失败计数归零。
    /// </summary>
    private void StreamDrainLoop()
    {
        while (_streamRunning)
        {
            StreamItem? item = null;
            lock (_streamLock)
            {
                while (_streamQueue.Count == 0 && _streamRunning)
                {
                    if (!Monitor.Wait(_streamLock, 500)) break;
                }
                if (_streamQueue.Count > 0)
                {
                    item = _streamQueue[0];
                    _streamQueue.RemoveAt(0);
                }
            }

            if (item == null) continue;

            // 可靠通道优先：文件上传/下载的每个分片都要抢同一把 _writeLock，而排空线程是
            // "写一帧 → 立刻重取锁" 的空转，C# 的 lock 不保证公平，实测（2026-12-18 MENGYAN
            // 推 92MB 包）文件通道被压到 ~200KB/s，300 秒传不完，还连带把发送通道判死触发自愈重建。
            // 这里在写帧之前给可靠写让路：有可靠写在排队就睡 1ms，单帧最多让 200ms。
            // 关键帧（IDR）不让路：画面可以从缺 P 帧恢复，但不能长时间没有 IDR。
            if (!item.Keyframe && Volatile.Read(ref _reliablePending) > 0)
            {
                long yieldStart = Environment.TickCount64;
                while (Volatile.Read(ref _reliablePending) > 0
                       && Environment.TickCount64 - yieldStart < 200)
                {
                    Thread.Sleep(1);
                }
            }

            // 诊断钩子放在写锁之外：只节流排空线程，不连带顶住可靠通道。
            // 注意：限速期间共享 TCP 发送缓冲仍可能反压到可靠通道，这是验收钩子的固有副作用，仅供压测。
            TestDrainGate?.Invoke();
            ApplyDiagnosticHook(item.Length);

            bool returned = false;
            try
            {
                FailureKind kind = FailureKind.None;
                bool ok = false;
                lock (_writeLock)
                {
                    if (_disposed)
                    {
                        kind = FailureKind.Hard;
                    }
                    else if (!_streamBroken)
                    {
                        (ok, kind) = WriteItem(item);
                    }
                    else
                    {
                        kind = FailureKind.Hard;
                    }
                }

                ArrayPool<byte>.Shared.Return(item.Payload);
                returned = true;

                if (ok)
                {
                    OnSuccess();
                    continue;
                }

                RecordFailure(item, kind);

                if (_consecutiveFailures >= MaxConsecutiveFailures)
                {
                    EnterBroken();
                    AbandonQueue();
                }
            }
            catch (Exception ex)
            {
                // 排空线程是唯一写视频的线程：让它静默死掉，连接就退化成"有流量没画面"的僵尸，
                // 而客户端只会表现为反复重连。未预期异常一律记硬错误，判死通道交会话层重建。
                Log.Error($"[通道] 排空线程异常（判死通道交给会话重建）：{ex.GetType().Name} {ex.Message}");
                if (!returned)
                {
                    try { ArrayPool<byte>.Shared.Return(item.Payload); } catch { /* 归还未必成功，不影响判死 */ }
                }
                EnterBroken();
                AbandonQueue();
            }
        }
    }

    /// <summary>持写锁写一帧；超时 / 可恢复 IO 异常按 <see cref="FailureKind"/> 分类。不在字节层重试——超时可能已写进半包，重发会破坏协议帧边界。</summary>
    private (bool ok, FailureKind kind) WriteItem(StreamItem item)
    {
        int timeoutMs = FrameTimeoutMs(item);
        byte[]? frame = null;
        int total = 0;
        try
        {
            if (_stream is System.Net.Sockets.NetworkStream ns)
            {
                ns.WriteTimeout = timeoutMs;
            }
            // 序号分配、加密、写出必须在同一把 _writeLock 内连续完成，保证线上顺序==序号顺序。
            frame = BuildEncryptedFrameLocked(item.Type, item.Payload.AsSpan(0, item.Length), out total);
            WriteToStream(frame, total);
            Interlocked.Add(ref _bytesSent, total);
            return (true, FailureKind.None);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            return (false, IsTimeout(ex) ? FailureKind.Timeout : FailureKind.Hard);
        }
        catch
        {
            return (false, FailureKind.Hard);
        }
        finally
        {
            if (frame != null) ArrayPool<byte>.Shared.Return(frame);
            if (_stream is System.Net.Sockets.NetworkStream ns2)
            {
                // NetworkStream.WriteTimeout 只接受 Timeout.Infinite(-1) 或 >0：赋 0 抛
                // ArgumentOutOfRangeException，而抛出点在 finally 里，会盖掉上面的 return 并杀死
                // StreamDrainLoop 线程。真机症状：握手瞬间断链、画面 0 fps、客户端反复重连。
                try { ns2.WriteTimeout = System.Threading.Timeout.Infinite; }
                catch (Exception ex) when (ex is ArgumentOutOfRangeException or ObjectDisposedException or System.IO.IOException)
                {
                    Log.Warn($"[通道] 恢复写超时失败：{ex.GetType().Name} {ex.Message}");
                }
            }
        }
    }

    /// <summary>按帧大小与自适应带宽估算写超时阈值：max(基线, 帧字节/带宽×1000×1.5)，夹到 [10ms, 5s]，给大 IDR 留足时间。</summary>
    private int FrameTimeoutMs(StreamItem item)
    {
        long bps = Math.Max(100_000, Interlocked.Read(ref _estBps));
        long bySize = (long)Math.Ceiling((item.Length + ProtocolInfo.HeaderSize) * 1000.0 / bps * 1.5);
        return (int)Math.Clamp(Math.Max(_streamWriteTimeoutMs, bySize), 10, 5000);
    }

    private static bool IsTimeout(Exception ex)
    {
        if (ex is System.Net.Sockets.SocketException se)
        {
            return se.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut;
        }
        if (ex.InnerException is System.Net.Sockets.SocketException inner)
        {
            return inner.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut;
        }
        return false;
    }

    private void RecordFailure(StreamItem item, FailureKind kind)
    {
        // 硬错误直接拉满连续计数，不必再等 3 次；超时按次累加，成功写出后归零。
        _consecutiveFailures = kind == FailureKind.Hard
            ? MaxConsecutiveFailures
            : _consecutiveFailures + 1;

        if (item.Keyframe)
        {
            Interlocked.Increment(ref _droppedKeyframeTimeout);
        }
        else
        {
            Interlocked.Increment(ref _droppedWriteTimeout);
        }
    }

    private void OnSuccess()
    {
        _consecutiveFailures = 0;

        long now = Environment.TickCount64;
        if (_lastThroughputTicks == 0)
        {
            _lastThroughputTicks = now;
            _lastThroughputBytes = Interlocked.Read(ref _bytesSent);
            return;
        }

        long elapsed = now - _lastThroughputTicks;
        if (elapsed < 200) return;

        long total = Interlocked.Read(ref _bytesSent);
        long rate = (total - _lastThroughputBytes) * 1000 / elapsed;
        if (rate > 0)
        {
            long est = (long)(0.7 * Interlocked.Read(ref _estBps) + 0.3 * rate);
            Interlocked.Exchange(ref _estBps, Math.Max(100_000, est));
        }
        _lastThroughputTicks = now;
        _lastThroughputBytes = total;
    }

    private void EnterBroken()
    {
        _streamBroken = true;
        _brokenSinceTicks = Environment.TickCount64;
    }

    /// <summary>判死后放弃队列里剩余帧：归还缓冲并计入拒绝计数，不继续往死连接上塞。</summary>
    private void AbandonQueue()
    {
        lock (_streamLock)
        {
            foreach (var q in _streamQueue)
            {
                ArrayPool<byte>.Shared.Return(q.Payload);
                Interlocked.Increment(ref _droppedRejected);
            }
            _streamQueue.Clear();
        }
    }

    /// <summary>
    /// 在 <see cref="_writeLock"/> 内构造一帧"头 + 加密体"。返回池借缓冲，长度由 <paramref name="total"/> 带出。
    /// 加密抛异常时在此方法内归还池缓冲再外抛，避免泄漏。
    /// </summary>
    private byte[] BuildEncryptedFrameLocked(MessageType type, ReadOnlySpan<byte> payload, out int total)
    {
        total = ProtocolInfo.HeaderSize + payload.Length;
        byte[] buf = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            buf[0] = (byte)type;
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(1, 4), payload.Length);
            if (payload.Length > 0)
            {
                payload.CopyTo(buf.AsSpan(ProtocolInfo.HeaderSize));
            }

            if (_enc != null && payload.Length > 0)
            {
                _enc.Transform(buf.AsSpan(ProtocolInfo.HeaderSize, payload.Length),
                    unchecked((ulong)Interlocked.Increment(ref _sendSeq)));
            }
            return buf;
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buf);
            throw;
        }
    }

    /// <summary>把已成型的一帧写到流上（调用方已持 <see cref="_writeLock"/>）。</summary>
    private void WriteToStream(byte[] buf, int total)
    {
        _stream.Write(buf, 0, total);
        _stream.Flush();
    }

    /// <summary>压测钩子：写出前的额外延迟 / 粗粒度令牌桶限速。默认配置下两次调用都是空操作。</summary>
    private void ApplyDiagnosticHook(int frameLength)
    {
        if (_testInjectWriteDelayMs > 0)
        {
            Thread.Sleep(_testInjectWriteDelayMs);
        }

        long bps = Interlocked.Read(ref _testInjectRateLimitBps);
        if (bps <= 0) return;

        long now = Environment.TickCount64;
        if (_testBucketTicks == 0)
        {
            _testBucketTicks = now;
            _testBucketBytes = bps;
        }

        RefillBucket(bps, now);
        while (_testBucketBytes < frameLength && _streamRunning)
        {
            Thread.Sleep(20);
            RefillBucket(bps, Environment.TickCount64);
        }
        _testBucketBytes -= frameLength;
    }

    private void RefillBucket(long bps, long now)
    {
        long elapsedMs = now - _testBucketTicks;
        if (elapsedMs <= 0) return;
        _testBucketBytes += bps * elapsedMs / 1000;
        if (_testBucketBytes > bps) _testBucketBytes = bps;
        _testBucketTicks = now;
    }

    private sealed class StreamItem
    {
        public MessageType Type;
        public byte[] Payload = null!;
        public int Length;
        public bool Keyframe;
    }

    /// <summary>读取一条消息。返回 false 表示对端已关闭连接。</summary>
    public bool TryRead(MessageBuffer target)
    {
        if (_disposed) return false;

        Span<byte> header = stackalloc byte[ProtocolInfo.HeaderSize];
        if (!ReadExact(header)) return false;

        var type = (MessageType)header[0];
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(1, 4));
        if (length < 0 || length > ProtocolInfo.MaxMessage)
        {
            throw new ProtocolException($"非法的消息长度 {length}");
        }

        target.EnsureCapacity(length);
        if (length > 0 && !ReadExact(target.Data.AsSpan(0, length))) return false;

        if (_dec != null && length > 0)
        {
            _dec.Transform(target.Data.AsSpan(0, length),
                unchecked((ulong)Interlocked.Increment(ref _recvSeq)));
        }

        target.Type = type;
        target.Length = length;
        Interlocked.Add(ref _bytesReceived, length + ProtocolInfo.HeaderSize);
        return true;
    }

    private bool ReadExact(Span<byte> dst)
    {
        int offset = 0;
        while (offset < dst.Length)
        {
            int read;
            try
            {
                read = _stream.Read(dst.Slice(offset));
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
            {
                return false;
            }

            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _streamRunning = false;

        // 唤醒排空线程并给它一个收尾窗口；后台线程，join 不上也不拖住退出路径。
        lock (_streamLock) Monitor.Pulse(_streamLock);
        try { _streamDrain?.Join(500); } catch { /* 忽略收尾异常 */ }

        lock (_streamLock)
        {
            foreach (var q in _streamQueue) ArrayPool<byte>.Shared.Return(q.Payload);
            _streamQueue.Clear();
        }

        _enc?.Dispose();
        _dec?.Dispose();
        if (_leaveOpen) return;
        try { _stream.Dispose(); } catch { /* 忽略关闭异常 */ }
    }
}

/// <summary>
/// AES-256-CTR。计数器块 = nonce(8B LE) || 块序号(8B LE)。
/// </summary>
internal sealed class AesCtr : IDisposable
{
    private readonly Aes _aes;
    private readonly ICryptoTransform _ecb;
    private byte[] _counter = Array.Empty<byte>();
    private byte[] _keystream = Array.Empty<byte>();

    public AesCtr(byte[] key)
    {
        _aes = Aes.Create();
        _aes.Mode = CipherMode.ECB;
        _aes.Padding = PaddingMode.None;
        _aes.Key = key;
        _ecb = _aes.CreateEncryptor();
    }

    public void Transform(Span<byte> data, ulong nonce)
    {
        if (data.Length == 0) return;

        int blocks = (data.Length + 15) >> 4;
        int needed = blocks * 16;
        if (_counter.Length < needed)
        {
            _counter = new byte[needed];
            _keystream = new byte[needed];
        }

        var counter = _counter.AsSpan(0, needed);
        for (int i = 0; i < blocks; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(counter.Slice(i * 16, 8), nonce);
            BinaryPrimitives.WriteUInt64LittleEndian(counter.Slice(i * 16 + 8, 8), (ulong)i);
        }

        if (_ecb.TransformBlock(_counter, 0, needed, _keystream, 0) != needed)
        {
            throw new CryptographicException("AES-CTR keystream 生成失败");
        }

        XorInPlace(data, _keystream.AsSpan(0, data.Length));
    }

    private static void XorInPlace(Span<byte> data, ReadOnlySpan<byte> key)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && data.Length >= Vector<byte>.Count)
        {
            var vd = MemoryMarshal.Cast<byte, Vector<byte>>(data);
            var vk = MemoryMarshal.Cast<byte, Vector<byte>>(key);
            int n = Math.Min(vd.Length, vk.Length);
            for (int j = 0; j < n; j++)
            {
                vd[j] ^= vk[j];
            }
            i = n * Vector<byte>.Count;
        }

        for (; i < data.Length; i++)
        {
            data[i] ^= key[i];
        }
    }

    public void Dispose()
    {
        _ecb.Dispose();
        _aes.Dispose();
    }
}

/// <summary>可变长写缓冲，避免每次都 new byte[]。</summary>
public sealed class SpanWriter
{
    private byte[] _buffer;
    private int _length;

    public SpanWriter(int capacity = 256)
    {
        _buffer = new byte[Math.Max(16, capacity)];
    }

    public int Length => _length;

    public ReadOnlySpan<byte> Span => _buffer.AsSpan(0, _length);

    public byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();

    public void Reset() => _length = 0;

    private void Ensure(int extra)
    {
        if (_length + extra <= _buffer.Length) return;
        int size = _buffer.Length;
        while (size < _length + extra) size *= 2;
        Array.Resize(ref _buffer, size);
    }

    public void U8(byte value)
    {
        Ensure(1);
        _buffer[_length++] = value;
    }

    public void U16(ushort value)
    {
        Ensure(2);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_length, 2), value);
        _length += 2;
    }

    public void I16(short value) => U16(unchecked((ushort)value));

    public void U32(uint value)
    {
        Ensure(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length, 4), value);
        _length += 4;
    }

    public void I32(int value) => U32(unchecked((uint)value));

    public void U64(ulong value)
    {
        Ensure(8);
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_length, 8), value);
        _length += 8;
    }

    public void I64(long value) => U64(unchecked((ulong)value));

    public void Bytes(ReadOnlySpan<byte> value)
    {
        Ensure(value.Length);
        value.CopyTo(_buffer.AsSpan(_length));
        _length += value.Length;
    }

    /// <summary>带 4 字节长度前缀的字节块。</summary>
    public void Blob(ReadOnlySpan<byte> value)
    {
        U32((uint)value.Length);
        Bytes(value);
    }

    /// <summary>带 2 字节长度前缀的 UTF-8 字符串。</summary>
    public void Str(string value)
    {
        int count = Encoding.UTF8.GetByteCount(value);
        if (count > ushort.MaxValue) count = ushort.MaxValue;
        U16((ushort)count);
        Ensure(count);
        Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_length, count));
        _length += count;
    }
}

/// <summary>只读解析器，越界即抛协议异常。</summary>
public ref struct SpanReader
{
    private readonly ReadOnlySpan<byte> _span;
    private int _position;

    public SpanReader(ReadOnlySpan<byte> span)
    {
        _span = span;
        _position = 0;
    }

    public int Remaining => _span.Length - _position;

    /// <summary>载荷总长度（只读）。</summary>
    public int Length => _span.Length;

    /// <summary>当前读取位置（只读）。</summary>
    public int Position => _position;

    /// <summary>窥探 count 字节，不推进位置；越界返回空 span，不抛异常。</summary>
    public ReadOnlySpan<byte> Peek(int count)
    {
        if (count < 0 || _position + count > _span.Length) return default;
        return _span.Slice(_position, count);
    }

    /// <summary>
    /// 窥探一个带 U16 长度前缀的字符串头：长度合法、边界内才返回字节切片；
    /// 不推进位置、不抛异常。名字合法性由调用方配合 <see cref="IsPrintableDeviceName"/> 校验。
    /// </summary>
    public bool TryPeekStrHeader(out int length, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        length = 0;
        if (Remaining < 2) return false;
        length = BinaryPrimitives.ReadUInt16LittleEndian(_span.Slice(_position, 2));
        if (_position + 2 + length > _span.Length) return false;
        bytes = _span.Slice(_position + 2, length);
        return true;
    }

    /// <summary>把位置复位到 [0, Length] 区间内（仅供双布局探测回退使用，不复用为通用写接口）。</summary>
    public void Restore(int position)
    {
        if (position < 0) position = 0;
        if (position > _span.Length) position = _span.Length;
        _position = position;
    }

    /// <summary>设备名可打印校验：非空、不超上限、无 NUL/控制字符、UTF-8 严格可解码、字符集合法。纯托管。</summary>
    public static bool IsPrintableDeviceName(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty || utf8.Length > 32) return false;
        string s;
        try
        {
            s = new UTF8Encoding(false, true).GetString(utf8);
        }
        catch (ArgumentException)
        {
            return false;
        }
        if (s.Length == 0) return false;
        foreach (var c in s)
        {
            if (char.IsControl(c)) return false;
            if (!(char.IsLetterOrDigit(c) || c == '.' || c == '\\' || c == '-' || c == ':' || c == '_' || c == ' '))
            {
                return false;
            }
        }
        return true;
    }

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || _position + count > _span.Length)
        {
            throw new ProtocolException("消息体长度不足");
        }
        var slice = _span.Slice(_position, count);
        _position += count;
        return slice;
    }

    public byte U8() => Take(1)[0];

    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    public short I16() => unchecked((short)U16());

    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public int I32() => unchecked((int)U32());

    public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

    public long I64() => unchecked((long)U64());

    public ReadOnlySpan<byte> Bytes(int count) => Take(count);

    public ReadOnlySpan<byte> Rest() => Take(Remaining);

    public string Str() => Encoding.UTF8.GetString(Take(U16()));

    public ReadOnlySpan<byte> Blob() => Take(checked((int)U32()));
}

/// <summary>握手认证相关。</summary>
public static class Auth
{
    /// <summary>由口令 + 盐派生 32 字节会话密钥。</summary>
    public static byte[] DeriveKey(string token, ReadOnlySpan<byte> salt)
    {
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(Normalize(token)),
            salt,
            ProtocolInfo.KdfIterations,
            HashAlgorithmName.SHA256,
            32);
    }

    /// <summary>
    /// 连接码归一化：忽略分隔符与大小写，让界面上显示的 ABCD-1234
    /// 和用户手输的 abcd1234 归一到同一个密钥。
    /// </summary>
    public static string Normalize(string token)
    {
        if (string.IsNullOrEmpty(token)) return string.Empty;

        var chars = new char[token.Length];
        int count = 0;
        foreach (char c in token)
        {
            if (c == '-' || c == ' ' || c == '_' || c == '\t' || c == '\r' || c == '\n') continue;
            chars[count++] = char.ToUpperInvariant(c);
        }
        return new string(chars, 0, count);
    }

    /// <summary>计算认证响应。</summary>
    public static byte[] ComputeResponse(byte[] sessionKey, ReadOnlySpan<byte> nonce)
    {
        return HMACSHA256.HashData(sessionKey, nonce);
    }

    /// <summary>恒定时间比较，避免时序侧信道。</summary>
    public static bool FixedEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>生成易读的随机连接码（去掉易混淆字符）。</summary>
    public static string GenerateCode(int length = 8)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<byte> random = stackalloc byte[length];
        RandomNumberGenerator.Fill(random);
        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = alphabet[random[i] % alphabet.Length];
        }
        return new string(chars);
    }
}
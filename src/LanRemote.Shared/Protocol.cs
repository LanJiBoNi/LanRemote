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
/// </summary>
public sealed class FramedConnection : IDisposable
{
    private readonly Stream _stream;
    private readonly AesCtr? _enc;
    private readonly AesCtr? _dec;
    private readonly bool _leaveOpen;
    private readonly object _writeLock = new();
    private long _sendSeq;
    private long _recvSeq;
    private long _bytesSent;
    private long _bytesReceived;
    private bool _disposed;

    public FramedConnection(Stream stream, byte[]? key, bool leaveOpen = false)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _leaveOpen = leaveOpen;
        if (key != null)
        {
            if (key.Length != 32) throw new ArgumentException("会话密钥必须为 32 字节", nameof(key));
            _enc = new AesCtr(key);
            _dec = new AesCtr(key);
        }
    }

    public bool IsEncrypted => _enc != null;

    public long BytesSent => Interlocked.Read(ref _bytesSent);

    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    /// <summary>发送一条消息。返回 false 表示对端已断开。</summary>
    public bool TryWrite(MessageType type, ReadOnlySpan<byte> payload)
    {
        if (_disposed) return false;

        // 视频帧、心跳、统计来自不同线程，必须串行化，否则会出现交错的半包
        lock (_writeLock)
        {
            int total = ProtocolInfo.HeaderSize + payload.Length;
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

                _stream.Write(buf, 0, total);
                _stream.Flush();
                Interlocked.Add(ref _bytesSent, total);
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
            {
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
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
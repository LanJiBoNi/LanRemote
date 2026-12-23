using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LanRemote.Agent.Input.Hid;

/// <summary>
/// 内核 VHF 虚拟 HID 设备的用户态出口（<c>\\.\LanRemoteVhid</c>）。
///
/// 一条报文一次 WriteFile：不经过 SendInput / mouse_event，事件在 Raw Input 队列里
/// 就是"这台 HID 设备发上来的"，游戏（Raw Input / DirectInput）才能收到。
/// 报文布局见 tools/VirtualHid/Public.h，与驱动严格一一对应：
///   ID 1 键盘      9 字节：修饰键 + 保留 + 6 个 usage
///   ID 2 相对鼠标  8 字节：按键 + int16 dx + int16 dy + int8 滚轮 + int8 横滚
///   ID 3 绝对鼠标  8 字节：按键 + uint16 x + uint16 y + int8 滚轮 + int8 横滚
///
/// 驱动没装 / 被卸载 / 句柄被占用时 TryOpen 返回 null，调用方回退到老的注入路径，
/// 所以这个类永远不能让"没装驱动"变成"键鼠不能用"。
/// </summary>
public sealed class VirtualHidDevice : IDisposable
{
    public const string DevicePath = @"\\.\LanRemoteVhid";

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

    /// <summary>CTL_CODE(0x8000, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS)</summary>
    private const uint IoctlStats = 0x80002004;

    private const byte ReportKeyboard = 1;
    private const byte ReportMouse = 2;
    private const byte ReportMouseAbs = 3;

    private readonly SafeFileHandle _handle;
    private readonly object _gate = new();
    private readonly byte[] _buf = new byte[9];   // 复用，250Hz 下不产生垃圾

    private long _sent;
    private long _failed;

    private VirtualHidDevice(SafeFileHandle handle) => _handle = handle;

    /// <summary>打开虚拟 HID 设备；驱动不在就返回 null（不抛异常）。</summary>
    public static VirtualHidDevice? TryOpen()
    {
        // 排查用：LANREMOTE_NO_VHID=1 强制走老路径（对比两种后端的差异）
        if (Environment.GetEnvironmentVariable("LANREMOTE_NO_VHID") == "1")
        {
            return null;
        }

        try
        {
            var handle = CreateFileW(DevicePath, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);

            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }

            return new VirtualHidDevice(handle);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 轻量只读探测设备是否在位：打开后立即关闭，不保留句柄、不与注入器句柄冲突。
    /// 握手 ack 时注入器尚未创建，用它在握手前判定后端并上报；驱动不在/被占用/环境变量强制时返回 false。
    /// </summary>
    public static bool IsDevicePresent()
    {
        if (Environment.GetEnvironmentVariable("LANREMOTE_NO_VHID") == "1") return false;

        try
        {
            var probe = CreateFileW(DevicePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
            if (probe.IsInvalid)
            {
                probe.Dispose();
                return false;
            }
            probe.Dispose();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool IsOpen => !_handle.IsInvalid;

    public long Sent => Interlocked.Read(ref _sent);
    public long Failed => Interlocked.Read(ref _failed);

    /// <summary>键盘报文：修饰键位图 + 最多 6 个同时按下的 usage。</summary>
    public bool KeyReport(byte modifiers, ReadOnlySpan<byte> keys)
    {
        lock (_gate)
        {
            if (!IsOpen) return false;

            _buf[0] = ReportKeyboard;
            _buf[1] = modifiers;
            _buf[2] = 0;
            for (int i = 0; i < 6; i++)
            {
                _buf[3 + i] = i < keys.Length ? keys[i] : (byte)0;
            }

            return Write(9);
        }
    }

    /// <summary>相对鼠标报文：位移是"设备计数"，游戏读 Raw Input 拿到的就是它。</summary>
    public bool MouseRelative(byte buttons, int dx, int dy, int wheel, int hwheel)
    {
        lock (_gate)
        {
            if (!IsOpen) return false;

            _buf[0] = ReportMouse;
            _buf[1] = buttons;
            _buf[2] = (byte)(dx & 0xFF);
            _buf[3] = (byte)((dx >> 8) & 0xFF);
            _buf[4] = (byte)(dy & 0xFF);
            _buf[5] = (byte)((dy >> 8) & 0xFF);
            _buf[6] = (byte)(sbyte)Math.Clamp(wheel, -127, 127);
            _buf[7] = (byte)(sbyte)Math.Clamp(hwheel, -127, 127);

            return Write(8);
        }
    }

    /// <summary>绝对鼠标报文：x/y 为 0..32767（主显示器）。</summary>
    public bool MouseAbsolute(byte buttons, int x, int y, int wheel, int hwheel)
    {
        lock (_gate)
        {
            if (!IsOpen) return false;

            int ax = Math.Clamp(x, 0, 32767);
            int ay = Math.Clamp(y, 0, 32767);

            _buf[0] = ReportMouseAbs;
            _buf[1] = buttons;
            _buf[2] = (byte)(ax & 0xFF);
            _buf[3] = (byte)((ax >> 8) & 0xFF);
            _buf[4] = (byte)(ay & 0xFF);
            _buf[5] = (byte)((ay >> 8) & 0xFF);
            _buf[6] = (byte)(sbyte)Math.Clamp(wheel, -127, 127);
            _buf[7] = (byte)(sbyte)Math.Clamp(hwheel, -127, 127);

            return Write(8);
        }
    }

    private bool Write(int length)
    {
        if (!WriteFile(_handle, _buf, length, out int written, IntPtr.Zero) || written != length)
        {
            Interlocked.Increment(ref _failed);
            return false;
        }

        Interlocked.Increment(ref _sent);
        return true;
    }

    /// <summary>驱动侧统计（提交 / 丢弃 / 合并 / 队列深度），用来判断瓶颈在哪。</summary>
    public bool TryGetStats(out uint submitted, out uint dropped, out uint merged, out uint queued, out bool ready)
    {
        submitted = dropped = merged = queued = 0;
        ready = false;

        var output = new byte[20];
        if (!DeviceIoControl(_handle, IoctlStats, null, 0, output, output.Length, out int returned, IntPtr.Zero)
            || returned < 20)
        {
            return false;
        }

        submitted = BitConverter.ToUInt32(output, 0);
        dropped = BitConverter.ToUInt32(output, 4);
        merged = BitConverter.ToUInt32(output, 8);
        queued = BitConverter.ToUInt32(output, 12);
        ready = BitConverter.ToUInt32(output, 16) != 0;
        return true;
    }

    public void Dispose()
    {
        try { _handle.Dispose(); } catch { /* 已关闭 */ }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, int count,
        out int written, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code,
        byte[]? inBuffer, int inLength, byte[]? outBuffer, int outLength, out int returned, IntPtr overlapped);
}
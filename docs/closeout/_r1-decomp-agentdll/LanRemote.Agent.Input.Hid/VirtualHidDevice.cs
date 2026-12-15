using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LanRemote.Agent.Input.Hid;

public sealed class VirtualHidDevice : IDisposable
{
	public const string DevicePath = "\\\\.\\LanRemoteVhid";

	private const uint GENERIC_WRITE = 1073741824u;

	private const uint FILE_SHARE_READ = 1u;

	private const uint FILE_SHARE_WRITE = 2u;

	private const uint OPEN_EXISTING = 3u;

	private const uint FILE_ATTRIBUTE_NORMAL = 128u;

	private const uint IoctlStats = 2147491844u;

	private const byte ReportKeyboard = 1;

	private const byte ReportMouse = 2;

	private const byte ReportMouseAbs = 3;

	private readonly SafeFileHandle _handle;

	private readonly object _gate = new object();

	private readonly byte[] _buf = new byte[9];

	private long _sent;

	private long _failed;

	public bool IsOpen => !_handle.IsInvalid;

	public long Sent => Interlocked.Read(ref _sent);

	public long Failed => Interlocked.Read(ref _failed);

	private VirtualHidDevice(SafeFileHandle handle)
	{
		_handle = handle;
	}

	public static VirtualHidDevice? TryOpen()
	{
		if (Environment.GetEnvironmentVariable("LANREMOTE_NO_VHID") == "1")
		{
			return null;
		}
		try
		{
			SafeFileHandle safeFileHandle = CreateFileW("\\\\.\\LanRemoteVhid", 1073741824u, 3u, IntPtr.Zero, 3u, 128u, IntPtr.Zero);
			if (safeFileHandle.IsInvalid)
			{
				safeFileHandle.Dispose();
				return null;
			}
			return new VirtualHidDevice(safeFileHandle);
		}
		catch
		{
			return null;
		}
	}

	public bool KeyReport(byte modifiers, ReadOnlySpan<byte> keys)
	{
		lock (_gate)
		{
			if (!IsOpen)
			{
				return false;
			}
			_buf[0] = 1;
			_buf[1] = modifiers;
			_buf[2] = 0;
			for (int i = 0; i < 6; i++)
			{
				_buf[3 + i] = (byte)((i < keys.Length) ? keys[i] : 0);
			}
			return Write(9);
		}
	}

	public bool MouseRelative(byte buttons, int dx, int dy, int wheel, int hwheel)
	{
		lock (_gate)
		{
			if (!IsOpen)
			{
				return false;
			}
			_buf[0] = 2;
			_buf[1] = buttons;
			_buf[2] = (byte)((uint)dx & 0xFFu);
			_buf[3] = (byte)((uint)(dx >> 8) & 0xFFu);
			_buf[4] = (byte)((uint)dy & 0xFFu);
			_buf[5] = (byte)((uint)(dy >> 8) & 0xFFu);
			_buf[6] = (byte)(sbyte)Math.Clamp(wheel, -127, 127);
			_buf[7] = (byte)(sbyte)Math.Clamp(hwheel, -127, 127);
			return Write(8);
		}
	}

	public bool MouseAbsolute(byte buttons, int x, int y, int wheel, int hwheel)
	{
		lock (_gate)
		{
			if (!IsOpen)
			{
				return false;
			}
			int num = Math.Clamp(x, 0, 32767);
			int num2 = Math.Clamp(y, 0, 32767);
			_buf[0] = 3;
			_buf[1] = buttons;
			_buf[2] = (byte)((uint)num & 0xFFu);
			_buf[3] = (byte)((uint)(num >> 8) & 0xFFu);
			_buf[4] = (byte)((uint)num2 & 0xFFu);
			_buf[5] = (byte)((uint)(num2 >> 8) & 0xFFu);
			_buf[6] = (byte)(sbyte)Math.Clamp(wheel, -127, 127);
			_buf[7] = (byte)(sbyte)Math.Clamp(hwheel, -127, 127);
			return Write(8);
		}
	}

	private bool Write(int length)
	{
		if (!WriteFile(_handle, _buf, length, out var written, IntPtr.Zero) || written != length)
		{
			Interlocked.Increment(ref _failed);
			return false;
		}
		Interlocked.Increment(ref _sent);
		return true;
	}

	public bool TryGetStats(out uint submitted, out uint dropped, out uint merged, out uint queued, out bool ready)
	{
		submitted = (dropped = (merged = (queued = 0u)));
		ready = false;
		byte[] array = new byte[20];
		if (!DeviceIoControl(_handle, 2147491844u, null, 0, array, array.Length, out var returned, IntPtr.Zero) || returned < 20)
		{
			return false;
		}
		submitted = BitConverter.ToUInt32(array, 0);
		dropped = BitConverter.ToUInt32(array, 4);
		merged = BitConverter.ToUInt32(array, 8);
		queued = BitConverter.ToUInt32(array, 12);
		ready = BitConverter.ToUInt32(array, 16) != 0;
		return true;
	}

	public void Dispose()
	{
		try
		{
			_handle.Dispose();
		}
		catch
		{
		}
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, int count, out int written, nint overlapped);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? inBuffer, int inLength, byte[]? outBuffer, int outLength, out int returned, nint overlapped);
}

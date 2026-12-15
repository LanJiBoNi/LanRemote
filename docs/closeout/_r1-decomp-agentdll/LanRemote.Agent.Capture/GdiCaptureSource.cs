using System;
using System.Runtime.InteropServices;
using LanRemote.Agent.Desktop;
using LanRemote.Shared;

namespace LanRemote.Agent.Capture;

public sealed class GdiCaptureSource : IScreenCapture, IDisposable
{
	private struct BITMAPINFOHEADER
	{
		public uint biSize;

		public int biWidth;

		public int biHeight;

		public ushort biPlanes;

		public ushort biBitCount;

		public uint biCompression;

		public uint biSizeImage;

		public int biXPelsPerMeter;

		public int biYPelsPerMeter;

		public uint biClrUsed;

		public uint biClrImportant;
	}

	private struct BITMAPINFO
	{
		public BITMAPINFOHEADER bmiHeader;
	}

	private const uint SRCCOPY = 13369376u;

	private nint _screenDc;

	private readonly nint _memDc;

	private readonly nint _bitmap;

	private readonly nint _oldBitmap;

	private readonly nint _bits;

	private readonly int _srcX;

	private readonly int _srcY;

	private long _dcVersion;

	private string _dcDesktop = "";

	private int _blackFrames;

	private long _lastBlackLog;

	private long _lastBltLog;

	private bool _disposed;

	public int Width { get; }

	public int Height { get; }

	public int Stride { get; }

	public nint Bits => _bits;

	[DllImport("user32.dll")]
	private static extern nint GetDC(nint hWnd);

	[DllImport("user32.dll")]
	private static extern int ReleaseDC(nint hWnd, nint hDC);

	[DllImport("gdi32.dll")]
	private static extern nint CreateCompatibleDC(nint hdc);

	[DllImport("gdi32.dll")]
	private static extern nint SelectObject(nint hdc, nint obj);

	[DllImport("gdi32.dll")]
	private static extern bool DeleteObject(nint obj);

	[DllImport("gdi32.dll")]
	private static extern bool DeleteDC(nint hdc);

	[DllImport("gdi32.dll", SetLastError = true)]
	private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);

	[DllImport("gdi32.dll")]
	private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO bmi, uint usage, out nint bits, nint section, uint offset);

	public GdiCaptureSource(MonitorInfo monitor)
	{
		if (monitor == null)
		{
			throw new ArgumentNullException("monitor");
		}
		Width = Math.Max(2, monitor.Width & -2);
		Height = Math.Max(2, monitor.Height & -2);
		Stride = Width * 4;
		_srcX = monitor.X;
		_srcY = monitor.Y;
		SecureDesktop.Ensure();
		_screenDc = GetDC(IntPtr.Zero);
		if (_screenDc == IntPtr.Zero)
		{
			throw new InvalidOperationException("无法获取桌面 DC");
		}
		_dcVersion = SecureDesktop.Version;
		_dcDesktop = SecureDesktop.ThreadName();
		string currentName = SecureDesktop.CurrentName;
		if (string.Equals(_dcDesktop, currentName, StringComparison.OrdinalIgnoreCase))
		{
			Log.Info($"GDI 抓屏初始化：线程桌面「{_dcDesktop}」，输入桌面「{currentName}」");
		}
		else
		{
			Log.Warn($"GDI 抓屏初始化：线程桌面「{_dcDesktop}」，但输入桌面是「{currentName}」——没绑过去，画面会是黑的");
		}
		_memDc = CreateCompatibleDC(_screenDc);
		BITMAPINFO bmi = new BITMAPINFO
		{
			bmiHeader = new BITMAPINFOHEADER
			{
				biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
				biWidth = Width,
				biHeight = -Height,
				biPlanes = 1,
				biBitCount = 32,
				biCompression = 0u
			}
		};
		_bitmap = CreateDIBSection(_screenDc, ref bmi, 0u, out _bits, IntPtr.Zero, 0u);
		if (_bitmap == IntPtr.Zero || _bits == IntPtr.Zero)
		{
			throw new InvalidOperationException("CreateDIBSection 失败");
		}
		_oldBitmap = SelectObject(_memDc, _bitmap);
	}

	public unsafe ReadOnlySpan<byte> Capture()
	{
		if (_disposed)
		{
			throw new ObjectDisposedException("GdiCaptureSource");
		}
		SecureDesktop.Ensure();
		RefreshDesktopDc();
		long tickCount = Environment.TickCount64;
		bool num = BitBlt(_memDc, 0, 0, Width, Height, _screenDc, _srcX, _srcY, 13369376u);
		long num2 = Environment.TickCount64 - tickCount;
		if (!num)
		{
			int lastWin32Error = Marshal.GetLastWin32Error();
			long tickCount2 = Environment.TickCount64;
			if (tickCount2 - _lastBltLog >= 3000)
			{
				_lastBltLog = tickCount2;
				Log.Warn($"BitBlt 失败（耗时 {num2}ms，错误 {lastWin32Error}，线程桌面「{SecureDesktop.ThreadName()}」，输入桌面「{SecureDesktop.CurrentName}」），沿用上一帧");
			}
		}
		else
		{
			if (num2 >= 300)
			{
				long tickCount3 = Environment.TickCount64;
				if (tickCount3 - _lastBltLog >= 3000)
				{
					_lastBltLog = tickCount3;
					Log.Warn($"BitBlt 异常缓慢：{num2}ms（线程桌面「{SecureDesktop.ThreadName()}」）");
				}
			}
			CheckBlackFrame();
		}
		return new ReadOnlySpan<byte>((void*)_bits, Stride * Height);
	}

	private unsafe void CheckBlackFrame()
	{
		bool flag = true;
		byte* bits = (byte*)_bits;
		int num = Stride * Height;
		for (int i = 0; i + 4 <= num; i += 4096)
		{
			if (*(uint*)(bits + i) != 0)
			{
				flag = false;
				break;
			}
		}
		if (!flag)
		{
			_blackFrames = 0;
			return;
		}
		_blackFrames++;
		if (_blackFrames >= 15)
		{
			long tickCount = Environment.TickCount64;
			if (tickCount - _lastBlackLog >= 10000)
			{
				_lastBlackLog = tickCount;
				string value = SecureDesktop.ThreadName();
				Log.Warn($"GDI 抓屏连续 {_blackFrames} 帧全黑（线程桌面「{value}」，输入桌面「{SecureDesktop.CurrentName}」），重取屏幕 DC");
				_dcVersion = -1L;
				_dcDesktop = "";
				_blackFrames = 0;
			}
		}
	}

	private void RefreshDesktopDc()
	{
		string text = SecureDesktop.ThreadName();
		long version = SecureDesktop.Version;
		if (version == _dcVersion && string.Equals(text, _dcDesktop, StringComparison.OrdinalIgnoreCase))
		{
			return;
		}
		nint dC = GetDC(IntPtr.Zero);
		if (dC != IntPtr.Zero)
		{
			nint screenDc = _screenDc;
			_screenDc = dC;
			_dcVersion = version;
			_dcDesktop = text;
			if (screenDc != IntPtr.Zero)
			{
				ReleaseDC(IntPtr.Zero, screenDc);
			}
			string currentName = SecureDesktop.CurrentName;
			if (string.Equals(text, currentName, StringComparison.OrdinalIgnoreCase))
			{
				Log.Info("GDI 抓屏已切到桌面「" + text + "」");
				return;
			}
			Log.Warn($"GDI 抓屏取到的是「{text}」的 DC，但当前输入桌面是「{currentName}」——本线程没能绑过去，画面会是黑的");
		}
	}

	public void Dispose()
	{
		if (!_disposed)
		{
			_disposed = true;
			if (_oldBitmap != IntPtr.Zero)
			{
				SelectObject(_memDc, _oldBitmap);
			}
			if (_bitmap != IntPtr.Zero)
			{
				DeleteObject(_bitmap);
			}
			if (_memDc != IntPtr.Zero)
			{
				DeleteDC(_memDc);
			}
			if (_screenDc != IntPtr.Zero)
			{
				ReleaseDC(IntPtr.Zero, _screenDc);
			}
		}
	}
}

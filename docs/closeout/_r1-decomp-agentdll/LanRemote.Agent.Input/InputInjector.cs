using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using LanRemote.Agent.Desktop;
using LanRemote.Agent.Input.Hid;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.Input;

public sealed class InputInjector : IDisposable
{
	private struct MOUSEINPUT
	{
		public int dx;

		public int dy;

		public uint mouseData;

		public uint dwFlags;

		public uint time;

		public nuint dwExtraInfo;
	}

	private struct KEYBDINPUT
	{
		public ushort wVk;

		public ushort wScan;

		public uint dwFlags;

		public uint time;

		public nuint dwExtraInfo;
	}

	[StructLayout(LayoutKind.Explicit)]
	private struct INPUTUNION
	{
		[FieldOffset(0)]
		public MOUSEINPUT mi;

		[FieldOffset(0)]
		public KEYBDINPUT ki;
	}

	private struct INPUT
	{
		public uint type;

		public INPUTUNION u;
	}

	private struct POINT
	{
		public int X;

		public int Y;
	}

	private struct CRECT
	{
		public int Left;

		public int Top;

		public int Right;

		public int Bottom;
	}

	private struct CURSORINFO
	{
		public int cbSize;

		public int flags;

		public nint hCursor;

		public POINT ptScreenPos;
	}

	private const uint INPUT_MOUSE = 0u;

	private const uint INPUT_KEYBOARD = 1u;

	private const uint InjectMarker = 1280462164u;

	private const uint KEYEVENTF_EXTENDEDKEY = 1u;

	private const uint KEYEVENTF_KEYUP = 2u;

	private const uint KEYEVENTF_SCANCODE = 8u;

	private const uint MOUSEEVENTF_MOVE = 1u;

	private const uint MOUSEEVENTF_LEFTDOWN = 2u;

	private const uint MOUSEEVENTF_LEFTUP = 4u;

	private const uint MOUSEEVENTF_RIGHTDOWN = 8u;

	private const uint MOUSEEVENTF_RIGHTUP = 16u;

	private const uint MOUSEEVENTF_MIDDLEDOWN = 32u;

	private const uint MOUSEEVENTF_MIDDLEUP = 64u;

	private const uint MOUSEEVENTF_XDOWN = 128u;

	private const uint MOUSEEVENTF_XUP = 256u;

	private const uint MOUSEEVENTF_WHEEL = 2048u;

	private const uint MOUSEEVENTF_HWHEEL = 4096u;

	private const uint MOUSEEVENTF_ABSOLUTE = 32768u;

	private const uint MOUSEEVENTF_VIRTUALDESK = 16384u;

	private const int SM_CXSCREEN = 0;

	private const int SM_CYSCREEN = 1;

	private const int SM_XVIRTUALSCREEN = 76;

	private const int SM_YVIRTUALSCREEN = 77;

	private const int SM_CXVIRTUALSCREEN = 78;

	private const int SM_CYVIRTUALSCREEN = 79;

	private const uint XBUTTON1 = 1u;

	private const uint XBUTTON2 = 2u;

	private const int CURSOR_SHOWING = 1;

	private const uint SPI_GETMOUSE = 3u;

	private const uint SPI_SETMOUSE = 4u;

	private const uint SPIF_UPDATEINIFILE = 1u;

	private const uint SPIF_SENDCHANGE = 2u;

	private const uint PROCESS_QUERY_LIMITED_INFORMATION = 4096u;

	private const uint TOKEN_QUERY = 8u;

	private const int TokenElevation = 20;

	private const uint GA_ROOT = 2u;

	private readonly object _gate = new object();

	private bool _accelOff;

	private int[]? _accelBackup;

	private bool _capturedLogged;

	private readonly VirtualHidDevice? _hid;

	private readonly byte[] _hidKeys = new byte[6];

	private byte _hidModifiers;

	private byte _hidButtons;

	private bool _hidRelative;

	private int _monitorX;

	private int _monitorY;

	private int _monitorWidth;

	private int _monitorHeight;

	private int _streamWidth;

	private int _streamHeight;

	private int _virtualX;

	private int _virtualY;

	private int _virtualWidth;

	private int _virtualHeight;

	private int _inputDpiPercent = 100;

	private long _lastRelLogTick;

	private long _geomTick;

	private static long _failures;

	private static int _lastError;

	private static long _lastSendFailLog;

	private static long _lastSecureHelperTick;

	public string LastClickDiag { get; private set; } = string.Empty;


	public string Backend
	{
		get
		{
			if (_hid == null)
			{
				return "MSG";
			}
			return "VHID";
		}
	}

	public bool HidActive => _hid != null;

	public static long Failures => Interlocked.Read(ref _failures);

	public static int LastError => _lastError;

	public static bool IsElevated
	{
		get
		{
			try
			{
				using WindowsIdentity ntIdentity = WindowsIdentity.GetCurrent();
				return new WindowsPrincipal(ntIdentity).IsInRole(WindowsBuiltInRole.Administrator);
			}
			catch
			{
				return false;
			}
		}
	}

	[DllImport("user32.dll", SetLastError = true)]
	private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

	[DllImport("user32.dll")]
	private static extern int GetSystemMetrics(int index);

	[DllImport("user32.dll")]
	private static extern bool GetCursorPos(out POINT point);

	[DllImport("user32.dll")]
	private static extern bool SetCursorPos(int x, int y);

	[DllImport("user32.dll")]
	private static extern bool GetClipCursor(out CRECT rect);

	[DllImport("user32.dll")]
	private static extern bool GetCursorInfo(ref CURSORINFO info);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool SystemParametersInfo(uint action, uint param, int[] data, uint winIni);

	[DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int vKey);

	[DllImport("user32.dll")]
	private static extern nint GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern nint WindowFromPoint(POINT point);

	[DllImport("user32.dll")]
	private static extern nint GetAncestor(nint hwnd, uint flags);

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint OpenProcess(uint access, bool inheritHandle, uint processId);

	[DllImport("kernel32.dll")]
	private static extern bool CloseHandle(nint handle);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool OpenProcessToken(nint process, uint access, out nint token);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool GetTokenInformation(nint token, int tokenInformationClass, out int tokenInformation, int tokenInformationLength, out int returnLength);

	private static string DescribeWindow(nint hwnd)
	{
		if (hwnd == IntPtr.Zero)
		{
			return "无";
		}
		try
		{
			nint num = GetAncestor(hwnd, 2u);
			if (num == IntPtr.Zero)
			{
				num = hwnd;
			}
			GetWindowThreadProcessId(num, out var processId);
			string text = $"pid{processId}";
			try
			{
				text = Process.GetProcessById((int)processId).ProcessName;
			}
			catch
			{
			}
			return text + "(" + (IsProcessElevated(processId) ? "管理员" : "普通权限") + ")";
		}
		catch
		{
			return "未知";
		}
	}

	private static bool IsProcessElevated(uint pid)
	{
		if (pid == 0)
		{
			return false;
		}
		nint num = OpenProcess(4096u, inheritHandle: false, pid);
		if (num == IntPtr.Zero)
		{
			return false;
		}
		try
		{
			if (!OpenProcessToken(num, 8u, out var token))
			{
				return false;
			}
			try
			{
				int tokenInformation;
				int returnLength;
				return GetTokenInformation(token, 20, out tokenInformation, 4, out returnLength) && tokenInformation != 0;
			}
			finally
			{
				CloseHandle(token);
			}
		}
		finally
		{
			CloseHandle(num);
		}
	}

	private string BuildClickDiag(bool sent, int tx, int ty)
	{
		string text = SecureInputAgent.TakeNote();
		bool flag = text.Contains("已被系统接受", StringComparison.Ordinal) || text.Contains("已触发", StringComparison.Ordinal);
		if (string.IsNullOrEmpty(text))
		{
			text = "无";
		}
		bool flag2 = false;
		for (int i = 0; i < 8; i++)
		{
			if (((uint)GetAsyncKeyState(1) & 0x8000u) != 0)
			{
				flag2 = true;
				break;
			}
			if (i < 7)
			{
				Thread.Sleep(10);
			}
		}
		string value = "未做";
		if (sent && !flag2 && !flag)
		{
			INPUT iNPUT = default(INPUT);
			iNPUT.type = 0u;
			INPUT iNPUT2 = iNPUT;
			iNPUT2.u.mi.dwFlags = 2u;
			iNPUT2.u.mi.dwExtraInfo = 1280462164u;
			iNPUT = default(INPUT);
			iNPUT.type = 0u;
			INPUT iNPUT3 = iNPUT;
			iNPUT3.u.mi.dwFlags = 4u;
			iNPUT3.u.mi.dwExtraInfo = 1280462164u;
			uint num = SendInput(1u, new INPUT[1] { iNPUT2 }, Marshal.SizeOf<INPUT>());
			int value2 = ((num == 0) ? Marshal.GetLastWin32Error() : 0);
			bool flag3 = false;
			for (int j = 0; j < 8; j++)
			{
				if (((uint)GetAsyncKeyState(1) & 0x8000u) != 0)
				{
					flag3 = true;
					break;
				}
				if (j < 7)
				{
					Thread.Sleep(10);
				}
			}
			uint value3 = SendInput(1u, new INPUT[1] { iNPUT3 }, Marshal.SizeOf<INPUT>());
			value = $"返回={num}/{value3} 错误={value2} 接受={flag3}";
			if (flag3)
			{
				flag2 = true;
			}
		}
		GetCursorPos(out var point);
		bool flag4 = Math.Abs(point.X - tx) <= 2 && Math.Abs(point.Y - ty) <= 2;
		nint hwnd = WindowFromPoint(point);
		string value4 = (flag ? "已被系统接受" : ((!sent) ? "系统拒绝了这次注入" : ((!flag2) ? "系统没有接受左键按下" : ((!flag4) ? "光标没有落到目标位置" : "已被系统接受"))));
		if (sent && !flag2 && !flag)
		{
			SecureDesktop.ResetBinding();
		}
		return $"verdict={value4} sent={sent} 左键按下={flag2} 光标=({point.X},{point.Y}) 目标=({tx},{ty}) 点中={DescribeWindow(hwnd)} 前台={DescribeWindow(GetForegroundWindow())} 桌面={SecureDesktop.CurrentName}/线程={SecureDesktop.ThreadName()} 后端={Backend} 安全桌面={text} SendInput探测={value} 被控端权限={(IsElevated ? "管理员" : "普通权限")} 累计失败={Failures}";
	}

	public InputInjector(MonitorInfo monitor)
	{
		_hid = VirtualHidDevice.TryOpen();
		Log.Info((_hid != null) ? "输入后端：内核虚拟 HID（\\\\.\\LanRemoteVhid）—— 游戏内可用" : "输入后端：消息注入（未检测到虚拟 HID 驱动，游戏内键鼠可能无效）");
		_monitorWidth = Math.Max(1, monitor.Width);
		_monitorHeight = Math.Max(1, monitor.Height);
		_streamWidth = _monitorWidth;
		_streamHeight = _monitorHeight;
		SetMonitor(monitor);
	}

	public void SetMonitor(MonitorInfo monitor)
	{
		_monitorX = monitor.X;
		_monitorY = monitor.Y;
		_monitorWidth = Math.Max(1, monitor.Width);
		_monitorHeight = Math.Max(1, monitor.Height);
		RefreshVirtualDesktop();
	}

	public void SetStreamSize(int width, int height)
	{
		_streamWidth = ((width > 0) ? width : _monitorWidth);
		_streamHeight = ((height > 0) ? height : _monitorHeight);
	}

	public void SetInputDpiPercent(int percent)
	{
		_inputDpiPercent = ((percent >= 100) ? percent : 100);
	}

	private (int Ax, int Ay) ConvertRelativeDelta(int nativeDx, int nativeDy)
	{
		(int Ax, int Ay) tuple = RemoteInputMath.ToScreenPhysical(nativeDx, nativeDy, _monitorWidth, _monitorHeight, _monitorWidth, _monitorHeight, _inputDpiPercent);
		int item = tuple.Ax;
		int item2 = tuple.Ay;
		long tickCount = Environment.TickCount64;
		if (tickCount - _lastRelLogTick >= 1000)
		{
			_lastRelLogTick = tickCount;
			Log.Info($"[相对鼠标] 增量 dx={nativeDx} dy={nativeDy} → 被控端位移 Δx={item} Δy={item2}（DPI={_inputDpiPercent}%，屏={_monitorWidth}×{_monitorHeight}）");
		}
		return (Ax: item, Ay: item2);
	}

	private void RefreshVirtualDesktop()
	{
		_virtualX = GetSystemMetrics(76);
		_virtualY = GetSystemMetrics(77);
		_virtualWidth = Math.Max(1, GetSystemMetrics(78));
		_virtualHeight = Math.Max(1, GetSystemMetrics(79));
	}

	private (int X, int Y) ToScreen(int streamX, int streamY, bool normalized)
	{
		if (normalized)
		{
			int num = Math.Clamp(streamX, 0, 65535);
			int num2 = Math.Clamp(streamY, 0, 65535);
			int value = _monitorX + (int)Math.Round((double)num * (double)Math.Max(0, _monitorWidth - 1) / 65535.0);
			int value2 = _monitorY + (int)Math.Round((double)num2 * (double)Math.Max(0, _monitorHeight - 1) / 65535.0);
			int item = Math.Clamp(value, _monitorX, _monitorX + _monitorWidth - 1);
			value2 = Math.Clamp(value2, _monitorY, _monitorY + _monitorHeight - 1);
			return (X: item, Y: value2);
		}
		int value3 = _monitorX + (int)((long)streamX * (long)_monitorWidth / Math.Max(1, _streamWidth));
		int value4 = _monitorY + (int)((long)streamY * (long)_monitorHeight / Math.Max(1, _streamHeight));
		int item2 = Math.Clamp(value3, _monitorX, _monitorX + _monitorWidth - 1);
		value4 = Math.Clamp(value4, _monitorY, _monitorY + _monitorHeight - 1);
		return (X: item2, Y: value4);
	}

	private void ResyncGeometry()
	{
		long tickCount = Environment.TickCount64;
		if (tickCount - _geomTick < 500)
		{
			return;
		}
		_geomTick = tickCount;
		if (_monitorX == 0 && _monitorY == 0)
		{
			int systemMetrics = GetSystemMetrics(0);
			int systemMetrics2 = GetSystemMetrics(1);
			if (systemMetrics > 0 && systemMetrics2 > 0 && (systemMetrics != _monitorWidth || systemMetrics2 != _monitorHeight))
			{
				_monitorWidth = systemMetrics;
				_monitorHeight = systemMetrics2;
				RefreshVirtualDesktop();
			}
		}
	}

	public bool InjectMouse(in MouseEvent evt)
	{
		if (evt.Action != 0 && evt.Action != MouseAction.MoveRelative)
		{
			ResyncGeometry();
		}
		if (SecureDesktop.IsSecure)
		{
			if (evt.Action == MouseAction.Down && evt.Button == MouseButton.Left && evt.X >= 0 && evt.Y >= 0)
			{
				long tickCount = Environment.TickCount64;
				if (tickCount - _lastSecureHelperTick >= 1200)
				{
					_lastSecureHelperTick = tickCount;
					try
					{
						(int, int) tuple = ToScreen(evt.X, evt.Y, evt.Normalized);
						int sx0 = tuple.Item1;
						int sy0 = tuple.Item2;
						LastClickDiag = BuildClickDiag(sent: true, sx0, sy0);
						Task.Run(delegate
						{
							SecureInputAgent.RunHelperProcess(sx0, sy0);
						});
					}
					catch
					{
					}
				}
			}
			return true;
		}
		if (SecureInputAgent.IsSecureDesktopActive() && TryForwardToSecureAgent(in evt))
		{
			if (evt.Action == MouseAction.Down && evt.Button == MouseButton.Left && evt.X >= 0 && evt.Y >= 0)
			{
				try
				{
					(int X, int Y) tuple2 = ToScreen(evt.X, evt.Y, evt.Normalized);
					int item = tuple2.X;
					int item2 = tuple2.Y;
					LastClickDiag = BuildClickDiag(sent: true, item, item2);
				}
				catch
				{
				}
			}
			return true;
		}
		if (_hid != null)
		{
			try
			{
				if (TryInjectMouseHid(in evt))
				{
					return true;
				}
			}
			catch (Exception ex)
			{
				Log.Debug("虚拟 HID 注入失败，回退消息注入：" + ex.Message);
			}
		}
		lock (_gate)
		{
			INPUT iNPUT = default(INPUT);
			iNPUT.type = 0u;
			INPUT input = iNPUT;
			bool flag = false;
			switch (evt.Action)
			{
			case MouseAction.Move:
				return MoveTo(ToScreen(evt.X, evt.Y, evt.Normalized));
			case MouseAction.MoveRelative:
			{
				var (num, num2) = ConvertRelativeDelta(evt.X, evt.Y);
				if (IsCursorCaptured())
				{
					EnsureAccelOff();
					input.u.mi.dx = num;
					input.u.mi.dy = num2;
					input.u.mi.dwFlags = 1u;
					break;
				}
				if (GetCursorPos(out var point))
				{
					RefreshVirtualDesktop();
					int x = Math.Clamp(point.X + num, _virtualX, _virtualX + _virtualWidth - 1);
					int y = Math.Clamp(point.Y + num2, _virtualY, _virtualY + _virtualHeight - 1);
					SetCursorPos(x, y);
					return true;
				}
				input.u.mi.dx = num;
				input.u.mi.dy = num2;
				input.u.mi.dwFlags = 1u;
				break;
			}
			case MouseAction.Down:
			case MouseAction.Up:
				if (evt.X >= 0 && evt.Y >= 0 && !IsCursorCaptured())
				{
					var (num3, num4) = ToScreen(evt.X, evt.Y, evt.Normalized);
					MoveTo((X: num3, Y: num4));
					if (!GetCursorPos(out var point2) || Math.Abs(point2.X - num3) > 2 || Math.Abs(point2.Y - num4) > 2)
					{
						SetCursorPos(num3, num4);
					}
				}
				ApplyButton(ref input, evt.Button, evt.Action == MouseAction.Down);
				flag = evt.Action == MouseAction.Down && evt.Button == MouseButton.Left && evt.X >= 0 && evt.Y >= 0;
				break;
			case MouseAction.Wheel:
			case MouseAction.HWheel:
				if (evt.X >= 0 && evt.Y >= 0)
				{
					MoveTo(ToScreen(evt.X, evt.Y, evt.Normalized));
				}
				input.u.mi.dwFlags = ((evt.Action == MouseAction.Wheel) ? 2048u : 4096u);
				input.u.mi.mouseData = (uint)evt.Delta;
				break;
			}
			bool flag2 = Send(ref input);
			if (flag)
			{
				try
				{
					(int X, int Y) tuple5 = ToScreen(evt.X, evt.Y, evt.Normalized);
					int item3 = tuple5.X;
					int item4 = tuple5.Y;
					LastClickDiag = BuildClickDiag(flag2, item3, item4);
				}
				catch
				{
				}
			}
			return flag2;
		}
	}

	private bool MoveTo((int X, int Y) target)
	{
		RefreshVirtualDesktop();
		INPUT iNPUT = default(INPUT);
		iNPUT.type = 0u;
		INPUT input = iNPUT;
		MoveAbsolute(ref input, target.X, target.Y);
		bool result = Send(ref input);
		if (GetCursorPos(out var point) && (point.X != target.X || point.Y != target.Y))
		{
			SetCursorPos(target.X, target.Y);
		}
		return result;
	}

	private bool TryForwardToSecureAgent(in MouseEvent evt)
	{
		switch (evt.Action)
		{
		case MouseAction.Move:
			var (value3, value4) = ToScreen(evt.X, evt.Y, evt.Normalized);
			return SecureInputAgent.TrySend($"MA {value3} {value4}");
		case MouseAction.MoveRelative:
			var (value5, value6) = ConvertRelativeDelta(evt.X, evt.Y);
			return SecureInputAgent.TrySend($"MM {value5} {value6}");
		case MouseAction.Down:
		case MouseAction.Up:
			if (evt.X >= 0 && evt.Y >= 0)
			{
				var (value, value2) = ToScreen(evt.X, evt.Y, evt.Normalized);
				if (!SecureInputAgent.TrySend($"MA {value} {value2}"))
				{
					return false;
				}
			}
			return SecureInputAgent.TrySend(((evt.Action == MouseAction.Down) ? "MD" : "MU") + " " + ButtonName(evt.Button));
		case MouseAction.Wheel:
			return SecureInputAgent.TrySend($"MW {evt.Delta}");
		case MouseAction.HWheel:
			return SecureInputAgent.TrySend($"MH {evt.Delta}");
		default:
			return false;
		}
	}

	private static string ButtonName(MouseButton button)
	{
		return button switch
		{
			MouseButton.Right => "r", 
			MouseButton.Middle => "m", 
			MouseButton.X1 => "x1", 
			MouseButton.X2 => "x2", 
			_ => "l", 
		};
	}

	public bool InjectKey(in KeyEvent evt)
	{
		if (SecureInputAgent.IsSecureDesktopActive() && SecureInputAgent.TrySend($"K{(evt.Down ? "D" : "U")} {evt.ScanCode} {evt.Extended}"))
		{
			return true;
		}
		if (_hid != null)
		{
			try
			{
				if (TryInjectKeyHid(in evt))
				{
					return true;
				}
			}
			catch (Exception ex)
			{
				Log.Debug("虚拟 HID 键盘注入失败，回退消息注入：" + ex.Message);
			}
		}
		lock (_gate)
		{
			SecureDesktop.Ensure();
			INPUT iNPUT = default(INPUT);
			iNPUT.type = 1u;
			INPUT input = iNPUT;
			uint num = 8u;
			if (evt.Extended)
			{
				num |= 1u;
			}
			if (!evt.Down)
			{
				num |= 2u;
			}
			input.u.ki.wVk = 0;
			input.u.ki.wScan = (ushort)evt.ScanCode;
			input.u.ki.dwFlags = num;
			return Send(ref input);
		}
	}

	public unsafe void ReleaseSystemModifiers()
	{
		if (_hid != null)
		{
			lock (_gate)
			{
				Array.Clear(_hidKeys);
				_hidModifiers = 0;
				_hidButtons = 0;
				_hid.KeyReport(0, _hidKeys);
				_hid.MouseRelative(0, 0, 0, 0, 0);
				if (_monitorX == 0 && _monitorY == 0 && GetCursorPos(out var point))
				{
					_hid.MouseAbsolute(0, ToHidAxis(point.X - _monitorX, _monitorWidth), ToHidAxis(point.Y - _monitorY, _monitorHeight), 0, 0);
				}
			}
		}
		byte* intPtr = stackalloc byte[8];
		ReadOnlySpan<ushort> readOnlySpan = RuntimeHelpers.CreateSpan<ushort>((RuntimeFieldHandle)/*OpCode not supported: LdMemberToken*/);
		// IL cpblk instruction
		Unsafe.CopyBlockUnaligned(intPtr, ref readOnlySpan[0], 8);
		ReadOnlySpan<ushort> readOnlySpan2 = new Span<ushort>(intPtr, 4);
		byte* intPtr2 = stackalloc byte[8];
		readOnlySpan = RuntimeHelpers.CreateSpan<ushort>((RuntimeFieldHandle)/*OpCode not supported: LdMemberToken*/);
		// IL cpblk instruction
		Unsafe.CopyBlockUnaligned(intPtr2, ref readOnlySpan[0], 8);
		ReadOnlySpan<ushort> readOnlySpan3 = new Span<ushort>(intPtr2, 4);
		lock (_gate)
		{
			readOnlySpan = readOnlySpan2;
			for (int i = 0; i < readOnlySpan.Length; i++)
			{
				ushort wScan = readOnlySpan[i];
				INPUT iNPUT = default(INPUT);
				iNPUT.type = 1u;
				INPUT input = iNPUT;
				input.u.ki.wScan = wScan;
				input.u.ki.dwFlags = 10u;
				Send(ref input);
			}
			readOnlySpan = readOnlySpan3;
			for (int i = 0; i < readOnlySpan.Length; i++)
			{
				ushort wScan2 = readOnlySpan[i];
				INPUT iNPUT = default(INPUT);
				iNPUT.type = 1u;
				INPUT input2 = iNPUT;
				input2.u.ki.wScan = wScan2;
				input2.u.ki.dwFlags = 11u;
				Send(ref input2);
			}
		}
	}

	public void Dispose()
	{
		RestoreAccel();
		_hid?.Dispose();
	}

	private bool IsCursorCaptured()
	{
		RefreshVirtualDesktop();
		bool flag = false;
		if (GetClipCursor(out var rect))
		{
			int num = rect.Right - rect.Left;
			int num2 = rect.Bottom - rect.Top;
			flag = num > 0 && num2 > 0 && (num < _virtualWidth - 4 || num2 < _virtualHeight - 4);
		}
		bool flag2 = false;
		CURSORINFO cURSORINFO = default(CURSORINFO);
		cURSORINFO.cbSize = Marshal.SizeOf<CURSORINFO>();
		CURSORINFO info = cURSORINFO;
		if (GetCursorInfo(ref info))
		{
			flag2 = (info.flags & 1) == 0;
		}
		bool flag3 = flag || flag2;
		if (flag3 && !_capturedLogged)
		{
			_capturedLogged = true;
			Log.Info($"[鼠标] 鼠标已被目标程序接管（光标被裁剪={flag}，光标隐藏={flag2}）→ 改发相对位移");
		}
		else if (!flag3)
		{
			_capturedLogged = false;
		}
		return flag3;
	}

	private void EnsureAccelOff()
	{
		if (_accelOff)
		{
			return;
		}
		try
		{
			int[] array = new int[3];
			if (SystemParametersInfo(3u, 0u, array, 0u))
			{
				_accelBackup = array;
				if (SystemParametersInfo(4u, 0u, new int[3], 3u))
				{
					_accelOff = true;
					Log.Info($"[鼠标] 已临时关闭指针加速（原值 {array[0]},{array[1]},{array[2]}），相对位移按 1:1 注入");
				}
			}
		}
		catch (Exception ex)
		{
			Log.Debug("[鼠标] 关闭指针加速失败：" + ex.Message);
		}
	}

	private void RestoreAccel()
	{
		if (!_accelOff || _accelBackup == null)
		{
			return;
		}
		try
		{
			if (SystemParametersInfo(4u, 0u, _accelBackup, 3u))
			{
				Log.Info("[鼠标] 已还原指针加速设置");
				_accelOff = false;
			}
		}
		catch (Exception ex)
		{
			Log.Debug("[鼠标] 还原指针加速失败：" + ex.Message);
		}
	}

	private void MoveAbsolute(ref INPUT input, int screenX, int screenY)
	{
		int num = screenX - _virtualX;
		int num2 = screenY - _virtualY;
		int value = (int)((double)num * 65535.0 / (double)Math.Max(1, _virtualWidth - 1));
		int value2 = (int)((double)num2 * 65535.0 / (double)Math.Max(1, _virtualHeight - 1));
		input.u.mi.dx = Math.Clamp(value, 0, 65535);
		input.u.mi.dy = Math.Clamp(value2, 0, 65535);
		input.u.mi.dwFlags = 49153u;
	}

	private static int ToHidAxis(int value, int size)
	{
		if (size <= 1)
		{
			return 0;
		}
		return (int)Math.Clamp((long)value * 32767L / (size - 1), 0L, 32767L);
	}

	private void SetHidButton(MouseButton button, bool down)
	{
		byte b = button switch
		{
			MouseButton.Left => 1, 
			MouseButton.Right => 2, 
			MouseButton.Middle => 4, 
			MouseButton.X1 => 8, 
			MouseButton.X2 => 16, 
			_ => 0, 
		};
		if (b != 0)
		{
			_hidButtons = (down ? ((byte)(_hidButtons | b)) : ((byte)(_hidButtons & ~b)));
		}
	}

	private bool TryInjectMouseHid(in MouseEvent evt)
	{
		VirtualHidDevice hid = _hid;
		if (hid == null)
		{
			return false;
		}
		SecureDesktop.Ensure();
		lock (_gate)
		{
			switch (evt.Action)
			{
			case MouseAction.Move:
				_hidRelative = false;
				if (_monitorX != 0 || _monitorY != 0)
				{
					return false;
				}
				var (num6, num7) = ToScreen(evt.X, evt.Y, evt.Normalized);
				return hid.MouseAbsolute(_hidButtons, ToHidAxis(num6 - _monitorX, _monitorWidth), ToHidAxis(num7 - _monitorY, _monitorHeight), 0, 0);
			case MouseAction.MoveRelative:
			{
				_hidRelative = true;
				(int Ax, int Ay) tuple2 = ConvertRelativeDelta(evt.X, evt.Y);
				int item3 = tuple2.Ax;
				int item4 = tuple2.Ay;
				int num4 = Math.Clamp(item3, -32767, 32767);
				int num5 = Math.Clamp(item4, -32767, 32767);
				if (num4 == 0 && num5 == 0)
				{
					return true;
				}
				return hid.MouseRelative(_hidButtons, num4, num5, 0, 0);
			}
			case MouseAction.Down:
			case MouseAction.Up:
			{
				bool flag = evt.Action == MouseAction.Down;
				if (_hidRelative)
				{
					SetHidButton(evt.Button, flag);
					bool flag2 = hid.MouseRelative(_hidButtons, 0, 0, 0, 0);
					if (flag && evt.Button == MouseButton.Left)
					{
						LastClickDiag = $"verdict={(flag2 ? "已由虚拟 HID 上报（相对）" : "HID 报文被退回")} 后端=VHID 左键按下=1 报文/{hid.Sent} 失败/{hid.Failed}";
					}
					return flag2;
				}
				if (_monitorX != 0 || _monitorY != 0)
				{
					return false;
				}
				int num2;
				int num3;
				if (evt.X >= 0 && evt.Y >= 0)
				{
					(int X, int Y) tuple = ToScreen(evt.X, evt.Y, evt.Normalized);
					int item = tuple.X;
					int item2 = tuple.Y;
					num2 = ToHidAxis(item - _monitorX, _monitorWidth);
					num3 = ToHidAxis(item2 - _monitorY, _monitorHeight);
					hid.MouseAbsolute(_hidButtons, num2, num3, 0, 0);
				}
				else
				{
					if (!GetCursorPos(out var point2))
					{
						return false;
					}
					num2 = ToHidAxis(point2.X - _monitorX, _monitorWidth);
					num3 = ToHidAxis(point2.Y - _monitorY, _monitorHeight);
				}
				SetHidButton(evt.Button, flag);
				bool flag3 = hid.MouseAbsolute(_hidButtons, num2, num3, 0, 0);
				if (flag && evt.Button == MouseButton.Left)
				{
					LastClickDiag = $"verdict={(flag3 ? "已由虚拟 HID 上报" : "HID 报文被退回")} 后端=VHID 左键按下=1 光标=({num2},{num3}) 报文/{hid.Sent} 失败/{hid.Failed}";
				}
				return flag3;
			}
			case MouseAction.Wheel:
			case MouseAction.HWheel:
			{
				int num = (int)Math.Round((double)evt.Delta / 120.0);
				if (num == 0)
				{
					return true;
				}
				int wheel = ((evt.Action == MouseAction.Wheel) ? num : 0);
				int hwheel = ((evt.Action == MouseAction.HWheel) ? num : 0);
				if (_hidRelative)
				{
					return hid.MouseRelative(_hidButtons, 0, 0, wheel, hwheel);
				}
				if (_monitorX != 0 || _monitorY != 0)
				{
					return false;
				}
				if (!GetCursorPos(out var point))
				{
					return false;
				}
				return hid.MouseAbsolute(_hidButtons, ToHidAxis(point.X - _monitorX, _monitorWidth), ToHidAxis(point.Y - _monitorY, _monitorHeight), wheel, hwheel);
			}
			default:
				return false;
			}
		}
	}

	private bool TryInjectKeyHid(in KeyEvent evt)
	{
		VirtualHidDevice hid = _hid;
		if (hid == null)
		{
			return false;
		}
		if (!HidKeyMap.TryMap(evt.ScanCode, evt.Extended, out var usage))
		{
			return false;
		}
		SecureDesktop.Ensure();
		lock (_gate)
		{
			if (HidKeyMap.IsModifier(usage))
			{
				byte b = HidKeyMap.ModifierBit(usage);
				_hidModifiers = (evt.Down ? ((byte)(_hidModifiers | b)) : ((byte)(_hidModifiers & ~b)));
				return hid.KeyReport(_hidModifiers, _hidKeys);
			}
			int num = Array.IndexOf(_hidKeys, usage);
			if (evt.Down)
			{
				if (num >= 0)
				{
					return true;
				}
				int num2 = Array.IndexOf(_hidKeys, (byte)0);
				if (num2 < 0)
				{
					return true;
				}
				_hidKeys[num2] = usage;
			}
			else
			{
				if (num < 0)
				{
					return true;
				}
				_hidKeys[num] = 0;
			}
			return hid.KeyReport(_hidModifiers, _hidKeys);
		}
	}

	private static void ApplyButton(ref INPUT input, MouseButton button, bool down)
	{
		switch (button)
		{
		case MouseButton.Left:
			input.u.mi.dwFlags |= (uint)(down ? 2 : 4);
			break;
		case MouseButton.Right:
			input.u.mi.dwFlags |= (uint)(down ? 8 : 16);
			break;
		case MouseButton.Middle:
			input.u.mi.dwFlags |= (uint)(down ? 32 : 64);
			break;
		case MouseButton.X1:
			input.u.mi.dwFlags |= (uint)(down ? 128 : 256);
			input.u.mi.mouseData = 1u;
			break;
		case MouseButton.X2:
			input.u.mi.dwFlags |= (uint)(down ? 128 : 256);
			input.u.mi.mouseData = 2u;
			break;
		}
	}

	private static bool Send(ref INPUT input)
	{
		if (input.type == 1)
		{
			input.u.ki.dwExtraInfo = 1280462164u;
		}
		else
		{
			input.u.mi.dwExtraInfo = 1280462164u;
		}
		try
		{
			Marshal.SetLastPInvokeError(0);
			if (input.type == 0)
			{
				mouse_event(input.u.mi.dwFlags, input.u.mi.dx, input.u.mi.dy, input.u.mi.mouseData, 1280462164u);
			}
			else
			{
				keybd_event((byte)input.u.ki.wVk, (byte)input.u.ki.wScan, input.u.ki.dwFlags, 1280462164u);
			}
			int lastPInvokeError = Marshal.GetLastPInvokeError();
			if (lastPInvokeError != 0)
			{
				_lastError = lastPInvokeError;
				Interlocked.Increment(ref _failures);
				long tickCount = Environment.TickCount64;
				if (tickCount - _lastSendFailLog >= 3000)
				{
					_lastSendFailLog = tickCount;
					Log.Warn($"注入被系统拒绝：错误 {lastPInvokeError}（{DescribeError(lastPInvokeError)}），桌面={SecureDesktop.CurrentName}，线程桌面={SecureDesktop.ThreadName()}，后端=MSG，{((lastPInvokeError == 5) ? "通常是完整性级别不够（UIPI）或桌面没切过去" : "见错误码")}");
				}
				SecureDesktop.ResetBinding();
				return false;
			}
			return true;
		}
		catch (Exception ex)
		{
			Interlocked.Increment(ref _failures);
			Log.Debug("注入异常：" + ex.Message);
			return false;
		}
	}

	[DllImport("user32.dll", SetLastError = true)]
	private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, nuint dwExtraInfo);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

	private static string DescribeError(int err)
	{
		return err switch
		{
			5 => "拒绝访问", 
			8 => "内存不足", 
			87 => "参数无效", 
			1400 => "句柄无效", 
			170 => "资源忙（线程已绑在别的桌面）", 
			_ => "未知", 
		};
	}
}

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LanRemote.Shared;

namespace LanRemote.Agent.Desktop;

public static class SecureInputAgent
{
	private sealed class Job
	{
		public string Line = string.Empty;

		public readonly ManualResetEventSlim Done = new ManualResetEventSlim(initialState: false);

		public bool Ok;
	}

	private struct MOUSEINPUT
	{
		public int dx;

		public int dy;

		public uint mouseData;

		public uint dwFlags;

		public uint time;

		public nint dwExtraInfo;
	}

	private struct KEYBDINPUT
	{
		public ushort wVk;

		public ushort wScan;

		public uint dwFlags;

		public uint time;

		public nint dwExtraInfo;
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

	private const string Tag = "[安全桌面]";

	private static long _notes;

	private static volatile string _lastNote = string.Empty;

	private static readonly object Gate = new object();

	private static readonly ManualResetEventSlim Bound = new ManualResetEventSlim(initialState: false);

	private static BlockingCollection<Job>? _queue;

	private static Thread? _thread;

	private static long _threadVersion = -1L;

	private static bool _threadBound;

	private static string _threadError = string.Empty;

	private static int _comHr = -1;

	private static int _dumpedVersion = -1;

	private const uint INPUT_MOUSE = 0u;

	private const uint INPUT_KEYBOARD = 1u;

	private const uint MOUSEEVENTF_MOVE = 1u;

	private const uint MOUSEEVENTF_LEFTDOWN = 2u;

	private const uint MOUSEEVENTF_LEFTUP = 4u;

	private const uint MOUSEEVENTF_RIGHTDOWN = 8u;

	private const uint MOUSEEVENTF_RIGHTUP = 16u;

	private const uint MOUSEEVENTF_MIDDLEDOWN = 32u;

	private const uint MOUSEEVENTF_MIDDLEUP = 64u;

	private const uint MOUSEEVENTF_XDOWN = 128u;

	private const uint MOUSEEVENTF_XUP = 256u;

	private const uint MOUSEEVENTF_ABSOLUTE = 32768u;

	private const uint MOUSEEVENTF_VIRTUALDESK = 16384u;

	private const uint KEYEVENTF_EXTENDEDKEY = 1u;

	private const uint KEYEVENTF_KEYUP = 2u;

	private const uint KEYEVENTF_SCANCODE = 8u;

	private const int SM_CXVIRTUALSCREEN = 78;

	private const int SM_CYVIRTUALSCREEN = 79;

	private const int SM_XVIRTUALSCREEN = 76;

	private const int SM_YVIRTUALSCREEN = 77;

	private const int VK_LBUTTON = 1;

	private static readonly Guid ClsidCuiAutomation = new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E");

	private static readonly Guid IidUnknown = new Guid("00000000-0000-0000-C000-000000000046");

	private static readonly Guid IidInvokePattern = new Guid("FB377FBE-8EA6-46D5-9C73-6499642D3059");

	private const int UIA_IsInvokePatternAvailablePropertyId = 30031;

	private const int UIA_InvokePatternId = 10000;

	private const int TreeScope_Descendants = 4;

	public static bool IsSecureDesktopActive()
	{
		return false;
	}

	private static bool IsSecureDesktopActiveLegacy()
	{
		string currentName = SecureDesktop.CurrentName;
		if (!string.IsNullOrEmpty(currentName) && !currentName.Equals("Default", StringComparison.OrdinalIgnoreCase))
		{
			return !currentName.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	public static int RunUiaHelper(string[] args)
	{
		int result = 0;
		int result2 = 0;
		string text = string.Empty;
		for (int i = 0; i < args.Length - 1; i++)
		{
			switch (args[i])
			{
			case "--x":
				int.TryParse(args[i + 1], out result);
				break;
			case "--y":
				int.TryParse(args[i + 1], out result2);
				break;
			case "--log":
				text = args[i + 1];
				break;
			}
		}
		if (!string.IsNullOrEmpty(text))
		{
			Log.Init(text, "LanRemote.SecureHelper");
		}
		SecureDesktop.StartWatcher();
		Thread.Sleep(650);
		nint num = SecureDesktop.TryGetHandle();
		if (num == IntPtr.Zero)
		{
			Log.Warn("安全桌面助手：拿不到安全桌面句柄（可能已经退回普通桌面）");
			return 3;
		}
		if (!SetThreadDesktop(num))
		{
			Log.Warn($"安全桌面助手：绑定桌面「{SecureDesktop.CurrentName}」失败，错误 {Marshal.GetLastWin32Error()}");
			return 4;
		}
		_comHr = CoInitializeEx(IntPtr.Zero, 0u);
		if (_comHr < 0)
		{
			Log.Warn($"安全桌面助手：COM 初始化失败 0x{_comHr:X8}");
			return 5;
		}
		Log.Info($"安全桌面助手：在 ({result},{result2}) 上触发界面自动化");
		string text2 = UiaInvokeAt(result, result2);
		Log.Info("安全桌面助手：" + text2);
		return 0;
	}

	public static void RunHelperProcess(int x, int y)
	{
		try
		{
			string text = Environment.ProcessPath ?? string.Empty;
			if (string.IsNullOrEmpty(text))
			{
				return;
			}
			using Process process = Process.Start(new ProcessStartInfo(text)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				WorkingDirectory = AppContext.BaseDirectory,
				ArgumentList = 
				{
					"--uia-click",
					"--x",
					x.ToString(),
					"--y",
					y.ToString()
				}
			});
			if (process != null && !process.WaitForExit(6000))
			{
				try
				{
					process.Kill(entireProcessTree: true);
				}
				catch
				{
				}
			}
			Log.Info($"安全桌面助手已执行（{x},{y}）");
		}
		catch (Exception ex)
		{
			Log.Warn("安全桌面助手启动失败：" + ex.Message);
		}
	}

	public static bool TrySend(string line)
	{
		if (!IsSecureDesktopActive())
		{
			return false;
		}
		BlockingCollection<Job> queue = GetQueue();
		if (queue == null)
		{
			return false;
		}
		Job job = new Job
		{
			Line = line
		};
		try
		{
			queue.Add(job);
		}
		catch (Exception ex)
		{
			Note("指令排队失败：" + ex.GetType().Name);
			return false;
		}
		if (!job.Done.Wait(3000))
		{
			Note("专用线程 3 秒没有完成指令（" + line + "），放弃本次");
			return false;
		}
		return job.Ok;
	}

	public static string TakeNote()
	{
		string lastNote = _lastNote;
		_lastNote = string.Empty;
		return lastNote;
	}

	private static void Note(string message)
	{
		long num = Interlocked.Increment(ref _notes);
		if (num <= 16 || num % 40 == 0L)
		{
			Log.Info("[安全桌面] " + message);
		}
	}

	private static BlockingCollection<Job>? GetQueue()
	{
		lock (Gate)
		{
			long version = SecureDesktop.Version;
			Thread thread = _thread;
			if (thread != null && thread.IsAlive && _threadBound && _threadVersion == version)
			{
				return _queue;
			}
			nint desk = SecureDesktop.TryGetHandle();
			if (desk == IntPtr.Zero)
			{
				Note("拿不到安全桌面的句柄，本次注入只能回退本地路径");
				return null;
			}
			try
			{
				_queue?.CompleteAdding();
			}
			catch
			{
			}
			BlockingCollection<Job> queue = new BlockingCollection<Job>();
			Bound.Reset();
			_queue = queue;
			_threadBound = false;
			_threadError = string.Empty;
			_threadVersion = version;
			_thread = new Thread((ThreadStart)delegate
			{
				SecureLoop(desk, queue, version);
			})
			{
				IsBackground = true,
				Name = "secure-input"
			};
			_thread.Start();
			if (!Bound.Wait(2000))
			{
				Note("专用注入线程 2 秒内没有绑定到安全桌面");
				return null;
			}
			if (!_threadBound)
			{
				Note("专用注入线程绑定安全桌面失败：" + _threadError);
				return null;
			}
			Note($"专用注入线程已就绪：桌面「{SecureDesktop.CurrentName}」，线程桌面「{ThreadDesktopName()}」");
			return queue;
		}
	}

	private static void SecureLoop(nint desk, BlockingCollection<Job> queue, long version)
	{
		try
		{
			bool num = SetThreadDesktop(desk);
			if (!num)
			{
				_threadError = $"SetThreadDesktop 失败，错误 {Marshal.GetLastWin32Error()}";
			}
			_threadBound = num;
			_dumpedVersion = -1;
			Bound.Set();
			if (!num)
			{
				return;
			}
			_comHr = CoInitializeEx(IntPtr.Zero, 0u);
			foreach (Job item in queue.GetConsumingEnumerable())
			{
				try
				{
					item.Ok = Handle(item.Line);
				}
				catch (Exception ex)
				{
					Note("注入指令执行失败：" + ex.GetType().Name + " " + ex.Message);
					item.Ok = false;
				}
				finally
				{
					item.Done.Set();
				}
			}
		}
		catch (Exception ex2)
		{
			_threadError = ex2.Message;
			_threadBound = false;
			Bound.Set();
		}
	}

	private static bool Handle(string line)
	{
		string[] array = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
		if (array.Length == 0)
		{
			return false;
		}
		switch (array[0])
		{
		case "MA":
			if (array.Length >= 3)
			{
				MoveAbsolute(int.Parse(array[1]), int.Parse(array[2]));
				return true;
			}
			break;
		case "MM":
			if (array.Length >= 3)
			{
				return SendRelative(int.Parse(array[1]), int.Parse(array[2])) != 0;
			}
			break;
		case "MD":
			return Button((array.Length >= 2) ? array[1] : "l", down: true);
		case "MU":
			return Button((array.Length >= 2) ? array[1] : "l", down: false);
		case "MW":
			if (array.Length >= 2)
			{
				return Wheel(int.Parse(array[1]), 2048u) != 0;
			}
			break;
		case "MH":
			if (array.Length >= 2)
			{
				return Wheel(int.Parse(array[1]), 4096u) != 0;
			}
			break;
		case "KD":
			if (array.Length >= 2)
			{
				return Key(int.Parse(array[1]), array.Length >= 3 && array[2] == "1", down: true);
			}
			break;
		case "KU":
			if (array.Length >= 2)
			{
				return Key(int.Parse(array[1]), array.Length >= 3 && array[2] == "1", down: false);
			}
			break;
		}
		return false;
	}

	[DllImport("user32.dll", SetLastError = true)]
	private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

	[DllImport("user32.dll")]
	private static extern int GetSystemMetrics(int index);

	[DllImport("user32.dll")]
	private static extern bool SetCursorPos(int x, int y);

	[DllImport("user32.dll")]
	private static extern bool GetCursorPos(out POINT point);

	[DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int vKey);

	[DllImport("user32.dll")]
	private static extern nint GetForegroundWindow();

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool SetThreadDesktop(nint desktop);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern nint GetThreadDesktop(uint threadId);

	[DllImport("kernel32.dll")]
	private static extern uint GetCurrentThreadId();

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool GetUserObjectInformationW(nint obj, int index, StringBuilder info, int length, out int needed);

	[DllImport("ole32.dll")]
	private static extern int CoInitializeEx(nint reserved, uint coInit);

	[DllImport("ole32.dll")]
	private static extern int CoCreateInstance(ref Guid clsid, nint punkOuter, uint dwClsContext, ref Guid riid, out nint ppv);

	private static string ThreadDesktopName()
	{
		try
		{
			StringBuilder stringBuilder = new StringBuilder(256);
			if (GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), 2, stringBuilder, stringBuilder.Capacity * 2, out var _))
			{
				return stringBuilder.ToString();
			}
		}
		catch
		{
		}
		return "未知";
	}

	private static void MoveAbsolute(int x, int y)
	{
		int systemMetrics = GetSystemMetrics(76);
		int systemMetrics2 = GetSystemMetrics(77);
		int num = Math.Max(1, GetSystemMetrics(78));
		int num2 = Math.Max(1, GetSystemMetrics(79));
		SetCursorPos(x, y);
		INPUT iNPUT = default(INPUT);
		iNPUT.type = 0u;
		INPUT iNPUT2 = iNPUT;
		iNPUT2.u.mi.dx = (int)Math.Clamp((long)(x - systemMetrics) * 65535L / Math.Max(1, num - 1), 0L, 65535L);
		iNPUT2.u.mi.dy = (int)Math.Clamp((long)(y - systemMetrics2) * 65535L / Math.Max(1, num2 - 1), 0L, 65535L);
		iNPUT2.u.mi.dwFlags = 49153u;
		SendInput(1u, new INPUT[1] { iNPUT2 }, Marshal.SizeOf<INPUT>());
	}

	private static uint SendRelative(int dx, int dy)
	{
		INPUT iNPUT = default(INPUT);
		iNPUT.type = 0u;
		INPUT iNPUT2 = iNPUT;
		iNPUT2.u.mi.dx = dx;
		iNPUT2.u.mi.dy = dy;
		iNPUT2.u.mi.dwFlags = 1u;
		return SendInput(1u, new INPUT[1] { iNPUT2 }, Marshal.SizeOf<INPUT>());
	}

	private static uint ButtonDown(string which, bool down, out uint flags)
	{
		flags = 0u;
		INPUT iNPUT = default(INPUT);
		iNPUT.type = 0u;
		INPUT iNPUT2 = iNPUT;
		switch (which)
		{
		case "r":
			flags = (down ? 8u : 16u);
			break;
		case "m":
			flags = (down ? 32u : 64u);
			break;
		case "x1":
			flags = (down ? 128u : 256u);
			iNPUT2.u.mi.mouseData = 1u;
			break;
		case "x2":
			flags = (down ? 128u : 256u);
			iNPUT2.u.mi.mouseData = 2u;
			break;
		default:
			flags = (down ? 2u : 4u);
			break;
		}
		iNPUT2.u.mi.dwFlags = flags;
		return SendInput(1u, new INPUT[1] { iNPUT2 }, Marshal.SizeOf<INPUT>());
	}

	private static bool Button(string which, bool down)
	{
		uint flags;
		uint num = ButtonDown(which, down, out flags);
		if (which != "l" || !down)
		{
			return num != 0;
		}
		Thread.Sleep(20);
		bool flag = LeftButtonDown();
		Note($"原生注入实测：SendInput={num} 错误={Marshal.GetLastWin32Error()} 左键按下={flag} 线程桌面「{ThreadDesktopName()}」");
		if (flag)
		{
			_lastNote = "原生注入已被系统接受";
			return true;
		}
		GetCursorPos(out var point);
		string text = UiaInvokeAt(point.X, point.Y);
		Note(text);
		_lastNote = text;
		return text.Contains("已触发");
	}

	private static bool LeftButtonDown()
	{
		return (GetAsyncKeyState(1) & 0x8000) != 0;
	}

	private static uint Wheel(int delta, uint flag)
	{
		INPUT iNPUT = default(INPUT);
		iNPUT.type = 0u;
		INPUT iNPUT2 = iNPUT;
		iNPUT2.u.mi.dwFlags = flag;
		iNPUT2.u.mi.mouseData = (uint)delta;
		return SendInput(1u, new INPUT[1] { iNPUT2 }, Marshal.SizeOf<INPUT>());
	}

	private static bool Key(int scanCode, bool extended, bool down)
	{
		uint num = 8u;
		if (extended)
		{
			num |= 1u;
		}
		if (!down)
		{
			num |= 2u;
		}
		INPUT iNPUT = default(INPUT);
		iNPUT.type = 1u;
		INPUT iNPUT2 = iNPUT;
		iNPUT2.u.ki.wScan = (ushort)scanCode;
		iNPUT2.u.ki.dwFlags = num;
		uint num2 = SendInput(1u, new INPUT[1] { iNPUT2 }, Marshal.SizeOf<INPUT>());
		if (down)
		{
			Note($"键盘原生注入实测：扫描码 {scanCode} SendInput={num2} 错误={Marshal.GetLastWin32Error()} 前台窗口=0x{GetForegroundWindow():X} 线程桌面「{ThreadDesktopName()}」");
		}
		_lastNote = string.Empty;
		return num2 != 0;
	}

	private static nint Slot(nint obj, int index)
	{
		return Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), index * IntPtr.Size);
	}

	private unsafe static string Describe(nint element)
	{
		int value = 0;
		string value2 = string.Empty;
		try
		{
			((delegate* unmanaged[Stdcall]<nint, out int, int>)((IntPtr)Slot(element, 21)).ToPointer())(element, out value);
		}
		catch
		{
		}
		try
		{
			nint num = default(nint);
			if (((delegate* unmanaged[Stdcall]<nint, out nint, int>)((IntPtr)Slot(element, 23)).ToPointer())(element, out num) >= 0 && num != IntPtr.Zero)
			{
				int num2 = Marshal.ReadInt32(num, -4);
				if (num2 >= 0 && num2 <= 2048 && num2 % 2 == 0)
				{
					value2 = Marshal.PtrToStringBSTR(num) ?? string.Empty;
				}
				Marshal.FreeBSTR(num);
			}
		}
		catch
		{
		}
		return $"类型{value}「{value2}」";
	}

	private unsafe static bool CanInvoke(nint element)
	{
		try
		{
			delegate* unmanaged[Stdcall]<nint, int, nint, int> delegate_002A = (delegate* unmanaged[Stdcall]<nint, int, nint, int>)((IntPtr)Slot(element, 10)).ToPointer();
			nint num = Marshal.AllocHGlobal(16);
			try
			{
				for (int i = 0; i < 16; i++)
				{
					Marshal.WriteByte(num, i, 0);
				}
				if (delegate_002A(element, 30031, num) < 0)
				{
					return false;
				}
				return (ushort)Marshal.ReadInt16(num) == 11 && Marshal.ReadInt32(num, 8) != 0;
			}
			finally
			{
				Marshal.FreeHGlobal(num);
			}
		}
		catch
		{
			return false;
		}
	}

	private unsafe static int Invoke(nint element)
	{
		Guid iidInvokePattern = IidInvokePattern;
		nint num = default(nint);
		int num2 = ((delegate* unmanaged[Stdcall]<nint, int, Guid*, out nint, int>)((IntPtr)Slot(element, 14)).ToPointer())(element, 10000, &iidInvokePattern, out num);
		if (num2 < 0 || num == IntPtr.Zero)
		{
			return num2;
		}
		try
		{
			return ((delegate* unmanaged[Stdcall]<nint, int>)((IntPtr)Slot(num, 3)).ToPointer())(num);
		}
		finally
		{
			Marshal.Release(num);
		}
	}

	private unsafe static string UiaInvokeAt(int x, int y)
	{
		if (_comHr < 0)
		{
			return "界面自动化不可用（COM 没初始化）";
		}
		Guid clsid = ClsidCuiAutomation;
		Guid riid = IidUnknown;
		int num = CoCreateInstance(ref clsid, IntPtr.Zero, 1u, ref riid, out var ppv);
		if (num < 0 || ppv == IntPtr.Zero)
		{
			return $"界面自动化创建失败 0x{num:X8}";
		}
		try
		{
			DumpDialog(ppv);
			delegate* unmanaged[Stdcall]<nint, long, out nint, int> delegate_002A = (delegate* unmanaged[Stdcall]<nint, long, out nint, int>)((IntPtr)Slot(ppv, 7)).ToPointer();
			long num2 = (long)((uint)x | ((ulong)(uint)y << 32));
			nint num3 = default(nint);
			num = delegate_002A(ppv, num2, out num3);
			if (num >= 0 && num3 != IntPtr.Zero)
			{
				nint zero = IntPtr.Zero;
				((delegate* unmanaged[Stdcall]<nint, out nint, int>)((IntPtr)Slot(ppv, 16)).ToPointer())(ppv, out zero);
				try
				{
					StringBuilder stringBuilder = new StringBuilder();
					nint num4 = num3;
					bool flag = false;
					try
					{
						for (int i = 0; i < 12; i++)
						{
							if (num4 == IntPtr.Zero)
							{
								break;
							}
							string text = Describe(num4);
							if (stringBuilder.Length > 0)
							{
								stringBuilder.Append(" ← ");
							}
							stringBuilder.Append(text);
							if (CanInvoke(num4))
							{
								int num5 = Invoke(num4);
								return (num5 >= 0) ? ("界面自动化已触发 " + text) : $"界面自动化触发 {text} 失败 0x{num5:X8}";
							}
							nint zero2 = IntPtr.Zero;
							if (zero != IntPtr.Zero && ((delegate* unmanaged[Stdcall]<nint, nint, out nint, int>)((IntPtr)Slot(zero, 3)).ToPointer())(zero, num4, out zero2) < 0)
							{
								zero2 = IntPtr.Zero;
							}
							if (flag)
							{
								Marshal.Release(num4);
							}
							num4 = zero2;
							flag = true;
						}
					}
					finally
					{
						if (flag && num4 != IntPtr.Zero)
						{
							Marshal.Release(num4);
						}
					}
					return $"界面自动化：点中 {stringBuilder}，没有可触发的按钮";
				}
				finally
				{
					if (zero != IntPtr.Zero)
					{
						Marshal.Release(zero);
					}
				}
			}
			return $"界面自动化找不到 ({x},{y}) 处的元素 0x{num:X8}";
		}
		finally
		{
			Marshal.Release(ppv);
		}
	}

	private unsafe static void DumpDialog(nint automation)
	{
		long num = Volatile.Read(ref _threadVersion);
		if (Interlocked.Exchange(ref _dumpedVersion, (int)num) == (int)num)
		{
			return;
		}
		try
		{
			nint foregroundWindow = GetForegroundWindow();
			if (foregroundWindow == IntPtr.Zero)
			{
				return;
			}
			nint num2 = default(nint);
			int num3 = ((delegate* unmanaged[Stdcall]<nint, nint, out nint, int>)((IntPtr)Slot(automation, 6)).ToPointer())(automation, foregroundWindow, out num2);
			if (num3 < 0 || num2 == IntPtr.Zero)
			{
				Note($"界面自动化：前台窗口 0x{foregroundWindow:X} 取不到元素 0x{num3:X8}");
				return;
			}
			try
			{
				nint num4 = default(nint);
				if (((delegate* unmanaged[Stdcall]<nint, out nint, int>)((IntPtr)Slot(automation, 21)).ToPointer())(automation, out num4) < 0)
				{
					return;
				}
				try
				{
					nint num5 = default(nint);
					if (((delegate* unmanaged[Stdcall]<nint, int, nint, out nint, int>)((IntPtr)Slot(num2, 6)).ToPointer())(num2, 4, num4, out num5) < 0 || num5 == IntPtr.Zero)
					{
						return;
					}
					try
					{
						int num6 = default(int);
						if (((delegate* unmanaged[Stdcall]<nint, out int, int>)((IntPtr)Slot(num5, 4)).ToPointer())(num5, out num6) < 0)
						{
							return;
						}
						StringBuilder stringBuilder = new StringBuilder();
						delegate* unmanaged[Stdcall]<nint, int, out nint, int> delegate_002A = (delegate* unmanaged[Stdcall]<nint, int, out nint, int>)((IntPtr)Slot(num5, 3)).ToPointer();
						int num7 = Math.Min(num6, 40);
						nint num8 = default(nint);
						for (int i = 0; i < num7; i++)
						{
							if (delegate_002A(num5, i, out num8) < 0 || num8 == IntPtr.Zero)
							{
								continue;
							}
							try
							{
								if (stringBuilder.Length > 0)
								{
									stringBuilder.Append("；");
								}
								stringBuilder.Append(Describe(num8));
								if (CanInvoke(num8))
								{
									stringBuilder.Append("(可触发)");
								}
							}
							finally
							{
								Marshal.Release(num8);
							}
						}
						Note($"前台窗口 0x{foregroundWindow:X} 共 {num6} 个界面元素：{stringBuilder}");
					}
					finally
					{
						Marshal.Release(num5);
					}
				}
				finally
				{
					Marshal.Release(num4);
				}
			}
			finally
			{
				Marshal.Release(num2);
			}
		}
		catch (Exception ex)
		{
			Note("界面自动化枚举元素失败：" + ex.GetType().Name + " " + ex.Message);
		}
	}
}

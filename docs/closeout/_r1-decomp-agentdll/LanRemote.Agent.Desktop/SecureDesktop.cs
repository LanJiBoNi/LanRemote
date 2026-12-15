using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using LanRemote.Shared;

namespace LanRemote.Agent.Desktop;

public static class SecureDesktop
{
	private const uint DESKTOP_READOBJECTS = 1u;

	private const uint DESKTOP_ENUMERATE = 64u;

	private const uint DESKTOP_WRITEOBJECTS = 128u;

	private const uint DESKTOP_SWITCHDESKTOP = 256u;

	private const uint ACCESS = 449u;

	private const int UOI_NAME = 2;

	private const int UOI_FLAGS = 1;

	private static readonly object Gate = new object();

	private static nint _handle = IntPtr.Zero;

	private static string _name = "Default";

	private static long _version;

	private static bool _deniedLogged;

	private static long _lastBindFailLog;

	private static Thread? _watcher;

	[ThreadStatic]
	private static nint _bound;

	public const string Unknown = "未知桌面";

	public static string CurrentName => Volatile.Read(ref _name);

	public static bool IsSecure
	{
		get
		{
			string currentName = CurrentName;
			if (!string.Equals(currentName, "Default", StringComparison.OrdinalIgnoreCase))
			{
				return currentName != "未知桌面";
			}
			return false;
		}
	}

	public static long Version => Interlocked.Read(ref _version);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool CloseDesktop(nint desktop);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool SetThreadDesktop(nint desktop);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern nint GetThreadDesktop(uint threadId);

	[DllImport("kernel32.dll")]
	private static extern uint GetCurrentThreadId();

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool GetUserObjectInformationW(nint obj, int index, StringBuilder info, int length, out int needed);

	public static void StartWatcher()
	{
		lock (Gate)
		{
			if (_watcher == null)
			{
				_watcher = new Thread(WatchLoop)
				{
					IsBackground = true,
					Name = "secure-desktop"
				};
				_watcher.Start();
			}
		}
	}

	private static void WatchLoop()
	{
		while (true)
		{
			try
			{
				Poll();
			}
			catch
			{
			}
			Thread.Sleep(400);
		}
	}

	public static void Poll()
	{
		nint num = OpenInputDesktop(0u, inherit: false, 449u);
		if (num == IntPtr.Zero)
		{
			int lastWin32Error = Marshal.GetLastWin32Error();
			if (!_deniedLogged)
			{
				_deniedLogged = true;
				if (IsElevated())
				{
					Log.Warn($"打开输入桌面失败（错误 {lastWin32Error}）：前台可能是安全桌面且本进程无 SYSTEM 权限");
				}
				else
				{
					Log.Warn($"打开输入桌面失败（错误 {lastWin32Error}）：本进程是普通权限，遇到 UAC/锁屏会抓不到也点不动；" + "请用 --install 装成系统服务运行");
				}
			}
			SetState(IntPtr.Zero, "未知桌面");
		}
		else
		{
			_deniedLogged = false;
			string name = NameOf(num);
			SetState(num, name);
		}
	}

	private static void SetState(nint handle, string name)
	{
		lock (Gate)
		{
			if (_name == name)
			{
				if (handle != IntPtr.Zero)
				{
					CloseDesktop(handle);
				}
				return;
			}
			nint handle2 = _handle;
			_handle = handle;
			_name = name;
			Interlocked.Increment(ref _version);
			if (handle2 != IntPtr.Zero && handle2 != handle)
			{
				CloseDesktop(handle2);
			}
			Log.Ok((name == "未知桌面") ? "输入桌面：无法访问（前台是安全桌面，但本进程没有 SYSTEM 权限）" : ((name == "Default") ? "输入桌面：Default（普通桌面）" : ("输入桌面切换为「" + name + "」（安全桌面，抓屏走 GDI，注入需 SYSTEM 权限）")));
		}
	}

	private static string NameOf(nint handle)
	{
		StringBuilder stringBuilder = new StringBuilder(256);
		if (GetUserObjectInformationW(handle, 2, stringBuilder, stringBuilder.Capacity * 2, out var _))
		{
			string text = stringBuilder.ToString();
			if (!string.IsNullOrWhiteSpace(text))
			{
				return text;
			}
			return "未知桌面";
		}
		return "未知桌面";
	}

	public static void Ensure()
	{
	}

	private static void EnsureLegacy()
	{
		nint handle = _handle;
		if (handle == IntPtr.Zero || (_bound == handle && string.Equals(ThreadName(), _name, StringComparison.OrdinalIgnoreCase)))
		{
			return;
		}
		if (SetThreadDesktop(handle))
		{
			_bound = handle;
			return;
		}
		int lastWin32Error = Marshal.GetLastWin32Error();
		_bound = IntPtr.Zero;
		long tickCount = Environment.TickCount64;
		if (tickCount - _lastBindFailLog >= 5000)
		{
			_lastBindFailLog = tickCount;
			Log.Warn($"切桌面失败：想绑到「{_name}」，线程当前在「{ThreadName()}」，错误 {lastWin32Error}");
		}
	}

	public static string ThreadName()
	{
		try
		{
			nint threadDesktop = GetThreadDesktop(GetCurrentThreadId());
			if (threadDesktop == IntPtr.Zero)
			{
				return "未知桌面";
			}
			return NameOf(threadDesktop);
		}
		catch
		{
			return "未知桌面";
		}
	}

	public static void ResetBinding()
	{
		_bound = IntPtr.Zero;
	}

	public static nint TryGetHandle()
	{
		lock (Gate)
		{
			return _handle;
		}
	}

	private static bool IsElevated()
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

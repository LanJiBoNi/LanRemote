using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace LanRemote.Agent.SystemTools;

public static class PowerControl
{
	private const int WM_SYSCOMMAND = 274;

	private const int SC_MONITORPOWER = 61808;

	private const int MONITOR_ON = -1;

	private const int MONITOR_OFF = 2;

	private const uint ES_CONTINUOUS = 2147483648u;

	private const uint ES_SYSTEM_REQUIRED = 2u;

	private const uint ES_DISPLAY_REQUIRED = 1u;

	private static readonly nint HWND_BROADCAST = new IntPtr(65535);

	private static volatile bool _screenOff;

	private static volatile bool _sessionActive;

	private static Thread? _keepAwakeThread;

	private static int _inFlight;

	public static bool IsScreenOff => _screenOff;

	[DllImport("user32.dll")]
	private static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

	[DllImport("user32.dll")]
	private static extern bool LockWorkStation();

	[DllImport("kernel32.dll")]
	private static extern uint SetThreadExecutionState(uint flags);

	public static void BeginSession()
	{
		_sessionActive = true;
		lock (typeof(PowerControl))
		{
			Thread keepAwakeThread = _keepAwakeThread;
			if (keepAwakeThread != null && keepAwakeThread.IsAlive)
			{
				return;
			}
			_keepAwakeThread = new Thread((ThreadStart)delegate
			{
				while (_sessionActive || _screenOff)
				{
					try
					{
						uint num = 2147483650u;
						if (!_screenOff)
						{
							num |= 1u;
						}
						SetThreadExecutionState(num);
					}
					catch
					{
					}
					for (int i = 0; i < 15; i++)
					{
						if (!_sessionActive && !_screenOff)
						{
							break;
						}
						Thread.Sleep(1000);
					}
				}
				try
				{
					SetThreadExecutionState(2147483648u);
				}
				catch
				{
				}
			})
			{
				IsBackground = true,
				Name = "session-keepawake"
			};
			_keepAwakeThread.Start();
		}
	}

	public static void EndSession()
	{
		_sessionActive = false;
	}

	public static void SetScreenOff(bool off)
	{
		_screenOff = off;
		if (!off)
		{
			return;
		}
		lock (typeof(PowerControl))
		{
			Thread keepAwakeThread = _keepAwakeThread;
			if (keepAwakeThread != null && keepAwakeThread.IsAlive)
			{
				return;
			}
			_keepAwakeThread = new Thread((ThreadStart)delegate
			{
				while (_screenOff)
				{
					try
					{
						SetThreadExecutionState(2147483650u);
					}
					catch
					{
					}
					for (int i = 0; i < 20; i++)
					{
						if (!_screenOff)
						{
							break;
						}
						Thread.Sleep(1000);
					}
				}
				try
				{
					SetThreadExecutionState(2147483648u);
				}
				catch
				{
				}
			})
			{
				IsBackground = true,
				Name = "screen-off-keepawake"
			};
			_keepAwakeThread.Start();
		}
	}

	public static bool MonitorOff(out string detail)
	{
		return Request(2, "已请求关闭显示器", force: false, out detail);
	}

	public static bool MonitorOn(out string detail)
	{
		return Request(-1, "已请求点亮显示器", force: true, out detail);
	}

	private static bool Request(int state, string okText, bool force, out string detail)
	{
		try
		{
			if (!force && Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
			{
				detail = "上一条显示器指令还在执行";
				return true;
			}
			if (force)
			{
				Interlocked.Exchange(ref _inFlight, 1);
			}
			Thread thread = new Thread((ThreadStart)delegate
			{
				try
				{
					SendMessage(HWND_BROADCAST, 274, 61808, state);
				}
				catch
				{
				}
				finally
				{
					Interlocked.Exchange(ref _inFlight, 0);
				}
			});
			thread.IsBackground = true;
			thread.Name = "monitor-power";
			thread.Start();
			detail = okText;
			return true;
		}
		catch (Exception ex)
		{
			Interlocked.Exchange(ref _inFlight, 0);
			detail = ex.Message;
			return false;
		}
	}

	public static bool LockSession(out string detail)
	{
		try
		{
			bool flag = LockWorkStation();
			detail = (flag ? "已锁定会话" : "锁定被系统拒绝（可能已在锁屏）");
			return flag;
		}
		catch (Exception ex)
		{
			detail = ex.Message;
			return false;
		}
	}

	public static void QuitSelf(Action? cleanup, int delayMs = 300)
	{
		Action cleanup2 = cleanup;
		Task.Run(async delegate
		{
			await Task.Delay(delayMs);
			try
			{
				cleanup2?.Invoke();
			}
			catch
			{
			}
			Environment.Exit(0);
		});
	}
}

using System;
using System.Collections.Generic;
using System.Threading;
using LanRemote.Agent.Desktop;
using LanRemote.Shared;

namespace LanRemote.Agent.Input;

public sealed class InputDispatcher : IDisposable
{
	private enum Kind : byte
	{
		Mouse,
		Key
	}

	private struct Item
	{
		public Kind Kind;

		public MouseEvent Mouse;

		public KeyEvent Key;

		public uint Seq;

		public long ClientTicks;

		public Action<uint, long>? Echo;
	}

	private readonly InputInjector _injector;

	private readonly object _gate = new object();

	private readonly LinkedList<Item> _queue = new LinkedList<Item>();

	private readonly AutoResetEvent _signal = new AutoResetEvent(initialState: false);

	private Thread _thread;

	private volatile bool _running = true;

	private long _threadDesktopVersion = -1L;

	private int _consecutiveBlocked;

	private long _injected;

	private long _coalesced;

	private long _worstDelayMs;

	private long _blocked;

	private long _threadRebuilds;

	private int _blockedSinceSuccess;

	private long ThreadRebuilds => Interlocked.Read(ref _threadRebuilds);

	public int Depth
	{
		get
		{
			lock (_gate)
			{
				return _queue.Count;
			}
		}
	}

	public long Injected => Interlocked.Read(ref _injected);

	public long Coalesced => Interlocked.Read(ref _coalesced);

	public long WorstDelayMs => Interlocked.Read(ref _worstDelayMs);

	public long Blocked => Interlocked.Read(ref _blocked);

	public long Rebuilt => Interlocked.Read(ref _threadRebuilds);

	public event Action<string>? ClickDiag;

	public event Action? InputDead;

	public InputDispatcher(InputInjector injector)
	{
		_injector = injector;
		_thread = StartThread();
	}

	private Thread StartThread()
	{
		Thread thread = new Thread(Loop);
		thread.IsBackground = true;
		thread.Name = "input-inject";
		thread.Priority = ThreadPriority.Highest;
		thread.Start();
		return thread;
	}

	private void RebuildThread()
	{
		if (!_running)
		{
			return;
		}
		Interlocked.Increment(ref _threadRebuilds);
		Thread thread = _thread;
		_thread = StartThread();
		try
		{
			if (thread != Thread.CurrentThread)
			{
				thread.Join(500);
			}
		}
		catch
		{
		}
	}

	public void EnqueueMouse(MouseEvent evt, uint seq, long clientTicks, Action<uint, long>? echo)
	{
		MouseAction action = evt.Action;
		bool flag = ((action == MouseAction.Move || action == MouseAction.MoveRelative) ? true : false);
		bool flag2 = flag;
		Item item = default(Item);
		item.Kind = Kind.Mouse;
		item.Mouse = evt;
		item.Seq = seq;
		item.ClientTicks = clientTicks;
		item.Echo = (flag2 ? null : echo);
		Item item2 = item;
		lock (_gate)
		{
			if (flag2 && TryMergeTail(item2))
			{
				Interlocked.Increment(ref _coalesced);
			}
			else
			{
				_queue.AddLast(item2);
			}
		}
		_signal.Set();
	}

	public void EnqueueKey(KeyEvent evt, uint seq, long clientTicks, Action<uint, long>? echo)
	{
		Item item = default(Item);
		item.Kind = Kind.Key;
		item.Key = evt;
		item.Seq = seq;
		item.ClientTicks = clientTicks;
		item.Echo = echo;
		Item value = item;
		lock (_gate)
		{
			_queue.AddLast(value);
		}
		_signal.Set();
	}

	private bool TryMergeTail(Item item)
	{
		LinkedListNode<Item> last = _queue.Last;
		if (last == null)
		{
			return false;
		}
		if (last.Value.Kind != 0)
		{
			return false;
		}
		if (last.Value.Mouse.Action != item.Mouse.Action)
		{
			return false;
		}
		if (item.Mouse.Action == MouseAction.Move)
		{
			Item value = last.Value;
			value.Mouse = item.Mouse;
			last.Value = value;
			return true;
		}
		Item value2 = last.Value;
		value2.Mouse = new MouseEvent
		{
			Action = MouseAction.MoveRelative,
			X = value2.Mouse.X + item.Mouse.X,
			Y = value2.Mouse.Y + item.Mouse.Y,
			Button = value2.Mouse.Button
		};
		last.Value = value2;
		return true;
	}

	private void Loop()
	{
		long num = Volatile.Read(ref _threadDesktopVersion);
		if (num < 0)
		{
			num = SecureDesktop.Version;
			Volatile.Write(ref _threadDesktopVersion, num);
		}
		while (_running)
		{
			long version = SecureDesktop.Version;
			if (version != num)
			{
				Volatile.Write(ref _threadDesktopVersion, version);
				Log.Warn($"输入桌面切换过（{num}→{version}），重建注入线程");
				if (Thread.CurrentThread == _thread)
				{
					RebuildThread();
				}
				break;
			}
			bool flag = false;
			Item item;
			lock (_gate)
			{
				LinkedListNode<Item> first = _queue.First;
				if (first != null)
				{
					item = first.Value;
					_queue.RemoveFirst();
					flag = true;
				}
				else
				{
					item = default(Item);
				}
			}
			if (!flag)
			{
				_signal.WaitOne(4);
				continue;
			}
			bool flag2 = true;
			try
			{
				flag2 = ((item.Kind == Kind.Mouse) ? _injector.InjectMouse(in item.Mouse) : _injector.InjectKey(in item.Key));
			}
			catch
			{
				flag2 = false;
			}
			if (!flag2)
			{
				Interlocked.Increment(ref _blocked);
				_blockedSinceSuccess++;
				if (_blockedSinceSuccess >= 12)
				{
					_blockedSinceSuccess = 0;
					Log.Error($"连续 12 次注入被拒（错误 {InputInjector.LastError}），线程重建也无效，请求重启被控端进程");
					this.InputDead?.Invoke();
					break;
				}
				if (++_consecutiveBlocked >= 3)
				{
					_consecutiveBlocked = 0;
					Log.Warn($"连续 3 次注入被拒（错误 {InputInjector.LastError}），重建注入线程");
					RebuildThread();
					break;
				}
			}
			else
			{
				_consecutiveBlocked = 0;
				_blockedSinceSuccess = 0;
			}
			Interlocked.Increment(ref _injected);
			if (item.Kind == Kind.Mouse && item.Mouse.Action == MouseAction.Down && item.Mouse.Button == MouseButton.Left)
			{
				string lastClickDiag = _injector.LastClickDiag;
				if (!string.IsNullOrEmpty(lastClickDiag))
				{
					this.ClickDiag?.Invoke(lastClickDiag);
				}
			}
			if (item.ClientTicks > 0)
			{
				long num2 = Environment.TickCount64 - item.ClientTicks;
				if (num2 > 0 && num2 > Interlocked.Read(ref _worstDelayMs))
				{
					Interlocked.Exchange(ref _worstDelayMs, num2);
				}
			}
			if (flag2)
			{
				item.Echo?.Invoke(item.Seq, item.ClientTicks);
			}
		}
	}

	public void Dispose()
	{
		_running = false;
		_signal.Set();
		try
		{
			_thread.Join(200);
		}
		catch
		{
		}
		_signal.Dispose();
	}
}

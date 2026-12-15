using System;
using LanRemote.Shared;

namespace LanRemote.Agent.Input;

public sealed class GamepadInjector
{
	private const int Deadzone = 8000;

	private const int TriggerThreshold = 40;

	private const int SC_A = 30;

	private const int SC_D = 32;

	private const int SC_S = 31;

	private const int SC_W = 17;

	private const int SC_Q = 16;

	private const int SC_R = 19;

	private const int SC_E = 18;

	private const int SC_F = 33;

	private const int SC_SPACE = 57;

	private const int SC_ESC = 1;

	private const int SC_ENTER = 28;

	private const int SC_TAB = 15;

	private const int SC_UP = 72;

	private const int SC_DOWN = 80;

	private const int SC_LEFT = 75;

	private const int SC_RIGHT = 77;

	private readonly InputInjector _injector;

	private readonly object _gate = new object();

	private GamepadState _last;

	private int _mouseRemainderX;

	private int _mouseRemainderY;

	public long LastActivityTicks { get; private set; }

	public GamepadInjector(InputInjector injector)
	{
		_injector = injector;
	}

	public void Apply(GamepadState state)
	{
		lock (_gate)
		{
			GamepadState last = _last;
			_last = state;
			LastActivityTicks = Environment.TickCount64;
			ApplyCore(last, state);
		}
	}

	private void ApplyCore(GamepadState previous, GamepadState state)
	{
		ApplyButton(previous, state, GamepadButtons.DPadUp, 72, extended: true);
		ApplyButton(previous, state, GamepadButtons.DPadDown, 80, extended: true);
		ApplyButton(previous, state, GamepadButtons.DPadLeft, 75, extended: true);
		ApplyButton(previous, state, GamepadButtons.DPadRight, 77, extended: true);
		ApplyButton(previous, state, GamepadButtons.Start, 28, extended: false);
		ApplyButton(previous, state, GamepadButtons.Back, 15, extended: false);
		ApplyButton(previous, state, GamepadButtons.A, 57, extended: false);
		ApplyButton(previous, state, GamepadButtons.B, 1, extended: false);
		ApplyButton(previous, state, GamepadButtons.X, 18, extended: false);
		ApplyButton(previous, state, GamepadButtons.Y, 33, extended: false);
		ApplyButton(previous, state, GamepadButtons.LeftShoulder, 16, extended: false);
		ApplyButton(previous, state, GamepadButtons.RightShoulder, 19, extended: false);
		ApplyAxis(state.LeftX, state.LeftY, previous.LeftX, previous.LeftY);
		ApplyLook(state.RightX, state.RightY);
		ApplyTrigger(previous.RightTrigger, state.RightTrigger, MouseButton.Left);
		ApplyTrigger(previous.LeftTrigger, state.LeftTrigger, MouseButton.Right);
	}

	public void ReleaseAll()
	{
		lock (_gate)
		{
			GamepadState last = _last;
			if (last.Buttons != 0 || last.LeftX != 0 || last.LeftY != 0 || last.LeftTrigger != 0 || last.RightTrigger != 0)
			{
				_last = default(GamepadState);
				ApplyCore(last, default(GamepadState));
			}
		}
	}

	private void ApplyButton(GamepadState previous, GamepadState current, GamepadButtons button, int scanCode, bool extended)
	{
		bool num = (previous.Buttons & button) != 0;
		bool flag = (current.Buttons & button) != 0;
		if (num != flag)
		{
			InputInjector injector = _injector;
			KeyEvent evt = new KeyEvent
			{
				Down = flag,
				ScanCode = scanCode,
				Extended = extended
			};
			injector.InjectKey(in evt);
		}
	}

	private void ApplyAxis(short x, short y, short previousX, short previousY)
	{
		bool flag = x < -8000;
		bool flag2 = x > 8000;
		bool flag3 = y > 8000;
		bool flag4 = y < -8000;
		bool flag5 = previousX < -8000;
		bool flag6 = previousX > 8000;
		bool flag7 = previousY > 8000;
		bool flag8 = previousY < -8000;
		if (flag != flag5)
		{
			Key(30, flag);
		}
		if (flag2 != flag6)
		{
			Key(32, flag2);
		}
		if (flag3 != flag7)
		{
			Key(17, flag3);
		}
		if (flag4 != flag8)
		{
			Key(31, flag4);
		}
	}

	private void ApplyLook(short x, short y)
	{
		if (Math.Abs(x) < 8000 && Math.Abs(y) < 8000)
		{
			_mouseRemainderX = (_mouseRemainderY = 0);
			return;
		}
		double num = 24.0;
		double num2 = (double)x / 32768.0 * num;
		double num3 = (double)(-y) / 32768.0 * num;
		_mouseRemainderX += (int)(num2 * 16.0);
		_mouseRemainderY += (int)(num3 * 16.0);
		int num4 = _mouseRemainderX / 16;
		int num5 = _mouseRemainderY / 16;
		_mouseRemainderX -= num4 * 16;
		_mouseRemainderY -= num5 * 16;
		if (num4 != 0 || num5 != 0)
		{
			InputInjector injector = _injector;
			MouseEvent evt = new MouseEvent
			{
				Action = MouseAction.MoveRelative,
				X = num4,
				Y = num5
			};
			injector.InjectMouse(in evt);
		}
	}

	private void ApplyTrigger(byte previous, byte current, MouseButton button)
	{
		bool num = previous >= 40;
		bool flag = current >= 40;
		if (num != flag)
		{
			InputInjector injector = _injector;
			MouseEvent evt = new MouseEvent
			{
				Action = (flag ? MouseAction.Down : MouseAction.Up),
				Button = button
			};
			injector.InjectMouse(in evt);
		}
	}

	private void Key(int scanCode, bool down)
	{
		InputInjector injector = _injector;
		KeyEvent evt = new KeyEvent
		{
			Down = down,
			ScanCode = scanCode,
			Extended = false
		};
		injector.InjectKey(in evt);
	}
}

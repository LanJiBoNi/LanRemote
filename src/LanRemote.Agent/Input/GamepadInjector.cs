using LanRemote.Agent.Input;
using LanRemote.Shared;

namespace LanRemote.Agent.Input;

/// <summary>
/// 手柄 → 远端输入。没有虚拟手柄驱动（ViGEm）时，把 XInput 状态映射成键盘鼠标，
/// 这样绝大多数游戏和模拟器都能直接用；映射表在下方集中维护，便于按游戏调整。
/// </summary>
public sealed class GamepadInjector
{
    private const int Deadzone = 8000;      // 约 0.24
    private const int TriggerThreshold = 40;

    // 扫描码（Set 1），扩展键单独标记
    private const int SC_A = 0x1E;
    private const int SC_D = 0x20;
    private const int SC_S = 0x1F;
    private const int SC_W = 0x11;
    private const int SC_Q = 0x10;
    private const int SC_R = 0x13;
    private const int SC_E = 0x12;
    private const int SC_F = 0x21;
    private const int SC_SPACE = 0x39;
    private const int SC_ESC = 0x01;
    private const int SC_ENTER = 0x1C;
    private const int SC_TAB = 0x0F;
    private const int SC_UP = 0x48;
    private const int SC_DOWN = 0x50;
    private const int SC_LEFT = 0x4B;
    private const int SC_RIGHT = 0x4D;

    private readonly InputInjector _injector;
    private readonly object _gate = new();
    private GamepadState _last;
    private int _mouseRemainderX;
    private int _mouseRemainderY;

    public GamepadInjector(InputInjector injector)
    {
        _injector = injector;
    }

    /// <summary>最近一次收到手柄状态的时间，用于判断手柄是否还在用。</summary>
    public long LastActivityTicks { get; private set; }

    public void Apply(GamepadState state)
    {
        lock (_gate)
        {
            var previous = _last;
            _last = state;
            LastActivityTicks = Environment.TickCount64;
            ApplyCore(previous, state);
        }
    }

    private void ApplyCore(GamepadState previous, GamepadState state)
    {
        ApplyButton(previous, state, GamepadButtons.DPadUp, SC_UP, extended: true);
        ApplyButton(previous, state, GamepadButtons.DPadDown, SC_DOWN, extended: true);
        ApplyButton(previous, state, GamepadButtons.DPadLeft, SC_LEFT, extended: true);
        ApplyButton(previous, state, GamepadButtons.DPadRight, SC_RIGHT, extended: true);
        ApplyButton(previous, state, GamepadButtons.Start, SC_ENTER, extended: false);
        ApplyButton(previous, state, GamepadButtons.Back, SC_TAB, extended: false);
        ApplyButton(previous, state, GamepadButtons.A, SC_SPACE, extended: false);
        ApplyButton(previous, state, GamepadButtons.B, SC_ESC, extended: false);
        ApplyButton(previous, state, GamepadButtons.X, SC_E, extended: false);
        ApplyButton(previous, state, GamepadButtons.Y, SC_F, extended: false);
        ApplyButton(previous, state, GamepadButtons.LeftShoulder, SC_Q, extended: false);
        ApplyButton(previous, state, GamepadButtons.RightShoulder, SC_R, extended: false);

        // 左摇杆 → WASD
        ApplyAxis(state.LeftX, state.LeftY, previous.LeftX, previous.LeftY);

        // 右摇杆 → 相对鼠标移动（视角）
        ApplyLook(state.RightX, state.RightY);

        // 扳机 → 左右键
        ApplyTrigger(previous.RightTrigger, state.RightTrigger, MouseButton.Left);
        ApplyTrigger(previous.LeftTrigger, state.LeftTrigger, MouseButton.Right);
    }

    /// <summary>会话结束/手柄拔掉时把所有按下的键松开，避免远端卡键。</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            var state = _last;
            if (state.Buttons == GamepadButtons.None && state.LeftX == 0 && state.LeftY == 0 &&
                state.LeftTrigger == 0 && state.RightTrigger == 0)
            {
                return;
            }

            _last = default;
            ApplyCore(state, default);
        }
    }

    private void ApplyButton(GamepadState previous, GamepadState current, GamepadButtons button, int scanCode, bool extended)
    {
        bool was = (previous.Buttons & button) != 0;
        bool now = (current.Buttons & button) != 0;
        if (was == now) return;

        _injector.InjectKey(new KeyEvent { Down = now, ScanCode = scanCode, Extended = extended });
    }

    private void ApplyAxis(short x, short y, short previousX, short previousY)
    {
        bool left = x < -Deadzone;
        bool right = x > Deadzone;
        bool up = y > Deadzone;      // XInput 的 Y 轴向上为正
        bool down = y < -Deadzone;

        bool previousLeft = previousX < -Deadzone;
        bool previousRight = previousX > Deadzone;
        bool previousUp = previousY > Deadzone;
        bool previousDown = previousY < -Deadzone;

        if (left != previousLeft) Key(SC_A, left);
        if (right != previousRight) Key(SC_D, right);
        if (up != previousUp) Key(SC_W, up);
        if (down != previousDown) Key(SC_S, down);
    }

    private void ApplyLook(short x, short y)
    {
        if (Math.Abs(x) < Deadzone && Math.Abs(y) < Deadzone)
        {
            _mouseRemainderX = _mouseRemainderY = 0;
            return;
        }

        // 摇杆值 → 像素增量，残留小数累加避免慢速推动时丢步
        double speed = 24.0;
        double dx = x / 32768.0 * speed;
        double dy = -y / 32768.0 * speed;

        _mouseRemainderX += (int)(dx * 16);
        _mouseRemainderY += (int)(dy * 16);

        int moveX = _mouseRemainderX / 16;
        int moveY = _mouseRemainderY / 16;
        _mouseRemainderX -= moveX * 16;
        _mouseRemainderY -= moveY * 16;

        if (moveX == 0 && moveY == 0) return;

        _injector.InjectMouse(new MouseEvent
        {
            Action = MouseAction.MoveRelative,
            X = moveX,
            Y = moveY,
        });
    }

    private void ApplyTrigger(byte previous, byte current, MouseButton button)
    {
        bool was = previous >= TriggerThreshold;
        bool now = current >= TriggerThreshold;
        if (was == now) return;

        _injector.InjectMouse(new MouseEvent
        {
            Action = now ? MouseAction.Down : MouseAction.Up,
            Button = button,
        });
    }

    private void Key(int scanCode, bool down)
    {
        _injector.InjectKey(new KeyEvent { Down = down, ScanCode = scanCode, Extended = false });
    }
}
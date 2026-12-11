using System.Runtime.InteropServices;
using LanRemote.Shared;

namespace LanRemote.Client;

/// <summary>
/// XInput 手柄采集：后台线程按 120Hz 轮询，状态有变化或摇杆超出死区才上报，
/// 空闲时不上报，避免白白占用带宽。拔掉手柄会自动停止。
/// </summary>
public sealed class GamepadPoller : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState14(uint index, out XINPUT_STATE state);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState910(uint index, out XINPUT_STATE state);

    private static bool _broken;

    private readonly Func<GamepadState, bool> _send;
    private Thread? _thread;
    private volatile bool _running;
    private int _lastPacket = -1;
    private GamepadState _lastSent;
    private bool _connected;

    public GamepadPoller(Func<GamepadState, bool> send)
    {
        _send = send;
    }

    public event Action<bool, string>? StateChanged;

    public bool IsConnected => _connected;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "gamepad" };
        _thread.Start();
    }

    private void Loop()
    {
        while (_running)
        {
            try
            {
                if (!Poll(out var state, out uint packet))
                {
                    if (_connected)
                    {
                        _connected = false;
                        _send(default);
                        StateChanged?.Invoke(false, "手柄已断开");
                    }

                    Thread.Sleep(500);
                    continue;
                }

                if (!_connected)
                {
                    _connected = true;
                    StateChanged?.Invoke(true, "手柄已连接");
                }

                if (packet != (uint)_lastPacket || Changed(state, _lastSent))
                {
                    _lastPacket = (int)packet;
                    _lastSent = state;
                    _send(state);
                }

                Thread.Sleep(8);
            }
            catch
            {
                Thread.Sleep(500);
            }
        }
    }

    private static bool Poll(out GamepadState state, out uint packet)
    {
        state = default;
        packet = 0;
        if (_broken) return false;

        try
        {
            uint result = XInputGetState14(0, out var raw);
            if (result != 0)
            {
                result = XInputGetState910(0, out raw);
            }

            if (result != 0) return false;

            packet = raw.dwPacketNumber;
            state = new GamepadState
            {
                Buttons = (GamepadButtons)raw.Gamepad.wButtons,
                LeftTrigger = raw.Gamepad.bLeftTrigger,
                RightTrigger = raw.Gamepad.bRightTrigger,
                LeftX = raw.Gamepad.sThumbLX,
                LeftY = raw.Gamepad.sThumbLY,
                RightX = raw.Gamepad.sThumbRX,
                RightY = raw.Gamepad.sThumbRY,
            };
            return true;
        }
        catch (DllNotFoundException)
        {
            _broken = true;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            _broken = true;
            return false;
        }
    }

    private static bool Changed(GamepadState a, GamepadState b)
    {
        const int threshold = 1500;
        return a.Buttons != b.Buttons
               || Math.Abs(a.LeftTrigger - b.LeftTrigger) > 8
               || Math.Abs(a.RightTrigger - b.RightTrigger) > 8
               || Math.Abs(a.LeftX - b.LeftX) > threshold
               || Math.Abs(a.LeftY - b.LeftY) > threshold
               || Math.Abs(a.RightX - b.RightX) > threshold
               || Math.Abs(a.RightY - b.RightY) > threshold;
    }

    public void Dispose()
    {
        _running = false;
        try { _thread?.Join(300); } catch { /* 忽略 */ }

        if (_connected)
        {
            _send(default);
            _connected = false;
        }
    }
}
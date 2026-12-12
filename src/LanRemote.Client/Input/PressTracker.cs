using LanRemote.Shared;

namespace LanRemote.Client;

/// <summary>
/// 记录本端「已经发到被控端按下、还没收到对应抬起」的输入：
/// 键盘按 scanCode + extended 记账（左右 Shift/Ctrl/Alt 公用一个 vk，必须用扫描码区分），
/// 鼠标只记左 / 右 / 中三键。退出、断链、panic 时照这份表逐键补 up。
/// 表本身不负责发送，只出快照；键盘钩子线程、UI 线程、定时器都可能碰，方法内加锁。
/// </summary>
public sealed class InputPressTracker
{
    private readonly object _lock = new();

    // key = scanCode | (extended ? 0x200 : 0) -> (scan, ext)
    private readonly Dictionary<int, (int Scan, bool Ext)> _keys = new();
    private bool _leftDown;
    private bool _rightDown;
    private bool _middleDown;

    public static int KeyId(int scanCode, bool extended) => scanCode | (extended ? 0x200 : 0);

    /// <summary>同步一条键盘 down/up 记录。scanCode 为 0 的合成键不记账（映射不出真实键）。</summary>
    public void TrackKey(int scanCode, bool extended, bool down)
    {
        if (scanCode <= 0) return;

        lock (_lock)
        {
            int id = KeyId(scanCode, extended);
            if (down) _keys[id] = (scanCode, extended);
            else _keys.Remove(id);
        }
    }

    /// <summary>同步一条鼠标按键 down/up。X1/X2 不在本记账范围（被控端也只跟踪三键）。</summary>
    public void TrackMouse(MouseButton button, bool down)
    {
        lock (_lock)
        {
            switch (button)
            {
                case MouseButton.Left: _leftDown = down; break;
                case MouseButton.Right: _rightDown = down; break;
                case MouseButton.Middle: _middleDown = down; break;
            }
        }
    }

    /// <summary>取出仍按着的键盘快照并清空记账：键盘 up 只补一次，重复 panic 不会重复发键。</summary>
    public List<(int Scan, bool Ext)> DrainKeys()
    {
        lock (_lock)
        {
            var snapshot = _keys.Values.ToList();
            _keys.Clear();
            return snapshot;
        }
    }

    /// <summary>取出仍按着的鼠标三键快照并清空记账。</summary>
    public (bool Left, bool Right, bool Middle) DrainMouse()
    {
        lock (_lock)
        {
            var snapshot = (_leftDown, _rightDown, _middleDown);
            _leftDown = _rightDown = _middleDown = false;
            return snapshot;
        }
    }
}

/// <summary>
/// 进程内还活着的会话登记册。进程级退出钩子（ProcessExit / UnhandledException / Ctrl+C）
/// 拿不到 MainWindow 持有的会话引用，遍历这里登记的弱引用逐个补 panic-release。
/// </summary>
internal static class SessionPanicRegistry
{
    private static readonly List<WeakReference<ClientSession>> _items = new();
    private static readonly object _lock = new();

    public static void Add(ClientSession session)
    {
        lock (_lock)
        {
            _items.RemoveAll(r => !r.TryGetTarget(out _));
            _items.Add(new WeakReference<ClientSession>(session));
        }
    }

    public static void Remove(ClientSession session)
    {
        lock (_lock)
        {
            _items.RemoveAll(r => !r.TryGetTarget(out var s) || ReferenceEquals(s, session));
        }
    }

    /// <summary>让所有仍存活的会话把还按着的输入补 up。逐个 try/catch，一条失败不影响其余。</summary>
    public static void PanicReleaseAll()
    {
        List<ClientSession> alive;
        lock (_lock)
        {
            alive = _items
                .Where(r => r.TryGetTarget(out _))
                .Select(r => r.TryGetTarget(out var s) ? s : null!)
                .Where(s => s != null)
                .ToList();
        }

        foreach (var session in alive)
        {
            try { session.PanicReleaseInputs(); }
            catch { /* 释放路径：连接可能正在断，忽略 */ }
        }
    }
}

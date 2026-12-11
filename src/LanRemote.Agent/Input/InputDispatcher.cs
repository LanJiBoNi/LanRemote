using LanRemote.Shared;

namespace LanRemote.Agent.Input;

/// <summary>
/// 输入注入调度器：读线程只管把事件放进队列，注入在独立线程上做。
///
/// 为什么必须这样：SendInput 是同步调用，一次 0.1~1ms。原来在收包线程里直接注入，
/// 高回报率鼠标一秒上千个移动事件时，队列只会越排越长——实测输入往返到过 641ms。
/// 这里做两件事：
///   1) 收包与注入解耦，收包线程永远不阻塞；
///   2) 队列内合并移动事件——绝对移动只留最新一个位置，相对移动累加位移，
///      按键/滚轮/按键按下这类"必须按顺序、一次都不能少"的事件原样保留。
/// 结果是无论对端发多快、发多少，注入延迟都稳定在 1ms 量级，且不会丢真实位移。
/// </summary>
public sealed class InputDispatcher : IDisposable
{
    private enum Kind : byte { Mouse, Key }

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
    private readonly object _gate = new();
    private readonly LinkedList<Item> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private Thread _thread;
    private volatile bool _running = true;

    /// <summary>这个注入线程上一次绑定的桌面版本。桌面一变，线程就得重开。</summary>
    private long _threadDesktopVersion = -1;
    private int _consecutiveBlocked;

    private long _injected;
    private long _coalesced;
    private long _worstDelayMs;
    private long _blocked;

    public InputDispatcher(InputInjector injector)
    {
        _injector = injector;
        _thread = StartThread();
    }

    private Thread StartThread()
    {
        var t = new Thread(Loop)
        {
            IsBackground = true,
            Name = "input-inject",
            Priority = ThreadPriority.Highest,
        };
        t.Start();
        return t;
    }

    /// <summary>
    /// 换一条干净线程继续注入。
    ///
    /// 桌面是"线程属性"：线程一旦用 SetThreadDesktop 绑过 Winlogon（UAC/锁屏），
    /// 系统回到 Default 之后这条线程往往再也切不回来——SetThreadDesktop 报 170（资源忙），
    /// 之后每一次注入都被拒（错误 5），现象就是"UAC 走一次，键鼠永久失灵"，
    /// 只有重启进程才恢复。所以这里不跟它讲道理，直接换线程，新线程第一次注入前会重新绑定。
    /// 队列留在原对象里，新线程接着消费，不会丢事件。
    /// </summary>
    private void RebuildThread()
    {
        if (!_running) return;

        Interlocked.Increment(ref _threadRebuilds);

        var old = _thread;
        _thread = StartThread();

        // 老线程自己会从 Loop 里退出（下面的版本检查就是出口），这里只等它一下
        try { if (old != Thread.CurrentThread) old.Join(500); } catch { /* 忽略 */ }
    }

    private long ThreadRebuilds => Interlocked.Read(ref _threadRebuilds);
    private long _threadRebuilds;

    /// <summary>队列里有没有积压（0 表示注入跟得上）。OSD/自检用。</summary>
    public int Depth
    {
        get { lock (_gate) return _queue.Count; }
    }

    public long Injected => Interlocked.Read(ref _injected);
    public long Coalesced => Interlocked.Read(ref _coalesced);
    public long WorstDelayMs => Interlocked.Read(ref _worstDelayMs);

    /// <summary>被系统拒绝注入的累计次数（UIPI 拦截、目标窗口提权）。</summary>
    public long Blocked => Interlocked.Read(ref _blocked);

    /// <summary>注入线程被重建过几次（桌面切换、连续注入被拒时重建）。</summary>
    public long Rebuilt => Interlocked.Read(ref _threadRebuilds);

    /// <summary>每次"左键按下"注入后触发，参数是被控端的现场快照文本。</summary>
    public event Action<string>? ClickDiag;

    /// <summary>
    /// 注入彻底送不进去了（换线程、重绑都救不回来）：宿主要靠它把整个被控端进程重开。
    /// 实测 UAC 走一圈之后，进程级状态会坏到"任何线程都返回错误 5"，只有重开进程能恢复。
    /// </summary>
    public event Action? InputDead;

    /// <summary>自上次成功注入以来，连续被拒的总次数。</summary>
    private int _blockedSinceSuccess;

    public void EnqueueMouse(MouseEvent evt, uint seq, long clientTicks, Action<uint, long>? echo)
    {
        bool isMove = evt.Action is MouseAction.Move or MouseAction.MoveRelative;
        var item = new Item
        {
            Kind = Kind.Mouse,
            Mouse = evt,
            Seq = seq,
            ClientTicks = clientTicks,
            Echo = isMove ? null : echo,   // 移动不需要回执，回执只给"按下/抬起/滚轮"这种离散动作
        };

        lock (_gate)
        {
            if (isMove && TryMergeTail(item))
            {
                Interlocked.Increment(ref _coalesced);
            }
            else
            {
                _queue.AddLast(item);
            }
        }

        _signal.Set();
    }

    public void EnqueueKey(KeyEvent evt, uint seq, long clientTicks, Action<uint, long>? echo)
    {
        var item = new Item
        {
            Kind = Kind.Key,
            Key = evt,
            Seq = seq,
            ClientTicks = clientTicks,
            Echo = echo,
        };

        lock (_gate) _queue.AddLast(item);
        _signal.Set();
    }

    /// <summary>只有"队尾也是移动"时才合并，这样按下/抬起之间的相对顺序绝不会被打乱。</summary>
    private bool TryMergeTail(Item item)
    {
        if (_queue.Last is not { } last) return false;
        if (last.Value.Kind != Kind.Mouse) return false;
        if (last.Value.Mouse.Action != item.Mouse.Action) return false;

        if (item.Mouse.Action == MouseAction.Move)
        {
            // 绝对移动：中间位置对最终落点毫无意义，直接换成最新的
            var merged = last.Value;
            merged.Mouse = item.Mouse;
            last.Value = merged;
            return true;
        }

        // 相对移动：位移必须累加，否则快速甩动会丢物理距离
        var acc = last.Value;
        acc.Mouse = new MouseEvent
        {
            Action = MouseAction.MoveRelative,
            X = acc.Mouse.X + item.Mouse.X,
            Y = acc.Mouse.Y + item.Mouse.Y,
            Button = acc.Mouse.Button,
        };
        last.Value = acc;
        return true;
    }

    private void Loop()
    {
        long myDesktopVersion = Volatile.Read(ref _threadDesktopVersion);
        if (myDesktopVersion < 0)
        {
            myDesktopVersion = Desktop.SecureDesktop.Version;
            Volatile.Write(ref _threadDesktopVersion, myDesktopVersion);
        }

        while (_running)
        {
            // 桌面被切换过（进出 UAC、锁屏）：这条线程绑过 Winlogon，系统回到 Default 后
            // 一般再也切不回来。留着它只会让"每一次注入都被拒"，必须换线程重绑。
            long desktopNow = Desktop.SecureDesktop.Version;
            if (desktopNow != myDesktopVersion)
            {
                Volatile.Write(ref _threadDesktopVersion, desktopNow);
                Log.Warn($"输入桌面切换过（{myDesktopVersion}→{desktopNow}），重建注入线程");
                if (ReferenceEquals(Thread.CurrentThread, _thread)) RebuildThread();
                return;
            }

            Item item;
            bool has = false;

            lock (_gate)
            {
                if (_queue.First is { } first)
                {
                    item = first.Value;
                    _queue.RemoveFirst();
                    has = true;
                }
                else
                {
                    item = default;
                }
            }

            if (!has)
            {
                _signal.WaitOne(4);
                continue;
            }

            bool injected = true;
            try
            {
                injected = item.Kind == Kind.Mouse
                    ? _injector.InjectMouse(item.Mouse)
                    : _injector.InjectKey(item.Key);
            }
            catch
            {
                // 注入失败（比如目标机正好在切会话）不能把注入线程弄死
                injected = false;
            }

            if (!injected)
            {
                Interlocked.Increment(ref _blocked);
                _blockedSinceSuccess++;

                // 换线程也救不回来：说明坏的是进程级状态（UAC 之后实测就是这样），
                // 继续原地重试只会让用户一直点不动。交给宿主重开进程。
                if (_blockedSinceSuccess >= 12)
                {
                    _blockedSinceSuccess = 0;
                    Log.Error($"连续 12 次注入被拒（错误 {InputInjector.LastError}），线程重建也无效，请求重启被控端进程");
                    InputDead?.Invoke();
                    return;
                }

                // 连着三次就换线程，别让用户一直对着"点了没反应"。
                if (++_consecutiveBlocked >= 3)
                {
                    _consecutiveBlocked = 0;
                    Log.Warn($"连续 3 次注入被拒（错误 {InputInjector.LastError}），重建注入线程");
                    RebuildThread();
                    return;
                }
            }
            else
            {
                _consecutiveBlocked = 0;
                _blockedSinceSuccess = 0;
            }
            Interlocked.Increment(ref _injected);

            // 左键按下之后，把被控端的"现场快照"交给会话层汇报给控制端。
            // SendInput 被 UIPI 拦掉时既不报错、返回值也是 1，光看返回值根本发现不了，
            // 所以必须由注入器自己核对"系统是不是真的认为左键按下了"。
            if (item.Kind == Kind.Mouse
                && item.Mouse.Action == MouseAction.Down
                && item.Mouse.Button == MouseButton.Left)
            {
                string diag = _injector.LastClickDiag;
                if (!string.IsNullOrEmpty(diag)) ClickDiag?.Invoke(diag);
            }

            if (item.ClientTicks > 0)
            {
                long delay = Environment.TickCount64 - item.ClientTicks;
                if (delay > 0 && delay > Interlocked.Read(ref _worstDelayMs))
                {
                    Interlocked.Exchange(ref _worstDelayMs, delay);
                }
            }

            // 回执在"注入完成之后"发，这样测出来的是真实的端到端时延，而不是排队时间。
            // 被系统挡掉（UIPI/权限不足）就不回执：控制端那边"丢 N"会跟着涨，问题在界面上可见。
            if (injected) item.Echo?.Invoke(item.Seq, item.ClientTicks);
        }
    }

    public void Dispose()
    {
        _running = false;
        _signal.Set();
        try { _thread.Join(200); } catch { /* 忽略 */ }
        _signal.Dispose();
    }
}

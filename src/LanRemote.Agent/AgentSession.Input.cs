using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanRemote.Agent.Capture;
using LanRemote.Agent.Encoding;
using LanRemote.Agent.Input;
using LanRemote.Agent.Net;
using LanRemote.Agent.SystemTools;
using LanRemote.Shared;
using LanRemote.Shared.Diag;
using LanRemote.Shared.Roles;
using LanRemote.Shared.Video;

namespace LanRemote.Agent;

public sealed partial class AgentSession
{
    private readonly object _keyLock = new();
    // 扫二维码式记"哪些键还按着" + 按下时刻：卡键看门狗据此判断该不该强制抬起
    private readonly Dictionary<long, long> _pressedKeys = new();
    private bool _leftDown, _rightDown, _middleDown;
    // 鼠标键按下时刻：P0-4 起鼠标键也纳入卡键判定（原来只是三个 bool，看不出"按了多久"）
    private long _leftDownAt, _rightDownAt, _middleDownAt;

    /// <summary>
    /// 最近一次从控制端收到**任何**报文的时刻。
    ///
    /// 这是 P0-4 的关键信号：控制端 1 秒发一次心跳，所以"链路连续几秒一条报文都没有"
    /// 只可能是对端没了（进程被杀 / 崩溃）或网断了（拔线 / 掉 WiFi）——这正是按键永远等不到 up
    /// 的那两种情形。用它区分"用户真按着键在操作"（心跳照常）和"对端已经没了"（心跳停了）。
    /// </summary>
    private long _lastLinkTicks;

    private void TrackMouse(MouseEvent mouse)
    {
        bool down = mouse.Action == MouseAction.Down;
        bool up = mouse.Action == MouseAction.Up;
        if (!down && !up) return;

        long now = Environment.TickCount64;
        switch (mouse.Button)
        {
            case MouseButton.Left: _leftDown = down; if (down) _leftDownAt = now; break;
            case MouseButton.Right: _rightDown = down; if (down) _rightDownAt = now; break;
            case MouseButton.Middle: _middleDown = down; if (down) _middleDownAt = now; break;
        }
    }

    private void TrackKey(KeyEvent key)
    {
        long token = (long)(uint)(key.ScanCode & 0xFFFF) | (key.Extended ? 1L << 32 : 0);
        lock (_keyLock)
        {
            if (key.Down) _pressedKeys[token] = Environment.TickCount64;
            else _pressedKeys.Remove(token);
        }
    }

    /// <summary>
    /// 卡键看门狗（P0-4 扩容版）。
    ///
    /// 原来只管修饰键（Alt/Ctrl/Shift/Win）按着超过 8 秒：修饰键粘住会让整个桌面失灵，
    /// 症状最显眼。但上一轮事故里一起粘住的还有普通键（W/A/S/D）和鼠标左键——普通键粘住等于
    /// 目标应用持续输入，鼠标左键粘住等于拖拽残留，一样是"人不在机器前才发现"的灾难。
    ///
    /// 现在分三档，判据逐档收紧，宁可少抬也不误抬：
    ///   1) 断链档（最硬）：控制端心跳停了（≥4 秒一条报文都没有）——对端已死或网已断，
    ///      这些键永远等不到 up，立刻全抬（含鼠标键），不等任何长计时。
    ///   2) 修饰键档：按着 ≥8 秒 + 控制端 ≥3 秒没给输入（原判据不变，这条已现场验证）。
    ///   3) 普通键/鼠标键档：按着 ≥20 秒 + 控制端 ≥10 秒没给输入。正常打字、正常拖拽、
    ///      按住方向键跑图都远到不了 20 秒；真到这一步基本就是"up 丢了"。
    /// 释放一律走 ReleaseAllInputs()（同一实现，不另写一套），日志带 [WRN] 便于现场 grep。
    /// </summary>
    private void StuckKeyWatch()
    {
        while (_running)
        {
            Thread.Sleep(1000);
            if (!_running) break;

            var injector = _injector;
            if (injector == null) continue;

            long now = Environment.TickCount64;

            // ── 档 1：链路已死 ──
            long sinceLink = now - Interlocked.Read(ref _lastLinkTicks);
            if (sinceLink >= 4000)
            {
                int held = PressedInputCount();
                if (held > 0)
                {
                    ReleaseAllInputs();
                    Log.Warn($"[WRN] 断链释放：控制端 {sinceLink}ms 一条报文都没有（心跳已停，判定对端没了或网断了），"
                             + $"已强制抬起 {held} 个按键/鼠标键，不再等 up");
                }

                // 已经 10 秒没有任何报文：这个会话八成是"半开连接"（对端被 kill / 拔线，TCP 还没超时）。
                // 再留着它只会占住唯一的那块屏幕编码（新控制端接不进来），所以主动收摊走 Teardown。
                // 这一步只清会话，不清机器状态：Teardown 会把虚拟屏/分辨率/缩放一并还原。
                if (sinceLink >= 10_000)
                {
                    Log.Warn($"[WRN] 链路 {sinceLink}ms 无任何报文，判定为半开连接，主动收摊（Teardown 会还原虚拟屏与分辨率）");
                    RequestStop();
                }

                continue;
            }

            // ── 档 2/3：链路还在，只是某些键按得太久 ──
            long sinceInput = now - Interlocked.Read(ref _lastInputTicks);
            if (sinceInput < 3000) continue;   // 控制端刚还在动：宁可不处理

            List<long>? modifiers = null;
            List<long>? others = null;
            lock (_keyLock)
            {
                foreach (var (token, downAt) in _pressedKeys)
                {
                    int scan = (int)(token & 0xFFFF);
                    long heldMs = now - downAt;

                    if (IsModifierScan(scan))
                    {
                        if (heldMs >= 8000) (modifiers ??= new List<long>()).Add(token);
                    }
                    else if (heldMs >= 20_000 && sinceInput >= 10_000)
                    {
                        (others ??= new List<long>()).Add(token);
                    }
                }
            }

            // 鼠标键同理：按着 ≥20 秒且 ≥10 秒没有任何输入，基本就是 up 丢了
            bool mouseStuck = sinceInput >= 10_000
                              && ((_leftDown && now - _leftDownAt >= 20_000)
                                  || (_rightDown && now - _rightDownAt >= 20_000)
                                  || (_middleDown && now - _middleDownAt >= 20_000));

            if (modifiers == null && others == null && !mouseStuck) continue;

            // 一到三级都走同一个释放实现：先按 token 逐个抬键盘，再由 ReleaseAllInputs 统一收尾
            foreach (long token in modifiers ?? new List<long>())
            {
                injector.InjectKey(new KeyEvent
                {
                    Down = false,
                    ScanCode = (int)(token & 0xFFFF),
                    Extended = (token & (1L << 32)) != 0,
                });
            }

            foreach (long token in others ?? new List<long>())
            {
                injector.InjectKey(new KeyEvent
                {
                    Down = false,
                    ScanCode = (int)(token & 0xFFFF),
                    Extended = (token & (1L << 32)) != 0,
                });
            }

            // 统一收尾：把记账清干净、鼠标键一起抬（X/Y=-1 不动光标）。
            // 上面对 modifiers/others 已经发过 up，这里再发一次是幂等的（系统对重复 up 无副作用），
            // 换来的是"记账与真实状态一定一致"，不做两套逻辑。
            ReleaseAllInputs();

            int total = (modifiers?.Count ?? 0) + (others?.Count ?? 0) + (mouseStuck ? 1 : 0);
            Log.Warn($"[WRN] 卡键释放：{total} 个键/鼠标键按着太久"
                     + $"（修饰键≥8s·普通键/鼠标键≥20s，控制端已 {sinceInput}ms 无输入），已强制抬起");
        }
    }

    /// <summary>当前有多少个"按下未抬起"的输入（键盘 + 鼠标键）。</summary>
    private int PressedInputCount()
    {
        lock (_keyLock)
        {
            int n = _pressedKeys.Count;
            if (_leftDown) n++;
            if (_rightDown) n++;
            if (_middleDown) n++;
            return n;
        }
    }

    /// <summary>0x1D=Ctrl 0x2A/0x36=Shift 0x38=Alt 0x5B/0x5C=Win。</summary>
    private static bool IsModifierScan(int scan)
    {
        return scan is 0x1D or 0x2A or 0x36 or 0x38 or 0x5B or 0x5C;
    }

    private void ReleaseAllInputs()
    {
        var injector = _injector;
        if (injector == null) return;

        lock (_keyLock)
        {
            foreach (long token in _pressedKeys.Keys.ToList())
            {
                injector.InjectKey(new KeyEvent
                {
                    Down = false,
                    ScanCode = (int)(token & 0xFFFF),
                    Extended = (token & (1L << 32)) != 0,
                });
            }
            _pressedKeys.Clear();
        }

        // X/Y 传负数 = "只抬按键，不要动光标"：释放时把光标跳到左上角是很讨厌的行为
        if (_leftDown) injector.InjectMouse(new MouseEvent { Action = MouseAction.Up, Button = MouseButton.Left, X = -1, Y = -1 });
        if (_rightDown) injector.InjectMouse(new MouseEvent { Action = MouseAction.Up, Button = MouseButton.Right, X = -1, Y = -1 });
        if (_middleDown) injector.InjectMouse(new MouseEvent { Action = MouseAction.Up, Button = MouseButton.Middle, X = -1, Y = -1 });
        _leftDown = _rightDown = _middleDown = false;
    }
}

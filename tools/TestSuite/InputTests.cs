using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using LanRemote.Shared;

namespace LanRemote.TestSuite;

/// <summary>
/// 鼠标/键盘闭环验证：在本机开一个可见窗口当"靶子"，通过协议把输入发到被控端，
/// 再回来检查光标真实位置、控件真实响应——不是"发了就算成功"。
/// </summary>
internal static class InputTests
{
    private static readonly List<(string Name, bool Ok, string Detail)> Results = new();

    public static IReadOnlyList<(string Name, bool Ok, string Detail)> Run(RawClient client, MonitorInfo monitor)
    {
        Results.Clear();

        using var sink = new InputSink();
        sink.WaitReady(5000);

        try
        {
            client.SendQuality(60);

            // 被控端握手后还要起编码器（实测 2.6 秒），这期间的输入会被丢掉，
            // 先等它真正就绪再动鼠标，否则测的是"初始化窗口"而不是输入链路。
            Thread.Sleep(3200);

            // 靶子必须是前台窗口：否则点击/按键会落到别的程序上（实测被"米哈游启动器"抢过前台），
            // 那样测出来的失败跟远控链路无关，只会误导。
            sink.EnsureForeground();

            AbsMoveCase(client, monitor, sink);
            RelMoveCase(client, monitor, sink);
            ClickCase(client, monitor, sink);
            WheelCase(client, monitor, sink);
            RapidClickCase(client, monitor, sink);
            HoldCase(client, monitor, sink);
            DragCase(client, monitor, sink);
            InputLatencyCase(client);
            KeyCase(client, monitor, sink, shift: true);
            KeyCase(client, monitor, sink, shift: false);
        }
        catch (Exception ex)
        {
            Results.Add(("输入测试异常", false, ex.Message));
        }

        return Results;
    }

    // ── I1 绝对定位 ──

    private static void AbsMoveCase(RawClient client, MonitorInfo monitor, InputSink sink)
    {
        var target = sink.ListPoint;              // 屏幕坐标
        var local = new { X = target.X - monitor.X, Y = target.Y - monitor.Y };

        var sw = Stopwatch.StartNew();
        client.SendMouse(new MouseEvent { Action = MouseAction.Move, X = local.X, Y = local.Y });

        bool ok = WaitCursor(target.X, target.Y, 1000, out long ms);
        Results.Add(("鼠标-绝对定位", ok,
            ok ? $"{target.X},{target.Y} 用 {ms} ms 到位" : $"1 秒内没到 {target.X},{target.Y}（实际 {CursorPos()}）"));
    }

    // ── I2 相对位移 ──

    private static void RelMoveCase(RawClient client, MonitorInfo monitor, InputSink sink)
    {
        var (bx, by) = CursorPos();
        const int dx = 48, dy = 32;

        client.SendMouse(new MouseEvent { Action = MouseAction.MoveRelative, X = dx, Y = dy });
        bool ok = WaitCursor(bx + dx, by + dy, 1000, out long ms);
        var (ax, ay) = CursorPos();

        int errX = Math.Abs(ax - (bx + dx));
        int errY = Math.Abs(ay - (by + dy));
        Results.Add(("鼠标-相对位移", ok,
            ok
                ? $"+{dx},+{dy} 用 {ms} ms 到位，误差 {errX}/{errY} px（1:1，不受系统加速放大）"
                : $"期望 {bx + dx},{by + dy}，实际 {ax},{ay}（实际位移 {ax - bx},{ay - by}）"));
    }

    // ── I3 左键点击 ──

    private static void ClickCase(RawClient client, MonitorInfo monitor, InputSink sink)
    {
        sink.ResetListSelection();
        var target = sink.FirstItemPoint;
        int lx = target.X - monitor.X, ly = target.Y - monitor.Y;

        client.SendMouse(new MouseEvent { Action = MouseAction.Down, Button = MouseButton.Left, X = lx, Y = ly });
        Thread.Sleep(40);
        client.SendMouse(new MouseEvent { Action = MouseAction.Up, Button = MouseButton.Left, X = lx, Y = ly });

        int index = sink.WaitSelection(1200);
        Results.Add(("鼠标-左键点击", index == 0,
            index == 0 ? "列表第 1 项被选中（说明点击真的落到控件上）" : $"选中索引 {index}"));
    }

    // ── I4 滚轮 ──

    private static void WheelCase(RawClient client, MonitorInfo monitor, InputSink sink)
    {
        sink.ResetScroll();
        var target = sink.ListPoint;
        int lx = target.X - monitor.X, ly = target.Y - monitor.Y;

        for (int i = 0; i < 3; i++)
        {
            client.SendMouse(new MouseEvent
            {
                Action = MouseAction.Wheel, Delta = -120, X = lx, Y = ly,
            });
            Thread.Sleep(30);
        }

        int top = sink.WaitScroll(1200);
        Results.Add(("鼠标-滚轮", top > 0, $"列表顶行滚到 {top}"));
    }

    // ── I7 连点（快速 5 连击，一个都不能丢）──

    private static void RapidClickCase(RawClient client, MonitorInfo monitor, InputSink sink)
    {
        sink.ResetPad();
        var target = sink.PadPoint;
        int lx = target.X - monitor.X, ly = target.Y - monitor.Y;

        client.TakeInputLatencies();
        int echoesBefore = client.InputEchoCount;

        const int clicks = 5;
        for (int i = 0; i < clicks; i++)
        {
            client.SendMouse(new MouseEvent { Action = MouseAction.Down, Button = MouseButton.Left, X = lx, Y = ly });
            Thread.Sleep(18);
            client.SendMouse(new MouseEvent { Action = MouseAction.Up, Button = MouseButton.Left, X = lx, Y = ly });
            Thread.Sleep(18);
        }

        bool ok = sink.WaitPadClicks(clicks, 1500);
        int got = sink.PadDownCount;
        int echoes = client.InputEchoCount - echoesBefore;

        Results.Add(("鼠标-连点 5 次", ok && echoes >= clicks * 2,
            ok && echoes >= clicks * 2
                ? $"靶子收到 {got} 次按下 / {sink.PadUpCount} 次松开，回执 {echoes} 个事件，无丢失"
                : $"靶子收到 {got} 次按下（期望 {clicks}），回执 {echoes} 个（期望 {clicks * 2}）"));
    }

    // ── I8 长按（按住 800ms，期间不能自己松开）──

    private static void HoldCase(RawClient client, MonitorInfo monitor, InputSink sink)
    {
        sink.ResetPad();
        var target = sink.PadPoint;
        int lx = target.X - monitor.X, ly = target.Y - monitor.Y;

        client.SendMouse(new MouseEvent { Action = MouseAction.Down, Button = MouseButton.Left, X = lx, Y = ly });
        Thread.Sleep(120);

        bool downSeen = sink.PadDownCount >= 1;
        bool stillDown = false;
        bool upSeenDuringHold = false;

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 800)
        {
            if ((GetAsyncKeyState(0x01) & 0x8000) != 0) stillDown = true;
            if (sink.PadUpCount > 0) upSeenDuringHold = true;
            Thread.Sleep(50);
        }

        client.SendMouse(new MouseEvent { Action = MouseAction.Up, Button = MouseButton.Left, X = lx, Y = ly });
        Thread.Sleep(120);

        bool released = (GetAsyncKeyState(0x01) & 0x8000) == 0;
        bool ok = downSeen && stillDown && !upSeenDuringHold && released && sink.PadUpCount >= 1;

        Results.Add(("鼠标-长按 800ms", ok,
            ok
                ? "按下后 800ms 内一直是按下状态，松开后立即释放（没有自己被弹起）"
                : $"按下={downSeen} 期间保持={stillDown} 提前松开={upSeenDuringHold} 松手后释放={released} up={sink.PadUpCount}"));
    }

    // ── I9 长按拖拽（按住移动 12 段，移动不能断）──

    private static void DragCase(RawClient client, MonitorInfo monitor, InputSink sink)
    {
        sink.ResetPad();
        var start = sink.PadPoint;
        int sx = start.X - monitor.X, sy = start.Y - monitor.Y;

        client.SendMouse(new MouseEvent { Action = MouseAction.Down, Button = MouseButton.Left, X = sx, Y = sy });
        Thread.Sleep(30);

        const int steps = 12;
        for (int i = 1; i <= steps; i++)
        {
            client.SendMouse(new MouseEvent
            {
                Action = MouseAction.Move, X = sx + i * 14, Y = sy + i * 6,
            });
            Thread.Sleep(12);
        }

        var last = (X: sx + steps * 14, Y: sy + steps * 6);
        client.SendMouse(new MouseEvent { Action = MouseAction.Up, Button = MouseButton.Left, X = last.X, Y = last.Y });
        Thread.Sleep(120);

        int moved = sink.PadMoveCount;
        bool cursorOk = WaitCursor(last.X + monitor.X, last.Y + monitor.Y, 800, out _);
        bool staysInside = sink.LastPadPoint.X >= 0 && sink.LastPadPoint.Y >= 0;

        bool ok = moved >= steps - 2 && cursorOk && staysInside;
        Results.Add(("鼠标-长按拖拽", ok,
            ok
                ? $"{steps} 段拖动收到 {moved} 次带按键的移动，终点 {last.X},{last.Y} 对准"
                : $"收到 {moved} 段移动（期望 {steps}），终点对齐={cursorOk}，最后落在 {sink.LastPadPoint}"));
    }

    // ── I10 输入延迟（每个事件都要回执，且不能慢）──

    private static void InputLatencyCase(RawClient client)
    {
        client.TakeInputLatencies();
        var (cx, cy) = CursorPos();

        int echoesBefore = client.InputEchoCount;
        for (int i = 0; i < 30; i++)
        {
            client.SendMouse(new MouseEvent { Action = MouseAction.Move, X = cx + (i % 5) * 3, Y = cy + (i % 3) * 3 });
            Thread.Sleep(12);
        }

        Thread.Sleep(250);
        var samples = client.TakeInputLatencies();
        int echoes = client.InputEchoCount - echoesBefore;

        if (samples.Count == 0)
        {
            Results.Add(("输入延迟（30 个移动事件）", false, "没有收到任何输入回执（被控端可能是不带 InputEcho 的旧版本）"));
            return;
        }

        samples.Sort();
        int p95 = samples[Math.Clamp((int)(samples.Count * 0.95), 0, samples.Count - 1)];
        int max = samples[^1];
        double avg = samples.Average();

        bool complete = echoes >= 30;
        bool fast = avg <= 25 && p95 <= 40 && max <= 80;

        Results.Add(("输入延迟（30 个移动事件）", complete && fast,
            $"{echoes}/30 个事件有回执 · 平均 {avg:F1} ms · P95 {p95} ms · 最大 {max} ms"));
    }

    // ── I5/I6 键盘 ──

    private static void KeyCase(RawClient client, MonitorInfo monitor, InputSink sink, bool shift)
    {
        string text = shift ? "LanRemote 2026 AZ" : "0123456789";
        string name = shift ? "键盘-大小写与符号" : "键盘-数字键";

        sink.ClickInto(sink.EditPoint, monitor, client);
        Thread.Sleep(120);
        sink.ClearText();

        if (!sink.EditFocused)
        {
            Results.Add((name, false, "文本框没拿到焦点，键盘事件根本到不了控件（先修焦点再谈按键）"));
            return;
        }

        var sw = Stopwatch.StartNew();
        var trace = new System.Text.StringBuilder();
        foreach (char ch in text)
        {
            SendChar(client, ch);
            Thread.Sleep(60);
            trace.Append(sink.Text.Length).Append(',');
        }

        bool ok = sink.WaitText(text, 2500);
        sw.Stop();

        if (!ok) Console.WriteLine($"        逐字校验长度轨迹：{trace}");

        string got = sink.Text;
        Results.Add((name, ok, ok ? $"输入 [{text}] 用 {sw.ElapsedMilliseconds} ms" : $"期望 [{text}]，实际 [{got}]"));
    }

    private static void SendChar(RawClient client, char ch)
    {
        short vkScan = VkKeyScanW(ch);
        if (vkScan == -1) return;

        int vk = vkScan & 0xFF;
        bool needShift = ((vkScan >> 8) & 1) != 0;
        int scan = (int)MapVirtualKeyW((uint)vk, 0);

        if (needShift) client.SendKey(new KeyEvent { Down = true, ScanCode = 0x2A, Extended = false }); // 左 Shift
        Thread.Sleep(4);
        client.SendKey(new KeyEvent { Down = true, ScanCode = scan, Extended = false });
        Thread.Sleep(4);
        client.SendKey(new KeyEvent { Down = false, ScanCode = scan, Extended = false });
        Thread.Sleep(4);
        if (needShift) client.SendKey(new KeyEvent { Down = false, ScanCode = 0x2A, Extended = false });
        Thread.Sleep(8);
    }

    // ── 工具 ──

    private static bool WaitCursor(int x, int y, int timeoutMs, out long elapsedMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var (cx, cy) = CursorPos();
            if (Math.Abs(cx - x) <= 2 && Math.Abs(cy - y) <= 2)
            {
                elapsedMs = sw.ElapsedMilliseconds;
                return true;
            }
            Thread.Sleep(8);
        }

        elapsedMs = timeoutMs;
        return false;
    }

    private static (int X, int Y) CursorPos()
    {
        return GetCursorPos(out POINT p) ? (p.X, p.Y) : (-1, -1);
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("imm32.dll")] private static extern IntPtr ImmAssociateContext(IntPtr hwnd, IntPtr himc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern short VkKeyScanW(char ch);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    /// <summary>独立的 STA 线程上跑一个窗口当输入靶子。</summary>
    private sealed class InputSink : IDisposable
    {
        private readonly ManualResetEventSlim _ready = new(false);
        private Form _form = null!;
        private TextBox _edit = null!;
        private ListBox _list = null!;
        private Panel _pad = null!;
        private Thread _thread = null!;

        private int _padDown, _padUp, _padMove;
        private Point _padLast;

        public Point ListPoint { get; private set; }
        public Point FirstItemPoint { get; private set; }
        public Point EditPoint { get; private set; }
        public Point PadPoint { get; private set; }

        public int PadDownCount => Volatile.Read(ref _padDown);
        public int PadUpCount => Volatile.Read(ref _padUp);
        public int PadMoveCount => Volatile.Read(ref _padMove);
        public Point LastPadPoint => _padLast;

        public InputSink()
        {
            _thread = new Thread(RunUi) { IsBackground = true, Name = "input-sink" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        private void RunUi()
        {
            _form = new Form
            {
                Text = "LanRemote 输入验证靶子",
                StartPosition = FormStartPosition.Manual,
                Location = new Point(180, 140),
                ClientSize = new Size(720, 640),
                BackColor = System.Drawing.Color.FromArgb(20, 24, 31),
                TopMost = true,
            };

            _edit = new TextBox
            {
                Location = new Point(24, 20),
                Width = 660,
                Font = new Font("Consolas", 16f),
                ImeMode = ImeMode.Disable,
            };

            _list = new ListBox
            {
                Location = new Point(24, 80),
                Size = new Size(660, 400),
                Font = new Font("Consolas", 12f),
            };
            for (int i = 0; i < 300; i++) _list.Items.Add($"行 {i:D3} — 用来看滚轮/点击是否真的生效");

            _pad = new Panel
            {
                Location = new Point(24, 492),
                Size = new Size(660, 128),
                BackColor = System.Drawing.Color.FromArgb(36, 44, 58),
                BorderStyle = BorderStyle.FixedSingle,
            };

            _pad.MouseDown += (_, _) => Interlocked.Increment(ref _padDown);
            _pad.MouseUp += (_, _) => Interlocked.Increment(ref _padUp);
            _pad.MouseMove += (s, me) =>
            {
                if (me.Button != MouseButtons.None)
                {
                    _padLast = me.Location;
                    Interlocked.Increment(ref _padMove);
                }
            };

            _form.Controls.Add(_edit);
            _form.Controls.Add(_list);
            _form.Controls.Add(_pad);
            _form.Shown += (_, _) =>
            {
                // 靶子窗口必须摘掉输入法：否则字母会进候选框（攒着等空格上屏），
                // 看起来就像"按键丢了/乱序了"。
                ImmAssociateContext(_edit.Handle, IntPtr.Zero);
                ImmAssociateContext(_form.Handle, IntPtr.Zero);

                _form.Activate();
                _form.Focus();
                _edit.Focus();

                ListPoint = _list.PointToScreen(new Point(200, 200));
                FirstItemPoint = _list.PointToScreen(new Point(200, 12));
                EditPoint = _edit.PointToScreen(new Point(100, 15));
                PadPoint = _pad.PointToScreen(new Point(120, 60));
                _ready.Set();
            };

            Application.Run(_form);
        }

        public void WaitReady(int timeoutMs) => _ready.Wait(timeoutMs);

        /// <summary>把靶子窗口抢回前台（其他程序抢走焦点会让点击/按键落到别处）。</summary>
        public bool EnsureForeground()
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                bool ok = (bool)_form.Invoke(() =>
                {
                    if (GetForegroundWindow() == _form.Handle) return true;

                    SetWindowPos(_form.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040);
                    ShowWindow(_form.Handle, 9);
                    _form.Activate();
                    SetForegroundWindow(_form.Handle);
                    return GetForegroundWindow() == _form.Handle;
                });

                if (ok) return true;
                Thread.Sleep(200);
            }

            return false;
        }

        public void ClickInto(Point screenPoint, MonitorInfo monitor, RawClient client)
        {
            int lx = screenPoint.X - monitor.X, ly = screenPoint.Y - monitor.Y;

            EnsureForeground();

            // 第一下点击可能只是把窗口激活，焦点不会进控件；所以要连点两下并核对焦点
            for (int attempt = 0; attempt < 3; attempt++)
            {
                client.SendMouse(new MouseEvent { Action = MouseAction.Move, X = lx, Y = ly });
                Thread.Sleep(40);
                client.SendMouse(new MouseEvent { Action = MouseAction.Down, Button = MouseButton.Left, X = lx, Y = ly });
                Thread.Sleep(40);
                client.SendMouse(new MouseEvent { Action = MouseAction.Up, Button = MouseButton.Left, X = lx, Y = ly });
                Thread.Sleep(120);

                if ((bool)_form.Invoke(() => _edit.Focused)) return;
            }

            _form.Invoke(() =>
            {
                _form.Activate();
                _edit.Focus();
            });
        }

        /// <summary>文本框当前是否真的拿到输入焦点（焦点不对，键盘测试等于白测）。</summary>
        public bool EditFocused => (bool)_form.Invoke(() => _edit.Focused);

        public string Text => (string)_form.Invoke(() => _edit.Text);

        public void ClearText() => _form.Invoke(() =>
        {
            _edit.Clear();
            _edit.Focus();
        });

        public void ResetListSelection() => _form.Invoke(() => _list.ClearSelected());

        public void ResetPad()
        {
            _form.Invoke(() =>
            {
                Interlocked.Exchange(ref _padDown, 0);
                Interlocked.Exchange(ref _padUp, 0);
                Interlocked.Exchange(ref _padMove, 0);
                _padLast = new Point(-1, -1);
            });
        }

        public bool WaitPadClicks(int expected, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (PadDownCount >= expected) return true;
                Thread.Sleep(20);
            }

            return false;
        }

        public void ResetScroll() => _form.Invoke(() => _list.TopIndex = 0);

        public int WaitSelection(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                int index = (int)_form.Invoke(() => _list.SelectedIndex);
                if (index >= 0) return index;
                Thread.Sleep(30);
            }
            return -1;
        }

        public int WaitScroll(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                int top = (int)_form.Invoke(() => _list.TopIndex);
                if (top > 0) return top;
                Thread.Sleep(30);
            }
            return 0;
        }

        public bool WaitText(string expected, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if ((string)_form.Invoke(() => _edit.Text) == expected) return true;
                Thread.Sleep(20);
            }
            return false;
        }

        public void Dispose()
        {
            try { _form?.Invoke(new Action(() => _form.Close())); } catch { /* 忽略 */ }
        }
    }
}
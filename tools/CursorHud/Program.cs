using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LanRemote.CursorHud;

/// <summary>
/// 被控端侧的输入靶子：大字显示当前光标坐标、点击计数、拖拽轨迹、最后按键。
/// 两台电脑联调时，控制端只看画面就能读出「鼠标到底落在哪、点了几次、拖了多远」，
/// 不用在被控端跑脚本，也不依赖本机光标（本机被游戏抓走也能测）。
/// </summary>
internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [STAThread]
    private static void Main()
    {
        // 不声明 DPI 感知，读到的坐标就是缩放后的假值
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new HudForm());
    }
}

internal sealed class HudForm : Form
{
    private readonly Panel _pad = new();
    private readonly TextBox _text = new();
    private readonly Label _cursor = new();
    private readonly Label _counts = new();
    private readonly Label _drag = new();
    private readonly Label _last = new();

    private int _leftDown, _leftUp, _rightDown, _wheel;
    private Point _dragStart;
    private bool _dragging;
    private long _dragDistance;
    private int _keyDowns;

    public HudForm()
    {
        Text = "输入靶子 · CursorHud（被控端）";
        ClientSize = new Size(760, 540);
        MinimumSize = new Size(600, 480);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(40, 40);
        TopMost = true;
        BackColor = Color.FromArgb(16, 20, 26);
        ForeColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 12f);

        _pad.Dock = DockStyle.Fill;
        _pad.BackColor = Color.FromArgb(10, 13, 18);
        _pad.Cursor = Cursors.Cross;
        Controls.Add(_pad);

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 150, BackColor = Color.FromArgb(24, 28, 36), Padding = new Padding(12) };
        Controls.Add(bottom);

        _text.Dock = DockStyle.Top;
        _text.Font = new Font("Consolas", 24f);
        _text.BackColor = Color.FromArgb(8, 10, 14);
        _text.ForeColor = Color.FromArgb(120, 220, 140);
        _text.BorderStyle = BorderStyle.FixedSingle;
        _text.PlaceholderText = "点这里，然后从控制端打字…";
        bottom.Controls.Add(_text);

        var hint = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 24,
            Text = "鼠标操作打在左侧黑板上；键盘打在输入框里（先点一下输入框）",
            ForeColor = Color.FromArgb(120, 130, 145),
            Font = new Font("Microsoft YaHei UI", 9f)
        };
        bottom.Controls.Add(hint);

        _cursor.Font = new Font("Consolas", 30f, FontStyle.Bold);
        _cursor.ForeColor = Color.FromArgb(120, 200, 255);
        _cursor.AutoSize = true;
        _cursor.Location = new Point(24, 24);
        _pad.Controls.Add(_cursor);

        _counts.Font = new Font("Consolas", 18f);
        _counts.ForeColor = Color.FromArgb(230, 230, 235);
        _counts.AutoSize = true;
        _counts.Location = new Point(26, 96);
        _pad.Controls.Add(_counts);

        _drag.Font = new Font("Consolas", 18f);
        _drag.ForeColor = Color.FromArgb(255, 210, 120);
        _drag.AutoSize = true;
        _drag.Location = new Point(26, 136);
        _pad.Controls.Add(_drag);

        _last.Font = new Font("Consolas", 18f);
        _last.ForeColor = Color.FromArgb(150, 220, 170);
        _last.AutoSize = true;
        _last.Location = new Point(26, 176);
        _pad.Controls.Add(_last);

        _pad.MouseDown += PadDown;
        _pad.MouseUp += PadUp;
        _pad.MouseMove += PadMove;
        _pad.MouseWheel += (_, e) => { _wheel += e.Delta / 120; Refresh_(); };

        _text.KeyDown += (_, e) => { _keyDowns++; _last.Text = $"按键 {_keyDowns}：{e.KeyData}"; };
        _text.KeyPress += (_, e) => { if (_text.Text.Length > 120) _text.Text = ""; };

        var timer = new System.Windows.Forms.Timer { Interval = 33 };
        timer.Tick += (_, _) => Refresh_();
        timer.Start();

        Refresh_();
    }

    private void PadDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _leftDown++;
            _dragging = true;
            _dragDistance = 0;
            _dragStart = PointToScreen(e.Location);
        }
        else if (e.Button == MouseButtons.Right)
        {
            _rightDown++;
        }

        Refresh_();
    }

    private void PadUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;

        _leftUp++;
        if (_dragging)
        {
            _dragging = false;
            var end = PointToScreen(e.Location);
            _drag.Text = $"拖拽 {_dragStart.X},{_dragStart.Y} → {end.X},{end.Y}  路程 {_dragDistance} px";
        }

        Refresh_();
    }

    private void PadMove(object? sender, MouseEventArgs e)
    {
        if (!_dragging) return;

        var p = PointToScreen(e.Location);
        _dragDistance += Math.Abs(p.X - _lastPt.X) + Math.Abs(p.Y - _lastPt.Y);
        _lastPt = p;
    }

    private Point _lastPt;

    private void Refresh_()
    {
        if (Native.GetCursorPos(out var p))
        {
            _cursor.Text = $"光标  X={p.X}  Y={p.Y}";
        }

        _counts.Text = $"左键 ↓{_leftDown}  ↑{_leftUp}    右键 {_rightDown}    滚轮 {_wheel}";
        if (_last.Text.Length == 0) _last.Text = "按键 0：—";
    }
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT p);
}
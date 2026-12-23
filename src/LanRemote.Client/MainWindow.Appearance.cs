using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using LanRemote.Client.Audio;
using LanRemote.Client.Diag;
using LanRemote.Shared.Diag;
using LanRemote.Client.Net;
using LanRemote.Client.Ui;
using LanRemote.Shared;
using LanRemote.Shared.Net;
using LanRemote.Shared.Video;
using RButton = LanRemote.Shared.MouseButton;
using RAction = LanRemote.Shared.MouseAction;
using WpfMouseButton = System.Windows.Input.MouseButton;

namespace LanRemote.Client;

public sealed partial class MainWindow
{
    /// <summary>WPF 颜色 → Win32 COLORREF。</summary>
    private static int Rgb(int r, int g, int b) => b << 16 | g << 8 | r;

    /// <summary>
    /// 无边框窗口补上原生窗口样式：WS_THICKFRAME 让 Windows 仍然认为这是个可缩放窗口，
    /// 于是拖到屏幕边缘吸附、Win+方向键贴边、最大化动画、系统菜单全都照旧可用。
    /// </summary>
    private void ApplyBorderlessStyles()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            const int GWL_STYLE = -16;
            const long WS_THICKFRAME = 0x00040000;
            const long WS_MAXIMIZEBOX = 0x00010000;
            const long WS_MINIMIZEBOX = 0x00020000;
            const long WS_SYSMENU = 0x00080000;

            long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            style |= WS_THICKFRAME | WS_MAXIMIZEBOX | WS_MINIMIZEBOX | WS_SYSMENU;
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));

            const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_FRAMECHANGED = 0x0020;
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_FRAMECHANGED);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("窗口样式设置失败：" + ex.Message);
        }
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    // ─────────────────────────── 窗口外观细节 ───────────────────────────

    /// <summary>
    /// 把 MainLayout 里的 SlimScroll 提成应用级默认样式。
    /// ScrollViewer 的滚动条是模板内部生成的，窗口级隐式样式管不到，
    /// 只有 Application.Resources 里的隐式样式才会对它生效。
    /// </summary>
    private void ApplyScrollBarStyle()
    {
        try
        {
            if (Application.Current == null) return;
            if (_root.TryFindResource("SlimScroll") is Style style)
            {
                Application.Current.Resources[typeof(ScrollBar)] = style;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("滚动条样式注册失败：" + ex.Message);
        }
    }

    /// <summary>新出现的滚动条（切换页签、列表刷新）统一套上细样式。</summary>
    private void OnScrollBarLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ScrollBar bar) return;
        if (TryFindResource("SlimScroll") is Style style && !ReferenceEquals(bar.Style, style)) bar.Style = style;
    }

    /// <summary>已经建好的滚动条兜底巡检一遍。</summary>
    private void RefreshScrollBars()
    {
        var style = TryFindResource("SlimScroll") as Style;
        if (style == null) return;
        Walk(_root);

        void Walk(DependencyObject node)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is ScrollBar bar && !ReferenceEquals(bar.Style, style)) bar.Style = style;
                Walk(child);
            }
        }
    }

    /// <summary>窗口/任务栏图标：和顶栏 logo 同一套渐变方块 + 白色播放箭头。</summary>
    private static ImageSource BuildWindowIcon()
    {
        const int size = 64;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var brush = new LinearGradientBrush(
                Color.FromRgb(0x4C, 0x8D, 0xFF), Color.FromRgb(0x2F, 0x67, 0xE0), 90);
            dc.DrawRoundedRectangle(brush, null, new Rect(0, 0, size, size), 15, 15);

            var glyph = new StreamGeometry();
            using (var g = glyph.Open())
            {
                g.BeginFigure(new Point(25, 19), true, true);
                g.LineTo(new Point(47, 32), true, false);
                g.LineTo(new Point(25, 45), true, false);
            }
            glyph.Freeze();
            dc.DrawGeometry(Brushes.White, null, glyph);
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        stream.Position = 0;

        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        frame.Freeze();
        return frame;
    }

    private T Find<T>(string name) where T : class
    {
        return _root.FindName(name) as T
               ?? throw new InvalidOperationException($"界面缺少控件：{name}");
    }
}

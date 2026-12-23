using System.Threading;
using System.Windows.Threading;

namespace LanRemote.Client;

public sealed partial class MainWindow
{
    /// <summary>
    /// 帧到达后合并调度一次 UI 线程上屏。
    /// 不能只等 CompositionTarget.Rendering：窗口无动画/未激活/副屏时 WPF 会把渲染事件降到约 30Hz，
    /// 解码 60fps 却只能每两帧上一帧。Rendering 仍保留为兜底（光标刷新与残留帧）。
    /// </summary>
    private void ScheduleRender()
    {
        if (Interlocked.Exchange(ref _renderScheduled, 1) != 0) return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                Interlocked.Exchange(ref _renderScheduled, 0);
                RenderPending();
            }));
        }
        catch
        {
            Interlocked.Exchange(ref _renderScheduled, 0);
        }
    }
}
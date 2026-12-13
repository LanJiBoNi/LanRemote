using LanRemote.Shared.Diag;

namespace LanRemote.Client.Diag;

/// <summary>
/// 控制端会话诊断日志的进程级单例。
///
/// 为什么要这一层：控制端的排障行来自两处——ClientSession（收包 fps / 重连事件）与
/// MainWindow（解码 fps / 显示 fps / 渲染尺寸 / 解码器 argv / 重建原因）。
/// 两边各自 open 一个文件会把"一次会话一份"拆成两份，用户打诊断包时还得自己拼。
/// 所以文件所有权收在这一个静态门面上，谁都能写，但只有一个文件、一次会话一份。
/// </summary>
public static class ClientDiag
{
    private static SessionDiag? _diag;

    /// <summary>当前会话日志路径（未开启或打不开时为 null）。</summary>
    public static string? Path => _diag?.Path;

    /// <summary>会话建立时开一份；enabled=false 时只关不开（用户关掉诊断时用）。</summary>
    public static void Start(bool enabled = true)
    {
        Stop();
        _diag = enabled ? SessionDiag.Open("client") : null;
    }

    /// <summary>会话结束/断链时收尾：写结论 + 关文件。</summary>
    public static void Finish(double avgFps, string extra = "")
    {
        try
        {
            _diag?.Summarize(avgFps, extra);
            _diag?.Dispose();
        }
        catch
        {
            // 诊断收尾失败不影响控制端
        }
        finally
        {
            _diag = null;
        }
    }

    public static void Stop()
    {
        try { _diag?.Dispose(); } catch { /* 忽略 */ }
        _diag = null;
    }

    public static void Cut(string text) => _diag?.Cut(text);
    public static void Note(string text) => _diag?.Note(text);
    public static void Sample(string text) => _diag?.Sample(text);
    public static void FailTier(string what) => _diag?.FailTier(what);
    public static void Tear(string why) => _diag?.Tear(why);
    public static int TearCount => _diag?.TearRebuilds ?? 0;
}

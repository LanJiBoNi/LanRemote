namespace LanRemote.Shared.Video;

/// <summary>
/// 像素吞吐预算：把"目标 120fps"换算成"这一档在这台机器上真正跑得动的帧率"。
///
/// 为什么要这一层：现场（2026-12-13 00:23）2560×1600 选了 120fps 档，被控端采纳 120fps 起流，
/// 但物理抓屏 + CPU 回读缩放根本喂不上，日志里 `配对失败=122/s`，画面上就是整屏横向撕裂。
/// 结论很明确：帧率不是"用户选多少就给多少"，而是"预算多少就给多少"，并且必须如实回报。
///
/// 预算值是按现场判据往保守里取的可持续值（不是理论峰值），全部做成纯函数便于单测。
/// </summary>
public static class PixelBudget
{
    /// <summary>
    /// 预算值来自本机实测（2026-12-13，RTX 5070 + 3440×1440，合成源 120fps）：
    ///   CPU bicubic 3440×1440→2000×1250 + yuv444p + hevc_nvenc = 266 fps（≈1316 MP/s）
    ///   CPU 同上但 nv12 = 259 fps；无缩放 444 = 236 fps；无缩放 nv12 = 288 fps
    ///   ddagrab 真实抓屏同样尺寸只有 63~65 fps —— 瓶颈在抓屏/屏刷新，不在 CPU 缩放
    /// 所以下面取的是"留足余量的可持续值"，不是理论峰值；超了才会丢帧/截断（画面上就是撕裂）。
    /// </summary>
    /// <summary>4:4:4 走 CPU 回读的上限（4K@60=497MP/s 会超，如实降 nv12）。</summary>
    public const double Cpu444Mps = 300;

    /// <summary>nv12 走 CPU 回读/缩放的上限（实测 1316MP/s，取 600 留一倍余量）。</summary>
    public const double CpuNv12Mps = 600;

    /// <summary>gdigrab → yuv444p（虚拟屏路径，CPU 转格式最贵）。</summary>
    public const double Gdi444Mps = 300;

    /// <summary>gdigrab → nv12（虚拟屏主路径）。</summary>
    public const double GdiNv12Mps = 600;

    /// <summary>ddagrab → scale_cuda → NVENC（缩放与色度转换全在显存里）。</summary>
    public const double GpuScaleMps = 600;

    /// <summary>按预算能跑到多少帧（未取整、未夹取）。</summary>
    public static double FpsFor(int w, int h, double budgetMps)
    {
        long px = (long)Math.Max(1, w) * Math.Max(1, h);
        return budgetMps * 1_000_000.0 / px;
    }

    /// <summary>
    /// 预算封顶后的可持续帧率：min(请求, 预算/像素数)，下限 15fps、上限取请求值。
    /// 例：2560×1600 请求 120fps，CPU 回读预算 100MP/s → 24fps（硬跑 120 就是现场那种撕裂）。
    /// </summary>
    public static int Sustainable(int w, int h, int want, double budgetMps)
    {
        double sustain = FpsFor(w, h, budgetMps);
        int cap = (int)Math.Floor(Math.Min(want, sustain));
        return Math.Clamp(cap, 15, Math.Clamp(want, 15, 240));
    }

    /// <summary>
    /// 真彩 4:4:4 值不值得保留：
    /// 请求帧率装得下 → 保留；
    /// 装不下，但 4:4:4 还能保住不低于 nv12 的 70% 帧率 → 仍保留（画质优先）；
    /// 否则降到 nv12（帧率优先——掉帧在画面上就是撕裂，比色度抽样严重得多）。
    /// </summary>
    public static bool WorthTrueColor(int w, int h, int want, double budget444, double budgetNv12)
    {
        double fps444 = FpsFor(w, h, budget444);
        double fpsNv12 = FpsFor(w, h, budgetNv12);
        return want <= fps444 || fps444 >= 0.7 * Math.Min(want, fpsNv12);
    }
}

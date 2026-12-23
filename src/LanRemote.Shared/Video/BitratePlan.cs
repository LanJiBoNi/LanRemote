namespace LanRemote.Shared.Video;

/// <summary>
/// 码率预算（纯函数，可单测）：像素 × 0.08 bpp × 60fps 基准 × 帧率补偿。
///
/// 2026-12-18 现场："码率突然变大了"。旧公式对 fps 线性计费：3440×1440 从 60 提到 120，
/// 目标码率直接从 23.8 Mbps 翻到 47.5 Mbps——用户只是想要更顺的画面，不是要两倍带宽。
/// 帧率翻倍时相邻帧的时域冗余也翻倍，每帧本来就不需要同样多的比特，所以超过 60 的部分
/// 每翻一倍只加 15%：120fps 等效 69fps（27.4 Mbps），144fps 等效 75.6fps（30 Mbps）。
/// </summary>
public static class BitratePlan
{
    /// <summary>基准每像素比特数（60fps 全额）。</summary>
    public const double BaseBpp = 0.08;

    /// <summary>帧率超过 60 之后，每"多一倍"帧率折算到等效帧率的增量。</summary>
    public const double FpsCompensation = 0.15;

    public const int MinKbps = 6000;
    public const int MaxKbps = 60000;

    /// <summary>帧率折算成"计费等效帧率"：60 以内原样，超过部分按 15%/倍 折算。</summary>
    public static double EffectiveFps(int fps)
    {
        if (fps <= 0) return 60;
        if (fps <= 60) return fps;
        double extra = (fps - 60) / 60.0;
        return 60 * (1.0 + FpsCompensation * extra);
    }

    /// <summary>给定屏尺寸与帧率，算目标码率（kbps，已夹到 6000~60000）。</summary>
    public static int Compute(int width, int height, int fps)
    {
        if (width <= 0 || height <= 0) return MinKbps;
        double pixelsPerSecond = (double)width * height * EffectiveFps(fps);
        int kbps = (int)(pixelsPerSecond * BaseBpp / 1000.0);
        return Math.Clamp(kbps, MinKbps, MaxKbps);
    }
}
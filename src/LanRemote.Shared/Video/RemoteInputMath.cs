namespace LanRemote.Shared.Video;

/// <summary>
/// 与输入/布局相关的纯几何换算（无 UI 依赖、可单测）。
///
/// 抽出来的原因：全屏黑边计算、相对鼠标"本地增量 → 远端位移"这条链以前散在
/// MainWindow / InputInjector 里，尺寸一变就对不上。把有确定输入输出的部分变成纯函数，
/// 才能用用例锁住"黑边对称、比例不变、N 像素按比例换算"这几条不变量。
/// </summary>
public static class RemoteInputMath
{
    /// <summary>
    /// 等比铺满计算：帧按"能装下的最大"缩放进画面区域，多出来的那一维由容器底色对称补黑边。
    /// 返回绘制矩形（DrawW×DrawH，居中）与黑边条矩形（BarX/BarY/BarW/BarH）。
    /// </summary>
    /// <param name="frameW">帧（编码流）宽；<paramref name="frameH"/> 帧高。</param>
    /// <param name="areaW">画面区域宽；<paramref name="areaH"/> 区域高（同一单位即可）。</param>
    public static (int DrawW, int DrawH, int BarX, int BarY, int BarW, int BarH) Letterbox(
        int frameW, int frameH, int areaW, int areaH)
    {
        if (frameW <= 0 || frameH <= 0 || areaW <= 0 || areaH <= 0)
            return (0, 0, 0, 0, Math.Max(0, areaW), Math.Max(0, areaH));

        double scale = Math.Min((double)areaW / frameW, (double)areaH / frameH);
        int drawW = Math.Max(1, (int)Math.Round(frameW * scale));
        int drawH = Math.Max(1, (int)Math.Round(frameH * scale));

        // 绘制区居中，两侧/上下的黑边各自对称，不允许单边留白
        int barX = (areaW - drawW) / 2;
        int barY = (areaH - drawH) / 2;
        int barW = Math.Max(0, areaW - drawW);
        int barH = Math.Max(0, areaH - drawH);

        return (drawW, drawH, barX, barY, barW, barH);
    }

    /// <summary>
    /// 舞台本地像素增量 → 远端原生像素增量。
    /// 按"屏幕占比"换算：手上划过舞台的一个比例，远端光标在原生屏上走同一个比例，
    /// 与控制端窗口拉多大、编码缩没缩无关。
    /// </summary>
    public static (int Dx, int Dy) ToNativeDelta(double dxStage, double dyStage,
        double stageW, double stageH, int nativeW, int nativeH)
    {
        if (stageW <= 0 || stageH <= 0 || nativeW <= 0 || nativeH <= 0) return (0, 0);

        double dxNative = dxStage * nativeW / stageW;
        double dyNative = dyStage * nativeH / stageH;
        return ((int)Math.Round(dxNative), (int)Math.Round(dyNative));
    }

    /// <summary>
    /// 远端原生像素增量 → 被控端屏幕物理位移。
    /// 先按原生屏与实际屏（超级屏/物理屏）的尺寸比换到屏上像素，再按 DPI 缩放折算：
    /// 物理位移 = 逻辑位移 ÷（缩放百分比/100）。100% 时 1:1，125% 时逻辑位移 ÷1.25。
    /// </summary>
    /// <param name="nativeDx">原生像素增量 X；<paramref name="nativeDy"/> 增量 Y。</param>
    /// <param name="monitorW">被控端实际屏宽；<paramref name="monitorH"/> 屏高。</param>
    /// <param name="nativeW">原生屏宽；<paramref name="nativeH"/> 原生屏高。</param>
    /// <param name="dpiPercent">被控端系统缩放百分比（100/125/150…）。</param>
    public static (int Ax, int Ay) ToScreenPhysical(int nativeDx, int nativeDy,
        int monitorW, int monitorH, int nativeW, int nativeH, int dpiPercent)
    {
        if (monitorW <= 0 || monitorH <= 0 || nativeW <= 0 || nativeH <= 0) return (0, 0);

        double scale = dpiPercent <= 0 ? 1.0 : dpiPercent / 100.0;
        double ax = nativeDx * (double)monitorW / nativeW / scale;
        double ay = nativeDy * (double)monitorH / nativeH / scale;
        return ((int)Math.Round(ax), (int)Math.Round(ay));
    }
}

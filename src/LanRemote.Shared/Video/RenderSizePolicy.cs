namespace LanRemote.Shared.Video;

/// <summary>输出模式（语义对齐界面上的三档选择）。</summary>
public enum OutputSizeMode
{
    /// <summary>跟随被控端：被控端多少分辨率就传多少。</summary>
    Native = 0,

    /// <summary>跟随当前显示屏：按主控端这块屏的像素传（P1-E 起允许放大，被控端会按这个尺寸建超级屏）。</summary>
    ClientScreen = 1,

    /// <summary>自定义缩放百分比（在 Native 基础上乘百分比）。</summary>
    Custom = 2,
}

/// <summary>
/// 编码尺寸与渲染尺寸的解析（纯策略，可单测）。
///
/// 从 `MainWindow.ResolveVideoSize` 抽出来的原因：这段是"画面为什么不够清晰"的核心——
/// 3440 宽先被缩到 2560 再放大回窗口，等于两次重采样。把它变成有输入有输出的纯函数以后，
/// 才能用测试固定住"不放大""等比""偶数宽高""上限"这几条不变量，再谈改策略。
/// </summary>
public static class RenderSizePolicy
{
    /// <summary>渲染上限宽度。WPF 位图通道在 4K 级别会掉到 12~20fps，这是实测出来的一条硬顶。</summary>
    public const int DefaultMaxRenderWidth = 2560;

    /// <summary>编码上限宽度（被控端显示器模式的实际上限）。</summary>
    public const int MaxEncodeWidth = 3840;

    /// <summary>
    /// 计算编码尺寸与渲染尺寸。
    /// </summary>
    /// <param name="nativeW">被控端当前分辨率宽。</param>
    /// <param name="nativeH">被控端当前分辨率高。</param>
    /// <param name="mode">输出模式。</param>
    /// <param name="scalePercent">缩放百分比（25~200，仅 Custom/降采样时生效）。</param>
    /// <param name="clientScreenW">主控端主屏物理像素宽（ClientScreen 模式用）。</param>
    /// <param name="clientScreenH">主控端主屏物理像素高。</param>
    /// <param name="maxRenderWidth">渲染上限宽（默认 2560）。</param>
    public static (int EncW, int EncH, int RenW, int RenH) Resolve(
        int nativeW,
        int nativeH,
        OutputSizeMode mode,
        int scalePercent,
        int clientScreenW,
        int clientScreenH,
        int maxRenderWidth = DefaultMaxRenderWidth)
    {
        if (nativeW <= 0 || nativeH <= 0) return (0, 0, 0, 0);

        // ── 口径重写（2026-12-13）───────────────────────────────────────────
        // 用户原话：改分辨率 = 真实改变被控端显示模式，绝不是编码端 scale；编码尺寸必须恒等于
        // 虚拟屏实际像素（3440×1440 就必须 encode 3440×1440）。
        // 所以这里 encode 一律取"被控端当前这块屏的实际像素"（nativeW/nativeH 来自被控端实测枚举，
        // 由 DisplayInfo 回传），<b>不再乘百分比、不再卡 3840 上限、不再按本机屏 contain-fit</b>。
        // 百分比（缩放）只作用在"本机渲染多少个像素"上——那只是本地显示，不算改分辨率。
        int encW = Even(Math.Max(320, nativeW));
        int encH = Even(Math.Max(180, nativeH));

        int pct = Math.Clamp(scalePercent, 25, 200);
        int renW = Even(Math.Max(160, (int)Math.Round(encW * pct / 100.0)));
        int renH = Even(Math.Max(90, (int)Math.Round(encH * pct / 100.0)));

        int maxRender = maxRenderWidth >= 640 ? maxRenderWidth : DefaultMaxRenderWidth;
        if (renW > maxRender)
        {
            renH = Even((int)Math.Round(renH * (maxRender / (double)renW)));
            renW = Even(maxRender);
        }

        _ = mode;
        _ = clientScreenW;
        _ = clientScreenH;
        return (encW, encH, Math.Max(160, renW), Math.Max(90, renH));
    }

    /// <summary>宽高必须是偶数：H.264/H.265 的 4:2:0 要求，奇数会直接启动失败。</summary>
    /// <summary>
    /// 把 W×H 的帧等比装进 areaW×areaH 的画面区域：只缩不放，比例严格不变，差出来的那一维留黑边。
    ///
    /// 这是"渲染面比例必须等于编码帧比例"的唯一实现点。旧代码在 MainWindow 里用
    /// <c>renW = Math.Min(renW, vw); renH = Math.Min(renH, vh);</c> 宽高各自夹，
    /// 16:9 的帧被塞进 16:10 的画面盒（现场：编码 2560×1440 / 渲染 1448×904），
    /// 比例当场被改掉——用户说的"改分辨率变成拉宽高比"就是这个。
    /// </summary>
    public static (int W, int H) FitInto(int w, int h, int areaW, int areaH)
    {
        var r = FitDisplay(w, h, areaW, areaH);
        return (r.W, r.H);
    }

    /// <summary>
    /// 画面在屏幕上的落点矩形（物理像素）：X/Y 是相对画面区域左上角的整数偏移，W/H 是偶数宽高。
    ///
    /// 和 <see cref="FitInto"/> 的区别只有一处：它把"居中位置"也一并算成<b>整数物理像素</b>，
    /// 客户端据此把 Image 摆到整数像素上（见 MainWindow.ApplyImageGeometry）。
    /// 非整数偏移会被 WPF 合成器做半像素重采样，整幅画面像蒙了层灰——这就是"像素不对齐"的观感来源。
    /// </summary>
    public readonly record struct DisplayRect(int X, int Y, int W, int H)
    {
        public bool IsEmpty => W <= 0 || H <= 0;
    }

    public static DisplayRect FitDisplay(int frameW, int frameH, int areaW, int areaH)
    {
        if (frameW <= 0 || frameH <= 0) return new DisplayRect(0, 0, 0, 0);
        // 画面区域还没布局出来：先按 1:1，等布局完成再对齐。
        if (areaW < 320 || areaH < 200) return new DisplayRect(0, 0, Even(frameW), Even(frameH));
        // 装得下：1:1 不缩放（最清楚），居中留黑边，不做任何放大。
        if (frameW <= areaW && frameH <= areaH)
            return new DisplayRect((areaW - Even(frameW)) / 2, (areaH - Even(frameH)) / 2, Even(frameW), Even(frameH));

        double k = Math.Min(areaW / (double)frameW, areaH / (double)frameH);
        int nw = Even(Math.Max(320, (int)Math.Round(frameW * k)));
        int nh = Even(Math.Max(180, (int)Math.Round(frameH * k)));
        // 偶数取整可能多出 2px：夹回区域以内，保证不会盖到边框/侧栏上。
        if (nw > areaW) nw = Even(areaW);
        if (nh > areaH) nh = Even(areaH);
        return new DisplayRect((areaW - nw) / 2, (areaH - nh) / 2, nw, nh);
    }

    private static int Even(int value) => value & ~1;
}
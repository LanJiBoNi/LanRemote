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

        int baseW;
        int baseH;

        switch (mode)
        {
            case OutputSizeMode.ClientScreen:
                {
                    // 「跟随当前显示屏（3440×1440）」的语义是"按我本机这块屏的尺寸建超级屏"，
                    // 所以编码基线就是本机屏像素本身。
                    //
                    // 旧实现用的是 contain-fit：fit = min(本机屏/原生)，再乘以原生尺寸。
                    // 现场就是被这条坑掉的——被控端原生 2560×1600、本机屏 3440×1440：
                    //   fit = min(3440/2560, 1440/1600) = 0.9 → 编码 2304×1440（= 2560×1600 × 0.9）。
                    // 于是界面下拉写着「跟随当前显示屏 3440×1440」、状态栏写「2560×1600 → 2304×1440」、
                    // 被控端真实传 2304×1440，三处数字互相打架，用户看到的就是"选了 3440×1440 画面没变化"。
                    // 现在基线直接取本机屏；上限仍由 MaxEncodeWidth（3840）兜住，超上限才等比收，
                    // 且收下来的结果会由被控端以「端侧缩放编码」如实写进日志，不静默。
                    baseW = clientScreenW > 0 ? clientScreenW : nativeW;
                    baseH = clientScreenH > 0 ? clientScreenH : nativeH;
                    break;
                }

            case OutputSizeMode.Native:
            case OutputSizeMode.Custom:
            default:
                baseW = Math.Max(320, nativeW);
                baseH = Math.Max(180, nativeH);
                break;
        }

        int pct = Math.Clamp(scalePercent, 25, 200);
        int encW = Even(Math.Max(160, (int)Math.Round(baseW * pct / 100.0)));
        int encH = Even(Math.Max(90, (int)Math.Round(baseH * pct / 100.0)));

        if (encW > MaxEncodeWidth)
        {
            encH = Even((int)Math.Round(encH * (MaxEncodeWidth / (double)encW)));
            encW = Even(MaxEncodeWidth);
        }

        int renW = encW;
        int renH = encH;
        int maxRender = maxRenderWidth >= 640 ? maxRenderWidth : DefaultMaxRenderWidth;

        if (renW > maxRender)
        {
            renH = Even((int)Math.Round(renH * (maxRender / (double)renW)));
            renW = Even(maxRender);
        }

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
        if (w <= 0 || h <= 0) return (0, 0);
        if (areaW < 320 || areaH < 200) return (w, h);   // 画面区域还没布局出来：先按 1:1
        if (w <= areaW && h <= areaH) return (w, h);     // 装得下：1:1 不缩放（最清楚）

        double k = Math.Min(areaW / (double)w, areaH / (double)h);
        int nw = Even(Math.Max(320, (int)Math.Round(w * k)));
        int nh = Even(Math.Max(180, (int)Math.Round(h * k)));
        return (nw, nh);
    }

    private static int Even(int value) => value & ~1;
}
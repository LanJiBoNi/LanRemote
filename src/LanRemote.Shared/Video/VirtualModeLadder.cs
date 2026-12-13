namespace LanRemote.Shared.Video;

/// <summary>一档可用的显示模式（宽、高、刷新率）。</summary>
public readonly record struct DisplayModeEntry(int Width, int Height, int Hz);

/// <summary>模式梯子的选择结果。</summary>
/// <param name="Width">最终实际套用的宽</param>
/// <param name="Height">最终实际套用的高</param>
/// <param name="Hz">最终实际套用的刷新率（0 表示由调用方沿用当前值）</param>
/// <param name="Degraded">是否发生了降级（请求的尺寸驱动里没有）</param>
/// <param name="Chain">降级链的人话描述（不降级时就是 "W×H"）</param>
/// <param name="Reason">降级原因（写日志用，要求一眼能看出是哪一档没支撑）</param>
public readonly record struct ModePick(int Width, int Height, int Hz, bool Degraded, string Chain, string Reason);

/// <summary>
/// 超级屏模式梯子（P1-D 纯策略，可单测）。
///
/// 现场问题：模式表只有"小于被控端"的档位，放大档（3440×1440 / 4K / 5K / 8K）根本进不来，
/// 而且驱动真不支持时旧代码只会"按面积取最接近"，既不说明白也没法验收。
///
/// 现在把规则钉成纯函数：
///   1) 驱动里有请求的尺寸 → 直接用（不降级）；
///   2) 没有 → 先看放大档梯子里"不大于请求面积"的最大一档；
///   3) 还没有 → 看驱动里"不大于请求面积"的最大一档（宁可小一点，也不偷偷超采样到更大）；
///   4) 最后才按面积最接近兜底。
/// 任何一次降级都必须给出链路 + 原因，禁止静默拉扁。
/// </summary>
public static class VirtualModeLadder
{
    /// <summary>放大档梯子（从大到小）。8K 是设计上限。</summary>
    public static readonly (int Width, int Height)[] UpscaleTiers =
    {
        (7680, 4320),
        (5120, 2880),
        (3840, 2160),
        (3440, 1440),
    };

    /// <summary>8K 像素宽上限：超过这个宽度一律按 7680 处理（协议/驱动都不支持更宽）。</summary>
    public const int MaxWidth = 7680;

    public static ModePick Pick(int targetW, int targetH, int targetHz, IEnumerable<DisplayModeEntry> available)
    {
        var modes = new List<DisplayModeEntry>();
        foreach (var m in available)
        {
            if (m.Width <= 0 || m.Height <= 0) continue;
            modes.Add(m);
        }

        if (targetW <= 0 || targetH <= 0 || modes.Count == 0)
        {
            return new ModePick(targetW, targetH, targetHz, true, $"{targetW}×{targetH}", "无可用模式表");
        }

        long targetArea = (long)targetW * targetH;

        // 1) 精确命中（同尺寸优先配同帧率）
        DisplayModeEntry? sameSizeOtherHz = null;
        foreach (var m in modes)
        {
            if (m.Width != targetW || m.Height != targetH) continue;
            if (targetHz > 0 && m.Hz == targetHz)
            {
                return new ModePick(m.Width, m.Height, m.Hz, false, $"{m.Width}×{m.Height}@{m.Hz}", string.Empty);
            }

            sameSizeOtherHz ??= m;
        }

        if (sameSizeOtherHz is { } same)
        {
            return new ModePick(same.Width, same.Height, same.Hz, false, $"{same.Width}×{same.Height}@{same.Hz}",
                targetHz > 0 ? $"请求 {targetHz}Hz 驱动没有，改套 {same.Hz}Hz" : string.Empty);
        }

        // 2) 放大档梯子里"不大于请求面积"的最大一档
        var chain = new List<string> { $"{targetW}×{targetH}" };
        foreach (var (w, h) in UpscaleTiers)
        {
            long area = (long)w * h;
            if (area > targetArea) continue;
            chain.Add($"{w}×{h}");
            var hit = modes.FirstOrDefault(m => m.Width == w && m.Height == h);
            if (hit.Width > 0)
            {
                return new ModePick(hit.Width, hit.Height, hit.Hz == 0 ? targetHz : hit.Hz, true,
                    string.Join("→", chain),
                    $"驱动模式表里没有 {targetW}×{targetH}（放大档未支撑），按梯子退到 {w}×{h}");
            }
        }

        // 3) 驱动里"不大于请求面积"的档位，按三条优先级挑最不坏的一档：
        //    a) 高度相同的（3440×1440 想退，优先退 2560×1440，保持高度、视觉上只是窄了一点）；
        //    b) 宽高比最接近的（3% 以内算同族）；
        //    c) 面积最大的。
        //    绝不"偷偷放大"到比请求更大的档——那等于把用户的 3440 请求变成 4K，带宽/解码全被拖垮。
        var below = modes.Where(m => (long)m.Width * m.Height <= targetArea).ToList();
        if (below.Count > 0)
        {
            double wantRatio = (double)targetW / targetH;

            var sameHeight = below.Where(m => m.Height == targetH)
                .OrderByDescending(m => (long)m.Width * m.Height)
                .ThenByDescending(m => m.Hz)
                .FirstOrDefault();
            if (sameHeight.Width > 0)
            {
                chain.Add($"{sameHeight.Width}×{sameHeight.Height}");
                return new ModePick(sameHeight.Width, sameHeight.Height, sameHeight.Hz, true, string.Join("→", chain),
                    $"驱动模式表不支持 {targetW}×{targetH}（无该放大档），退到同高度的 {sameHeight.Width}×{sameHeight.Height}");
            }

            var sameFamily = below.Where(m => Math.Abs((double)m.Width / m.Height - wantRatio) / wantRatio <= 0.03)
                .OrderByDescending(m => (long)m.Width * m.Height)
                .ThenByDescending(m => m.Hz)
                .FirstOrDefault();
            var pick = sameFamily.Width > 0
                ? sameFamily
                : below.OrderByDescending(m => (long)m.Width * m.Height).ThenByDescending(m => m.Hz).First();

            chain.Add($"{pick.Width}×{pick.Height}");
            return new ModePick(pick.Width, pick.Height, pick.Hz, true, string.Join("→", chain),
                $"驱动模式表不支持 {targetW}×{targetH}（无该放大档），退到可用的 {pick.Width}×{pick.Height}");
        }

        // 4) 面积最接近兜底（表里全比目标小是常态，走到这里说明目标反而比全表都小）
        var nearest = modes.OrderBy(m => Math.Abs((long)m.Width * m.Height - targetArea)).First();
        chain.Add($"{nearest.Width}×{nearest.Height}");
        return new ModePick(nearest.Width, nearest.Height, nearest.Hz, true, string.Join("→", chain),
            $"驱动模式表不支持 {targetW}×{targetH}，按面积最接近退到 {nearest.Width}×{nearest.Height}");
    }

    /// <summary>
    /// 缺档时的降级：只在"同宽高比"的档里挑（面积不大于请求），面积最大的优先。
    /// 一条硬口径：改分辨率绝不许改比例（用户原话"不是拉宽高比"）。
    /// 同比例一个都没有，才退到"面积最近且不大于请求"的一档，并在 Reason 里写清"比例已变"。
    /// </summary>
    public static ModePick PickSameAspect(int targetW, int targetH, int targetHz, IEnumerable<DisplayModeEntry> available)
    {
        var modes = new List<DisplayModeEntry>();
        foreach (var m in available)
        {
            if (m.Width > 0 && m.Height > 0) modes.Add(m);
        }

        if (targetW <= 0 || targetH <= 0 || modes.Count == 0)
        {
            return new ModePick(targetW, targetH, targetHz, true, $"{targetW}×{targetH}", "无可用模式表");
        }

        double wantRatio = (double)targetW / targetH;
        long targetArea = (long)targetW * targetH;

        // 0) 表里正好有该档（同尺寸、同帧率优先）→ 精确命中，不算降级。
        DisplayModeEntry? sameSizeOtherHz = null;
        foreach (var m in modes)
        {
            if (m.Width != targetW || m.Height != targetH) continue;
            if (targetHz > 0 && m.Hz == targetHz)
            {
                return new ModePick(m.Width, m.Height, m.Hz, false, $"{m.Width}×{m.Height}@{m.Hz}", string.Empty);
            }

            sameSizeOtherHz ??= m;
        }

        if (sameSizeOtherHz is { } same)
        {
            return new ModePick(same.Width, same.Height, same.Hz, false, $"{same.Width}×{same.Height}@{same.Hz}",
                targetHz > 0 ? $"请求 {targetHz}Hz 驱动没有，改套 {same.Hz}Hz" : string.Empty);
        }

        var sameFamily = modes
            .Where(m => Math.Abs((double)m.Width / m.Height - wantRatio) / wantRatio <= 0.01)
            .Where(m => (long)m.Width * m.Height <= targetArea)
            .OrderByDescending(m => (long)m.Width * m.Height)
            .ThenByDescending(m => m.Hz)
            .ToList();

        if (sameFamily.Count > 0)
        {
            var best = sameFamily[0];
            return new ModePick(best.Width, best.Height, best.Hz, true, $"{targetW}×{targetH}→{best.Width}×{best.Height}",
                $"驱动模式表没有 {targetW}×{targetH}，退到同宽高比、面积不大于请求的最大档 {best.Width}×{best.Height}");
        }

        var below = modes
            .Where(m => (long)m.Width * m.Height <= targetArea)
            .OrderByDescending(m => (long)m.Width * m.Height)
            .ThenByDescending(m => m.Hz)
            .FirstOrDefault();

        if (below.Width > 0)
        {
            return new ModePick(below.Width, below.Height, below.Hz, true, $"{targetW}×{targetH}→{below.Width}×{below.Height}",
                $"驱动模式表没有 {targetW}×{targetH}，也没有任何同宽高比的档，退到面积最大的 {below.Width}×{below.Height}（比例已变，必须如实告知用户）");
        }

        var any = modes.OrderBy(m => Math.Abs((long)m.Width * m.Height - targetArea)).First();
        return new ModePick(any.Width, any.Height, any.Hz, true, $"{targetW}×{targetH}→{any.Width}×{any.Height}",
            $"驱动模式表里所有档都比请求大，只能取面积最接近的 {any.Width}×{any.Height}");
    }

    /// <summary>目标是否属于"放大档"（面积大于原生）。</summary>
    public static bool IsUpscale(int targetW, int targetH, int nativeW, int nativeH)
    {
        if (targetW <= 0 || targetH <= 0 || nativeW <= 0 || nativeH <= 0) return false;
        return (long)targetW * targetH > (long)nativeW * nativeH;
    }
}

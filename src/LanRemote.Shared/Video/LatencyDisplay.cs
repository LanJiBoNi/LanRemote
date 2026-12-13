namespace LanRemote.Shared.Video;

/// <summary>
/// 延迟样本的显示状态（纯策略，无 UI 依赖、可单测）。
///
/// 抽出来的原因：以前主界面直接拿 videoLatencyMs 往状态栏填，样本陈旧（帧龄超阈）或两侧时钟
/// 未对齐时，也会把不可信的数字亮出来，等于展示假值。这里把"能不能显示、显示成什么"下沉为
/// 纯函数：Unknown 渲染「—」，Live 正常显示，Stale 面板保留旧值但由调用方加陈旧文案。
///
/// 口径顺序（见 <see cref="Decide"/>）：
/// 1. 时钟未对齐（clockAligned == false）→ Unknown，即使有样本也不显示假值；
/// 2. 样本量程外（&lt; 0 或 &gt; rangeMaxMs）→ Unknown；
/// 3. 帧龄超阈（frameAgeMs &gt; staleThresholdMs）→ Stale，Value 保留旧样本；
/// 4. 其余 → Live。
///
/// 注意区分：Stale ≠ Unknown。Stale 是"旧值还在、只是陈旧"，面板保留数值并标陈旧；
/// Unknown 是"无可信值"，面板必须渲染「—」。clockAligned == null（旧端未回传对齐标记）
/// 按已对齐处理，不判 Unknown。
///
/// 硬约束：不引用 WPF/Win32/Process/UI/Drawing 类型；纯托管；输入确定、输出确定。
/// </summary>
public enum LatencyState
{
    /// <summary>无可信值：时钟未对齐或样本量程外，面板渲染「—」。</summary>
    Unknown = 0,

    /// <summary>样本新鲜且可信，正常显示。</summary>
    Live = 1,

    /// <summary>样本陈旧：帧龄超阈，面板保留旧值并标陈旧文案。</summary>
    Stale = 2,
}

/// <summary>
/// 延迟显示判定结果：<see cref="Value"/> 为要显示的毫秒值（Unknown 时为 null）；
/// <see cref="State"/> 为显示状态。
/// </summary>
/// <param name="Value">可显示的延迟毫秒值；Unknown 时为 null。</param>
/// <param name="State">显示状态。</param>
public readonly record struct LatencyDecision(int? Value, LatencyState State);

/// <summary>
/// 延迟样本显示判定（纯策略，可单测）。
/// </summary>
public static class LatencyDisplay
{
    /// <summary>
    /// 判定延迟样本是否可显示、以什么状态显示。
    /// </summary>
    /// <param name="videoLatencyMs">本次实测视频延迟（毫秒）。</param>
    /// <param name="frameAgeMs">样本帧龄（毫秒）：样本距今多久。</param>
    /// <param name="clockAligned">时钟是否已对齐；null = 旧端未回传对齐标记，按已对齐处理。</param>
    /// <param name="staleThresholdMs">帧龄陈旧阈值（超过即 Stale），默认 400；恰等于阈值不算超阈。</param>
    /// <param name="rangeMaxMs">可信量程上限（毫秒），默认 10000；超过按 Unknown。</param>
    public static LatencyDecision Decide(
        int videoLatencyMs, int frameAgeMs, bool? clockAligned,
        int staleThresholdMs = 400, int rangeMaxMs = 10000)
    {
        // 1. 时钟未对齐：两侧时钟没对齐，延迟差不可信，不显示假值
        if (clockAligned == false)
            return new LatencyDecision(null, LatencyState.Unknown);

        // 2. 量程外：负值或超上限都不算可信样本
        if (videoLatencyMs < 0 || videoLatencyMs > rangeMaxMs)
            return new LatencyDecision(null, LatencyState.Unknown);

        // 3. 帧龄超阈：旧值保留，标陈旧（Stale 不是 Unknown，调用方加陈旧文案）
        if (frameAgeMs > staleThresholdMs)
            return new LatencyDecision(videoLatencyMs, LatencyState.Stale);

        // 4. 新鲜且可信
        return new LatencyDecision(videoLatencyMs, LatencyState.Live);
    }
}

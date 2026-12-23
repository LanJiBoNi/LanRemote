namespace LanRemote.Shared.Video;

/// <summary>
/// 预热回退后的帧率落点解析（纯策略，无 UI 依赖、可单测）。
///
/// 从主窗口画质协商流程抽出来：预热一轮成功后，帧率是按新请求档走，还是退回旧档，
/// 取决于"预热是否成功"以及"是否靠旧参数顶住恢复"。这里只解析最终 fps，不做上下限钳制
/// （钳制在调用方既有 Math.Clamp(qualityFps, 5, 240) 口径，避免重复造钳制）。
///
/// 口径：<c>warmSucceeded &amp;&amp; !recoveredOnOldParams</c> → requestedFps；
/// 其余（预热失败、或按旧参数顶住恢复）→ oldFps。
///
/// 硬约束：不引用 WPF/Win32/Process/UI/Drawing 类型；纯托管；输入确定、输出确定。
/// </summary>
public static class FpsPlan
{
    /// <summary>
    /// 解析预热/回退后应使用的帧率。
    /// </summary>
    /// <param name="requestedFps">本次请求的新帧率。</param>
    /// <param name="oldFps">回退时沿用的旧帧率。</param>
    /// <param name="recoveredOnOldParams">是否按旧参数顶住恢复（true 时即使预热成功也回旧档）。</param>
    /// <param name="warmSucceeded">预热是否成功。</param>
    /// <returns>预热成功且未按旧参数顶住 → requestedFps；其余（预热失败、或旧参数恢复）→ oldFps。</returns>
    public static int ResolveWarmRollback(
        int requestedFps, int oldFps, bool recoveredOnOldParams, bool warmSucceeded)
    {
        if (warmSucceeded && !recoveredOnOldParams)
            return requestedFps;

        return oldFps;
    }

    /// <summary>
    /// 建到某块屏（物理/虚拟）后，会话目标帧率与屏刷新取小，得到实际可达帧率。
    /// 会话请求值不被低刷新屏封顶污染：屏刷新抬升后据此把可达帧率抬回。
    /// 钳制沿用既有口径 5..240；屏刷新未知（≤0）时不压请求值。
    /// </summary>
    public static int AttainableAfterScreen(int requestedFps, int modeRefreshHz)
    {
        int requested = requestedFps > 0 ? requestedFps : modeRefreshHz;
        if (requested <= 0) requested = 60;
        int attainable = modeRefreshHz > 0 ? Math.Min(requested, modeRefreshHz) : requested;
        return Math.Clamp(attainable, 5, 240);
    }
}

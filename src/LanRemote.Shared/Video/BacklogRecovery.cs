namespace LanRemote.Shared.Video;

/// <summary>
/// 前台回拉时机判定（纯时钟间隔策略，无队列/会话依赖、可单测）。
///
/// 从主窗口后台积压恢复流程抽出来：以前"回到前台要不要强制 flush 一轮"的判断散在会话/输入
/// 状态里，这里只做纯判定：已连接、输入未被释放、且距上次 flush 已到最小间隔（或首次 flush），
/// 才允许恢复。纯时钟间隔判定，不碰任何队列/会话对象。
///
/// 口径：<c>connected &amp;&amp; !inputReleased &amp;&amp; (lastFlushTicks &lt;= 0 ||
/// nowTicks - lastFlushTicks &gt;= minInterval)</c>；minInterval &lt; 0 按 0 处理。
/// 间隔与 ticks 必须使用同一时钟单位（由调用方保证换算一致）。
///
/// 硬约束：不引用 WPF/Win32/Process/UI/Drawing 类型；纯托管；输入确定、输出确定。
/// </summary>
public static class BacklogRecovery
{
    /// <summary>
    /// 判定回到前台时是否应触发一次积压恢复 flush。
    /// </summary>
    /// <param name="lastFlushTicks">上次 flush 的时钟刻度（Ticks）；&lt;= 0 表示尚未 flush 过。</param>
    /// <param name="nowTicks">当前时钟刻度（Ticks）。</param>
    /// <param name="minIntervalMs">两次恢复之间的最小间隔；&lt; 0 按 0 处理。单位与 ticks 时钟一致。</param>
    /// <param name="connected">当前会话是否已连接。</param>
    /// <param name="inputReleased">输入是否已被释放（如失去焦点/让出控制权）；true 时不恢复。</param>
    public static bool ShouldRecoverOnForeground(
        long lastFlushTicks, long nowTicks, long minIntervalMs, bool connected, bool inputReleased)
    {
        if (!connected) return false;
        if (inputReleased) return false;

        long interval = minIntervalMs < 0 ? 0 : minIntervalMs;

        // 首次（还没 flush 过）直接允许；否则间隔内不重复触发
        if (lastFlushTicks <= 0) return true;

        return nowTicks - lastFlushTicks >= interval;
    }
}

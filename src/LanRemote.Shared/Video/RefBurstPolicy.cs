namespace LanRemote.Shared.Video;

/// <summary>
/// 缺参考帧突发判定（纯策略，无 UI/Process/Win32/Drawing/Sockets 依赖，可单测）。
///
/// 背景：ffmpeg 解码侧稳态仍会间歇性报 `Could not find ref with POC`（参考帧缺失）。
/// 当 POC 告警在短窗口内密集出现，说明当前 GOP 已被打断、靠后续 P 帧救不回来，
/// 客户端应主动催一帧 IDR 重新起头；而零散告警（起播/单个参考帧丢失）不触发，
/// 避免频繁要关键帧导致编码器重启、码控重新爬坡。
///
/// 判定口径：滑动窗口内累计缺参考告警数 ≥ 阈值，且距上次催关键帧超过冷却期 → 允许请求 IDR。
/// 计数随解码器重建/清队归零（回调侧把新基线传进来即可，策略内部自适应负增量）。
/// </summary>
public sealed class RefBurstPolicy
{
    /// <summary>突发统计窗口（毫秒）：跨样点累计告警数的有效期。</summary>
    public const int WindowMs = 1000;

    /// <summary>窗口内累计告警达到该数量才视为突发。</summary>
    public const int Threshold = 12;

    /// <summary>两次催关键帧之间的最小间隔（毫秒），防止 IDR 风暴。</summary>
    public const int CooldownMs = 1500;

    private long _baselineCount;
    private long _windowStartTicks;
    private long _accumulated;
    private long _lastRequestTicks;

    /// <summary>
    /// 采样一次缺参考告警计数，判断是否应当催关键帧。
    /// </summary>
    /// <param name="missingRefCount">解码器侧累计缺参考告警数（只读快照，不要求调用方清零）。</param>
    /// <param name="nowTicks">当前时刻（TickCount64 口径，与计数基线同一时钟）。</param>
    /// <returns>true = 达到突发条件且不在冷却期，调用方应走现有通道请求 IDR。</returns>
    public bool ShouldRequestIdr(long missingRefCount, long nowTicks)
    {
        long delta = missingRefCount - _baselineCount;
        _baselineCount = missingRefCount;

        // 计数被重建/清队归零，或负增量：不构成突发，累计窗口一并复位。
        if (delta <= 0)
        {
            _accumulated = 0;
            _windowStartTicks = nowTicks;
            return false;
        }

        if (_windowStartTicks == 0 || nowTicks - _windowStartTicks > WindowMs)
        {
            _accumulated = 0;
            _windowStartTicks = nowTicks;
        }
        _accumulated += delta;

        if (_accumulated < Threshold) return false;
        if (_lastRequestTicks != 0 && nowTicks - _lastRequestTicks < CooldownMs) return false;

        _lastRequestTicks = nowTicks;
        _accumulated = 0;
        return true;
    }

    /// <summary>会话/解码器重建后复位策略状态。</summary>
    public void Reset()
    {
        _baselineCount = 0;
        _windowStartTicks = 0;
        _accumulated = 0;
        _lastRequestTicks = 0;
    }
}

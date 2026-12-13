namespace LanRemote.Shared.Video;

/// <summary>
/// 单调时间戳（pts）校验结论的拒绝原因。
/// </summary>
public enum PtsRejectReason
{
    /// <summary>未拒绝：正常通过。</summary>
    None = 0,

    /// <summary>未对齐时钟（pts=0）：不做单调判定，也不建立基线。</summary>
    Unaligned = 1,

    /// <summary>收到的第一个已对齐时间戳，直接接受并建立基线。</summary>
    First = 2,

    /// <summary>与上一帧时间戳完全相同（并列/重复 pts），拒绝。</summary>
    Duplicate = 3,

    /// <summary>时间戳回退（比上一帧还旧），拒绝。</summary>
    Backward = 4,

    /// <summary>关键帧（IDR）允许重置基线，即使与上一帧并列/回退也接受。</summary>
    KeyframeReset = 5,

    /// <summary>在已有基线之上正常递增，通过。</summary>
    Ok = 6,
}

/// <summary>
/// 单调 pts 校验结果（纯策略，无 UI/Process/Win32/Drawing/Sockets 依赖，可单测）。
/// </summary>
/// <param name="Accept">是否接受这一帧进入解码器与 pts 配对队列。</param>
/// <param name="Reason">判定原因；拒绝时说明被挡在哪条规则。</param>
/// <param name="Baseline">更新后的单调基线：接受且已对齐时为本帧 pts，未对齐时保持上一条基线。</param>
public readonly record struct PtsDecision(bool Accept, PtsRejectReason Reason, uint Baseline);

/// <summary>
/// 视频帧时间戳单调保护（纯函数、可单测）。
///
/// 背景：裸 H.264/HEVC 管道没有自带时间戳，ffmpeg 按解码顺序给帧排 dts；当上游把同一采集时刻
/// 并列写进两个访问单元（或编码器重复发一帧），客户端若不拦，解码器会收到两条并列 pts，
/// 输出 rawvideo 时反复报 <c>non monotonically increasing dts</c>，并让 pts 配对队列错位。
///
/// 口径顺序：
/// 1. <see cref="incomingPts"/> == 0：两侧时钟未对齐，时间戳不可信，不做单调判定，基线不动；
/// 2. <see cref="lastPts"/> == 0：本会话第一个已对齐样本，接受并把基线立住；
/// 3. 关键帧（IDR）：允许重置基线，并列/回退也接受（重同步本来就要从这张 IDR 重新起头）；
/// 4. 与基线完全相同：重复 pts，拒绝；
/// 5. 比基线还小：回退（陈旧帧），拒绝；
/// 6. 其余：正常递增，接受并推进基线。
///
/// 注意：uint 回绕（约 49.7 天一次）不在本策略补偿范围内——会话不可能跨这么久；回绕边界按
/// 普通回退拒绝，由调用方在重同步/清队列时把基线一起清零即可恢复。
/// </summary>
public static class PtsGuard
{
    /// <summary>
    /// 校验一帧的 pts 是否满足单调递增。
    /// </summary>
    /// <param name="lastPts">上一条被接受的已对齐 pts；0 表示还没有基线。</param>
    /// <param name="incomingPts">本帧 pts；0 表示时钟未对齐。</param>
    /// <param name="keyframe">本帧是否为关键帧（IDR）。</param>
    public static PtsDecision Check(uint lastPts, uint incomingPts, bool keyframe)
    {
        // 1. 未对齐时钟：时间戳不可信，不参与单调判定，基线保持原样
        if (incomingPts == 0)
        {
            return new PtsDecision(true, PtsRejectReason.Unaligned, lastPts);
        }

        // 2. 首个已对齐样本：立住基线
        if (lastPts == 0)
        {
            return new PtsDecision(true, PtsRejectReason.First, incomingPts);
        }

        // 3. 关键帧允许重置基线：重同步从 IDR 重新起头，不被并列/回退挡在外面
        if (keyframe)
        {
            return new PtsDecision(true, PtsRejectReason.KeyframeReset, incomingPts);
        }

        // 4. 并列 pts：重复访问单元，拒绝
        if (incomingPts == lastPts)
        {
            return new PtsDecision(false, PtsRejectReason.Duplicate, lastPts);
        }

        // 5. 回退：陈旧帧，拒绝
        if (incomingPts < lastPts)
        {
            return new PtsDecision(false, PtsRejectReason.Backward, lastPts);
        }

        // 6. 正常递增
        return new PtsDecision(true, PtsRejectReason.Ok, incomingPts);
    }
}

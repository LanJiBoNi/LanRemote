namespace LanRemote.Shared.Video;

/// <summary>
/// 握手快照键：用来判断二次补发的 HelloAck 是否真的带来了拓扑变化。
/// 纯数据、无 UI/Process/Win32/Drawing/Sockets 依赖，可单测。
/// </summary>
public readonly record struct HandshakeKey(
    int MonitorCount,
    int NativeWidth,
    int NativeHeight,
    VideoCodec Codec,
    bool TrueColor);

/// <summary>
/// 握手同步判定（纯策略）。
///
/// 背景：被控端在切虚拟屏/重建管线后会补发一次 HelloAck；客户端若把二次 Ack 当首次握手处理，
/// 会清零尺寸基线、force 重建解码器、重发种子建屏指令、重复强制关键帧，形成
/// 「Ack → 重发 DisplayMode → 被控端重建 → 再回 Ack」的乒乓。
///
/// 判定口径：屏数、原生宽高、编码格式、真彩开关任一变化才算拓扑真变；其余字段（设备名、
/// 能力位、缩放百分比、时钟对齐、帧率上限等元数据）二次 Ack 照常回写，但不触发重建/重发。
/// </summary>
public static class HandshakeSyncPolicy
{
    /// <summary>
    /// 两次握手的拓扑是否发生变化。
    /// </summary>
    /// <param name="previous">上一次已采纳的握手快照；default 视为空快照（首次一律视为变化）。</param>
    /// <param name="next">本次握手快照。</param>
    public static bool TopologyChanged(HandshakeKey previous, HandshakeKey next)
    {
        return previous.MonitorCount != next.MonitorCount
            || previous.NativeWidth != next.NativeWidth
            || previous.NativeHeight != next.NativeHeight
            || previous.Codec != next.Codec
            || previous.TrueColor != next.TrueColor;
    }

    /// <summary>
    /// 种子建屏/还原指令是否应当发出：仅当命令行配置了种子、且本会话尚未发出过时才发（一次会话一次）。
    /// </summary>
    /// <param name="seedConfigured">命令行是否指定了输出模式种子。</param>
    /// <param name="alreadySent">本会话是否已经发出过种子指令。</param>
    public static bool ShouldSendSeededDisplay(bool seedConfigured, bool alreadySent)
        => seedConfigured && !alreadySent;

    /// <summary>
    /// 是否应当随强制关键帧同步帧率/真彩：仅拓扑真变（或首次握手）且确实需要同步时才发；
    /// 二次 Ack 拓扑未变不重复发强制关键帧。
    /// </summary>
    /// <param name="topologyChanged">本次握手是否带来拓扑变化（首次握手视为 true）。</param>
    /// <param name="fpsOrColorNeedsSync">帧率或真彩是否确实需要向被控端同步。</param>
    public static bool ShouldSyncQuality(bool topologyChanged, bool fpsOrColorNeedsSync)
        => topologyChanged && fpsOrColorNeedsSync;
}

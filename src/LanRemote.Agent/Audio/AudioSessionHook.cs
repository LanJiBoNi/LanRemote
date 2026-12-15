using LanRemote.Agent.SystemTools;
using LanRemote.Shared;

namespace LanRemote.Agent.Audio;

/// <summary>
/// 会话级音频挂点桥接：AgentSession 只在 AUDIO-HOOK 注释段内调 Attach/Detach/SetMuted，
/// 不在会话类里声明音频字段，避免改动 Hook 段之外的任何位置。
/// 同一时刻只有一条远控会话（与被控端单会话模型一致）。
/// </summary>
internal static class AudioSessionHook
{
    private static readonly object Gate = new();
    private static AudioStreamer? _streamer;

    public static void Attach(Func<FramedConnection?> connection, Func<(long OffsetMs, bool Aligned)> clock)
    {
        Detach();

        // 每次连接都从干净状态起步：清掉上一次会话可能遗留的系统静音，
        // 否则整机静音会让采集端到端为 0（声音"一直没做"的隐性原因之一）。
        try
        {
            if (AudioControl.TryGetMute(out bool leftMuted) && leftMuted)
            {
                AudioControl.SetMute(false, out _);
                Log.Info("音频：检测到上次遗留的系统静音，已取消（连接从干净状态起步）");
            }
        }
        catch { /* 音频子系统异常不影响会话建立 */ }

        var streamer = new AudioStreamer(
            (type, payload) =>
            {
                var c = connection();
                if (c == null) return false;
                // 音频帧属于可丢流（走有界队列，拥塞时丢旧帧计数）；音频协商包必须可靠送达。
                return type == MessageType.AudioFrame
                    ? c.TryWriteStream(type, payload, keyframe: false)
                    : c.TryWrite(type, payload);
            },
            clock);

        lock (Gate)
        {
            _streamer = streamer;
        }

        streamer.Start();
    }

    public static void Detach()
    {
        AudioStreamer? streamer;
        lock (Gate)
        {
            streamer = _streamer;
            _streamer = null;
        }

        streamer?.Dispose();

        // 退出即还原：会话期间为"静音"而压下的系统静音，断开时一律恢复。
        try
        {
            if (AudioControl.TryGetMute(out bool muted) && muted)
            {
                AudioControl.SetMute(false, out _);
                Log.Info("音频：会话结束，已恢复被控端系统声音（取消静音）");
            }
        }
        catch { /* 退出路径异常忽略 */ }
    }

    public static void SetMuted(bool muted)
    {
        lock (Gate) _streamer?.SetMuted(muted);
    }
}

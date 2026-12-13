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

        var streamer = new AudioStreamer(
            (type, payload) => connection()?.TryWrite(type, payload) == true,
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
    }

    public static void SetMuted(bool muted)
    {
        lock (Gate) _streamer?.SetMuted(muted);
    }
}

using System;
using LanRemote.Shared;

namespace LanRemote.Agent.Audio;

internal static class AudioSessionHook
{
	private static readonly object Gate = new object();

	private static AudioStreamer? _streamer;

	public static void Attach(Func<FramedConnection?> connection, Func<(long OffsetMs, bool Aligned)> clock)
	{
		Func<FramedConnection?> connection2 = connection;
		Detach();
		AudioStreamer audioStreamer = new AudioStreamer((MessageType type, byte[] payload) => connection2()?.TryWrite(type, payload) ?? false, clock);
		lock (Gate)
		{
			_streamer = audioStreamer;
		}
		audioStreamer.Start();
	}

	public static void Detach()
	{
		AudioStreamer streamer;
		lock (Gate)
		{
			streamer = _streamer;
			_streamer = null;
		}
		streamer?.Dispose();
	}

	public static void SetMuted(bool muted)
	{
		lock (Gate)
		{
			_streamer?.SetMuted(muted);
		}
	}
}

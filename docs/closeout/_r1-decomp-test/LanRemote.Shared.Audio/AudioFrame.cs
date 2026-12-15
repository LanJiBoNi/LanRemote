using System;

namespace LanRemote.Shared.Audio;

public sealed class AudioFrame
{
	public uint Seq { get; init; }

	public ulong TicksMs { get; init; }

	public byte[] Pcm { get; init; } = Array.Empty<byte>();

}

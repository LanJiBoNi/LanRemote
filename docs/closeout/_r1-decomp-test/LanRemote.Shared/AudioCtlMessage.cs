using System;

namespace LanRemote.Shared;

public sealed class AudioCtlMessage
{
	public ushort SampleRate { get; init; } = 48000;


	public byte Channels { get; init; } = 2;


	public byte FrameMs { get; init; } = 20;


	public uint Seq { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(10);
		spanWriter.U16(SampleRate);
		spanWriter.U8(Channels);
		spanWriter.U8(FrameMs);
		spanWriter.U32(Seq);
		return spanWriter.ToArray();
	}

	public static AudioCtlMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		return new AudioCtlMessage
		{
			SampleRate = spanReader.U16(),
			Channels = spanReader.U8(),
			FrameMs = spanReader.U8(),
			Seq = ((spanReader.Remaining >= 4) ? spanReader.U32() : 0u)
		};
	}
}

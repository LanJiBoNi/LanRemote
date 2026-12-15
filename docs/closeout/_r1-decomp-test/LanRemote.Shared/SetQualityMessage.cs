using System;

namespace LanRemote.Shared;

public sealed class SetQualityMessage
{
	public byte Fps { get; init; }

	public int BitrateKbps { get; init; }

	public byte Flags { get; init; }

	public bool TrueColor
	{
		get
		{
			return (Flags & 2) != 0;
		}
		init
		{
			Flags = (value ? ((byte)(Flags | 2u)) : ((byte)(Flags & 0xFFFFFFFDu)));
		}
	}

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(8);
		spanWriter.U8(Fps);
		spanWriter.U32((uint)Math.Max(0, BitrateKbps));
		spanWriter.U8(Flags);
		return spanWriter.ToArray();
	}

	public static SetQualityMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		return new SetQualityMessage
		{
			Fps = spanReader.U8(),
			BitrateKbps = (int)spanReader.U32(),
			Flags = spanReader.U8()
		};
	}
}

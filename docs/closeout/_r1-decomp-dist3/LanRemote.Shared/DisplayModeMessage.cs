using System;

namespace LanRemote.Shared;

public sealed class DisplayModeMessage
{
	public int Width { get; init; }

	public int Height { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(8);
		spanWriter.U16((ushort)Math.Clamp(Width, 0, 16384));
		spanWriter.U16((ushort)Math.Clamp(Height, 0, 16384));
		return spanWriter.ToArray();
	}

	public static DisplayModeMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		return new DisplayModeMessage
		{
			Width = spanReader.U16(),
			Height = spanReader.U16()
		};
	}
}

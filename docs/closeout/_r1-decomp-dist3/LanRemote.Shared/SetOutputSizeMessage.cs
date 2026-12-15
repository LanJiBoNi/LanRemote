using System;

namespace LanRemote.Shared;

public sealed class SetOutputSizeMessage
{
	public int Width { get; init; }

	public int Height { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(8);
		spanWriter.U16((ushort)Math.Clamp(Width, 0, 7680));
		spanWriter.U16((ushort)Math.Clamp(Height, 0, 4320));
		return spanWriter.ToArray();
	}

	public static SetOutputSizeMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		return new SetOutputSizeMessage
		{
			Width = spanReader.U16(),
			Height = spanReader.U16()
		};
	}
}

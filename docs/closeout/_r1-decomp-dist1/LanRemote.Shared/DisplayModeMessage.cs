using System;

namespace LanRemote.Shared;

public sealed class DisplayModeMessage
{
	public int Width { get; init; }

	public int Height { get; init; }

	public byte Follow { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(8);
		spanWriter.U16((ushort)Math.Clamp(Width, 0, 16384));
		spanWriter.U16((ushort)Math.Clamp(Height, 0, 16384));
		spanWriter.U8(Follow);
		return spanWriter.ToArray();
	}

	public static DisplayModeMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		int width = spanReader.U16();
		int height = spanReader.U16();
		byte follow = (byte)((payload.Length >= 5) ? spanReader.U8() : 0);
		return new DisplayModeMessage
		{
			Width = width,
			Height = height,
			Follow = follow
		};
	}
}

using System;

namespace LanRemote.Shared;

public sealed class ControlMessage
{
	public ControlAction Action { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(8);
		spanWriter.U8((byte)Action);
		return spanWriter.ToArray();
	}

	public static ControlMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		return new ControlMessage
		{
			Action = (ControlAction)spanReader.U8()
		};
	}
}

using System;

namespace LanRemote.Shared;

public sealed class ControlMessage
{
	public ControlAction Action { get; init; }

	public int Value { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(8);
		spanWriter.U8((byte)Action);
		spanWriter.I32(Value);
		return spanWriter.ToArray();
	}

	public static ControlMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		ControlAction action = (ControlAction)spanReader.U8();
		int value = 0;
		if (spanReader.Remaining >= 4)
		{
			value = spanReader.I32();
		}
		return new ControlMessage
		{
			Action = action,
			Value = value
		};
	}
}

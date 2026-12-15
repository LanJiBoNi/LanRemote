using System;

namespace LanRemote.Shared;

public sealed class ControlAckMessage
{
	public ControlAction Action { get; init; }

	public bool Ok { get; init; }

	public string Detail { get; init; } = string.Empty;


	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(64);
		spanWriter.U8((byte)Action);
		spanWriter.U8(Ok ? ((byte)1) : ((byte)0));
		spanWriter.Str(Detail);
		return spanWriter.ToArray();
	}

	public static ControlAckMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		return new ControlAckMessage
		{
			Action = (ControlAction)spanReader.U8(),
			Ok = (spanReader.U8() != 0),
			Detail = spanReader.Str()
		};
	}
}

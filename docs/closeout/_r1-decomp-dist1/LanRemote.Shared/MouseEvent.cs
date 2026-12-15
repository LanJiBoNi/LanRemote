using System;

namespace LanRemote.Shared;

public readonly struct MouseEvent
{
	public MouseAction Action { get; init; }

	public MouseButton Button { get; init; }

	public int X { get; init; }

	public int Y { get; init; }

	public int Delta { get; init; }

	public uint Seq { get; init; }

	public long ClientTicksMs { get; init; }

	public bool Normalized { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(32);
		spanWriter.U8((byte)Action);
		spanWriter.U8((byte)Button);
		spanWriter.I32(X);
		spanWriter.I32(Y);
		spanWriter.I32(Delta);
		spanWriter.U32(Seq);
		spanWriter.I64(ClientTicksMs);
		spanWriter.U8(Normalized ? ((byte)1) : ((byte)0));
		return spanWriter.ToArray();
	}

	public static MouseEvent Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		MouseEvent mouseEvent = default(MouseEvent);
		mouseEvent.Action = (MouseAction)spanReader.U8();
		mouseEvent.Button = (MouseButton)spanReader.U8();
		mouseEvent.X = spanReader.I32();
		mouseEvent.Y = spanReader.I32();
		mouseEvent.Delta = spanReader.I32();
		MouseEvent result = mouseEvent;
		if (spanReader.Remaining >= 12)
		{
			mouseEvent = default(MouseEvent);
			mouseEvent.Action = result.Action;
			mouseEvent.Button = result.Button;
			mouseEvent.X = result.X;
			mouseEvent.Y = result.Y;
			mouseEvent.Delta = result.Delta;
			mouseEvent.Seq = spanReader.U32();
			mouseEvent.ClientTicksMs = spanReader.I64();
			result = mouseEvent;
		}
		if (spanReader.Remaining >= 1)
		{
			mouseEvent = default(MouseEvent);
			mouseEvent.Action = result.Action;
			mouseEvent.Button = result.Button;
			mouseEvent.X = result.X;
			mouseEvent.Y = result.Y;
			mouseEvent.Delta = result.Delta;
			mouseEvent.Seq = result.Seq;
			mouseEvent.ClientTicksMs = result.ClientTicksMs;
			mouseEvent.Normalized = spanReader.U8() != 0;
			result = mouseEvent;
		}
		return result;
	}
}

using System;

namespace LanRemote.Shared;

public readonly struct StatsMessage
{
	public int Fps { get; init; }

	public int BitrateKbps { get; init; }

	public int CaptureUs { get; init; }

	public int EncodeUs { get; init; }

	public int QueuedFrames { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(24);
		spanWriter.U16((ushort)Math.Clamp(Fps, 0, 65535));
		spanWriter.U32((uint)Math.Max(0, BitrateKbps));
		spanWriter.U32((uint)Math.Max(0, CaptureUs));
		spanWriter.U32((uint)Math.Max(0, EncodeUs));
		spanWriter.U16((ushort)Math.Clamp(QueuedFrames, 0, 65535));
		return spanWriter.ToArray();
	}

	public static StatsMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		StatsMessage result = default(StatsMessage);
		result.Fps = spanReader.U16();
		result.BitrateKbps = (int)spanReader.U32();
		result.CaptureUs = (int)spanReader.U32();
		result.EncodeUs = (int)spanReader.U32();
		result.QueuedFrames = spanReader.U16();
		return result;
	}
}

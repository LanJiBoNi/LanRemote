using System;

namespace LanRemote.Shared;

public static class AudioFramePacket
{
	public const int HeaderSize = 14;

	public static byte[] Encode(uint seq, ulong ticksMs, ReadOnlySpan<byte> pcm)
	{
		SpanWriter spanWriter = new SpanWriter(14 + pcm.Length);
		spanWriter.U32(seq);
		spanWriter.U64(ticksMs);
		spanWriter.U16((ushort)Math.Min(pcm.Length, 65535));
		spanWriter.Bytes(pcm);
		return spanWriter.ToArray();
	}

	public static bool TryDecode(ReadOnlySpan<byte> payload, out uint seq, out ulong ticksMs, out ReadOnlySpan<byte> pcm)
	{
		seq = 0u;
		ticksMs = 0uL;
		pcm = default(ReadOnlySpan<byte>);
		if (payload.Length < 14)
		{
			return false;
		}
		SpanReader spanReader = new SpanReader(payload);
		seq = spanReader.U32();
		ticksMs = spanReader.U64();
		ushort num = spanReader.U16();
		if (num != spanReader.Remaining)
		{
			return false;
		}
		pcm = spanReader.Bytes(num);
		return true;
	}
}

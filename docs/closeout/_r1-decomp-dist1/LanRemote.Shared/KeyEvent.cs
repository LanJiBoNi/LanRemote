using System;

namespace LanRemote.Shared;

public readonly struct KeyEvent
{
	public bool Down { get; init; }

	public int ScanCode { get; init; }

	public bool Extended { get; init; }

	public uint Seq { get; init; }

	public long ClientTicksMs { get; init; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(16);
		spanWriter.U8(Down ? ((byte)1) : ((byte)0));
		spanWriter.U16((ushort)ScanCode);
		spanWriter.U8(Extended ? ((byte)1) : ((byte)0));
		spanWriter.U32(Seq);
		spanWriter.I64(ClientTicksMs);
		return spanWriter.ToArray();
	}

	public static KeyEvent Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		KeyEvent keyEvent = default(KeyEvent);
		keyEvent.Down = spanReader.U8() != 0;
		keyEvent.ScanCode = spanReader.U16();
		keyEvent.Extended = spanReader.U8() != 0;
		KeyEvent result = keyEvent;
		if (spanReader.Remaining >= 12)
		{
			keyEvent = default(KeyEvent);
			keyEvent.Down = result.Down;
			keyEvent.ScanCode = result.ScanCode;
			keyEvent.Extended = result.Extended;
			keyEvent.Seq = spanReader.U32();
			keyEvent.ClientTicksMs = spanReader.I64();
			result = keyEvent;
		}
		return result;
	}
}

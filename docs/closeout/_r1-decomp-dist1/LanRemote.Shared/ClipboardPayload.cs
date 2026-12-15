using System;
using System.Text;

namespace LanRemote.Shared;

public static class ClipboardPayload
{
	public static byte[] Serialize(string text)
	{
		SpanWriter spanWriter = new SpanWriter(64);
		spanWriter.U8(0);
		spanWriter.Blob(Encoding.UTF8.GetBytes(text));
		return spanWriter.ToArray();
	}

	public static string Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		spanReader.U8();
		return Encoding.UTF8.GetString(spanReader.Blob());
	}
}

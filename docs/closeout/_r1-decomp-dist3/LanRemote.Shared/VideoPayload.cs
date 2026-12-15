using System;
using System.Buffers.Binary;

namespace LanRemote.Shared;

public static class VideoPayload
{
	public const int H264HeaderSize = 6;

	public const int RawHeaderSize = 14;

	public static void WriteH264Header(Span<byte> dst, bool keyframe, uint ptsMs)
	{
		dst[0] = 1;
		dst[1] = (keyframe ? ((byte)1) : ((byte)0));
		BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(2), ptsMs);
	}

	public static void WriteRawHeader(Span<byte> dst, bool keyframe, uint ptsMs, int x, int y, int w, int h)
	{
		dst[0] = 2;
		dst[1] = (keyframe ? ((byte)1) : ((byte)0));
		BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(2), ptsMs);
		BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(6), (short)x);
		BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(8), (short)y);
		BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(10), (ushort)w);
		BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(12), (ushort)h);
	}
}

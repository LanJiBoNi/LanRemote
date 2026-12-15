using System;

namespace LanRemote.Shared;

public readonly struct VideoPacketHeader
{
	public VideoCodec Codec { get; init; }

	public bool Keyframe { get; init; }

	public uint PtsMs { get; init; }

	public int X { get; init; }

	public int Y { get; init; }

	public int Width { get; init; }

	public int Height { get; init; }

	public int DataOffset { get; init; }

	public static VideoPacketHeader Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		VideoCodec videoCodec = (VideoCodec)spanReader.U8();
		byte b = spanReader.U8();
		uint ptsMs = spanReader.U32();
		VideoPacketHeader result;
		if (videoCodec == VideoCodec.RawBgra)
		{
			result = default(VideoPacketHeader);
			result.Codec = videoCodec;
			result.Keyframe = (b & 1) != 0;
			result.PtsMs = ptsMs;
			result.X = spanReader.I16();
			result.Y = spanReader.I16();
			result.Width = spanReader.U16();
			result.Height = spanReader.U16();
			result.DataOffset = payload.Length - spanReader.Remaining;
			return result;
		}
		result = default(VideoPacketHeader);
		result.Codec = videoCodec;
		result.Keyframe = (b & 1) != 0;
		result.PtsMs = ptsMs;
		result.DataOffset = payload.Length - spanReader.Remaining;
		return result;
	}
}

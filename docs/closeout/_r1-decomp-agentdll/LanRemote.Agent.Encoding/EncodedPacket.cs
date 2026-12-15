using System;
using System.Buffers;
using LanRemote.Shared;

namespace LanRemote.Agent.Encoding;

public sealed class EncodedPacket : IDisposable
{
	private byte[]? _buffer;

	public byte[] Buffer => _buffer ?? throw new ObjectDisposedException("EncodedPacket");

	public int Length { get; }

	public bool Keyframe { get; }

	public VideoCodec Codec { get; }

	public ReadOnlySpan<byte> Span => Buffer.AsSpan(0, Length);

	public EncodedPacket(byte[] buffer, int length, bool keyframe, VideoCodec codec)
	{
		_buffer = buffer;
		Length = length;
		Keyframe = keyframe;
		Codec = codec;
	}

	public void Dispose()
	{
		byte[] buffer = _buffer;
		_buffer = null;
		if (buffer != null)
		{
			ArrayPool<byte>.Shared.Return(buffer);
		}
	}
}

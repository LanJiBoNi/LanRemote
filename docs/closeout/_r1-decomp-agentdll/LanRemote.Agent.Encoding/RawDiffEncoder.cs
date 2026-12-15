using System;
using System.Buffers;
using LanRemote.Shared;

namespace LanRemote.Agent.Encoding;

public sealed class RawDiffEncoder : IVideoEncoder, IDisposable
{
	private const int TileSize = 64;

	private byte[] _previous = Array.Empty<byte>();

	private int _width;

	private int _height;

	private int _stride;

	private Action<EncodedPacket>? _onPacket;

	private bool _forceKeyframe = true;

	private long _frameCounter;

	public VideoCodec Codec => VideoCodec.RawBgra;

	public string Name => "raw-bgra-diff";

	public void Start(int width, int height, int fps, int bitrateKbps, Action<EncodedPacket> onPacket)
	{
		_width = width;
		_height = height;
		_stride = width * 4;
		_onPacket = onPacket;
		_previous = new byte[_stride * height];
		_forceKeyframe = true;
	}

	public void RequestKeyframe()
	{
		_forceKeyframe = true;
	}

	public unsafe void PushFrame(nint bits, int stride, int width, int height)
	{
		if (_onPacket == null || width != _width || height != _height)
		{
			return;
		}
		ReadOnlySpan<byte> readOnlySpan = new ReadOnlySpan<byte>((void*)bits, _stride * height);
		_frameCounter++;
		int num = (_width + 64 - 1) / 64;
		int num2 = (_height + 64 - 1) / 64;
		int num3 = int.MaxValue;
		int num4 = int.MaxValue;
		int num5 = -1;
		int num6 = -1;
		if (_forceKeyframe)
		{
			num3 = 0;
			num4 = 0;
			num5 = num - 1;
			num6 = num2 - 1;
		}
		else
		{
			for (int i = 0; i < num2; i++)
			{
				int num7 = i * 64;
				int num8 = Math.Min(64, _height - num7);
				for (int j = 0; j < num; j++)
				{
					int num9 = j * 64;
					int length = Math.Min(64, _width - num9) * 4;
					bool flag = false;
					for (int k = 0; k < num8; k++)
					{
						int start = (num7 + k) * _stride + num9 * 4;
						if (!readOnlySpan.Slice(start, length).SequenceEqual(_previous.AsSpan(start, length)))
						{
							flag = true;
							break;
						}
					}
					if (flag)
					{
						if (j < num3)
						{
							num3 = j;
						}
						if (j > num5)
						{
							num5 = j;
						}
						if (i < num4)
						{
							num4 = i;
						}
						if (i > num6)
						{
							num6 = i;
						}
					}
				}
			}
		}
		if (num5 < 0)
		{
			return;
		}
		int num10 = num3 * 64;
		int num11 = num4 * 64;
		int num12 = Math.Min((num5 + 1) * 64, _width) - num10;
		int num13 = Math.Min((num6 + 1) * 64, _height) - num11;
		bool forceKeyframe = _forceKeyframe;
		int num14 = 14 + num12 * num13 * 4;
		byte[] array = ArrayPool<byte>.Shared.Rent(num14);
		VideoPayload.WriteRawHeader(array, forceKeyframe, (uint)(_frameCounter * 16), num10, num11, num12, num13);
		int num15 = 14;
		for (int l = 0; l < num13; l++)
		{
			int start2 = (num11 + l) * _stride + num10 * 4;
			readOnlySpan.Slice(start2, num12 * 4).CopyTo(array.AsSpan(num15));
			num15 += num12 * 4;
		}
		readOnlySpan.CopyTo(_previous);
		_forceKeyframe = false;
		EncodedPacket encodedPacket = new EncodedPacket(array, num14, forceKeyframe, VideoCodec.RawBgra);
		try
		{
			_onPacket(encodedPacket);
		}
		finally
		{
			encodedPacket.Dispose();
		}
	}

	public void Dispose()
	{
		_previous = Array.Empty<byte>();
		_onPacket = null;
	}
}

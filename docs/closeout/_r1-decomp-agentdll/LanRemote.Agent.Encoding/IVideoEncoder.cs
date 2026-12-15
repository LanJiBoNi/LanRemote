using System;
using LanRemote.Shared;

namespace LanRemote.Agent.Encoding;

public interface IVideoEncoder : IDisposable
{
	VideoCodec Codec { get; }

	string Name { get; }

	void Start(int width, int height, int fps, int bitrateKbps, Action<EncodedPacket> onPacket);

	void PushFrame(nint bits, int stride, int width, int height);

	void RequestKeyframe();
}

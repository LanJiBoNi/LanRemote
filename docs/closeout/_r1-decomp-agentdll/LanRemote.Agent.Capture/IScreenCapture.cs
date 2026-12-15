using System;

namespace LanRemote.Agent.Capture;

public interface IScreenCapture : IDisposable
{
	int Width { get; }

	int Height { get; }

	int Stride { get; }

	nint Bits { get; }

	ReadOnlySpan<byte> Capture();
}

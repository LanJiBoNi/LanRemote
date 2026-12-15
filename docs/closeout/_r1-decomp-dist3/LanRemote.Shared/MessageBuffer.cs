using System;

namespace LanRemote.Shared;

public sealed class MessageBuffer
{
	public byte[] Data = new byte[16384];

	public int Length;

	public MessageType Type;

	public ReadOnlySpan<byte> Span => Data.AsSpan(0, Length);

	public void EnsureCapacity(int size)
	{
		if (Data.Length < size)
		{
			Data = new byte[Math.Max(size, Data.Length * 2)];
		}
	}
}

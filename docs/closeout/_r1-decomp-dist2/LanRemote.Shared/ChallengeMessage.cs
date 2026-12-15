using System;

namespace LanRemote.Shared;

public sealed class ChallengeMessage
{
	public byte[] Nonce { get; init; } = new byte[16];


	public byte[] Salt { get; init; } = new byte[16];


	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(40);
		spanWriter.Bytes(Nonce);
		spanWriter.Bytes(Salt);
		return spanWriter.ToArray();
	}

	public static ChallengeMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		return new ChallengeMessage
		{
			Nonce = spanReader.Bytes(16).ToArray(),
			Salt = spanReader.Bytes(16).ToArray()
		};
	}
}

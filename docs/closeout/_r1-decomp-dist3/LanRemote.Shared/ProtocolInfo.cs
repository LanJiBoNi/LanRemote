namespace LanRemote.Shared;

public static class ProtocolInfo
{
	public const ushort Version = 1;

	public const int MaxMessage = 67108864;

	public const int HeaderSize = 5;

	public const int ChallengeSize = 16;

	public const int ResponseSize = 32;

	public const int KdfIterations = 20000;
}

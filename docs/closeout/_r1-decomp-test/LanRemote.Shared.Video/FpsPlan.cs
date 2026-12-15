namespace LanRemote.Shared.Video;

public static class FpsPlan
{
	public static int ResolveWarmRollback(int requestedFps, int oldFps, bool recoveredOnOldParams, bool warmSucceeded)
	{
		if (warmSucceeded && !recoveredOnOldParams)
		{
			return requestedFps;
		}
		return oldFps;
	}
}

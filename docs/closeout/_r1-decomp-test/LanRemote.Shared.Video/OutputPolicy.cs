namespace LanRemote.Shared.Video;

public static class OutputPolicy
{
	public const int ModeClientScreen = 0;

	public const int ModeNative = 1;

	public const int ModeCustom = 2;

	public static bool NeedsSuperScreen(int mode, int reqW, int reqH, int nativeW, int nativeH)
	{
		if (mode == 1)
		{
			return false;
		}
		if (reqW <= 0 || reqH <= 0 || nativeW <= 0 || nativeH <= 0)
		{
			return false;
		}
		if (reqW == nativeW)
		{
			return reqH != nativeH;
		}
		return true;
	}

	public static bool RestorePhysical(int mode)
	{
		return mode == 1;
	}
}

namespace LanRemote.Shared.Video;

public static class BacklogRecovery
{
	public static bool ShouldRecoverOnForeground(long lastFlushTicks, long nowTicks, long minIntervalMs, bool connected, bool inputReleased)
	{
		if (!connected)
		{
			return false;
		}
		if (inputReleased)
		{
			return false;
		}
		long num = ((minIntervalMs < 0) ? 0 : minIntervalMs);
		if (lastFlushTicks <= 0)
		{
			return true;
		}
		return nowTicks - lastFlushTicks >= num;
	}
}

namespace LanRemote.Shared.Video;

public static class LatencyDisplay
{
	public static LatencyDecision Decide(int videoLatencyMs, int frameAgeMs, bool? clockAligned, int staleThresholdMs = 400, int rangeMaxMs = 10000)
	{
		if (clockAligned == false)
		{
			return new LatencyDecision(null, LatencyState.Unknown);
		}
		if (videoLatencyMs < 0 || videoLatencyMs > rangeMaxMs)
		{
			return new LatencyDecision(null, LatencyState.Unknown);
		}
		if (frameAgeMs > staleThresholdMs)
		{
			return new LatencyDecision(videoLatencyMs, LatencyState.Stale);
		}
		return new LatencyDecision(videoLatencyMs, LatencyState.Live);
	}
}

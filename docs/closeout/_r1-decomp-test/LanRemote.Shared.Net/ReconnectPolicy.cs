using System;

namespace LanRemote.Shared.Net;

public static class ReconnectPolicy
{
	public const int MaxAttempts = 8;

	public static int DelayMs(int attempt)
	{
		if (attempt <= 1)
		{
			return 1000;
		}
		return Math.Min(1000 << Math.Min(attempt - 1, 3), 8000);
	}

	public static string ProgressText(int attempt, int max = 8)
	{
		return $"重连中 {Math.Clamp(attempt, 1, max)}/{max}";
	}

	public static bool ShouldRetry(int failedAttempts)
	{
		return failedAttempts < 8;
	}
}

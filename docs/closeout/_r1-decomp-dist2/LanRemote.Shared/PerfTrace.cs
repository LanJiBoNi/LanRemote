using System;
using System.Diagnostics;

namespace LanRemote.Shared;

public static class PerfTrace
{
	private static readonly bool EnabledOnce = string.Equals(Environment.GetEnvironmentVariable("LR_PERF_TRACE"), "1", StringComparison.Ordinal);

	public static bool Enabled => EnabledOnce;

	public static long Us(long tickDelta)
	{
		return (long)((double)tickDelta * 1000000.0 / (double)Stopwatch.Frequency);
	}
}

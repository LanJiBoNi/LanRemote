using System;
using System.IO;

namespace LanRemote.Shared;

public static class BuildStamp
{
	public static long TicksUtc { get; } = TicksOf(Environment.ProcessPath);


	public static long TicksOf(string? path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return 0L;
		}
		try
		{
			return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;
		}
		catch
		{
			return 0L;
		}
	}
}

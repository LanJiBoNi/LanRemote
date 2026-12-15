using System;
using System.IO;

namespace LanRemote.Shared;

public static class FfmpegLocator
{
	private static string? _cached;

	public static string? Locate(string? explicitPath)
	{
		if (!string.IsNullOrWhiteSpace(explicitPath))
		{
			if (!File.Exists(explicitPath))
			{
				return null;
			}
			return explicitPath;
		}
		if (_cached != null && File.Exists(_cached))
		{
			return _cached;
		}
		string environmentVariable = Environment.GetEnvironmentVariable("LANREMOTE_FFMPEG");
		if (!string.IsNullOrWhiteSpace(environmentVariable) && File.Exists(environmentVariable))
		{
			_cached = environmentVariable;
			return environmentVariable;
		}
		string[] array = new string[2]
		{
			AppContext.BaseDirectory,
			Path.Combine(AppContext.BaseDirectory, "ffmpeg")
		};
		foreach (string path in array)
		{
			try
			{
				string text = Path.Combine(path, "ffmpeg.exe");
				if (File.Exists(text))
				{
					_cached = text;
					return text;
				}
			}
			catch
			{
			}
		}
		array = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
		foreach (string text2 in array)
		{
			try
			{
				string text3 = Path.Combine(text2.Trim('"'), "ffmpeg.exe");
				if (File.Exists(text3))
				{
					_cached = text3;
					return text3;
				}
			}
			catch
			{
			}
		}
		return null;
	}
}

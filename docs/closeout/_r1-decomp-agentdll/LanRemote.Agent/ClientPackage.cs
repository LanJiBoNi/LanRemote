using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LanRemote.Agent;

public static class ClientPackage
{
	private const long MinSize = 1000000L;

	private static readonly object Gate = new object();

	private static string? _cached;

	private static long _cachedAt;

	public static string? Find(AgentOptions options)
	{
		lock (Gate)
		{
			long tickCount = Environment.TickCount64;
			if (_cached != null && tickCount - _cachedAt < 30000)
			{
				return _cached;
			}
			_cachedAt = tickCount;
			_cached = Scan(options);
			return _cached;
		}
	}

	public static long SizeOf(string? path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return 0L;
		}
		try
		{
			FileInfo fileInfo = new FileInfo(path);
			return fileInfo.Exists ? fileInfo.Length : 0;
		}
		catch
		{
			return 0L;
		}
	}

	private static string? Scan(AgentOptions options)
	{
		string fullPath = Path.GetFullPath(Environment.ProcessPath ?? string.Empty);
		List<string> list = new List<string>
		{
			Path.Combine(AppContext.BaseDirectory, "LanRemote.Client.exe"),
			Path.Combine(AppContext.BaseDirectory, "LanRemote.exe")
		};
		try
		{
			string fullPath2 = Path.GetFullPath(options.ResolveReceiveDir());
			if (Directory.Exists(fullPath2))
			{
				list.AddRange(Directory.EnumerateFiles(fullPath2, "LanRemote.Client*.exe").OrderByDescending(File.GetLastWriteTimeUtc));
			}
		}
		catch
		{
		}
		string fileName = Path.GetFileName(fullPath);
		if (fileName.Equals("LanRemote.exe", StringComparison.OrdinalIgnoreCase) || fileName.Equals("LanRemote.Client.exe", StringComparison.OrdinalIgnoreCase))
		{
			list.Insert(0, fullPath);
		}
		foreach (string item in list)
		{
			if (LooksUsable(item))
			{
				return Path.GetFullPath(item);
			}
		}
		return null;
	}

	private static bool LooksUsable(string path)
	{
		try
		{
			FileInfo fileInfo = new FileInfo(path);
			return fileInfo.Exists && fileInfo.Length >= 1000000;
		}
		catch
		{
			return false;
		}
	}
}

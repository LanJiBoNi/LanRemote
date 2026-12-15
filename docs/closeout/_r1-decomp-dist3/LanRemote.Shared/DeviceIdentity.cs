using System;
using System.IO;

namespace LanRemote.Shared;

public static class DeviceIdentity
{
	private static Guid? _cached;

	public static string FilePath
	{
		get
		{
			string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote");
			Directory.CreateDirectory(text);
			return Path.Combine(text, "device.id");
		}
	}

	public static Guid Get()
	{
		if (_cached.HasValue)
		{
			return _cached.Value;
		}
		try
		{
			string filePath = FilePath;
			if (File.Exists(filePath) && Guid.TryParse(File.ReadAllText(filePath).Trim(), out var result))
			{
				_cached = result;
				return result;
			}
			Guid guid = Guid.NewGuid();
			File.WriteAllText(filePath, guid.ToString());
			_cached = guid;
			return guid;
		}
		catch
		{
			_cached = Guid.NewGuid();
			return _cached.Value;
		}
	}
}

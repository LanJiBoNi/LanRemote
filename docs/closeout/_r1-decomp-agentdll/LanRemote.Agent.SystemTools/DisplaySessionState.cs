using System;
using System.IO;
using System.Text.Json;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.SystemTools;

public static class DisplaySessionState
{
	public sealed class Preference
	{
		public int Width { get; set; }

		public int Height { get; set; }

		public int Follow { get; set; }

		public int NativeWidth { get; set; }

		public int NativeHeight { get; set; }

		public int NativeHz { get; set; }

		public string DeviceName { get; set; } = string.Empty;


		public string SavedAt { get; set; } = string.Empty;


		public bool IsValid
		{
			get
			{
				if (Width > 0)
				{
					return Height > 0;
				}
				return false;
			}
		}
	}

	private static readonly object Gate = new object();

	private static int _controllers;

	private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
	{
		WriteIndented = true
	};

	public static int Count
	{
		get
		{
			lock (Gate)
			{
				return _controllers;
			}
		}
	}

	public static bool IsLastController => Count <= 1;

	private static string StatePath
	{
		get
		{
			try
			{
				string text = Path.Combine(AppContext.BaseDirectory, "state");
				Directory.CreateDirectory(text);
				return Path.Combine(text, "display-preference.json");
			}
			catch
			{
				return Path.Combine(AppContext.BaseDirectory, "display-preference.json");
			}
		}
	}

	public static int Acquire()
	{
		lock (Gate)
		{
			_controllers++;
			Log.Info($"[租约] 控制端接入，当前控制端数={_controllers}");
			return _controllers;
		}
	}

	public static int Release()
	{
		lock (Gate)
		{
			if (_controllers > 0)
			{
				_controllers--;
			}
			Log.Info($"[租约] 控制端断开，剩余控制端数={_controllers}{((_controllers == 0) ? "（允许还原显示模式）" : "（保持虚拟屏）")}");
			return _controllers;
		}
	}

	public static void SavePreference(int width, int height, int follow, NativeSnapshot? native)
	{
		try
		{
			Preference value = new Preference
			{
				Width = width,
				Height = height,
				Follow = follow,
				NativeWidth = (native?.NativeW ?? 0),
				NativeHeight = (native?.NativeH ?? 0),
				NativeHz = (native?.NativeRefreshHz ?? 0),
				DeviceName = (native?.DeviceName ?? string.Empty),
				SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
			};
			File.WriteAllText(StatePath, JsonSerializer.Serialize(value, JsonOpts));
			Log.Info($"[偏好] 已记录显示偏好 {width}×{height}（follow={follow}，原生 {(((object)native == null) ? "unknown" : $"{native.NativeW}×{native.NativeH}")}）");
		}
		catch (Exception ex)
		{
			Log.Warn("[偏好] 写入失败：" + ex.Message);
		}
	}

	public static Preference? LoadPreference()
	{
		try
		{
			if (!File.Exists(StatePath))
			{
				return null;
			}
			Preference preference = JsonSerializer.Deserialize<Preference>(File.ReadAllText(StatePath), JsonOpts);
			return (preference != null && preference.IsValid) ? preference : null;
		}
		catch (Exception ex)
		{
			Log.Warn("[偏好] 读取失败：" + ex.Message);
			return null;
		}
	}

	public static void ClearPreference()
	{
		try
		{
			if (File.Exists(StatePath))
			{
				File.Delete(StatePath);
			}
			Log.Info("[偏好] 已清除显示偏好（回到跟随被控端/原生）");
		}
		catch (Exception ex)
		{
			Log.Warn("[偏好] 清除失败：" + ex.Message);
		}
	}
}

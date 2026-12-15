using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.SystemTools;

public static class VddModeSource
{
	public const string DefaultConfigPath = "C:\\VirtualDisplayDriver\\vdd_settings.xml";

	public const string DefaultInstanceId = "ROOT\\DISPLAY\\0005";

	private static readonly object Gate = new object();

	private static string ConfigPath
	{
		get
		{
			string environmentVariable = Environment.GetEnvironmentVariable("LR_VDD_CONFIG");
			if (!string.IsNullOrWhiteSpace(environmentVariable))
			{
				return environmentVariable;
			}
			return "C:\\VirtualDisplayDriver\\vdd_settings.xml";
		}
	}

	private static string InstanceId
	{
		get
		{
			string environmentVariable = Environment.GetEnvironmentVariable("LR_VDD_INSTANCE");
			if (!string.IsNullOrWhiteSpace(environmentVariable))
			{
				return environmentVariable;
			}
			return "ROOT\\DISPLAY\\0005";
		}
	}

	public static List<(int W, int H, int Hz)> Parse(string path, out string detail)
	{
		try
		{
			if (!File.Exists(path))
			{
				detail = "配置文件不存在：" + path;
				return new List<(int, int, int)>();
			}
			string detail2;
			List<(int W, int H, int Hz)> result = VddConfigXml.Parse(File.ReadAllText(path), out detail2);
			detail = path + " " + detail2;
			return result;
		}
		catch (Exception ex)
		{
			detail = "读取 " + path + " 失败：" + ex.Message;
			return new List<(int, int, int)>();
		}
	}

	public static bool Contains(int width, int height, out string detail)
	{
		foreach (var item in Parse(ConfigPath, out detail))
		{
			if (item.W == width && item.H == height)
			{
				return true;
			}
		}
		detail += $"；未找到 {width}×{height}";
		return false;
	}

	public static bool Ensure(int width, int height, int hz, out bool added, out bool reloadOk, out string detail)
	{
		lock (Gate)
		{
			added = false;
			reloadOk = false;
			width &= -2;
			height &= -2;
			if (width <= 0 || height <= 0)
			{
				detail = "非法尺寸";
				return false;
			}
			string configPath = ConfigPath;
			string detail2;
			List<(int, int, int)> list = Parse(configPath, out detail2);
			if (!File.Exists(configPath))
			{
				detail = ((detail2.Length > 0) ? detail2 : ("配置文件不存在：" + configPath));
				return false;
			}
			bool flag = false;
			foreach (var item in list)
			{
				if (item.Item1 == width && item.Item2 == height)
				{
					flag = true;
					break;
				}
			}
			if (flag)
			{
				detail = $"模式已存在：{width}×{height}（{detail2}）";
				return true;
			}
			if (!TryAddMode(configPath, width, height, (hz <= 0) ? 60 : hz, out string detail3))
			{
				detail = detail3;
				return false;
			}
			added = true;
			detail = detail3;
			reloadOk = ReloadDriver(out string detail4);
			detail = detail + "；" + detail4;
			return true;
		}
	}

	private static bool TryAddMode(string path, int width, int height, int hz, out string detail)
	{
		try
		{
			bool added;
			string detail2;
			string text = VddConfigXml.EnsureMode(File.ReadAllText(path), width, height, hz, out added, out detail2);
			if (text == null)
			{
				detail = "改写 " + path + " 失败：" + detail2;
				Log.Warn("[VDD] " + detail);
				return false;
			}
			if (!added)
			{
				detail = detail2;
				return true;
			}
			string text2 = $"{path}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
			try
			{
				File.Copy(path, text2, overwrite: false);
			}
			catch
			{
			}
			string text3 = path + ".tmp";
			File.WriteAllText(text3, text);
			File.Copy(text3, path, overwrite: true);
			try
			{
				File.Delete(text3);
			}
			catch
			{
			}
			detail = $"{detail2}（{path}，备份 {Path.GetFileName(text2)}）";
			Log.Info("[VDD] " + detail);
			return true;
		}
		catch (Exception ex)
		{
			detail = $"改写 {path} 失败：{ex.Message}（多为文件只读/无权限）";
			Log.Warn("[VDD] " + detail);
			return false;
		}
	}

	public static bool ReloadDriver(out string detail)
	{
		StringBuilder stringBuilder = new StringBuilder();
		(int Code, string Output) tuple = Run("pnputil.exe", "/restart-device \"" + InstanceId + "\"");
		int item = tuple.Code;
		string item2 = tuple.Output;
		StringBuilder stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder3 = stringBuilder2;
		StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(23, 2, stringBuilder2);
		handler.AppendLiteral("restart-device → exit=");
		handler.AppendFormatted(item);
		handler.AppendLiteral(" ");
		handler.AppendFormatted(Trim(item2));
		stringBuilder3.Append(ref handler);
		bool flag = item == 0;
		if (!flag)
		{
			(int Code, string Output) tuple2 = Run("pnputil.exe", "/disable-device \"" + InstanceId + "\" /force");
			int item3 = tuple2.Code;
			string item4 = tuple2.Output;
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder4 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(24, 2, stringBuilder2);
			handler.AppendLiteral("；disable-device → exit=");
			handler.AppendFormatted(item3);
			handler.AppendLiteral(" ");
			handler.AppendFormatted(Trim(item4));
			stringBuilder4.Append(ref handler);
			(int Code, string Output) tuple3 = Run("pnputil.exe", "/enable-device \"" + InstanceId + "\"");
			int item5 = tuple3.Code;
			string item6 = tuple3.Output;
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder5 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(23, 2, stringBuilder2);
			handler.AppendLiteral("；enable-device → exit=");
			handler.AppendFormatted(item5);
			handler.AppendLiteral(" ");
			handler.AppendFormatted(Trim(item6));
			stringBuilder5.Append(ref handler);
			flag = item3 == 0 && item5 == 0;
		}
		if (!flag)
		{
			detail = $"驱动没重启成功（需要管理员权限，或实例号 {InstanceId} 不对）：{stringBuilder}";
			Log.Warn("[VDD] " + detail);
			return false;
		}
		Thread.Sleep(1200);
		detail = $"驱动已重启（{stringBuilder}）";
		Log.Info("[VDD] " + detail);
		return true;
	}

	private static (int Code, string Output) Run(string exe, string args)
	{
		try
		{
			Process process = Process.Start(new ProcessStartInfo(exe, args)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			});
			if (process == null)
			{
				return (Code: -1, Output: "启动失败");
			}
			string item = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
			if (!process.WaitForExit(15000))
			{
				try
				{
					process.Kill();
				}
				catch
				{
				}
				return (Code: -2, Output: "超时");
			}
			return (Code: process.ExitCode, Output: item);
		}
		catch (Exception ex)
		{
			return (Code: -3, Output: ex.Message);
		}
	}

	private static string Trim(string s)
	{
		s = s.Replace("\r", " ").Replace("\n", " ").Trim();
		if (s.Length <= 160)
		{
			return s;
		}
		return s.Substring(0, 160);
	}
}

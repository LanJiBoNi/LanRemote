using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using LanRemote.Shared;

namespace LanRemote.Agent.Capture;

public static class DxgiOutputs
{
	private const int MaxProbe = 4;

	private static readonly object Gate = new object();

	private static readonly Dictionary<(int W, int H), List<int>> BySize = new Dictionary<(int, int), List<int>>();

	private static bool _probed;

	private static string? _probedFor;

	public static void Reset()
	{
		lock (Gate)
		{
			_probed = false;
			_probedFor = null;
			BySize.Clear();
		}
	}

	public static int Resolve(string ffmpegPath, MonitorInfo monitor)
	{
		if (string.IsNullOrEmpty(ffmpegPath) || monitor == null)
		{
			return -1;
		}
		lock (Gate)
		{
			if (!_probed || !string.Equals(_probedFor, ffmpegPath, StringComparison.OrdinalIgnoreCase))
			{
				Probe(ffmpegPath);
				_probed = true;
				_probedFor = ffmpegPath;
			}
			(int, int) key = (monitor.Width & -2, monitor.Height & -2);
			if (BySize.TryGetValue(key, out List<int> value) && value.Count == 1)
			{
				return value[0];
			}
			if (monitor.Primary && BySize.Count > 0)
			{
				return 0;
			}
			return -1;
		}
	}

	private static void Probe(string ffmpegPath)
	{
		BySize.Clear();
		for (int i = 0; i < 4; i++)
		{
			var (num, num2) = ProbeOne(ffmpegPath, i);
			if (num > 0 && num2 > 0)
			{
				(int, int) key = (num & -2, num2 & -2);
				if (!BySize.TryGetValue(key, out List<int> value))
				{
					value = new List<int>();
					BySize[key] = value;
				}
				value.Add(i);
			}
		}
		foreach (KeyValuePair<(int, int), List<int>> item in BySize)
		{
			Log.Info($"DXGI 输出探测：{item.Key.Item1}x{item.Key.Item2} → 序号 {string.Join(",", item.Value)}");
		}
	}

	private static (int W, int H) ProbeOne(string ffmpegPath, int index)
	{
		try
		{
			using Process process = Process.Start(new ProcessStartInfo(ffmpegPath, $"-hide_banner -loglevel info -f lavfi -i ddagrab=output_idx={index} -frames:v 1 -f null -")
			{
				RedirectStandardError = true,
				RedirectStandardOutput = true,
				UseShellExecute = false,
				CreateNoWindow = true
			});
			if (process == null)
			{
				return (W: 0, H: 0);
			}
			string input = process.StandardError.ReadToEnd();
			if (!process.WaitForExit(4000))
			{
				try
				{
					process.Kill(entireProcessTree: true);
				}
				catch
				{
				}
			}
			Match match = Regex.Match(input, "ddagrab.*?(\\d{3,5})x(\\d{3,5})");
			if (!match.Success)
			{
				match = Regex.Match(input, "Video:.*?(\\d{3,5})x(\\d{3,5})");
			}
			if (!match.Success)
			{
				return (W: 0, H: 0);
			}
			return (W: int.Parse(match.Groups[1].Value), H: int.Parse(match.Groups[2].Value));
		}
		catch
		{
			return (W: 0, H: 0);
		}
	}
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LanRemote.Shared;

namespace LanRemote.Agent.Encoding;

public static class Ffmpeg
{
	private static HashSet<string>? _cachedEncoders;

	private static bool? _cudaDerive;

	private static string _cudaDerivePath = string.Empty;

	private static readonly object CudaGate = new object();

	public static string? Locate(string? explicitPath)
	{
		if (!string.IsNullOrWhiteSpace(explicitPath))
		{
			return FfmpegLocator.Locate(explicitPath);
		}
		return FfmpegLocator.Locate(null);
	}

	public static HashSet<string> GetEncoders(string ffmpegPath)
	{
		if (_cachedEncoders != null)
		{
			return _cachedEncoders;
		}
		HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		try
		{
			using Process process = Process.Start(new ProcessStartInfo(ffmpegPath, "-hide_banner -encoders")
			{
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true
			});
			if (process != null)
			{
				string text = process.StandardOutput.ReadToEnd();
				process.WaitForExit(5000);
				string[] array = text.Split('\n');
				for (int i = 0; i < array.Length; i++)
				{
					string text2 = array[i].Trim();
					int num = text2.IndexOf(' ');
					if (num > 0 && num + 1 < text2.Length)
					{
						string text3 = text2;
						int num2 = num + 1;
						string text4 = text3.Substring(num2, text3.Length - num2).TrimStart();
						int num3 = text4.IndexOf(' ');
						string text5 = ((num3 > 0) ? text4.Substring(0, num3) : text4);
						if (text5.Length > 1 && text5.All((char c) => char.IsLetterOrDigit(c) || c == '_'))
						{
							hashSet.Add(text5);
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("探测 ffmpeg 编码器失败：" + ex.Message);
		}
		_cachedEncoders = hashSet;
		return hashSet;
	}

	public static bool CanDeriveCudaFromD3d11()
	{
		lock (CudaGate)
		{
			if (_cudaDerive.HasValue)
			{
				return _cudaDerive.Value;
			}
		}
		string text = FfmpegLocator.Locate(null);
		if (string.IsNullOrWhiteSpace(text))
		{
			lock (CudaGate)
			{
				_cudaDerive = false;
				_cudaDerivePath = "无 ffmpeg";
			}
			return false;
		}
		bool flag = false;
		string text2 = string.Empty;
		try
		{
			using Process process = Process.Start(new ProcessStartInfo(text, "-hide_banner -loglevel error -f lavfi -i ddagrab=framerate=1:output_idx=0:draw_mouse=0 -vf hwmap=derive_device=cuda -frames:v 1 -f null -")
			{
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true
			});
			if (process != null)
			{
				string text3 = process.StandardError.ReadToEnd();
				process.WaitForExit(4000);
				flag = process.HasExited && process.ExitCode == 0;
				if (!flag)
				{
					text2 = text3.Split('\n').FirstOrDefault((string l) => l.Contains("hwmap") || l.Contains("cuda")) ?? text3.Trim();
				}
			}
		}
		catch (Exception ex)
		{
			text2 = ex.Message;
		}
		lock (CudaGate)
		{
			_cudaDerive = flag;
			_cudaDerivePath = (flag ? text : ("不可用（" + text2 + "）"));
		}
		Log.Info(flag ? "[缩放] 探测：d3d11→cuda 派生可用，GPU 内缩放（scale_cuda）这条路会优先尝试" : ("[缩放] 探测：d3d11→cuda 派生不可用 → GPU 内缩放不可用，改走 CPU 回读并封顶帧率。原因：" + text2));
		return flag;
	}
}

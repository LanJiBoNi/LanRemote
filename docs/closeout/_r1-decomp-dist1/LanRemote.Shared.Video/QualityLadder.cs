using System;

namespace LanRemote.Shared.Video;

public static class QualityLadder
{
	public static readonly int[] Fps = new int[10] { 30, 40, 45, 50, 60, 90, 120, 144, 165, 240 };

	public const int DefaultFps = 60;

	public static int NextLower(int current)
	{
		for (int num = Fps.Length - 1; num >= 0; num--)
		{
			if (Fps[num] < current)
			{
				return Fps[num];
			}
		}
		return current;
	}

	public static int NextHigher(int current)
	{
		int[] fps = Fps;
		foreach (int num in fps)
		{
			if (num > current)
			{
				return num;
			}
		}
		return current;
	}

	public static int Clamp(int fps)
	{
		if (fps >= Fps[^1])
		{
			return Fps[^1];
		}
		int result = Fps[0];
		int[] fps2 = Fps;
		foreach (int num in fps2)
		{
			if (num > fps)
			{
				break;
			}
			result = num;
		}
		return result;
	}

	public static bool IsValid(int fps)
	{
		return Array.IndexOf(Fps, fps) >= 0;
	}
}

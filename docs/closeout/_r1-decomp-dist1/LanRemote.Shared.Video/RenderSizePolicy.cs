using System;

namespace LanRemote.Shared.Video;

public static class RenderSizePolicy
{
	public const int DefaultMaxRenderWidth = 2560;

	public const int MaxEncodeWidth = 3840;

	public static (int EncW, int EncH, int RenW, int RenH) Resolve(int nativeW, int nativeH, OutputSizeMode mode, int scalePercent, int clientScreenW, int clientScreenH, int maxRenderWidth = 2560)
	{
		if (nativeW <= 0 || nativeH <= 0)
		{
			return (EncW: 0, EncH: 0, RenW: 0, RenH: 0);
		}
		int num;
		int num2;
		switch (mode)
		{
		case OutputSizeMode.ClientScreen:
		{
			double num3 = Math.Min((double)clientScreenW / (double)Math.Max(1, nativeW), (double)clientScreenH / (double)Math.Max(1, nativeH));
			if (num3 <= 0.0)
			{
				num3 = 1.0;
			}
			num = Even(Math.Max(320, (int)Math.Round((double)nativeW * num3)));
			num2 = Even(Math.Max(180, (int)Math.Round((double)nativeH * num3)));
			break;
		}
		default:
			num = Math.Max(320, nativeW);
			num2 = Math.Max(180, nativeH);
			break;
		}
		int num4 = Math.Clamp(scalePercent, 25, 200);
		int num5 = Even(Math.Max(160, (int)Math.Round((double)(num * num4) / 100.0)));
		int num6 = Even(Math.Max(90, (int)Math.Round((double)(num2 * num4) / 100.0)));
		if (num5 > 3840)
		{
			num6 = Even((int)Math.Round((double)num6 * (3840.0 / (double)num5)));
			num5 = Even(3840);
		}
		int num7 = num5;
		int num8 = num6;
		int num9 = ((maxRenderWidth >= 640) ? maxRenderWidth : 2560);
		if (num7 > num9)
		{
			num8 = Even((int)Math.Round((double)num8 * ((double)num9 / (double)num7)));
			num7 = Even(num9);
		}
		return (EncW: num5, EncH: num6, RenW: Math.Max(160, num7), RenH: Math.Max(90, num8));
	}

	private static int Even(int value)
	{
		return value & -2;
	}
}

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
		int num = Even(Math.Max(320, nativeW));
		int num2 = Even(Math.Max(180, nativeH));
		int num3 = Math.Clamp(scalePercent, 25, 200);
		int num4 = Even(Math.Max(160, (int)Math.Round((double)(num * num3) / 100.0)));
		int num5 = Even(Math.Max(90, (int)Math.Round((double)(num2 * num3) / 100.0)));
		int num6 = ((maxRenderWidth >= 640) ? maxRenderWidth : 2560);
		if (num4 > num6)
		{
			num5 = Even((int)Math.Round((double)num5 * ((double)num6 / (double)num4)));
			num4 = Even(num6);
		}
		return (EncW: num, EncH: num2, RenW: Math.Max(160, num4), RenH: Math.Max(90, num5));
	}

	public static (int W, int H) FitInto(int w, int h, int areaW, int areaH)
	{
		if (w <= 0 || h <= 0)
		{
			return (W: 0, H: 0);
		}
		if (areaW < 320 || areaH < 200)
		{
			return (W: w, H: h);
		}
		if (w <= areaW && h <= areaH)
		{
			return (W: w, H: h);
		}
		double num = Math.Min((double)areaW / (double)w, (double)areaH / (double)h);
		int item = Even(Math.Max(320, (int)Math.Round((double)w * num)));
		int item2 = Even(Math.Max(180, (int)Math.Round((double)h * num)));
		return (W: item, H: item2);
	}

	private static int Even(int value)
	{
		return value & -2;
	}
}

using System;

namespace LanRemote.Shared.Video;

public static class PixelBudget
{
	public const double Cpu444Mps = 300.0;

	public const double CpuNv12Mps = 600.0;

	public const double Gdi444Mps = 300.0;

	public const double GdiNv12Mps = 600.0;

	public const double GpuScaleMps = 600.0;

	public static double FpsFor(int w, int h, double budgetMps)
	{
		long num = (long)Math.Max(1, w) * (long)Math.Max(1, h);
		return budgetMps * 1000000.0 / (double)num;
	}

	public static int Sustainable(int w, int h, int want, double budgetMps)
	{
		double val = FpsFor(w, h, budgetMps);
		return Math.Clamp((int)Math.Floor(Math.Min(want, val)), 15, Math.Clamp(want, 15, 240));
	}

	public static bool WorthTrueColor(int w, int h, int want, double budget444, double budgetNv12)
	{
		double num = FpsFor(w, h, budget444);
		double val = FpsFor(w, h, budgetNv12);
		if (!((double)want <= num))
		{
			return num >= 0.7 * Math.Min(want, val);
		}
		return true;
	}
}

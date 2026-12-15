using System;

namespace LanRemote.Shared.Video;

public static class ViewportMap
{
	public readonly record struct Layout(double DipW, double DipH, double DrawW, double DrawH, double OffsetX, double OffsetY);

	public static Layout? ComputeLayout(double stageW, double stageH, int renderW, int renderH, double dpiX, double dpiY)
	{
		if (stageW <= 0.0 || stageH <= 0.0 || renderW <= 0 || renderH <= 0 || dpiX <= 0.0 || dpiY <= 0.0)
		{
			return null;
		}
		double num = (double)renderW / dpiX;
		double num2 = (double)renderH / dpiY;
		double num3 = Math.Min(stageW / num, stageH / num2);
		double num4 = num * num3;
		double num5 = num2 * num3;
		double offsetX = (stageW - num4) / 2.0;
		double offsetY = (stageH - num5) / 2.0;
		return new Layout(num, num2, num4, num5, offsetX, offsetY);
	}

	public static (int X, int Y, bool Inside) MapPoint(double stageW, double stageH, int renderW, int renderH, double dpiX, double dpiY, double pointX, double pointY, bool clamp)
	{
		Layout? layout = ComputeLayout(stageW, stageH, renderW, renderH, dpiX, dpiY);
		if (!layout.HasValue)
		{
			return (X: 0, Y: 0, Inside: false);
		}
		Layout value = layout.Value;
		double num = pointX - value.OffsetX;
		double num2 = pointY - value.OffsetY;
		bool flag = num >= 0.0 && num < value.DrawW && num2 >= 0.0 && num2 < value.DrawH;
		double num3 = ((value.DrawW > 0.0) ? (num / value.DrawW) : 0.0);
		double num4 = ((value.DrawH > 0.0) ? (num2 / value.DrawH) : 0.0);
		double num5 = num3 * (double)renderW;
		double num6 = num4 * (double)renderH;
		if (!flag && clamp)
		{
			num5 = Math.Clamp(num5, 0.0, renderW - 1);
			num6 = Math.Clamp(num6, 0.0, renderH - 1);
		}
		int num7 = (int)Math.Round(num5);
		int num8 = (int)Math.Round(num6);
		if (!flag && clamp)
		{
			num7 = Math.Clamp(num7, 0, renderW - 1);
			num8 = Math.Clamp(num8, 0, renderH - 1);
		}
		return (X: num7, Y: num8, Inside: flag);
	}
}

using System;

namespace LanRemote.Shared.Video;

public static class RemoteInputMath
{
	public static (int DrawW, int DrawH, int BarX, int BarY, int BarW, int BarH) Letterbox(int frameW, int frameH, int areaW, int areaH)
	{
		if (frameW <= 0 || frameH <= 0 || areaW <= 0 || areaH <= 0)
		{
			return (DrawW: 0, DrawH: 0, BarX: 0, BarY: 0, BarW: Math.Max(0, areaW), BarH: Math.Max(0, areaH));
		}
		double num = Math.Min((double)areaW / (double)frameW, (double)areaH / (double)frameH);
		int num2 = Math.Max(1, (int)Math.Round((double)frameW * num));
		int num3 = Math.Max(1, (int)Math.Round((double)frameH * num));
		int item = (areaW - num2) / 2;
		int item2 = (areaH - num3) / 2;
		int item3 = Math.Max(0, areaW - num2);
		int item4 = Math.Max(0, areaH - num3);
		return (DrawW: num2, DrawH: num3, BarX: item, BarY: item2, BarW: item3, BarH: item4);
	}

	public static (int Dx, int Dy) ToNativeDelta(double dxStage, double dyStage, double stageW, double stageH, int nativeW, int nativeH)
	{
		if (stageW <= 0.0 || stageH <= 0.0 || nativeW <= 0 || nativeH <= 0)
		{
			return (Dx: 0, Dy: 0);
		}
		double a = dxStage * (double)nativeW / stageW;
		return new ValueTuple<int, int>(item2: (int)Math.Round(dyStage * (double)nativeH / stageH), item1: (int)Math.Round(a));
	}

	public static (int Ax, int Ay) ToScreenPhysical(int nativeDx, int nativeDy, int monitorW, int monitorH, int nativeW, int nativeH, int dpiPercent)
	{
		if (monitorW <= 0 || monitorH <= 0 || nativeW <= 0 || nativeH <= 0)
		{
			return (Ax: 0, Ay: 0);
		}
		double num = ((dpiPercent <= 0) ? 1.0 : ((double)dpiPercent / 100.0));
		double a = (double)nativeDx * (double)monitorW / (double)nativeW / num;
		return new ValueTuple<int, int>(item2: (int)Math.Round((double)nativeDy * (double)monitorH / (double)nativeH / num), item1: (int)Math.Round(a));
	}
}

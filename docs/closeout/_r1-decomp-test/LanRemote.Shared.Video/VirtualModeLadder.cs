using System;
using System.Collections.Generic;
using System.Linq;

namespace LanRemote.Shared.Video;

public static class VirtualModeLadder
{
	public static readonly (int Width, int Height)[] UpscaleTiers = new(int, int)[4]
	{
		(7680, 4320),
		(5120, 2880),
		(3840, 2160),
		(3440, 1440)
	};

	public const int MaxWidth = 7680;

	public static ModePick Pick(int targetW, int targetH, int targetHz, IEnumerable<DisplayModeEntry> available)
	{
		List<DisplayModeEntry> list = new List<DisplayModeEntry>();
		foreach (DisplayModeEntry item in available)
		{
			if (item.Width > 0 && item.Height > 0)
			{
				list.Add(item);
			}
		}
		if (targetW <= 0 || targetH <= 0 || list.Count == 0)
		{
			return new ModePick(targetW, targetH, targetHz, Degraded: true, $"{targetW}×{targetH}", "无可用模式表");
		}
		long targetArea = (long)targetW * (long)targetH;
		DisplayModeEntry? displayModeEntry = null;
		foreach (DisplayModeEntry item2 in list)
		{
			if (item2.Width == targetW && item2.Height == targetH)
			{
				if (targetHz > 0 && item2.Hz == targetHz)
				{
					return new ModePick(item2.Width, item2.Height, item2.Hz, Degraded: false, $"{item2.Width}×{item2.Height}@{item2.Hz}", string.Empty);
				}
				DisplayModeEntry valueOrDefault = displayModeEntry.GetValueOrDefault();
				if (!displayModeEntry.HasValue)
				{
					valueOrDefault = item2;
					displayModeEntry = valueOrDefault;
				}
			}
		}
		if (displayModeEntry.HasValue)
		{
			DisplayModeEntry valueOrDefault2 = displayModeEntry.GetValueOrDefault();
			return new ModePick(valueOrDefault2.Width, valueOrDefault2.Height, valueOrDefault2.Hz, Degraded: false, $"{valueOrDefault2.Width}×{valueOrDefault2.Height}@{valueOrDefault2.Hz}", (targetHz > 0) ? $"请求 {targetHz}Hz 驱动没有，改套 {valueOrDefault2.Hz}Hz" : string.Empty);
		}
		List<string> list2 = new List<string> { $"{targetW}×{targetH}" };
		(int, int)[] upscaleTiers = UpscaleTiers;
		for (int i = 0; i < upscaleTiers.Length; i++)
		{
			var (w, h) = upscaleTiers[i];
			if ((long)w * (long)h <= targetArea)
			{
				list2.Add($"{w}×{h}");
				DisplayModeEntry displayModeEntry2 = list.FirstOrDefault((DisplayModeEntry m) => m.Width == w && m.Height == h);
				if (displayModeEntry2.Width > 0)
				{
					return new ModePick(displayModeEntry2.Width, displayModeEntry2.Height, (displayModeEntry2.Hz == 0) ? targetHz : displayModeEntry2.Hz, Degraded: true, string.Join("→", list2), $"驱动模式表里没有 {targetW}×{targetH}（放大档未支撑），按梯子退到 {w}×{h}");
				}
			}
		}
		List<DisplayModeEntry> list3 = list.Where((DisplayModeEntry m) => (long)m.Width * (long)m.Height <= targetArea).ToList();
		if (list3.Count > 0)
		{
			double wantRatio = (double)targetW / (double)targetH;
			DisplayModeEntry displayModeEntry3 = (from m in list3
				where m.Height == targetH
				orderby (long)m.Width * (long)m.Height descending, m.Hz descending
				select m).FirstOrDefault();
			if (displayModeEntry3.Width > 0)
			{
				list2.Add($"{displayModeEntry3.Width}×{displayModeEntry3.Height}");
				return new ModePick(displayModeEntry3.Width, displayModeEntry3.Height, displayModeEntry3.Hz, Degraded: true, string.Join("→", list2), $"驱动模式表不支持 {targetW}×{targetH}（无该放大档），退到同高度的 {displayModeEntry3.Width}×{displayModeEntry3.Height}");
			}
			DisplayModeEntry displayModeEntry4 = (from m in list3
				where Math.Abs((double)m.Width / (double)m.Height - wantRatio) / wantRatio <= 0.03
				orderby (long)m.Width * (long)m.Height descending, m.Hz descending
				select m).FirstOrDefault();
			DisplayModeEntry displayModeEntry5 = ((displayModeEntry4.Width > 0) ? displayModeEntry4 : (from m in list3
				orderby (long)m.Width * (long)m.Height descending, m.Hz descending
				select m).First());
			list2.Add($"{displayModeEntry5.Width}×{displayModeEntry5.Height}");
			return new ModePick(displayModeEntry5.Width, displayModeEntry5.Height, displayModeEntry5.Hz, Degraded: true, string.Join("→", list2), $"驱动模式表不支持 {targetW}×{targetH}（无该放大档），退到可用的 {displayModeEntry5.Width}×{displayModeEntry5.Height}");
		}
		DisplayModeEntry displayModeEntry6 = list.OrderBy((DisplayModeEntry m) => Math.Abs((long)m.Width * (long)m.Height - targetArea)).First();
		list2.Add($"{displayModeEntry6.Width}×{displayModeEntry6.Height}");
		return new ModePick(displayModeEntry6.Width, displayModeEntry6.Height, displayModeEntry6.Hz, Degraded: true, string.Join("→", list2), $"驱动模式表不支持 {targetW}×{targetH}，按面积最接近退到 {displayModeEntry6.Width}×{displayModeEntry6.Height}");
	}

	public static ModePick PickSameAspect(int targetW, int targetH, int targetHz, IEnumerable<DisplayModeEntry> available)
	{
		List<DisplayModeEntry> list = new List<DisplayModeEntry>();
		foreach (DisplayModeEntry item in available)
		{
			if (item.Width > 0 && item.Height > 0)
			{
				list.Add(item);
			}
		}
		if (targetW <= 0 || targetH <= 0 || list.Count == 0)
		{
			return new ModePick(targetW, targetH, targetHz, Degraded: true, $"{targetW}×{targetH}", "无可用模式表");
		}
		double wantRatio = (double)targetW / (double)targetH;
		long targetArea = (long)targetW * (long)targetH;
		DisplayModeEntry? displayModeEntry = null;
		foreach (DisplayModeEntry item2 in list)
		{
			if (item2.Width == targetW && item2.Height == targetH)
			{
				if (targetHz > 0 && item2.Hz == targetHz)
				{
					return new ModePick(item2.Width, item2.Height, item2.Hz, Degraded: false, $"{item2.Width}×{item2.Height}@{item2.Hz}", string.Empty);
				}
				DisplayModeEntry valueOrDefault = displayModeEntry.GetValueOrDefault();
				if (!displayModeEntry.HasValue)
				{
					valueOrDefault = item2;
					displayModeEntry = valueOrDefault;
				}
			}
		}
		if (displayModeEntry.HasValue)
		{
			DisplayModeEntry valueOrDefault2 = displayModeEntry.GetValueOrDefault();
			return new ModePick(valueOrDefault2.Width, valueOrDefault2.Height, valueOrDefault2.Hz, Degraded: false, $"{valueOrDefault2.Width}×{valueOrDefault2.Height}@{valueOrDefault2.Hz}", (targetHz > 0) ? $"请求 {targetHz}Hz 驱动没有，改套 {valueOrDefault2.Hz}Hz" : string.Empty);
		}
		List<DisplayModeEntry> list2 = (from m in list
			where Math.Abs((double)m.Width / (double)m.Height - wantRatio) / wantRatio <= 0.01
			where (long)m.Width * (long)m.Height <= targetArea
			orderby (long)m.Width * (long)m.Height descending, m.Hz descending
			select m).ToList();
		if (list2.Count > 0)
		{
			DisplayModeEntry displayModeEntry2 = list2[0];
			return new ModePick(displayModeEntry2.Width, displayModeEntry2.Height, displayModeEntry2.Hz, Degraded: true, $"{targetW}×{targetH}→{displayModeEntry2.Width}×{displayModeEntry2.Height}", $"驱动模式表没有 {targetW}×{targetH}，退到同宽高比、面积不大于请求的最大档 {displayModeEntry2.Width}×{displayModeEntry2.Height}");
		}
		DisplayModeEntry displayModeEntry3 = (from m in list
			where (long)m.Width * (long)m.Height <= targetArea
			orderby (long)m.Width * (long)m.Height descending, m.Hz descending
			select m).FirstOrDefault();
		if (displayModeEntry3.Width > 0)
		{
			return new ModePick(displayModeEntry3.Width, displayModeEntry3.Height, displayModeEntry3.Hz, Degraded: true, $"{targetW}×{targetH}→{displayModeEntry3.Width}×{displayModeEntry3.Height}", $"驱动模式表没有 {targetW}×{targetH}，也没有任何同宽高比的档，退到面积最大的 {displayModeEntry3.Width}×{displayModeEntry3.Height}（比例已变，必须如实告知用户）");
		}
		DisplayModeEntry displayModeEntry4 = list.OrderBy((DisplayModeEntry m) => Math.Abs((long)m.Width * (long)m.Height - targetArea)).First();
		return new ModePick(displayModeEntry4.Width, displayModeEntry4.Height, displayModeEntry4.Hz, Degraded: true, $"{targetW}×{targetH}→{displayModeEntry4.Width}×{displayModeEntry4.Height}", $"驱动模式表里所有档都比请求大，只能取面积最接近的 {displayModeEntry4.Width}×{displayModeEntry4.Height}");
	}

	public static bool IsUpscale(int targetW, int targetH, int nativeW, int nativeH)
	{
		if (targetW <= 0 || targetH <= 0 || nativeW <= 0 || nativeH <= 0)
		{
			return false;
		}
		return (long)targetW * (long)targetH > (long)nativeW * (long)nativeH;
	}
}

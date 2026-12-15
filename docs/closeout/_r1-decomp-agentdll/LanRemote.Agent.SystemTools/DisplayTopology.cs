using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using LanRemote.Agent.Capture;
using LanRemote.Shared;

namespace LanRemote.Agent.SystemTools;

public static class DisplayTopology
{
	private struct Luid
	{
		public uint LowPart;

		public int HighPart;
	}

	private struct Rational
	{
		public uint Numerator;

		public uint Denominator;
	}

	private struct SourceInfo
	{
		public Luid AdapterId;

		public uint Id;

		public uint ModeInfoIdx;

		public uint StatusFlags;
	}

	private struct TargetInfo
	{
		public Luid AdapterId;

		public uint Id;

		public uint ModeInfoIdx;

		public uint OutputTechnology;

		public uint Rotation;

		public uint Scaling;

		public Rational RefreshRate;

		public uint ScanLineOrdering;

		public int TargetAvailable;

		public uint StatusFlags;
	}

	private struct PathInfo
	{
		public SourceInfo Source;

		public TargetInfo Target;

		public uint Flags;
	}

	private struct SourceMode
	{
		public uint Width;

		public uint Height;

		public uint PixelFormat;

		public int PositionX;

		public int PositionY;
	}

	private struct SignalRegion
	{
		public uint Cx;

		public uint Cy;
	}

	private struct VideoSignalInfo
	{
		public ulong PixelRate;

		public Rational HSyncFreq;

		public Rational VSyncFreq;

		public SignalRegion ActiveSize;

		public SignalRegion TotalSize;

		public uint AdditionalSignalInfo;

		public uint ScanLineOrdering;
	}

	private struct TargetMode
	{
		public VideoSignalInfo Signal;
	}

	[StructLayout(LayoutKind.Explicit, Size = 64)]
	private struct ModeInfo
	{
		[FieldOffset(0)]
		public uint InfoType;

		[FieldOffset(4)]
		public uint Id;

		[FieldOffset(8)]
		public Luid AdapterId;

		[FieldOffset(16)]
		public SourceMode Source;

		[FieldOffset(16)]
		public TargetMode Target;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct SourceDeviceName
	{
		public uint Type;

		public uint Size;

		public Luid AdapterId;

		public uint Id;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string GdiDeviceName;
	}

	public sealed record SavedDisplay(string DeviceName, int Width, int Height, int RefreshHz, int X, int Y);

	private const uint QDC_ALL_PATHS = 1u;

	private const uint QDC_VIRTUAL_MODE_AWARE = 16u;

	private const uint SDC_TOPOLOGY_EXTEND = 4u;

	private const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 32u;

	private const uint SDC_APPLY = 128u;

	private const uint SDC_SAVE_TO_DATABASE = 512u;

	private const uint SDC_ALLOW_CHANGES = 1024u;

	private const uint SDC_FORCE_MODE_ENUMERATION = 4096u;

	private const uint SDC_VIRTUAL_MODE_AWARE = 32768u;

	private static readonly uint[] FlagSets = new uint[4] { 34464u, 33952u, 32928u, 37024u };

	private const uint PathActive = 1u;

	private const uint ModeSource = 1u;

	private static readonly object Gate = new object();

	private static PathInfo[]? _savedPaths;

	private static ModeInfo[]? _savedModes;

	public static SavedDisplay? Saved { get; private set; }

	[DllImport("user32.dll")]
	private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

	[DllImport("user32.dll")]
	private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] PathInfo[] pathArray, ref uint numModeInfoArrayElements, [Out] ModeInfo[] modeInfoArray, nint currentTopologyId);

	[DllImport("user32.dll")]
	private static extern int SetDisplayConfig(uint numPathArrayElements, [In] PathInfo[] pathArray, uint numModeInfoArrayElements, [In] ModeInfo[] modeInfoArray, uint flags);

	[DllImport("user32.dll")]
	private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName deviceName);

	public static SavedDisplay? SavePhysical(string? exceptDevice = null)
	{
		lock (Gate)
		{
			Saved = null;
			if (!TryQuery(out PathInfo[] paths, out ModeInfo[] modes, out string error))
			{
				Log.Error("保存显示拓扑失败：" + error);
				return null;
			}
			_savedPaths = paths;
			_savedModes = modes;
			string virtualDeviceName = VirtualScreen.VirtualDeviceName;
			foreach (MonitorInfo item in Monitors.Enumerate())
			{
				if ((string.IsNullOrEmpty(exceptDevice) || !string.Equals(item.Name, exceptDevice, StringComparison.OrdinalIgnoreCase)) && (string.IsNullOrEmpty(virtualDeviceName) || !string.Equals(item.Name, virtualDeviceName, StringComparison.OrdinalIgnoreCase)) && !LooksVirtual(item.Name))
				{
					Saved = new SavedDisplay(item.Name, item.Width, item.Height, 0, item.X, item.Y);
					Log.Info($"已保存显示拓扑：{paths.Length} 条 path / {modes.Length} 条 mode，物理屏 {item.Name} {item.Width}×{item.Height}@({item.X},{item.Y})");
					return Saved;
				}
			}
			Log.Info($"已保存显示拓扑：{paths.Length} 条 path / {modes.Length} 条 mode（未找到物理屏）");
			return Saved;
		}
	}

	public static bool SwitchToSingle(string gdiName, int width, int height, int refreshHz, out string detail)
	{
		lock (Gate)
		{
			detail = string.Empty;
			if (!TryQuery(out PathInfo[] paths, out ModeInfo[] modes, out string error))
			{
				detail = error;
				return false;
			}
			int num = -1;
			int num2 = -1;
			for (int i = 0; i < paths.Length; i++)
			{
				if ((paths[i].Flags & (true ? 1u : 0u)) != 0)
				{
					if (string.Equals(GetGdiName(paths[i]), gdiName, StringComparison.OrdinalIgnoreCase))
					{
						num = i;
					}
					else if (num2 < 0)
					{
						num2 = i;
					}
				}
			}
			if (num < 0)
			{
				detail = $"拓扑里没有活动的 {gdiName}（活动输出：{DescribeActive(paths)}）";
				return false;
			}
			if (num2 < 0)
			{
				detail = "已是单目标拓扑（" + gdiName + "），跳过 CCD 提交";
				Log.Ok("显示拓扑：" + detail);
				return true;
			}
			PathInfo pathInfo = paths[num];
			ModeInfo[] array = (ModeInfo[])modes.Clone();
			int num3 = 0;
			for (int j = 0; j < array.Length; j++)
			{
				if (array[j].InfoType == 1 && array[j].AdapterId.LowPart == pathInfo.Source.AdapterId.LowPart && array[j].AdapterId.HighPart == pathInfo.Source.AdapterId.HighPart && array[j].Id == pathInfo.Source.Id)
				{
					array[j].Source.PositionX = 0;
					array[j].Source.PositionY = 0;
					num3++;
				}
			}
			if (num3 == 0)
			{
				Log.Warn("虚拟屏 " + gdiName + " 没有对应的源模式条目，位置可能不在原点");
			}
			PathInfo[] array2 = (PathInfo[])paths.Clone();
			for (int k = 0; k < array2.Length; k++)
			{
				if (k != num)
				{
					array2[k].Flags &= 4294967294u;
				}
			}
			List<PathInfo> list = new List<PathInfo> { pathInfo };
			if (num2 >= 0)
			{
				PathInfo item = paths[num2];
				item.Flags &= 4294967294u;
				list.Add(item);
			}
			(string, PathInfo[])[] array3 = new(string, PathInfo[])[3]
			{
				("整表", array2),
				("单条", new PathInfo[1] { pathInfo }),
				("两条", list.ToArray())
			};
			for (int l = 0; l < array3.Length; l++)
			{
				(string, PathInfo[]) tuple = array3[l];
				string item2 = tuple.Item1;
				PathInfo[] item3 = tuple.Item2;
				uint[] flagSets = FlagSets;
				foreach (uint num4 in flagSets)
				{
					int num5 = SetDisplayConfig((uint)item3.Length, item3, (uint)array.Length, array, num4);
					if (num5 == 0)
					{
						detail = $"{item2}形态提交成功（flags 0x{num4:X}，{width}×{height}@{refreshHz} 为目标，源模式补正 {num3} 条）";
						Log.Ok("显示拓扑已切换：只留 " + gdiName + "，" + detail);
						return true;
					}
					Log.Warn($"SetDisplayConfig {item2}形态失败 rc={num5}（flags 0x{num4:X}）");
				}
			}
			RestorePhysical(out string _);
			detail = "三种提交形态都被系统拒绝，已回灌原拓扑";
			return false;
		}
	}

	public static bool RestorePhysical(out string detail)
	{
		lock (Gate)
		{
			detail = string.Empty;
			if (_savedPaths == null || _savedModes == null)
			{
				detail = "没有保存过拓扑，跳过恢复";
				return false;
			}
			uint[] flagSets = FlagSets;
			foreach (uint num in flagSets)
			{
				int num2 = SetDisplayConfig((uint)_savedPaths.Length, _savedPaths, (uint)_savedModes.Length, _savedModes, num);
				if (num2 == 0)
				{
					detail = "已恢复原拓扑（活动输出：" + DescribeActive(_savedPaths) + "）";
					Log.Ok(detail);
					return true;
				}
				Log.Warn($"恢复原拓扑失败 rc={num2}（flags 0x{num:X}）");
			}
			if (ExtendAll())
			{
				detail = "原拓扑恢复被拒，已改用扩展模式把屏都挂回来";
				Log.Warn(detail);
				return true;
			}
			detail = "恢复原拓扑失败";
			Log.Error(detail);
			return false;
		}
	}

	public static bool DetachVirtual(string gdiName, out string detail)
	{
		lock (Gate)
		{
			detail = string.Empty;
			if (string.IsNullOrEmpty(gdiName))
			{
				detail = "没有可摘的虚拟屏设备名";
				return false;
			}
			if (!TryQuery(out PathInfo[] paths, out ModeInfo[] modes, out string error))
			{
				detail = error;
				return false;
			}
			int num = 0;
			int num2 = 0;
			PathInfo[] array = (PathInfo[])paths.Clone();
			for (int i = 0; i < array.Length; i++)
			{
				if ((array[i].Flags & (true ? 1u : 0u)) != 0 && string.Equals(GetGdiName(array[i]), gdiName, StringComparison.OrdinalIgnoreCase))
				{
					array[i].Flags &= 4294967294u;
					num++;
				}
			}
			for (int j = 0; j < array.Length; j++)
			{
				if ((array[j].Flags & (true ? 1u : 0u)) != 0)
				{
					num2++;
				}
			}
			if (num == 0)
			{
				detail = $"拓扑里没有活动的 {gdiName}（活动输出：{DescribeActive(paths)}）";
				return false;
			}
			if (num2 == 0)
			{
				detail = "摘掉 " + gdiName + " 会让桌面一块屏都不剩，已放弃";
				Log.Warn(detail);
				return false;
			}
			ModeInfo[] array2 = (ModeInfo[])modes.Clone();
			int num3 = 0;
			for (int k = 0; k < array.Length; k++)
			{
				if ((array[k].Flags & 1) == 0)
				{
					continue;
				}
				for (int l = 0; l < array2.Length; l++)
				{
					if (array2[l].InfoType == 1 && array2[l].AdapterId.LowPart == array[k].Source.AdapterId.LowPart && array2[l].AdapterId.HighPart == array[k].Source.AdapterId.HighPart && array2[l].Id == array[k].Source.Id)
					{
						array2[l].Source.PositionX = 0;
						array2[l].Source.PositionY = 0;
						num3++;
					}
				}
			}
			uint[] flagSets = FlagSets;
			foreach (uint num4 in flagSets)
			{
				int num5 = SetDisplayConfig((uint)array.Length, array, (uint)array2.Length, array2, num4);
				if (num5 == 0)
				{
					detail = $"已把虚拟屏 {gdiName} 摘出桌面（{num} 条活动 path，剩 {num2} 块屏，源位置补正 {num3} 条，flags 0x{num4:X}）";
					Log.Ok(detail);
					return true;
				}
				Log.Warn($"摘虚拟屏 {gdiName} 失败 rc={num5}（flags 0x{num4:X}）");
			}
			detail = "摘虚拟屏 " + gdiName + " 的四种提交形态都被系统拒绝";
			Log.Warn(detail);
			return false;
		}
	}

	public static bool ActivateVirtual(string gdiName, int width, int height, out string detail)
	{
		lock (Gate)
		{
			detail = string.Empty;
			if (!TryQuery(out PathInfo[] paths, out ModeInfo[] modes, out string error))
			{
				detail = error;
				return false;
			}
			int num = -1;
			for (int i = 0; i < paths.Length; i++)
			{
				if (string.Equals(GetGdiName(paths[i]), gdiName, StringComparison.OrdinalIgnoreCase))
				{
					num = i;
					break;
				}
			}
			if (num < 0)
			{
				detail = $"拓扑里没有 {gdiName} 这条 path（活动输出：{DescribeActive(paths)}）";
				return false;
			}
			if ((paths[num].Flags & (true ? 1u : 0u)) != 0)
			{
				detail = gdiName + " 已经是活动输出";
				return true;
			}
			PathInfo pathInfo = paths[num];
			ModeInfo[] array = (ModeInfo[])modes.Clone();
			int num2 = 0;
			int num3 = RightEdge(paths, modes);
			for (int j = 0; j < array.Length; j++)
			{
				if (array[j].InfoType == 1 && array[j].AdapterId.LowPart == pathInfo.Source.AdapterId.LowPart && array[j].AdapterId.HighPart == pathInfo.Source.AdapterId.HighPart && array[j].Id == pathInfo.Source.Id)
				{
					if (array[j].Source.PositionX < num3)
					{
						array[j].Source.PositionX = num3;
					}
					if (array[j].Source.PositionY != 0)
					{
						array[j].Source.PositionY = 0;
					}
					num2++;
				}
			}
			if (num2 == 0)
			{
				Log.Warn(gdiName + " 没有可用的源模式条目，走合成兜底");
			}
			PathInfo[] array2 = (PathInfo[])paths.Clone();
			array2[num].Flags |= 1u;
			uint num4 = uint.MaxValue;
			if (num2 == 0)
			{
				ModeInfo modeInfo = default(ModeInfo);
				modeInfo.InfoType = 1u;
				modeInfo.Id = pathInfo.Source.Id;
				modeInfo.AdapterId = pathInfo.Source.AdapterId;
				modeInfo.Source.Width = ((width > 0) ? ((uint)width) : 1920u);
				modeInfo.Source.Height = ((height > 0) ? ((uint)height) : 1080u);
				modeInfo.Source.PixelFormat = 32u;
				modeInfo.Source.PositionX = num3;
				modeInfo.Source.PositionY = 0;
				Array.Resize(ref array, array.Length + 1);
				array[^1] = modeInfo;
				num4 = (uint)(array.Length - 1);
				array2[num].Source.ModeInfoIdx = num4;
				num2 = 1;
				Log.Warn($"{gdiName} 没有可用的源模式条目，已合成 1 条 {modeInfo.Source.Width}×{modeInfo.Source.Height}@({num3},0)");
			}
			uint[] flagSets = FlagSets;
			foreach (uint num5 in flagSets)
			{
				int num6 = SetDisplayConfig((uint)array2.Length, array2, (uint)array.Length, array, num5);
				if (num6 == 0)
				{
					detail = $"{gdiName} 已挂回桌面（flags 0x{num5:X}，" + ((num4 == uint.MaxValue) ? $"源位置补正 {num2} 条" : $"合成源模式 idx={num4}") + $"，右边界 {num3}）";
					Log.Ok(detail);
					return true;
				}
				Log.Warn($"激活 {gdiName} 失败 rc={num6}（flags 0x{num5:X}）");
			}
			detail = "激活 " + gdiName + " 的四种提交形态都被系统拒绝";
			return false;
		}
	}

	private static int RightEdge(PathInfo[] paths, ModeInfo[] modes)
	{
		int num = 0;
		for (int i = 0; i < paths.Length; i++)
		{
			PathInfo pathInfo = paths[i];
			if ((pathInfo.Flags & 1) == 0)
			{
				continue;
			}
			for (int j = 0; j < modes.Length; j++)
			{
				ModeInfo modeInfo = modes[j];
				if (modeInfo.InfoType == 1 && modeInfo.AdapterId.LowPart == pathInfo.Source.AdapterId.LowPart && modeInfo.AdapterId.HighPart == pathInfo.Source.AdapterId.HighPart && modeInfo.Id == pathInfo.Source.Id)
				{
					int num2 = modeInfo.Source.PositionX + (int)modeInfo.Source.Width;
					if (num2 > num)
					{
						num = num2;
					}
				}
			}
		}
		return num;
	}

	public static bool ExtendAll()
	{
		uint[] array = new uint[3] { 32900u, 33924u, 34436u };
		foreach (uint num in array)
		{
			int num2 = SetDisplayConfig(0u, Array.Empty<PathInfo>(), 0u, Array.Empty<ModeInfo>(), num);
			if (num2 == 0)
			{
				Log.Info($"扩展开所有显示输出 rc=0（flags 0x{num:X}）");
				return true;
			}
			Log.Warn($"扩展开显示输出失败 rc={num2}（flags 0x{num:X}）");
		}
		return false;
	}

	private static bool TryQuery(out PathInfo[] paths, out ModeInfo[] modes, out string error)
	{
		paths = Array.Empty<PathInfo>();
		modes = Array.Empty<ModeInfo>();
		error = string.Empty;
		for (int i = 0; i < 3; i++)
		{
			int displayConfigBufferSizes = GetDisplayConfigBufferSizes(17u, out var numPathArrayElements, out var numModeInfoArrayElements);
			if (displayConfigBufferSizes != 0)
			{
				error = $"GetDisplayConfigBufferSizes 失败 rc={displayConfigBufferSizes}";
				return false;
			}
			PathInfo[] array = new PathInfo[Math.Max(1u, numPathArrayElements)];
			ModeInfo[] array2 = new ModeInfo[Math.Max(1u, numModeInfoArrayElements)];
			uint numPathArrayElements2 = (uint)array.Length;
			uint numModeInfoArrayElements2 = (uint)array2.Length;
			displayConfigBufferSizes = QueryDisplayConfig(17u, ref numPathArrayElements2, array, ref numModeInfoArrayElements2, array2, IntPtr.Zero);
			if (displayConfigBufferSizes == 0)
			{
				Array.Resize(ref array, (int)numPathArrayElements2);
				Array.Resize(ref array2, (int)numModeInfoArrayElements2);
				paths = array;
				modes = array2;
				return true;
			}
			error = $"QueryDisplayConfig 失败 rc={displayConfigBufferSizes}";
			Thread.Sleep(120);
		}
		return false;
	}

	private static string GetGdiName(PathInfo path)
	{
		SourceDeviceName sourceDeviceName = default(SourceDeviceName);
		sourceDeviceName.Type = 1u;
		sourceDeviceName.Size = (uint)Marshal.SizeOf<SourceDeviceName>();
		sourceDeviceName.AdapterId = path.Source.AdapterId;
		sourceDeviceName.Id = path.Source.Id;
		sourceDeviceName.GdiDeviceName = string.Empty;
		SourceDeviceName deviceName = sourceDeviceName;
		if (DisplayConfigGetDeviceInfo(ref deviceName) != 0)
		{
			return string.Empty;
		}
		return deviceName.GdiDeviceName;
	}

	private static string DescribeActive(PathInfo[] paths)
	{
		List<string> list = new List<string>();
		for (int i = 0; i < paths.Length; i++)
		{
			PathInfo path = paths[i];
			if ((path.Flags & (true ? 1u : 0u)) != 0)
			{
				string gdiName = GetGdiName(path);
				if (!string.IsNullOrEmpty(gdiName))
				{
					list.Add(gdiName);
				}
			}
		}
		if (list.Count != 0)
		{
			return string.Join("、", list);
		}
		return "无";
	}

	private static bool LooksVirtual(string deviceName)
	{
		string virtualDeviceName = VirtualScreen.VirtualDeviceName;
		if (!string.IsNullOrEmpty(virtualDeviceName) && string.Equals(deviceName, virtualDeviceName, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		return deviceName.Contains("DISPLAY8", StringComparison.OrdinalIgnoreCase);
	}
}

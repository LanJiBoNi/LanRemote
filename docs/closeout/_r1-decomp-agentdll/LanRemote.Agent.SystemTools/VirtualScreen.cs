using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.SystemTools;

public static class VirtualScreen
{
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct DISPLAY_DEVICE
	{
		public int cb;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string DeviceName;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string DeviceString;

		public int StateFlags;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string DeviceID;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
		public string DeviceKey;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct DEVMODE
	{
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string dmDeviceName;

		public ushort dmSpecVersion;

		public ushort dmDriverVersion;

		public ushort dmSize;

		public ushort dmDriverExtra;

		public uint dmFields;

		public int dmPositionX;

		public int dmPositionY;

		public uint dmDisplayOrientation;

		public uint dmDisplayFixedOutput;

		public short dmColor;

		public short dmDuplex;

		public short dmYResolution;

		public short dmTTOption;

		public short dmCollate;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string dmFormName;

		public ushort dmLogPixels;

		public uint dmBitsPerPel;

		public uint dmPelsWidth;

		public uint dmPelsHeight;

		public uint dmDisplayFlags;

		public uint dmDisplayFrequency;

		public uint dmICMMethod;

		public uint dmICMIntent;

		public uint dmMediaType;

		public uint dmDitherType;

		public uint dmReserved1;

		public uint dmReserved2;

		public uint dmPanningWidth;

		public uint dmPanningHeight;
	}

	private sealed record Display(string DeviceName, string DeviceString, string DeviceId, bool Attached);

	private const uint CDS_UPDATEREGISTRY = 1u;

	private const uint CDS_SET_PRIMARY = 16u;

	private const int ENUM_CURRENT_SETTINGS = -1;

	private const int ENUM_REGISTRY_SETTINGS = -2;

	private const uint DM_PELSWIDTH = 524288u;

	private const uint DM_PELSHEIGHT = 1048576u;

	private const uint DM_DISPLAYFREQUENCY = 4194304u;

	private const uint DM_POSITION = 32u;

	private static readonly object Gate = new object();

	private static readonly List<string> Detached = new List<string>();

	private static Timer? _safetyTimer;

	private static bool _active;

	private static bool _confirmed;

	public static bool Active => _active;

	public static bool Confirmed => _confirmed;

	public static string? VirtualDeviceName { get; private set; }

	public static int LastModeWidth { get; private set; }

	public static int LastModeHeight { get; private set; }

	public static int LastModeHz { get; private set; }

	public static string LastModeNote { get; private set; } = string.Empty;


	public static bool LastModeDegraded { get; private set; }

	public static string LastModeTableSummary { get; private set; } = string.Empty;


	public static int LastSubmitRc { get; private set; }

	public static bool LastModeExisted { get; private set; }

	public static string LastModeReadback { get; private set; } = string.Empty;


	public static string LastModeEnsureNote { get; private set; } = string.Empty;


	public static event Action? SafetyExpired;

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool EnumDisplayDevices(string? device, int index, ref DISPLAY_DEVICE deviceInfo, uint flags);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern int ChangeDisplaySettingsEx(string? deviceName, ref DEVMODE devMode, nint hwnd, uint flags, nint param);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern int ChangeDisplaySettingsEx(string? deviceName, nint devMode, nint hwnd, uint flags, nint param);

	public static int DetachPhysicalStable(out string detail)
	{
		detail = string.Empty;
		int num = 0;
		for (int i = 0; i < 4; i++)
		{
			string detail2;
			int num2 = DetachPhysical(out detail2);
			num += num2;
			detail = detail2;
			Thread.Sleep(600);
			List<Display> list = Enumerate();
			Display display = FindVirtual(list);
			bool flag = false;
			foreach (Display item in list)
			{
				if (item.Attached && (!(display != null) || !string.Equals(item.DeviceName, display.DeviceName, StringComparison.OrdinalIgnoreCase)))
				{
					flag = true;
					break;
				}
			}
			if (!flag)
			{
				detail += $"（第 {i + 1} 次后稳定，物理屏全部断开）";
				Log.Ok(detail);
				return num;
			}
			Log.Warn($"物理输出又被系统挂回来了，第 {i + 1} 次重摘");
		}
		Log.Warn("连续摘除仍未稳定：" + detail);
		return num;
	}

	public static bool HasVirtual()
	{
		try
		{
			return FindVirtual(Enumerate()) != null;
		}
		catch
		{
			return false;
		}
	}

	public static bool TryEnter(int width, int height, int fps, out string detail)
	{
		lock (Gate)
		{
			detail = string.Empty;
			if (_active)
			{
				detail = "已经在虚拟屏模式";
				return true;
			}
			_confirmed = false;
			List<Display> list = Enumerate();
			Display display = FindVirtual(list);
			if (display == null)
			{
				detail = "这台机器上没有虚拟显示器，先装 Virtual Display Driver";
				return false;
			}
			foreach (Display item in list)
			{
				Log.Info($"显示输出：{item.DeviceName} · {item.DeviceString} · 已连接={item.Attached} · {item.DeviceId}");
			}
			DisplayTopology.SavePhysical(display.DeviceName);
			if (width <= 0 || height <= 0)
			{
				DEVMODE dEVMODE = default(DEVMODE);
				dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
				DEVMODE devMode = dEVMODE;
				if (EnumDisplaySettings(display.DeviceName, -1, ref devMode))
				{
					width = (int)devMode.dmPelsWidth;
					height = (int)devMode.dmPelsHeight;
					Log.Warn($"关闭屏幕没给尺寸，沿用超级屏当前模式 {width}×{height}");
				}
				else
				{
					width = 1920;
					height = 1080;
				}
			}
			bool flag = false;
			int width2 = 0;
			int height2 = 0;
			if (width > 0 && height > 0)
			{
				ApplyMode(display.DeviceName, width, height, fps);
				flag = TryGetCurrentMode(display.DeviceName, out width2, out height2);
			}
			if (!IsOnDesktop(list, display.DeviceName))
			{
				Log.Warn("虚拟屏不在桌面拓扑里，先走系统扩展命令把它挂回桌面");
				bool flag2 = ExtendViaDisplaySwitch() && WaitForOnDesktop(display.DeviceName, 1500);
				if (!flag2)
				{
					flag2 = DisplayTopology.ExtendAll() && WaitForOnDesktop(display.DeviceName, 1500);
				}
				if (!flag2)
				{
					Log.Warn("扩展开没能把虚拟屏挂回桌面，改用显式激活");
					flag2 = DisplayTopology.ActivateVirtual(display.DeviceName, width, height, out string detail2) && WaitForOnDesktop(display.DeviceName, 1500);
					if (!flag2)
					{
						Log.Warn("显式激活也失败：" + detail2);
					}
				}
				if (!flag2)
				{
					detail = "虚拟显示器没有挂到桌面（扩展与显式激活都失败），先手动在显示设置里启用它";
					Log.Warn(detail);
					return false;
				}
				list = Enumerate();
				display = FindVirtual(list) ?? display;
				int width3 = 0;
				int height3 = 0;
				bool flag3 = flag && TryGetCurrentMode(display.DeviceName, out width3, out height3) && width3 == width2 && height3 == height2;
				if (width > 0 && height > 0 && !flag3)
				{
					ApplyMode(display.DeviceName, width, height, fps);
				}
			}
			int width4 = ((width2 > 0) ? width2 : width);
			int height4 = ((height2 > 0) ? height2 : height);
			int refreshHz = ((LastModeHz > 0) ? LastModeHz : fps);
			string detail3;
			bool flag4 = DisplayTopology.SwitchToSingle(display.DeviceName, width4, height4, refreshHz, out detail3);
			if (!flag4)
			{
				Log.Warn("切虚拟屏失败（" + detail3 + "），扩展开重挂后重试一次");
				if ((!DisplayTopology.ExtendAll() || !WaitForOnDesktop(display.DeviceName, 1500)) && !IsOnDesktop(list, display.DeviceName))
				{
					DisplayTopology.ActivateVirtual(display.DeviceName, width4, height4, out string _);
					WaitForOnDesktop(display.DeviceName, 1500);
				}
				list = Enumerate();
				display = FindVirtual(list) ?? display;
				flag4 = DisplayTopology.SwitchToSingle(display.DeviceName, width4, height4, refreshHz, out detail3);
			}
			if (!flag4)
			{
				detail = "显示拓扑切换失败：" + detail3;
				Log.Error("[切档] FAIL：" + detail);
				return false;
			}
			Display display2 = FindVirtual(Enumerate()) ?? display;
			VirtualDeviceName = display2.DeviceName;
			_active = true;
			_safetyTimer?.Dispose();
			_safetyTimer = new Timer(delegate
			{
				if (_active)
				{
					Log.Warn("虚拟屏模式 25 秒没被确认，自动恢复物理输出（避免把用户锁在没画面的机器上）");
					try
					{
						VirtualScreen.SafetyExpired?.Invoke();
					}
					catch
					{
					}
					TryExit(out string _);
				}
			}, null, 25000, -1);
			int width5 = 0;
			int height5 = 0;
			bool num = TryGetCurrentMode(display2.DeviceName, out width5, out height5);
			string value = (num ? $"{width5}×{height5}" : "尺寸未知");
			bool flag5 = num && width > 0 && (width5 != width || height5 != height);
			if (num)
			{
				LastModeWidth = width5;
				LastModeHeight = height5;
				LastModeDegraded = flag5;
				if (flag5 && LastModeNote.Length == 0)
				{
					LastModeNote = $"已降级到 {width5}×{height5}（请求 {width}×{height}@{fps}，驱动模式表没有该档）";
				}
			}
			string value2 = (flag5 ? ("，" + (LastModeNote.Contains($"{width5}×{height5}", StringComparison.Ordinal) ? LastModeNote : $"已降级到 {width5}×{height5}（请求 {width}×{height}@{fps}）")) : string.Empty);
			detail = $"桌面已搬到虚拟屏 {display2.DeviceName} {value}，物理屏已断信号（{detail3}）{value2}";
			Log.Ok(detail);
			return true;
		}
	}

	public static bool ApplyActiveMode(int width, int height, int fps, out string detail)
	{
		lock (Gate)
		{
			detail = string.Empty;
			if (!_active)
			{
				detail = "当前不在超级屏模式";
				return false;
			}
			string virtualDeviceName = VirtualDeviceName;
			if (string.IsNullOrEmpty(virtualDeviceName))
			{
				detail = "找不到超级屏设备";
				return false;
			}
			bool flag = ApplyMode(virtualDeviceName, width, height, fps);
			int width2 = 0;
			int height2 = 0;
			int num;
			if (flag)
			{
				num = (TryGetCurrentMode(virtualDeviceName, out width2, out height2) ? 1 : 0);
				if (num != 0)
				{
					goto IL_0073;
				}
			}
			else
			{
				num = 0;
			}
			width2 = width;
			height2 = height;
			goto IL_0073;
			IL_0073:
			string text = $"{width2}×{height2}@{fps}";
			bool flag2 = width2 != width || height2 != height;
			if (num != 0)
			{
				LastModeWidth = width2;
				LastModeHeight = height2;
				LastModeDegraded = flag2;
			}
			detail = (flag ? ("超级屏 " + virtualDeviceName + " 已切到 " + text + ((flag2 && LastModeNote.Length > 0) ? ("，" + LastModeNote) : string.Empty) + ((flag2 && LastModeNote.Length == 0) ? $"（已降级到 {width2}×{height2}，驱动没有 {width}×{height} 这一档）" : string.Empty)) : $"超级屏 {virtualDeviceName} 切 {width}×{height}@{fps} 失败");
			if (flag)
			{
				List<Display> list = Enumerate();
				Display display = FindVirtual(list);
				if (display != null)
				{
					VirtualDeviceName = display.DeviceName;
				}
				int width3 = ((LastModeWidth > 0) ? LastModeWidth : width);
				int height3 = ((LastModeHeight > 0) ? LastModeHeight : height);
				bool flag3 = false;
				foreach (Display item in list)
				{
					if (item.Attached && !string.Equals(item.DeviceName, VirtualDeviceName, StringComparison.OrdinalIgnoreCase))
					{
						flag3 = true;
						break;
					}
				}
				if (flag3)
				{
					Log.Warn("[拓扑] 换模式后物理屏疑似回到拓扑，重新提交「只留虚拟屏」");
					if (!DisplayTopology.SwitchToSingle(VirtualDeviceName, width3, height3, (LastModeHz > 0) ? LastModeHz : fps, out string detail2))
					{
						Log.Error("[拓扑] FAIL：物理屏重新挂回且再提交失败：" + detail2);
					}
				}
			}
			Log.Info(detail);
			return flag;
		}
	}

	public static (int Width, int Height) CurrentMode()
	{
		try
		{
			Display display = FindVirtual(Enumerate());
			if (display == null)
			{
				return (Width: 0, Height: 0);
			}
			DEVMODE dEVMODE = default(DEVMODE);
			dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
			DEVMODE devMode = dEVMODE;
			if (!EnumDisplaySettings(display.DeviceName, -1, ref devMode))
			{
				return (Width: 0, Height: 0);
			}
			return (Width: (int)devMode.dmPelsWidth, Height: (int)devMode.dmPelsHeight);
		}
		catch
		{
			return (Width: 0, Height: 0);
		}
	}

	public static bool RestorePhysicalToNative(int nativeW, int nativeH, out string detail)
	{
		detail = string.Empty;
		try
		{
			List<Display> list = Enumerate();
			Display display = FindVirtual(list);
			Display display2 = null;
			foreach (Display item in list)
			{
				if (item.Attached && (!(display != null) || !string.Equals(item.DeviceName, display.DeviceName, StringComparison.OrdinalIgnoreCase)))
				{
					display2 = item;
					break;
				}
			}
			if ((object)display2 == null)
			{
				detail = "没有找到物理输出";
				return false;
			}
			DEVMODE dEVMODE = default(DEVMODE);
			dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
			DEVMODE devMode = dEVMODE;
			if (!EnumDisplaySettings(display2.DeviceName, -1, ref devMode))
			{
				detail = "读取物理屏当前模式失败";
				return false;
			}
			if (devMode.dmPelsWidth == (uint)nativeW && devMode.dmPelsHeight == (uint)nativeH)
			{
				detail = $"物理屏已是原生 {nativeW}×{nativeH}";
				return true;
			}
			DEVMODE? dEVMODE2 = null;
			int num = 0;
			while (true)
			{
				dEVMODE = default(DEVMODE);
				dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
				DEVMODE devMode2 = dEVMODE;
				if (!EnumDisplaySettings(display2.DeviceName, num, ref devMode2))
				{
					break;
				}
				if (devMode2.dmPelsWidth == (uint)nativeW && devMode2.dmPelsHeight == (uint)nativeH)
				{
					dEVMODE2 = devMode2;
					break;
				}
				num++;
			}
			if (!dEVMODE2.HasValue)
			{
				detail = $"物理屏模式表无原生档位 {nativeW}×{nativeH}";
				return false;
			}
			DEVMODE devMode3 = dEVMODE2.Value;
			devMode3.dmPositionX = 0;
			devMode3.dmPositionY = 0;
			devMode3.dmFields |= 1572896u;
			int num2 = ChangeDisplaySettingsEx(display2.DeviceName, ref devMode3, IntPtr.Zero, 17u, IntPtr.Zero);
			if (num2 != 0)
			{
				detail = $"拉回原生档位提交失败 rc={num2}";
				return false;
			}
			detail = $"物理屏已拉回原生 {nativeW}×{nativeH}";
			return true;
		}
		catch (Exception ex)
		{
			detail = "拉回原生档位异常：" + ex.Message;
			return false;
		}
	}

	public static bool RestoreIfStuck(out string detail)
	{
		lock (Gate)
		{
			detail = string.Empty;
			List<Display> list;
			try
			{
				list = Enumerate();
			}
			catch
			{
				return false;
			}
			Display display = FindVirtual(list);
			Display display2 = null;
			foreach (Display item in list)
			{
				if (item.Attached && (!(display != null) || !string.Equals(item.DeviceName, display.DeviceName, StringComparison.OrdinalIgnoreCase)))
				{
					display2 = item;
					break;
				}
			}
			if (display2 != null)
			{
				return false;
			}
			Log.Warn("启动自检：桌面上没有任何物理输出（上次退出没还原），先把输出全部扩展开");
			DisplayTopology.ExtendAll();
			Thread.Sleep(2000);
			list = Enumerate();
			display = FindVirtual(list);
			foreach (Display item2 in list)
			{
				if (item2.Attached && (!(display != null) || !string.Equals(item2.DeviceName, display.DeviceName, StringComparison.OrdinalIgnoreCase)))
				{
					display2 = item2;
					break;
				}
			}
			if (display2 == null)
			{
				detail = "扩展后仍然找不到物理输出，需要手动在显示设置里启用显示器";
				Log.Warn(detail);
				return false;
			}
			DEVMODE dEVMODE = default(DEVMODE);
			dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
			DEVMODE devMode = dEVMODE;
			if (!EnumDisplaySettings(display2.DeviceName, -2, ref devMode) && !EnumDisplaySettings(display2.DeviceName, -1, ref devMode))
			{
				detail = "拿不到 " + display2.DeviceName + " 的显示模式";
				return false;
			}
			devMode.dmPositionX = 0;
			devMode.dmPositionY = 0;
			devMode.dmFields |= 32u;
			int num = ChangeDisplaySettingsEx(display2.DeviceName, ref devMode, IntPtr.Zero, 17u, IntPtr.Zero);
			detail = $"已把物理屏 {display2.DeviceName} 接回桌面并把主屏还给它 rc={num}";
			Log.Ok(detail);
			if (DetachVirtualIfAttached(out string detail2))
			{
				detail = detail + "，" + detail2;
			}
			return num == 0;
		}
	}

	public static bool DetachVirtualIfAttached(out string detail)
	{
		lock (Gate)
		{
			detail = string.Empty;
			try
			{
				List<Display> list = Enumerate();
				Display display = FindVirtual(list);
				if (display == null)
				{
					detail = "没有虚拟屏设备";
					string text = ((list.Count == 0) ? "枚举为空" : string.Join("、", list.ConvertAll((Display d) => d.DeviceName + "=" + d.DeviceString + (d.Attached ? "(挂桌面)" : ""))));
					Log.Warn("摘虚拟屏：没识别出虚拟屏设备，当前输出 " + text);
					return false;
				}
				if (!display.Attached)
				{
					detail = "虚拟屏 " + display.DeviceName + " 本来就没挂在桌面";
					return false;
				}
				if (DisplayTopology.DetachVirtual(display.DeviceName, out string detail2))
				{
					detail = detail2;
					return true;
				}
				Log.Warn("CCD 摘虚拟屏没成功，退回注册表方式：" + detail2);
				int num = ChangeDisplaySettingsEx(display.DeviceName, IntPtr.Zero, IntPtr.Zero, 1u, IntPtr.Zero);
				detail = $"已把虚拟屏 {display.DeviceName} 摘出桌面 rc={num}（仅写入注册表，需重新登录生效）";
				if (num == 0)
				{
					Log.Ok(detail);
				}
				else
				{
					Log.Warn(detail);
				}
				return false;
			}
			catch (Exception ex)
			{
				detail = "摘出虚拟屏失败：" + ex.Message;
				Log.Warn(detail);
				return false;
			}
		}
	}

	public static void Confirm()
	{
		lock (Gate)
		{
			_safetyTimer?.Dispose();
			_safetyTimer = null;
			_confirmed = true;
		}
	}

	public static int DetachPhysical(out string detail)
	{
		lock (Gate)
		{
			detail = string.Empty;
			List<Display> list = Enumerate();
			Display display = FindVirtual(list);
			Detached.Clear();
			foreach (Display item in list)
			{
				if (item.Attached && (!(display != null) || !string.Equals(item.DeviceName, display.DeviceName, StringComparison.OrdinalIgnoreCase)))
				{
					int num = ChangeDisplaySettingsEx(item.DeviceName, IntPtr.Zero, IntPtr.Zero, 1u, IntPtr.Zero);
					if (num == 0)
					{
						Detached.Add(item.DeviceName);
						Log.Ok($"已摘出物理输出：{item.DeviceName}（{item.DeviceString}）");
					}
					else
					{
						Log.Warn($"摘出物理输出失败：{item.DeviceName} rc={num}");
					}
				}
			}
			if (Detached.Count == 0)
			{
				detail = "没有摘到物理输出（可能系统拒绝了拓扑变更）";
				return 0;
			}
			if (display != null)
			{
				DEVMODE dEVMODE = default(DEVMODE);
				dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
				DEVMODE devMode = dEVMODE;
				if (EnumDisplaySettings(display.DeviceName, -1, ref devMode))
				{
					devMode.dmPositionX = 0;
					devMode.dmPositionY = 0;
					devMode.dmFields |= 32u;
					ChangeDisplaySettingsEx(display.DeviceName, ref devMode, IntPtr.Zero, 17u, IntPtr.Zero);
				}
			}
			detail = $"物理输出已断开 {Detached.Count} 块，桌面留在虚拟屏";
			Log.Ok(detail);
			return Detached.Count;
		}
	}

	public static bool TryExit(out string detail)
	{
		lock (Gate)
		{
			detail = string.Empty;
			_safetyTimer?.Dispose();
			_safetyTimer = null;
			_active = false;
			_confirmed = false;
			if (DisplayTopology.RestorePhysical(out string detail2))
			{
				Detached.Clear();
				detail = detail2;
				try
				{
					Display display = FindVirtual(Enumerate());
					if (display != null && display.Attached)
					{
						int value = ChangeDisplaySettingsEx(display.DeviceName, IntPtr.Zero, IntPtr.Zero, 1u, IntPtr.Zero);
						Log.Info($"已把超级屏摘出桌面（{display.DeviceName} rc={value}），桌面只剩物理屏");
						detail += $"，超级屏已摘出桌面 rc={value}";
					}
				}
				catch (Exception ex)
				{
					Log.Warn("摘出超级屏失败：" + ex.Message);
				}
				return true;
			}
			Log.Warn("CCD 恢复失败，退回逐块恢复：" + detail2);
			if (Detached.Count == 0)
			{
				List<Display> list = Enumerate();
				Display display2 = FindVirtual(list);
				Display display3 = null;
				foreach (Display item in list)
				{
					if (item.Attached && (!(display2 != null) || !string.Equals(item.DeviceName, display2.DeviceName, StringComparison.OrdinalIgnoreCase)))
					{
						display3 = item;
						break;
					}
				}
				if (display3 != null)
				{
					DEVMODE dEVMODE = default(DEVMODE);
					dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
					DEVMODE devMode = dEVMODE;
					if (EnumDisplaySettings(display3.DeviceName, -1, ref devMode) || EnumDisplaySettings(display3.DeviceName, -2, ref devMode))
					{
						devMode.dmPositionX = 0;
						devMode.dmPositionY = 0;
						devMode.dmFields |= 32u;
						ChangeDisplaySettingsEx(display3.DeviceName, ref devMode, IntPtr.Zero, 17u, IntPtr.Zero);
						Log.Ok("已把主屏还给物理屏：" + display3.DeviceName);
					}
				}
				detail = "已退回物理屏";
				return true;
			}
			string text = null;
			string[] array = Detached.ToArray();
			foreach (string text2 in array)
			{
				DEVMODE dEVMODE = default(DEVMODE);
				dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
				DEVMODE devMode2 = dEVMODE;
				if (EnumDisplaySettings(text2, -2, ref devMode2) || EnumDisplaySettings(text2, -1, ref devMode2))
				{
					devMode2.dmFields |= 32u;
					if (text == null)
					{
						devMode2.dmPositionX = 0;
						devMode2.dmPositionY = 0;
						devMode2.dmFields |= 5767168u;
						text = text2;
						ChangeDisplaySettingsEx(text2, ref devMode2, IntPtr.Zero, 17u, IntPtr.Zero);
					}
					else
					{
						devMode2.dmPositionX = 0;
						devMode2.dmPositionY = 0;
						ChangeDisplaySettingsEx(text2, ref devMode2, IntPtr.Zero, 1u, IntPtr.Zero);
					}
					Log.Ok($"已恢复输出：{text2} {devMode2.dmPelsWidth}x{devMode2.dmPelsHeight}@{devMode2.dmDisplayFrequency}");
				}
			}
			Detached.Clear();
			detail = "物理显示器已恢复";
			return true;
		}
	}

	private static bool ExtendViaDisplaySwitch()
	{
		try
		{
			Process process = Process.Start(new ProcessStartInfo("C:\\Windows\\System32\\DisplaySwitch.exe", "/extend")
			{
				UseShellExecute = true,
				CreateNoWindow = true
			});
			if (process == null)
			{
				return false;
			}
			process.WaitForExit(3000);
			Log.Info("已执行 DisplaySwitch /extend（系统扩展命令）");
			return true;
		}
		catch (Exception ex)
		{
			Log.Warn("DisplaySwitch /extend 执行失败：" + ex.Message);
			return false;
		}
	}

	private static bool ApplyMode(string deviceName, int width, int height, int fps)
	{
		DEVMODE dEVMODE = default(DEVMODE);
		dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
		DEVMODE devMode = dEVMODE;
		if (!EnumDisplaySettings(deviceName, -1, ref devMode) && !EnumDisplaySettings(deviceName, -2, ref devMode))
		{
			return false;
		}
		uint num = ((width > 0) ? ((uint)width) : devMode.dmPelsWidth);
		uint num2 = ((height > 0) ? ((uint)height) : devMode.dmPelsHeight);
		uint num3 = ((fps > 0) ? ((uint)fps) : devMode.dmDisplayFrequency);
		if (devMode.dmPelsWidth == num && devMode.dmPelsHeight == num2 && (fps <= 0 || devMode.dmDisplayFrequency == num3))
		{
			LastModeWidth = (int)devMode.dmPelsWidth;
			LastModeHeight = (int)devMode.dmPelsHeight;
			LastModeHz = (int)devMode.dmDisplayFrequency;
			LastModeDegraded = false;
			LastModeNote = string.Empty;
			LastModeExisted = true;
			LastModeReadback = $"{LastModeWidth}×{LastModeHeight}@{LastModeHz}";
			LastSubmitRc = 0;
			Log.Info($"[切档] 已在目标档：{deviceName} {LastModeReadback}（无需提交）");
			return true;
		}
		List<DisplayModeEntry> list = new List<DisplayModeEntry>();
		List<DEVMODE> list2 = new List<DEVMODE>();
		List<string> list3 = ReadModeTable(deviceName, list, list2);
		bool flag2 = (LastModeExisted = ModeTableHas(list, (int)num, (int)num2));
		LastModeTableSummary = $"{deviceName} 共 {list3.Count} 档，含目标档 {num}×{num2}={(flag2 ? "是" : "否")}";
		Log.Info("[模式表] " + LastModeTableSummary + ((list3.Count > 0) ? ("：" + string.Join(", ", list3)) : string.Empty));
		if (!flag2)
		{
			bool added;
			bool reloadOk;
			string detail;
			bool num4 = VddModeSource.Ensure((int)num, (int)num2, (int)num3, out added, out reloadOk, out detail);
			LastModeEnsureNote = $"补模式 {num}×{num2}@{num3}：文件已加={added} 驱动重启={reloadOk}｜{detail}";
			Log.Info("[补档] " + LastModeEnsureNote);
			if (num4)
			{
				long tickCount = Environment.TickCount64;
				while (Environment.TickCount64 - tickCount < 5000)
				{
					list.Clear();
					list2.Clear();
					list3 = ReadModeTable(deviceName, list, list2);
					if (ModeTableHas(list, (int)num, (int)num2))
					{
						flag2 = true;
						break;
					}
					Thread.Sleep(400);
				}
				LastModeExisted = flag2;
				LastModeTableSummary = $"{deviceName} 共 {list3.Count} 档，含目标档 {num}×{num2}={(flag2 ? "是" : "否")}（补档后）";
				Log.Info("[模式表] " + LastModeTableSummary);
				if (!flag2)
				{
					Log.Error($"[补档] FAIL：模式已写进配置但驱动模式表里仍然没有 {num}×{num2}" + "（驱动没重载？vdd_settings.xml 需要管理员权限写 + 重启设备实例）");
				}
			}
			else
			{
				Log.Error("[补档] FAIL：" + detail);
			}
		}
		ModePick modePick = (flag2 ? VirtualModeLadder.Pick((int)num, (int)num2, (int)num3, list) : VirtualModeLadder.PickSameAspect((int)num, (int)num2, (int)num3, list));
		if (modePick.Degraded)
		{
			Log.Warn($"[降级] {deviceName} 请求 {num}×{num2}@{num3} → 降级链 {modePick.Chain}，实际 {modePick.Width}×{modePick.Height}@{modePick.Hz}：{modePick.Reason}（物理屏保持关闭，不回滚）");
		}
		DEVMODE? dEVMODE2 = null;
		foreach (DEVMODE item in list2)
		{
			if (item.dmPelsWidth == (uint)modePick.Width && item.dmPelsHeight == (uint)modePick.Height)
			{
				if (modePick.Hz > 0 && item.dmDisplayFrequency == (uint)modePick.Hz)
				{
					dEVMODE2 = item;
					break;
				}
				dEVMODE = dEVMODE2.GetValueOrDefault();
				if (!dEVMODE2.HasValue)
				{
					dEVMODE = item;
					dEVMODE2 = dEVMODE;
				}
			}
		}
		if (!dEVMODE2.HasValue)
		{
			Log.Warn($"[切档] 模式表里没有 {modePick.Width}×{modePick.Height} 的 DEVMODE 条目，用当前条目改宽高提交");
		}
		DEVMODE target = dEVMODE2.GetValueOrDefault(devMode);
		target.dmPositionX = 0;
		target.dmPositionY = 0;
		target.dmFields |= 32u;
		target.dmPelsWidth = (uint)modePick.Width;
		target.dmPelsHeight = (uint)modePick.Height;
		if (modePick.Hz > 0)
		{
			target.dmDisplayFrequency = (uint)modePick.Hz;
		}
		int aw;
		int ah;
		int hz;
		int num5 = SubmitAndVerify(deviceName, ref target, out aw, out ah, out hz);
		if (num5 != 0 || aw != modePick.Width || ah != modePick.Height)
		{
			Log.Warn($"[切档] 首次提交未落下：rc={num5} 读回={aw}×{ah}（目标 {modePick.Width}×{modePick.Height}），重试一次");
			num5 = SubmitAndVerify(deviceName, ref target, out aw, out ah, out hz);
		}
		LastSubmitRc = num5;
		LastModeReadback = ((aw > 0) ? $"{aw}×{ah}" : "读回失败");
		LastModeWidth = ((aw > 0) ? aw : ((int)target.dmPelsWidth));
		LastModeHeight = ((ah > 0) ? ah : ((int)target.dmPelsHeight));
		LastModeHz = (int)target.dmDisplayFrequency;
		bool flag3 = num5 == 0 && LastModeWidth == (int)num && LastModeHeight == (int)num2;
		LastModeDegraded = num5 == 0 && (!flag3 || modePick.Degraded);
		if (!flag3)
		{
			LastModeNote = (modePick.Degraded ? $"请求 {num}×{num2} 未落下，退到同比例最近档 {LastModeWidth}×{LastModeHeight}（{modePick.Reason}）" : $"提交 rc={num5}，读回 {LastModeReadback}，与请求 {num}×{num2} 不符");
		}
		else
		{
			LastModeNote = string.Empty;
		}
		Log.Info($"[切档] 请求 {num}×{num2}@{num3} → 模式存在={(LastModeExisted ? "是" : "否")} → 设模式 rc={num5} → 读回 {LastModeReadback} → 结果={(flag3 ? "成功" : ("FAIL：" + LastModeNote))}");
		return num5 == 0;
	}

	private static List<string> ReadModeTable(string deviceName, List<DisplayModeEntry> entries, List<DEVMODE> raw)
	{
		List<string> list = new List<string>();
		for (int i = 0; i < 400; i++)
		{
			DEVMODE dEVMODE = default(DEVMODE);
			dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
			DEVMODE devMode = dEVMODE;
			if (!EnumDisplaySettings(deviceName, i, ref devMode))
			{
				break;
			}
			list.Add($"{devMode.dmPelsWidth}×{devMode.dmPelsHeight}@{devMode.dmDisplayFrequency}");
			entries.Add(new DisplayModeEntry((int)devMode.dmPelsWidth, (int)devMode.dmPelsHeight, (int)devMode.dmDisplayFrequency));
			raw.Add(devMode);
		}
		return list;
	}

	private static bool ModeTableHas(List<DisplayModeEntry> entries, int w, int h)
	{
		foreach (DisplayModeEntry entry in entries)
		{
			if (entry.Width == w && entry.Height == h)
			{
				return true;
			}
		}
		return false;
	}

	private static int SubmitAndVerify(string deviceName, ref DEVMODE target, out int aw, out int ah, out int hz)
	{
		int num = ChangeDisplaySettingsEx(deviceName, ref target, IntPtr.Zero, 17u, IntPtr.Zero);
		if (num != 0)
		{
			num = ChangeDisplaySettingsEx(deviceName, ref target, IntPtr.Zero, 1u, IntPtr.Zero);
		}
		bool num2 = TryGetCurrentMode(deviceName, out aw, out ah);
		DEVMODE devMode = new DEVMODE
		{
			dmSize = (ushort)Marshal.SizeOf<DEVMODE>()
		};
		hz = (int)(EnumDisplaySettings(deviceName, -1, ref devMode) ? devMode.dmDisplayFrequency : 0);
		if (!num2)
		{
			aw = 0;
			ah = 0;
		}
		return num;
	}

	private static bool TryGetCurrentMode(string deviceName, out int width, out int height)
	{
		width = 0;
		height = 0;
		DEVMODE dEVMODE = default(DEVMODE);
		dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
		DEVMODE devMode = dEVMODE;
		if (!EnumDisplaySettings(deviceName, -1, ref devMode))
		{
			return false;
		}
		width = (int)devMode.dmPelsWidth;
		height = (int)devMode.dmPelsHeight;
		return true;
	}

	private static bool IsOnDesktop(List<Display> all, string deviceName)
	{
		foreach (Display item in all)
		{
			if (item.Attached && string.Equals(item.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	private static bool WaitForOnDesktop(string deviceName, int timeoutMs)
	{
		long tickCount = Environment.TickCount64;
		while (Environment.TickCount64 - tickCount < timeoutMs)
		{
			if (IsOnDesktop(Enumerate(), deviceName))
			{
				return true;
			}
			Thread.Sleep(50);
		}
		return false;
	}

	private static Display? FindVirtual(List<Display> all)
	{
		Display display = null;
		foreach (Display item in all)
		{
			if (VirtualScreenMatcher.IsVirtual(item.DeviceId, item.DeviceString))
			{
				if (item.Attached)
				{
					return item;
				}
				if ((object)display == null)
				{
					display = item;
				}
			}
		}
		return display;
	}

	private static List<Display> Enumerate()
	{
		List<Display> list = new List<Display>();
		for (int i = 0; i < 128; i++)
		{
			DISPLAY_DEVICE deviceInfo = NewDisplayDevice();
			if (!EnumDisplayDevices(null, i, ref deviceInfo, 0u))
			{
				break;
			}
			bool attached = ((uint)deviceInfo.StateFlags & (true ? 1u : 0u)) != 0 && (deviceInfo.StateFlags & 8) == 0;
			list.Add(new Display(deviceInfo.DeviceName, deviceInfo.DeviceString, deviceInfo.DeviceID, attached));
		}
		return list;
	}

	private static DISPLAY_DEVICE NewDisplayDevice()
	{
		DISPLAY_DEVICE result = default(DISPLAY_DEVICE);
		result.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
		return result;
	}
}

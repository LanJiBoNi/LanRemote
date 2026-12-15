using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace LanRemote.Agent.SystemTools;

public static class DisplayModeControl
{
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct DEVMODE
	{
		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string dmDeviceName;

		public short dmSpecVersion;

		public short dmDriverVersion;

		public short dmSize;

		public short dmDriverExtra;

		public int dmFields;

		public int dmPositionX;

		public int dmPositionY;

		public int dmDisplayOrientation;

		public int dmDisplayFixedOutput;

		public short dmColor;

		public short dmDuplex;

		public short dmYResolution;

		public short dmTTOption;

		public short dmCollate;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string dmFormName;

		public short dmLogPixels;

		public int dmBitsPerPel;

		public int dmPelsWidth;

		public int dmPelsHeight;

		public int dmDisplayFlags;

		public int dmDisplayFrequency;

		public int dmICMMethod;

		public int dmICMIntent;

		public int dmMediaType;

		public int dmDitherType;

		public int dmReserved1;

		public int dmReserved2;

		public int dmPanningWidth;

		public int dmPanningHeight;
	}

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

	private const int ENUM_CURRENT_SETTINGS = -1;

	private const int DM_PELSWIDTH = 524288;

	private const int DM_PELSHEIGHT = 1048576;

	private const int DM_DISPLAYFREQUENCY = 4194304;

	private const uint CDS_UPDATEREGISTRY = 1u;

	private const uint CDS_TEST = 2u;

	private const int DISP_CHANGE_SUCCESSFUL = 0;

	private static readonly object Gate = new object();

	private static DEVMODE? _saved;

	private static string? _savedDevice;

	public static bool HasPendingChange => _saved.HasValue;

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref DEVMODE devMode);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int ChangeDisplaySettingsExW(string deviceName, ref DEVMODE devMode, nint hwnd, uint flags, nint param);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool EnumDisplayDevicesW(string device, uint devNum, ref DISPLAY_DEVICE displayDevice);

	public static (int W, int H) Current(string deviceName)
	{
		DEVMODE devMode = NewDevMode();
		if (!EnumDisplaySettingsW(deviceName, -1, ref devMode))
		{
			return (W: 0, H: 0);
		}
		return (W: devMode.dmPelsWidth, H: devMode.dmPelsHeight);
	}

	public static bool Supports(string deviceName, int w, int h)
	{
		for (int i = 0; i < 512; i++)
		{
			DEVMODE devMode = NewDevMode();
			if (!EnumDisplaySettingsW(deviceName, i, ref devMode))
			{
				break;
			}
			if (devMode.dmPelsWidth == w && devMode.dmPelsHeight == h)
			{
				return true;
			}
		}
		return false;
	}

	public static List<(int W, int H)> Modes(string deviceName)
	{
		SortedSet<(int, int)> sortedSet = new SortedSet<(int, int)>();
		for (int i = 0; i < 512; i++)
		{
			DEVMODE devMode = NewDevMode();
			if (!EnumDisplaySettingsW(deviceName, i, ref devMode))
			{
				break;
			}
			if (devMode.dmBitsPerPel >= 32)
			{
				sortedSet.Add((devMode.dmPelsWidth, devMode.dmPelsHeight));
			}
		}
		return sortedSet.ToList();
	}

	public static (bool Ok, string Detail) Apply(string deviceName, int width, int height)
	{
		if (width <= 0 || height <= 0)
		{
			return Restore(deviceName);
		}
		lock (Gate)
		{
			DEVMODE devMode = NewDevMode();
			if (!EnumDisplaySettingsW(deviceName, -1, ref devMode))
			{
				return (Ok: false, Detail: "读不到 " + deviceName + " 的当前显示模式");
			}
			if (!_saved.HasValue || _savedDevice != deviceName)
			{
				_saved = devMode;
				_savedDevice = deviceName;
			}
			if (devMode.dmPelsWidth == width && devMode.dmPelsHeight == height)
			{
				return (Ok: true, Detail: $"已经是 {width}×{height}");
			}
			if (!Supports(deviceName, width, height))
			{
				string value = string.Join("、", from m in Modes(deviceName).TakeLast(6)
					select $"{m.W}×{m.H}");
				return (Ok: false, Detail: $"这块屏不支持 {width}×{height}（支持的有：{value}）");
			}
			DEVMODE devMode2 = NewDevMode();
			devMode2.dmDeviceName = deviceName;
			devMode2.dmSize = (short)Marshal.SizeOf<DEVMODE>();
			devMode2.dmPelsWidth = width;
			devMode2.dmPelsHeight = height;
			devMode2.dmFields = 1572864;
			int num = 0;
			for (int i = 0; i < 512; i++)
			{
				DEVMODE devMode3 = NewDevMode();
				if (!EnumDisplaySettingsW(deviceName, i, ref devMode3))
				{
					break;
				}
				if (devMode3.dmPelsWidth == width && devMode3.dmPelsHeight == height && devMode3.dmBitsPerPel == 32)
				{
					int dmDisplayFrequency = devMode3.dmDisplayFrequency;
					if (dmDisplayFrequency > 1 && (num == 0 || Math.Abs(dmDisplayFrequency - 60) < Math.Abs(num - 60)))
					{
						num = dmDisplayFrequency;
					}
				}
			}
			if (num > 0)
			{
				devMode2.dmDisplayFrequency = num;
				devMode2.dmFields |= 4194304;
			}
			int num2 = ChangeDisplaySettingsExW(deviceName, ref devMode2, IntPtr.Zero, 1u, IntPtr.Zero);
			string item;
			switch (num2)
			{
			case 1:
				item = "改分辨率被拒绝，需要重启（DISP_CHANGE_RESTART）";
				goto IL_02c0;
			case -1:
				item = "显示驱动报 DISP_CHANGE_FAILED";
				goto IL_02c0;
			case -2:
				item = "这种分辨率这块屏不支持（DISP_CHANGE_BADMODE）";
				goto IL_02c0;
			default:
				item = $"改分辨率失败，代码 {num2}";
				goto IL_02c0;
			case 0:
				{
					(int, int) tuple = Current(deviceName);
					return (tuple.Item1 == width && tuple.Item2 == height) ? (Ok: true, Detail: $"{tuple.Item1}×{tuple.Item2} {((num > 0) ? (num + "Hz") : string.Empty)}".Trim()) : (Ok: false, Detail: $"系统只切到了 {tuple.Item1}×{tuple.Item2}");
				}
				IL_02c0:
				return (Ok: false, Detail: item);
			}
		}
	}

	public static (bool Ok, string Detail) Restore(string deviceName)
	{
		lock (Gate)
		{
			if (!_saved.HasValue)
			{
				return (Ok: true, Detail: "没改过分辨率");
			}
			DEVMODE devMode = _saved.Value;
			devMode.dmDeviceName = deviceName;
			devMode.dmSize = (short)Marshal.SizeOf<DEVMODE>();
			int num = ChangeDisplaySettingsExW(deviceName, ref devMode, IntPtr.Zero, 1u, IntPtr.Zero);
			_saved = null;
			_savedDevice = null;
			if (num != 0)
			{
				return (Ok: false, Detail: $"还原分辨率失败，代码 {num}");
			}
			(int, int) tuple = Current(deviceName);
			return (Ok: true, Detail: $"已还原 {tuple.Item1}×{tuple.Item2}");
		}
	}

	private static DEVMODE NewDevMode()
	{
		DEVMODE result = default(DEVMODE);
		result.dmDeviceName = string.Empty;
		result.dmFormName = string.Empty;
		result.dmSize = (short)Marshal.SizeOf<DEVMODE>();
		return result;
	}
}

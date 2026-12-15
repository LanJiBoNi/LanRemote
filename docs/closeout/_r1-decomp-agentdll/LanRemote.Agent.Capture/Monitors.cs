using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using LanRemote.Agent.SystemTools;
using LanRemote.Shared;

namespace LanRemote.Agent.Capture;

public static class Monitors
{
	private struct RECT
	{
		public int Left;

		public int Top;

		public int Right;

		public int Bottom;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct MONITORINFOEX
	{
		public int cbSize;

		public RECT rcMonitor;

		public RECT rcWork;

		public uint dwFlags;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
		public string szDevice;
	}

	private delegate bool MonitorEnumProc(nint hMonitor, nint hdc, ref RECT rect, nint data);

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

	private const uint MONITORINFOF_PRIMARY = 1u;

	private const uint ENUM_CURRENT_SETTINGS = uint.MaxValue;

	[DllImport("user32.dll")]
	private static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc callback, nint data);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFOEX info);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool EnumDisplaySettingsW(string deviceName, uint modeNum, ref DEVMODE devMode);

	private static int CurrentRefreshHz(string deviceName)
	{
		try
		{
			DEVMODE dEVMODE = default(DEVMODE);
			dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
			DEVMODE devMode = dEVMODE;
			if (EnumDisplaySettingsW(deviceName, uint.MaxValue, ref devMode))
			{
				uint dmDisplayFrequency = devMode.dmDisplayFrequency;
				if (dmDisplayFrequency != 0 && dmDisplayFrequency < 1000)
				{
					return (int)devMode.dmDisplayFrequency;
				}
			}
		}
		catch
		{
		}
		return 0;
	}

	public static List<MonitorInfo> Enumerate()
	{
		List<MonitorInfo> result = new List<MonitorInfo>();
		MonitorEnumProc monitorEnumProc = delegate(nint hMonitor, nint hdc, ref RECT rect, nint data)
		{
			MONITORINFOEX mONITORINFOEX = default(MONITORINFOEX);
			mONITORINFOEX.cbSize = Marshal.SizeOf<MONITORINFOEX>();
			MONITORINFOEX info = mONITORINFOEX;
			bool monitorInfoW = GetMonitorInfoW(hMonitor, ref info);
			RECT rECT = (monitorInfoW ? info.rcMonitor : rect);
			DpiReading.Reading reading = (monitorInfoW ? DpiReading.ReadOne(hMonitor, info.szDevice) : default(DpiReading.Reading));
			result.Add(new MonitorInfo
			{
				X = rECT.Left,
				Y = rECT.Top,
				Width = rECT.Right - rECT.Left,
				Height = rECT.Bottom - rECT.Top,
				Primary = (monitorInfoW && (info.dwFlags & 1) != 0),
				Hz = (monitorInfoW ? CurrentRefreshHz(info.szDevice) : 0),
				ScalePercent = reading.Percent,
				Dpi = reading.Dpi,
				Name = (monitorInfoW ? info.szDevice : $"DISPLAY{result.Count + 1}")
			});
			return true;
		};
		EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, monitorEnumProc, IntPtr.Zero);
		GC.KeepAlive(monitorEnumProc);
		if (result.Count == 0)
		{
			result.Add(new MonitorInfo
			{
				X = 0,
				Y = 0,
				Width = 1920,
				Height = 1080,
				Primary = true,
				Name = "PRIMARY"
			});
		}
		result = result.OrderByDescending((MonitorInfo m) => m.Primary).ToList();
		return result;
	}
}

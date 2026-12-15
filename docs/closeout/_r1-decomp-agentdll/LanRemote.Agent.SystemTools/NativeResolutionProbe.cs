using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using LanRemote.Agent.Capture;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.SystemTools;

public static class NativeResolutionProbe
{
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

	private const int ENUM_CURRENT_SETTINGS = -1;

	private const int ENUM_REGISTRY_SETTINGS = -2;

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

	public static NativeSnapshot? CapturePrimary()
	{
		List<MonitorInfo> source = Monitors.Enumerate();
		MonitorInfo monitorInfo = source.FirstOrDefault((MonitorInfo m) => m.Primary) ?? source.FirstOrDefault();
		if (monitorInfo == null)
		{
			return null;
		}
		DEVMODE dEVMODE = default(DEVMODE);
		dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
		DEVMODE devMode = dEVMODE;
		dEVMODE = default(DEVMODE);
		dEVMODE.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
		DEVMODE devMode2 = dEVMODE;
		bool flag = EnumDisplaySettings(monitorInfo.Name, -2, ref devMode);
		bool flag2 = EnumDisplaySettings(monitorInfo.Name, -1, ref devMode2);
		if (!flag && !flag2)
		{
			return null;
		}
		DEVMODE dEVMODE2;
		string source2;
		if (flag)
		{
			dEVMODE2 = devMode;
			source2 = "registry";
			if (flag2 && (devMode.dmPelsWidth != devMode2.dmPelsWidth || devMode.dmPelsHeight != devMode2.dmPelsHeight))
			{
				Log.Warn($"原生分辨率快照：注册表 {devMode.dmPelsWidth}×{devMode.dmPelsHeight} 与当前会话 {devMode2.dmPelsWidth}×{devMode2.dmPelsHeight} 不一致，以注册表为准");
			}
		}
		else
		{
			dEVMODE2 = devMode2;
			source2 = "current";
		}
		if (dEVMODE2.dmPelsWidth == 0 || dEVMODE2.dmPelsHeight == 0)
		{
			return null;
		}
		return new NativeSnapshot((int)dEVMODE2.dmPelsWidth, (int)dEVMODE2.dmPelsHeight, (int)dEVMODE2.dmDisplayFrequency, monitorInfo.Name, source2, Environment.TickCount64);
	}
}

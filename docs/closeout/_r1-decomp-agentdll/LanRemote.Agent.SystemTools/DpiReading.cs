using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using LanRemote.Shared;
using Microsoft.Win32;

namespace LanRemote.Agent.SystemTools;

internal static class DpiReading
{
	public readonly record struct Reading(int Percent, int Dpi, string Source);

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

	private const int MDT_EFFECTIVE_DPI = 0;

	private const string DesktopKey = "Control Panel\\Desktop";

	private const string PerMonitorKey = "Control Panel\\Desktop\\PerMonitorSettings";

	[DllImport("user32.dll")]
	private static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc callback, nint data);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFOEX info);

	[DllImport("shcore.dll")]
	private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

	[DllImport("shcore.dll")]
	private static extern int GetScaleFactorForMonitor(nint hmonitor, out int scale);

	public static Dictionary<string, Reading> ReadAll()
	{
		Dictionary<string, Reading> result = new Dictionary<string, Reading>(StringComparer.OrdinalIgnoreCase);
		try
		{
			MonitorEnumProc monitorEnumProc = delegate(nint hMonitor, nint hdc, ref RECT rect, nint data)
			{
				MONITORINFOEX mONITORINFOEX = default(MONITORINFOEX);
				mONITORINFOEX.cbSize = Marshal.SizeOf<MONITORINFOEX>();
				MONITORINFOEX info = mONITORINFOEX;
				if (!GetMonitorInfoW(hMonitor, ref info) || string.IsNullOrEmpty(info.szDevice))
				{
					return true;
				}
				result[info.szDevice] = ReadOne(hMonitor, info.szDevice);
				return true;
			};
			EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, monitorEnumProc, IntPtr.Zero);
			GC.KeepAlive(monitorEnumProc);
		}
		catch (Exception ex)
		{
			Log.Warn("[DPI] 枚举显示器 DPI 失败（只读）：" + ex.Message);
		}
		return result;
	}

	public static Reading ReadOne(nint hMonitor, string? deviceName)
	{
		int num = 0;
		int num2 = 0;
		try
		{
			if (GetDpiForMonitor(hMonitor, 0, out var dpiX, out var _) == 0 && dpiX != 0)
			{
				num = (int)dpiX;
			}
		}
		catch
		{
		}
		try
		{
			if (GetScaleFactorForMonitor(hMonitor, out var scale) == 0 && scale > 0)
			{
				num2 = scale;
			}
		}
		catch
		{
		}
		if (num2 <= 0)
		{
			_ = string.Empty;
		}
		(int Percent, string Note) tuple = ReadRegistry(deviceName);
		int item = tuple.Percent;
		string item2 = tuple.Note;
		int percent = ((num2 > 0) ? num2 : ((num > 0) ? ((int)Math.Round((double)num * 100.0 / 96.0)) : item));
		List<string> list = new List<string>();
		if (num2 > 0)
		{
			list.Add("GetScaleFactorForMonitor");
		}
		if (num > 0)
		{
			list.Add("GetDpiForMonitor");
		}
		if (item2.Length > 0)
		{
			list.Add("注册表");
		}
		string text = ((list.Count == 0) ? "读不到" : string.Join("+", list));
		return new Reading(percent, num, text + ((item2.Length > 0) ? ("（" + item2 + "）") : string.Empty));
	}

	public static int PrimaryPercent(out string source)
	{
		source = "读不到";
		Dictionary<string, Reading> dictionary = ReadAll();
		if (dictionary.Count == 0)
		{
			return 0;
		}
		Reading reading = dictionary.Values.FirstOrDefault((Reading r) => r.Percent > 0);
		if (reading.Percent <= 0)
		{
			return 0;
		}
		source = reading.Source;
		return reading.Percent;
	}

	public static int PercentOf(string? deviceName)
	{
		Dictionary<string, Reading> dictionary = ReadAll();
		if (!string.IsNullOrEmpty(deviceName) && dictionary.TryGetValue(deviceName, out var value) && value.Percent > 0)
		{
			return value.Percent;
		}
		return dictionary.Values.FirstOrDefault((Reading x) => x.Percent > 0).Percent;
	}

	public static string DescribeAll()
	{
		Dictionary<string, Reading> dictionary = ReadAll();
		if (dictionary.Count == 0)
		{
			return "[DPI] FAIL：一块屏的 DPI 都没读到";
		}
		StringBuilder stringBuilder = new StringBuilder();
		foreach (var (value, reading2) in dictionary)
		{
			if (stringBuilder.Length > 0)
			{
				stringBuilder.AppendLine();
			}
			stringBuilder.Append((reading2.Percent > 0) ? $"[DPI] {value} 实读 scale={reading2.Percent}%（每屏 DPI={reading2.Dpi}，来源={reading2.Source}）" : $"[DPI] FAIL：{value} 缩放读不到（{reading2.Source}）");
		}
		return stringBuilder.ToString();
	}

	public static bool RefuseSet(int percent, out string detail)
	{
		string source;
		int value = PrimaryPercent(out source);
		detail = $"本版本禁止改被控端系统缩放（只读上报）：收到 {percent}%，当前实读 {value}%（{source}）" + "。要改请在被控端「设置 → 显示 → 缩放与布局」自己改；虚拟屏的参数只在虚拟屏上设，物理屏不动";
		Log.Warn("[DPI] FAIL：" + detail);
		return false;
	}

	public static bool NotifyResidualSnapshot(out string detail)
	{
		detail = string.Empty;
		try
		{
			string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote", "dpi-snapshot.txt");
			if (!File.Exists(text))
			{
				return false;
			}
			string text2 = text + $".found-{DateTime.Now:yyyyMMdd-HHmmss}";
			try
			{
				File.Move(text, text2, overwrite: true);
			}
			catch
			{
			}
			string source;
			int value = PrimaryPercent(out source);
			detail = $"发现历史遗留 DPI 快照（上一版本曾改过系统缩放），已改名为 {Path.GetFileName(text2)}；本版本不做任何 DPI 写入。当前实读缩放 {value}%（{source}）" + "——若现场仍是你不想要的 200%，请在被控端「设置 → 显示」手动改回";
			Log.Warn("[DPI] " + detail);
			return true;
		}
		catch (Exception ex)
		{
			detail = "检查 DPI 快照失败：" + ex.Message;
			Log.Warn("[DPI] " + detail);
			return false;
		}
	}

	private static (int Percent, string Note) ReadRegistry(string? deviceName)
	{
		try
		{
			using RegistryKey registryKey = Registry.CurrentUser.OpenSubKey("Control Panel\\Desktop", writable: false);
			int value = ((registryKey?.GetValue("Win8DpiScaling") is int num) ? num : (-1));
			int num3 = ((registryKey?.GetValue("LogPixels") is int num2) ? num2 : 0);
			using RegistryKey registryKey2 = Registry.CurrentUser.OpenSubKey("Control Panel\\Desktop\\PerMonitorSettings", writable: false);
			if (registryKey2 == null)
			{
				return (Percent: 0, Note: (num3 > 0) ? $"LogPixels={num3}" : string.Empty);
			}
			int num4 = 0;
			string text = string.Empty;
			string[] subKeyNames = registryKey2.GetSubKeyNames();
			foreach (string text2 in subKeyNames)
			{
				using RegistryKey registryKey3 = registryKey2.OpenSubKey(text2, writable: false);
				if (registryKey3?.GetValue("DpiValue") is int num5)
				{
					int num6 = IndexToPercent(num5);
					bool flag = !string.IsNullOrEmpty(deviceName) && text2.Contains(ShortName(deviceName), StringComparison.OrdinalIgnoreCase);
					if (num6 > 0 && (flag || num4 == 0))
					{
						num4 = num6;
						text = $"PerMonitorSettings[{text2}] DpiValue={num5}→{num6}%";
					}
				}
			}
			if (text.Length == 0)
			{
				text = $"Win8DpiScaling={value} LogPixels={num3}";
			}
			return (Percent: num4, Note: text);
		}
		catch
		{
			return (Percent: 0, Note: string.Empty);
		}
	}

	private static int IndexToPercent(int index)
	{
		int num = (index + 6) * 25;
		if (num < 100 || num > 500)
		{
			return 0;
		}
		return num;
	}

	private static string ShortName(string deviceName)
	{
		return deviceName.Replace("\\\\.\\", string.Empty, StringComparison.Ordinal);
	}
}

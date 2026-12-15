using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LanRemote.Agent.Capture;
using LanRemote.Shared;

namespace LanRemote.Agent.SystemTools;

public static class DisplayProbe
{
	private static readonly (int W, int H)[] Tiers = new(int, int)[4]
	{
		(3440, 1440),
		(3840, 1600),
		(5120, 2880),
		(7680, 4320)
	};

	public static int Run(string[] args)
	{
		string text = ValueOf(args, "--probe-out");
		List<string> lines = new List<string>();
		Emit("=== LanRemote 分辨率链路体检（只读：不切模式、不改配置、不监听端口）===");
		Emit($"机器：{Environment.MachineName}  时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
		List<MonitorInfo> list = Monitors.Enumerate();
		foreach (MonitorInfo item in list)
		{
			Emit($"[显示] {item.Name} {item.Width}×{item.Height}@{item.Hz}Hz 主屏={item.Primary}");
		}
		MonitorInfo monitorInfo = list.FirstOrDefault((MonitorInfo m) => m.Primary) ?? list.FirstOrDefault();
		string detail;
		List<(int, int, int)> list2 = VddModeSource.Parse(Env("LR_VDD_CONFIG", "C:\\VirtualDisplayDriver\\vdd_settings.xml"), out detail);
		Emit("[模式表] " + detail);
		if (list2.Count > 0)
		{
			Emit("[模式表] 明细：" + string.Join(", ", list2.Select<(int, int, int), string>(((int W, int H, int Hz) m) => $"{m.W}×{m.H}@{m.Hz}")));
		}
		(int, int)[] tiers = Tiers;
		for (int i = 0; i < tiers.Length; i++)
		{
			(int, int) tuple = tiers[i];
			int w = tuple.Item1;
			int h = tuple.Item2;
			bool flag = list2.Any<(int, int, int)>(((int W, int H, int Hz) m) => m.W == w && m.H == h);
			Emit($"[切档] 体检 请求 {w}×{h} → 模式存在={(flag ? "是" : "否")}" + (flag ? " → 可直接切（真机切档时会打 rc/读回/编码三行）" : " → 切档时会先 [补档]（改 vdd_settings.xml + 重启驱动实例），补档后仍没有就如实 FAIL"));
		}
		if (monitorInfo != null)
		{
			int width = monitorInfo.Width;
			int height = monitorInfo.Height;
			Emit($"[编码尺寸] 屏={monitorInfo.Width}×{monitorInfo.Height} → 编码={width}×{height}（锁定=False，锁定档=0×0，请求=0×0，屏刷新={monitorInfo.Hz}Hz）");
			Emit($"[渲染面] 编码 {width}×{height} → 渲染 {width}×{height}（1:1 不缩放）");
			int num = 120;
			int value = ((monitorInfo.Hz > 0) ? Math.Min(num, monitorInfo.Hz) : num);
			if (monitorInfo.Hz > 0 && num > monitorInfo.Hz)
			{
				Emit($"[帧率] FAIL：请求 {num}fps 高于屏幕实际刷新率 {monitorInfo.Hz}Hz → 按 {value}fps 起流");
			}
			else
			{
				Emit($"[帧率] 请求 {num}fps ≤ 屏刷新 {((monitorInfo.Hz > 0) ? monitorInfo.Hz.ToString() : "未知")}Hz → 按 {value}fps 起流");
			}
		}
		else
		{
			Emit("[显示] FAIL：一块屏都没枚举到");
		}
		Emit($"[输出] 虚拟屏在位={VirtualScreen.Active} 已确认={VirtualScreen.Confirmed} 设备={VirtualScreen.VirtualDeviceName ?? "未识别"}");
		Emit("=== 体检结束（真机切档请在被控端选一档分辨率，然后 grep [切档]/[编码尺寸]/[补档]/[降级]）===");
		if (!string.IsNullOrWhiteSpace(text))
		{
			try
			{
				File.WriteAllLines(text, lines);
				Console.WriteLine("已写入 " + text);
			}
			catch (Exception ex)
			{
				Console.WriteLine("写 " + text + " 失败：" + ex.Message);
			}
		}
		return 0;
		void Emit(string s)
		{
			lines.Add(s);
			Console.WriteLine(s);
		}
	}

	private static string Env(string name, string fallback)
	{
		string environmentVariable = Environment.GetEnvironmentVariable(name);
		if (!string.IsNullOrWhiteSpace(environmentVariable))
		{
			return environmentVariable;
		}
		return fallback;
	}

	private static string? ValueOf(string[] args, string flag)
	{
		int num = Array.IndexOf(args, flag);
		if (num < 0 || num + 1 >= args.Length)
		{
			return null;
		}
		return args[num + 1];
	}
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace LanRemote.Shared;

public sealed class DisplayInfoMessage
{
	public int ActiveMonitor { get; init; }

	public List<MonitorInfo> Monitors { get; init; } = new List<MonitorInfo>();


	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(64);
		spanWriter.U8((byte)Math.Clamp(ActiveMonitor, 0, 255));
		spanWriter.U8((byte)Math.Min(Monitors.Count, 16));
		foreach (MonitorInfo item in Monitors.Take(16))
		{
			item.Write(spanWriter);
		}
		return spanWriter.ToArray();
	}

	public static DisplayInfoMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader r = new SpanReader(payload);
		int activeMonitor = r.U8();
		int num = r.U8();
		List<MonitorInfo> list = new List<MonitorInfo>(num);
		for (int i = 0; i < num; i++)
		{
			list.Add(MonitorInfo.Read(ref r));
		}
		return new DisplayInfoMessage
		{
			ActiveMonitor = activeMonitor,
			Monitors = list
		};
	}
}

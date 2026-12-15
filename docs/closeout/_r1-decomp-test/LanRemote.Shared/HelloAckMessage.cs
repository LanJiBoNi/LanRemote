using System;
using System.Collections.Generic;

namespace LanRemote.Shared;

public sealed class HelloAckMessage
{
	public HelloStatus Status { get; set; }

	public bool Encrypted { get; set; } = true;


	public string HostName { get; set; } = string.Empty;


	public VideoCodec Codec { get; set; }

	public int ActiveMonitor { get; set; }

	public int Fps { get; set; }

	public List<MonitorInfo> Monitors { get; set; } = new List<MonitorInfo>();


	public string Message { get; set; } = string.Empty;


	public AgentCapabilities Capabilities { get; set; }

	public string DeviceId { get; set; } = string.Empty;


	public long BuildTicksUtc { get; set; }

	public string AppVersion { get; set; } = string.Empty;


	public string ClientPackagePath { get; set; } = string.Empty;


	public long ClientPackageSize { get; set; }

	public int ScalePercent { get; set; }

	public bool ClockAligned { get; set; }

	public int ClockOffsetMs { get; set; }

	public bool HasClockAlignment { get; set; }

	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(160);
		spanWriter.U8((byte)Status);
		spanWriter.U8(Encrypted ? ((byte)1) : ((byte)0));
		spanWriter.Str(HostName);
		spanWriter.U8((byte)Codec);
		spanWriter.U8((byte)ActiveMonitor);
		spanWriter.U8((byte)Math.Clamp(Fps, 1, 240));
		spanWriter.U8((byte)Monitors.Count);
		foreach (MonitorInfo monitor in Monitors)
		{
			monitor.Write(spanWriter);
		}
		spanWriter.Str(Message);
		spanWriter.U16((ushort)Capabilities);
		spanWriter.Str(DeviceId ?? string.Empty);
		spanWriter.I64(BuildTicksUtc);
		spanWriter.Str(AppVersion ?? string.Empty);
		spanWriter.Str(ClientPackagePath ?? string.Empty);
		spanWriter.I64(ClientPackageSize);
		spanWriter.U16((ushort)Math.Clamp(ScalePercent, 0, 600));
		spanWriter.U8(ClockAligned ? ((byte)1) : ((byte)0));
		spanWriter.I32(ClockOffsetMs);
		foreach (MonitorInfo monitor2 in Monitors)
		{
			monitor2.WriteTail(spanWriter);
		}
		return spanWriter.ToArray();
	}

	public static HelloAckMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader r = new SpanReader(payload);
		HelloAckMessage helloAckMessage = new HelloAckMessage
		{
			Status = (HelloStatus)r.U8(),
			Encrypted = (r.U8() != 0),
			HostName = r.Str(),
			Codec = (VideoCodec)r.U8(),
			ActiveMonitor = r.U8(),
			Fps = r.U8()
		};
		int num = r.U8();
		for (int i = 0; i < num; i++)
		{
			helloAckMessage.Monitors.Add(MonitorInfo.Read(ref r));
		}
		helloAckMessage.Message = r.Str();
		if (r.Remaining >= 2)
		{
			helloAckMessage.Capabilities = (AgentCapabilities)r.U16();
		}
		if (r.Remaining >= 2)
		{
			helloAckMessage.DeviceId = r.Str();
		}
		if (r.Remaining >= 8)
		{
			helloAckMessage.BuildTicksUtc = r.I64();
		}
		if (r.Remaining >= 2)
		{
			helloAckMessage.AppVersion = r.Str();
		}
		if (r.Remaining >= 2)
		{
			helloAckMessage.ClientPackagePath = r.Str();
		}
		if (r.Remaining >= 8)
		{
			helloAckMessage.ClientPackageSize = r.I64();
		}
		if (r.Remaining >= 2)
		{
			helloAckMessage.ScalePercent = r.U16();
		}
		if (r.Remaining >= 1)
		{
			helloAckMessage.ClockAligned = r.U8() != 0;
			helloAckMessage.HasClockAlignment = true;
			if (r.Remaining >= 4)
			{
				helloAckMessage.ClockOffsetMs = r.I32();
			}
		}
		if (r.Remaining >= helloAckMessage.Monitors.Count * 6)
		{
			for (int j = 0; j < helloAckMessage.Monitors.Count; j++)
			{
				MonitorInfo.ReadTail(ref r, helloAckMessage.Monitors[j]);
			}
		}
		return helloAckMessage;
	}
}

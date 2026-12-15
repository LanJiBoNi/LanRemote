using System;

namespace LanRemote.Shared;

public sealed class HelloMessage
{
	public ushort Version { get; set; } = 1;


	public byte MonitorIndex { get; set; }

	public VideoCodec PreferredCodec { get; set; } = VideoCodec.H264;


	public byte MaxFps { get; set; } = 60;


	public byte Flags { get; set; } = 1;


	public byte[] Response { get; set; } = new byte[32];


	public long ClientTicksMs { get; set; }

	public string AppVersion { get; set; } = string.Empty;


	public byte[] Serialize()
	{
		SpanWriter spanWriter = new SpanWriter(56);
		spanWriter.U16(Version);
		spanWriter.U8(MonitorIndex);
		spanWriter.U8((byte)PreferredCodec);
		spanWriter.U8(MaxFps);
		spanWriter.U8(Flags);
		spanWriter.Bytes(Response);
		if (ClientTicksMs > 0)
		{
			spanWriter.I64(ClientTicksMs);
		}
		spanWriter.Str(AppVersion ?? string.Empty);
		return spanWriter.ToArray();
	}

	public static HelloMessage Parse(ReadOnlySpan<byte> payload)
	{
		SpanReader spanReader = new SpanReader(payload);
		HelloMessage helloMessage = new HelloMessage
		{
			Version = spanReader.U16(),
			MonitorIndex = spanReader.U8(),
			PreferredCodec = (VideoCodec)spanReader.U8(),
			MaxFps = spanReader.U8(),
			Flags = spanReader.U8(),
			Response = spanReader.Bytes(32).ToArray()
		};
		if (spanReader.Remaining >= 8)
		{
			helloMessage.ClientTicksMs = spanReader.I64();
		}
		if (spanReader.Remaining >= 2)
		{
			helloMessage.AppVersion = spanReader.Str();
		}
		return helloMessage;
	}
}

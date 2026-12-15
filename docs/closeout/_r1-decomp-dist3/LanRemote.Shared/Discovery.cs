using System;
using System.Text;

namespace LanRemote.Shared;

public static class Discovery
{
	public sealed class Beacon
	{
		public Guid DeviceId { get; init; }

		public string Name { get; init; } = string.Empty;


		public int Port { get; init; }

		public int Fps { get; init; }

		public AgentCapabilities Capabilities { get; init; }

		public int ScreenWidth { get; init; }

		public int ScreenHeight { get; init; }

		public long UptimeSeconds { get; init; }

		public string Address { get; set; } = string.Empty;

	}

	public const int Port = 8769;

	public const string BroadcastAddress = "255.255.255.255";

	private const string Magic = "LRDISCO1";

	public const byte Version = 1;

	public static byte[] Build(Guid deviceId, string name, int port, int fps, AgentCapabilities capabilities, int screenWidth, int screenHeight, long uptimeSeconds)
	{
		string text = (name ?? string.Empty).Trim();
		if (text.Length > 48)
		{
			text = text.Substring(0, 48);
		}
		SpanWriter spanWriter = new SpanWriter(text.Length * 3 + 64);
		spanWriter.Str("LRDISCO1");
		spanWriter.U8(1);
		spanWriter.Blob(deviceId.ToByteArray());
		spanWriter.Str(text);
		spanWriter.U16((ushort)Math.Clamp(port, 0, 65535));
		spanWriter.U16((ushort)Math.Clamp(fps, 0, 1000));
		spanWriter.U16((ushort)capabilities);
		spanWriter.U16((ushort)Math.Clamp(screenWidth, 0, 65535));
		spanWriter.U16((ushort)Math.Clamp(screenHeight, 0, 65535));
		spanWriter.U32((uint)Math.Clamp(uptimeSeconds, 0L, 4294967295L));
		return spanWriter.ToArray();
	}

	public static bool TryParse(ReadOnlySpan<byte> data, out Beacon beacon)
	{
		beacon = new Beacon();
		try
		{
			SpanReader spanReader = new SpanReader(data);
			if (spanReader.Str() != "LRDISCO1")
			{
				return false;
			}
			if (spanReader.U8() != 1)
			{
				return false;
			}
			ReadOnlySpan<byte> readOnlySpan = spanReader.Blob();
			if (readOnlySpan.Length != 16)
			{
				return false;
			}
			string name = spanReader.Str();
			int port = spanReader.U16();
			int fps = spanReader.U16();
			AgentCapabilities capabilities = (AgentCapabilities)spanReader.U16();
			int screenWidth = spanReader.U16();
			int screenHeight = spanReader.U16();
			long uptimeSeconds = spanReader.U32();
			beacon = new Beacon
			{
				DeviceId = new Guid(readOnlySpan.ToArray()),
				Name = name,
				Port = port,
				Fps = fps,
				Capabilities = capabilities,
				ScreenWidth = screenWidth,
				ScreenHeight = screenHeight,
				UptimeSeconds = uptimeSeconds
			};
			return true;
		}
		catch
		{
			return false;
		}
	}

	public static string BuildShareCode(string host, int port, string token)
	{
		return $"{host}:{port}/{Auth.Normalize(token)}";
	}

	public static (string Host, int Port, string Token) ParseShareCode(string input, string fallbackHost, int fallbackPort)
	{
		string text = (input ?? string.Empty).Trim();
		if (text.Length == 0)
		{
			return (Host: fallbackHost, Port: fallbackPort, Token: string.Empty);
		}
		string item = fallbackHost;
		int item2 = fallbackPort;
		string text2 = string.Empty;
		int num = text.IndexOf("://", StringComparison.Ordinal);
		if (num > 0)
		{
			string text3 = text;
			int num2 = num + 3;
			text = text3.Substring(num2, text3.Length - num2);
		}
		int num3 = text.IndexOf('@');
		if (num3 > 0 && num3 < text.Length - 1)
		{
			text2 = text.Substring(0, num3);
			string text3 = text;
			int num2 = num3 + 1;
			text = text3.Substring(num2, text3.Length - num2);
		}
		int num4 = text.IndexOf('/');
		if (num4 >= 0)
		{
			if (num4 < text.Length - 1)
			{
				string text3 = text;
				int num2 = num4 + 1;
				text2 = text3.Substring(num2, text3.Length - num2);
			}
			text = text.Substring(0, num4);
		}
		if (text.Length > 0)
		{
			int num5 = text.LastIndexOf(':');
			if (num5 > 0)
			{
				string text3 = text;
				int num2 = num5 + 1;
				if (int.TryParse(text3.Substring(num2, text3.Length - num2), out var result) && result > 0 && result <= 65535)
				{
					item = text.Substring(0, num5);
					item2 = result;
					goto IL_0153;
				}
			}
			if (LooksLikeAddress(text))
			{
				item = text;
			}
			else if (text2.Length == 0)
			{
				text2 = text;
			}
		}
		goto IL_0153;
		IL_0153:
		return (Host: item, Port: item2, Token: Auth.Normalize(text2));
	}

	private static bool LooksLikeAddress(string text)
	{
		if (!text.Contains('.') && !text.Equals("localhost", StringComparison.OrdinalIgnoreCase))
		{
			return text.Contains(':');
		}
		return true;
	}

	public static string LocalMachineName()
	{
		try
		{
			return Environment.MachineName;
		}
		catch
		{
			return "Unknown";
		}
	}

	public static int Utf8Length(string text)
	{
		return Encoding.UTF8.GetByteCount(text ?? string.Empty);
	}
}

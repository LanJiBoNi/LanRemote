using System;

namespace LanRemote.Shared.Video;

public static class VirtualScreenMatcher
{
	public static bool IsVirtual(string? deviceId, string? deviceString)
	{
		string text = (deviceId ?? string.Empty).ToUpperInvariant();
		string text2 = (deviceString ?? string.Empty).ToUpperInvariant();
		if (!text.Contains("MTT", StringComparison.Ordinal) && !text.Contains("VDD", StringComparison.Ordinal) && !text2.Contains("VDD", StringComparison.Ordinal))
		{
			return text2.Contains("VIRTUAL DISPLAY DRIVER", StringComparison.Ordinal);
		}
		return true;
	}
}

using System;

namespace LanRemote.Shared;

public static class VersionStamp
{
	public const string Version = "1.1.11";

	public static string Display => "v1.1.11";

	public static string Normalize(string? text)
	{
		string text2 = (text ?? string.Empty).Trim();
		if (!text2.StartsWith("v", StringComparison.OrdinalIgnoreCase))
		{
			return text2;
		}
		string text3 = text2;
		return text3.Substring(1, text3.Length - 1).Trim();
	}

	public static string DisplayOf(string? text)
	{
		string text2 = Normalize(text);
		if (text2.Length != 0)
		{
			return "v" + text2;
		}
		return "未知版本";
	}

	public static int Compare(string? left, string? right)
	{
		string text = Normalize(left);
		string text2 = Normalize(right);
		if (text.Length == 0 || text2.Length == 0)
		{
			return string.CompareOrdinal(text, text2);
		}
		if (System.Version.TryParse(text, out Version result) && System.Version.TryParse(text2, out Version result2))
		{
			return result.CompareTo(result2);
		}
		return string.CompareOrdinal(text, text2);
	}

	public static bool Same(string? left, string? right)
	{
		string text = Normalize(left);
		string text2 = Normalize(right);
		if (text.Length == 0 || text2.Length == 0)
		{
			return false;
		}
		if (!(text == text2))
		{
			return Compare(text, text2) == 0;
		}
		return true;
	}
}

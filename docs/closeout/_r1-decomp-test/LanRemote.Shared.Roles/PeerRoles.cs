using System;

namespace LanRemote.Shared.Roles;

public static class PeerRoles
{
	public const string ControllerArgument = "controller";

	public const string ControlledArgument = "controlled";

	public static bool TryParse(string? text, out PeerRole role)
	{
		role = PeerRole.Controller;
		if (string.IsNullOrWhiteSpace(text))
		{
			return false;
		}
		switch (text.Trim().ToLowerInvariant())
		{
		case "controller":
		case "client":
		case "master":
		case "主控":
		case "主控端":
		case "control":
			role = PeerRole.Controller;
			return true;
		case "controlled":
		case "被控":
		case "被控端":
		case "agent":
		case "slave":
		case "host":
			role = PeerRole.Controlled;
			return true;
		default:
			return false;
		}
	}

	public static string ToArgument(PeerRole role)
	{
		if (role != 0)
		{
			return "controlled";
		}
		return "controller";
	}

	public static string DisplayName(PeerRole role)
	{
		if (role != 0)
		{
			return "被控端";
		}
		return "主控端";
	}

	public static string? ReadFromArguments(string[]? args)
	{
		if (args == null)
		{
			return null;
		}
		for (int i = 0; i < args.Length; i++)
		{
			string text = args[i];
			if (text.StartsWith("--role=", StringComparison.OrdinalIgnoreCase))
			{
				string text2 = text;
				int length = "--role=".Length;
				return text2.Substring(length, text2.Length - length);
			}
			if (text.Equals("--role", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
			{
				return args[i + 1];
			}
		}
		return null;
	}
}

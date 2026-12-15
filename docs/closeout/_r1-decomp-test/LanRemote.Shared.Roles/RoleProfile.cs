using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanRemote.Shared.Roles;

public sealed class RoleProfile
{
	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		WriteIndented = true,
		Converters = { (JsonConverter)new JsonStringEnumConverter() }
	};

	public PeerRole Role { get; set; }

	public string Name { get; set; } = Environment.MachineName;


	public int Port { get; set; } = 8765;


	public string? LastHost { get; set; }

	[JsonIgnore]
	public string Path { get; private set; } = DefaultPath();


	public static string DefaultPath()
	{
		return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote", "role.json");
	}

	public static RoleProfile Load(string? path, out string? error)
	{
		error = null;
		string text = path ?? DefaultPath();
		try
		{
			if (!File.Exists(text))
			{
				return new RoleProfile
				{
					Path = text
				};
			}
			RoleProfile? obj = JsonSerializer.Deserialize<RoleProfile>(File.ReadAllText(text), JsonOptions) ?? new RoleProfile();
			obj.Path = text;
			return obj;
		}
		catch (Exception ex) when (((ex is IOException || ex is JsonException || ex is UnauthorizedAccessException) ? 1 : 0) != 0)
		{
			error = "读取身份档案失败（" + text + "）：" + ex.Message;
			return new RoleProfile
			{
				Path = text
			};
		}
	}

	public bool Save(string? path = null)
	{
		string path2 = path ?? Path ?? DefaultPath();
		try
		{
			string directoryName = System.IO.Path.GetDirectoryName(path2);
			if (!string.IsNullOrEmpty(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			File.WriteAllText(path2, JsonSerializer.Serialize(this, JsonOptions));
			Path = path2;
			return true;
		}
		catch (Exception ex) when (((ex is IOException || ex is UnauthorizedAccessException) ? 1 : 0) != 0)
		{
			return false;
		}
	}

	public static RoleProfile Resolve(string[]? args, out string? warning)
	{
		warning = null;
		string error;
		RoleProfile roleProfile = Load(null, out error);
		warning = error;
		string text = PeerRoles.ReadFromArguments(args);
		if (text == null)
		{
			return roleProfile;
		}
		if (PeerRoles.TryParse(text, out var role))
		{
			roleProfile.Role = role;
		}
		else
		{
			warning = "无法识别的角色 '" + text + "'，沿用档案里的 " + PeerRoles.DisplayName(roleProfile.Role);
		}
		return roleProfile;
	}
}

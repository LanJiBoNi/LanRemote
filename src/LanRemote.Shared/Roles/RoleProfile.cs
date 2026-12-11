using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanRemote.Shared.Roles;

/// <summary>
/// 本机身份档案：这台机器是主控端还是被控端、叫什么名字、默认端口、上次连过谁。
///
/// 落盘位置：<c>%LOCALAPPDATA%\LanRemote\role.json</c>（按用户隔离，服务模式走 SYSTEM 目录）。
/// 作用：让"这台机是什么身份"成为可查询、可审计的事实，而不是靠"启动哪个 exe"来暗示。
/// 这是角色互调的地基（见 docs/architecture/SPEC.md §5）：先把身份从可执行文件里解耦出来。
/// </summary>
public sealed class RoleProfile
{
    /// <summary>本机角色。默认主控端，因为首次运行几乎都是"我要去连别人"。</summary>
    public PeerRole Role { get; set; } = PeerRole.Controller;

    /// <summary>本机显示名（发现广播、日志、设备列表用）。</summary>
    public string Name { get; set; } = Environment.MachineName;

    /// <summary>被控端监听端口。</summary>
    public int Port { get; set; } = 8765;

    /// <summary>最近一次连接的目标（主控端用）。</summary>
    public string? LastHost { get; set; }

    [JsonIgnore]
    public string Path { get; private set; } = DefaultPath();

    public static string DefaultPath() => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote", "role.json");

    /// <summary>读取档案；文件不存在或损坏时返回默认值，并在 <paramref name="error"/> 里说明原因。</summary>
    public static RoleProfile Load(string? path, out string? error)
    {
        error = null;
        string file = path ?? DefaultPath();

        try
        {
            if (!File.Exists(file)) return new RoleProfile { Path = file };

            string json = File.ReadAllText(file);
            var profile = JsonSerializer.Deserialize<RoleProfile>(json, JsonOptions) ?? new RoleProfile();
            profile.Path = file;
            return profile;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 配置坏了不能拦住启动：退回默认值，但要留话给上层写日志
            error = $"读取身份档案失败（{file}）：{ex.Message}";
            return new RoleProfile { Path = file };
        }
    }

    /// <summary>写入档案。失败返回 false，不影响运行。</summary>
    public bool Save(string? path = null)
    {
        string file = path ?? Path ?? DefaultPath();

        try
        {
            string? dir = System.IO.Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            File.WriteAllText(file, JsonSerializer.Serialize(this, JsonOptions));
            Path = file;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>命令行优先、其次档案。<c>--role</c> 解析失败时写一条警告并沿用档案值。</summary>
    public static RoleProfile Resolve(string[]? args, out string? warning)
    {
        warning = null;
        var profile = Load(null, out string? loadError);
        warning = loadError;

        string? text = PeerRoles.ReadFromArguments(args);
        if (text == null) return profile;

        if (PeerRoles.TryParse(text, out var role))
        {
            profile.Role = role;
        }
        else
        {
            warning = $"无法识别的角色 '{text}'，沿用档案里的 {PeerRoles.DisplayName(profile.Role)}";
        }

        return profile;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };
}
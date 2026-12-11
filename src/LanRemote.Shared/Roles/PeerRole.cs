namespace LanRemote.Shared.Roles;

/// <summary>对端角色。同一份软件，靠这个值决定装载哪套能力。</summary>
public enum PeerRole
{
    /// <summary>主控端：连接、解码、呈现、采集本机输入。</summary>
    Controller = 0,

    /// <summary>被控端：抓屏、编码、注入远端输入。</summary>
    Controlled = 1,
}

/// <summary>
/// 角色文本解析与显示名（纯函数）。
///
/// 命令行、配置文件和日志都必须走这里，避免"controller / Controller / 主控"三套写法各自为政，
/// 也避免哪天手滑写成 "controll" 时静默退回默认角色——解析失败必须能看出来。
/// </summary>
public static class PeerRoles
{
    public const string ControllerArgument = "controller";
    public const string ControlledArgument = "controlled";

    /// <summary>解析角色文本，接受常见别名。空值返回 false，由调用方决定默认角色。</summary>
    public static bool TryParse(string? text, out PeerRole role)
    {
        role = PeerRole.Controller;
        if (string.IsNullOrWhiteSpace(text)) return false;

        switch (text.Trim().ToLowerInvariant())
        {
            case "controller":
            case "control":
            case "client":
            case "master":
            case "主控":
            case "主控端":
                role = PeerRole.Controller;
                return true;

            case "controlled":
            case "agent":
            case "host":
            case "slave":
            case "被控":
            case "被控端":
                role = PeerRole.Controlled;
                return true;

            default:
                return false;
        }
    }

    /// <summary>命令行参数取值（写配置文件、拼启动命令用）。</summary>
    public static string ToArgument(PeerRole role) =>
        role == PeerRole.Controller ? ControllerArgument : ControlledArgument;

    /// <summary>给人看的中文名。</summary>
    public static string DisplayName(PeerRole role) =>
        role == PeerRole.Controller ? "主控端" : "被控端";

    /// <summary>从命令行数组里取 <c>--role=xxx</c> 或 <c>--role xxx</c>，取不到返回 null。</summary>
    public static string? ReadFromArguments(string[]? args)
    {
        if (args == null) return null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];

            if (a.StartsWith("--role=", StringComparison.OrdinalIgnoreCase))
            {
                return a["--role=".Length..];
            }

            if (a.Equals("--role", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
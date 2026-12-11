using System.Text;

namespace LanRemote.Shared;

/// <summary>
/// 局域网自动发现：被控端每隔 1 秒往 8769 广播一个 beacon，控制端只要监听这个端口
/// 就能把"当前在线的电脑"列出来，不用手输 IP。
///
/// 广播里**不放连接码**——连接码是密钥，只存在控制端本地（最近连接记录）。
/// 发现列表只回答"谁在线、叫什么、在哪个地址"。
/// </summary>
public static class Discovery
{
    /// <summary>发现用的 UDP 端口（和视频/控制的 8765 不冲突，也不需要占用它）。</summary>
    public const int Port = 8769;

    /// <summary>广播目标地址。</summary>
    public const string BroadcastAddress = "255.255.255.255";

    /// <summary>beacon 里的标识串，用于丢弃端口上的无关流量。</summary>
    private const string Magic = "LRDISCO1";

    public const byte Version = 1;

    /// <summary>一台在线的被控端。</summary>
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

        /// <summary>收到这个 beacon 的源 IP（由接收方填，不在报文里）。</summary>
        public string Address { get; set; } = string.Empty;
    }

    public static byte[] Build(
        Guid deviceId,
        string name,
        int port,
        int fps,
        AgentCapabilities capabilities,
        int screenWidth,
        int screenHeight,
        long uptimeSeconds)
    {
        string safeName = (name ?? string.Empty).Trim();
        if (safeName.Length > 48) safeName = safeName[..48];

        var w = new SpanWriter(safeName.Length * 3 + 64);
        w.Str(Magic);
        w.U8(Version);
        w.Blob(deviceId.ToByteArray());
        w.Str(safeName);
        w.U16((ushort)Math.Clamp(port, 0, 65535));
        w.U16((ushort)Math.Clamp(fps, 0, 1000));
        w.U16((ushort)capabilities);
        w.U16((ushort)Math.Clamp(screenWidth, 0, 65535));
        w.U16((ushort)Math.Clamp(screenHeight, 0, 65535));
        w.U32((uint)Math.Clamp(uptimeSeconds, 0, uint.MaxValue));
        return w.ToArray();
    }

    public static bool TryParse(ReadOnlySpan<byte> data, out Beacon beacon)
    {
        beacon = new Beacon();

        try
        {
            var r = new SpanReader(data);
            if (r.Str() != Magic) return false;
            if (r.U8() != Version) return false;

            var idBytes = r.Blob();
            if (idBytes.Length != 16) return false;

            string name = r.Str();
            int port = r.U16();
            int fps = r.U16();
            var caps = (AgentCapabilities)r.U16();
            int width = r.U16();
            int height = r.U16();
            long uptime = r.U32();

            beacon = new Beacon
            {
                DeviceId = new Guid(idBytes.ToArray()),
                Name = name,
                Port = port,
                Fps = fps,
                Capabilities = caps,
                ScreenWidth = width,
                ScreenHeight = height,
                UptimeSeconds = uptime,
            };
            return true;
        }
        catch
        {
            // 端口上可能有别的程序，格式不对就当没收到
            return false;
        }
    }

    /// <summary>把主机名 + IP + 端口拼成一个可以直接贴进聊天窗口的"连接串"。</summary>
    public static string BuildShareCode(string host, int port, string token)
        => $"{host}:{port}/{Auth.Normalize(token)}";

    /// <summary>
    /// 解析用户粘贴的连接串。支持这些写法（都归一化到同一组参数）：
    /// <c>192.168.1.20:8765/TEST7777</c>、<c>192.168.1.20/TEST7777</c>、
    /// <c>TEST7777@192.168.1.20:8765</c>、只有 <c>TEST7777</c>（地址沿用当前输入）。
    /// </summary>
    public static (string Host, int Port, string Token) ParseShareCode(string input, string fallbackHost, int fallbackPort)
    {
        string text = (input ?? string.Empty).Trim();
        if (text.Length == 0) return (fallbackHost, fallbackPort, string.Empty);

        string host = fallbackHost;
        int port = fallbackPort;
        string token = string.Empty;

        // 去掉常见前缀，允许直接粘贴 "lanremote://host:port/token"
        int scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0) text = text[(scheme + 3)..];

        int at = text.IndexOf('@');
        if (at > 0 && at < text.Length - 1)
        {
            token = text[..at];
            text = text[(at + 1)..];
        }

        int slash = text.IndexOf('/');
        if (slash >= 0)
        {
            if (slash < text.Length - 1) token = text[(slash + 1)..];
            text = text[..slash];
        }

        if (text.Length > 0)
        {
            int colon = text.LastIndexOf(':');
            if (colon > 0 && int.TryParse(text[(colon + 1)..], out int parsedPort) && parsedPort > 0 && parsedPort <= 65535)
            {
                host = text[..colon];
                port = parsedPort;
            }
            else if (LooksLikeAddress(text))
            {
                host = text;
            }
            else if (token.Length == 0)
            {
                token = text;
            }
        }

        return (host, port, Auth.Normalize(token));
    }

    private static bool LooksLikeAddress(string text)
        => text.Contains('.') || text.Equals("localhost", StringComparison.OrdinalIgnoreCase) || text.Contains(':');

    /// <summary>本机设备名（控制端也用它来标注"这是本机"）。</summary>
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

    /// <summary>把 Name 转成 UTF-8 字节数，超出 beacon 容量时截断（防御异常机器名）。</summary>
    public static int Utf8Length(string text) => Encoding.UTF8.GetByteCount(text ?? string.Empty);
}

/// <summary>
/// 本机的稳定身份：第一次运行时生成一个 GUID 存到用户目录，之后一直复用。
/// 控制端靠它把"这台电脑"和最近连接记录对上（换了 IP 也认得）。
/// </summary>
public static class DeviceIdentity
{
    private static Guid? _cached;

    public static string FilePath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "device.id");
        }
    }

    public static Guid Get()
    {
        if (_cached.HasValue) return _cached.Value;

        try
        {
            string path = FilePath;
            if (File.Exists(path))
            {
                string text = File.ReadAllText(path).Trim();
                if (Guid.TryParse(text, out var saved))
                {
                    _cached = saved;
                    return saved;
                }
            }

            var created = Guid.NewGuid();
            File.WriteAllText(path, created.ToString());
            _cached = created;
            return created;
        }
        catch
        {
            // 写不进磁盘（权限/只读）就每次启动换一个 id，功能不受影响
            _cached = Guid.NewGuid();
            return _cached.Value;
        }
    }
}
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanRemote.Client.Net;

/// <summary>一台连过的电脑（只在控制端本地保存，连接码不参与局域网广播）。</summary>
public sealed class RecentDevice
{
    public string DeviceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 8765;

    /// <summary>内存中是可用的明文连接码；落盘时由 ProtectedTokenConverter 用 DPAPI 加密。</summary>
    [JsonConverter(typeof(ProtectedTokenConverter))]
    public string Token { get; set; } = string.Empty;

    public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public string Title => string.IsNullOrWhiteSpace(Name) ? Host : Name;

    /// <summary>界面上一律不写 IP:端口，只说"这台已经配过对了"，免得被人瞟一眼就抄走。</summary>
    [JsonIgnore]
    public string Detail => string.IsNullOrEmpty(Token) ? "局域网 · 还需连接码" : "局域网 · 已配对";

    [JsonIgnore]
    public string TimeText
    {
        get
        {
            var span = DateTime.UtcNow - LastUsedUtc;
            if (span.TotalMinutes < 1) return "刚刚连接";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} 分钟前";
            if (span.TotalHours < 24) return $"{(int)span.TotalHours} 小时前";
            if (span.TotalDays < 30) return $"{(int)span.TotalDays} 天前";
            return LastUsedUtc.ToLocalTime().ToString("yyyy-MM-dd");
        }
    }
}

/// <summary>控制端本地配置：最近连接 + 启动行为。</summary>
public sealed class ClientSettings
{
    /// <summary>启动时自动连上一次连过的电脑。</summary>
    public bool AutoConnectLast { get; set; } = true;

    /// <summary>信息面板吸附的角：LeftTop / RightTop / LeftBottom / RightBottom。</summary>
    public string InfoOverlayCorner { get; set; } = "LeftTop";

    /// <summary>信息面板不透明度（0.35–1.0）。</summary>
    public double InfoOverlayOpacity { get; set; } = 0.92;

    /// <summary>真彩 4:4:4（色度不抽样），码率约翻倍，默认关。</summary>
    public bool TrueColor { get; set; }

    /// <summary>
    /// 控制端虚拟音量（0–200%，100 = 原样）。只缩放"这边听到的"音频，
    /// 不碰被控端系统音量，所以不会把被控端弄出声、也不会影响它的静音状态。
    /// </summary>
    public double AudioVolume { get; set; } = 100;

    public List<RecentDevice> Recent { get; set; } = new();
}

/// <summary>
/// 读写 <c>%LOCALAPPDATA%\LanRemote\client.json</c>。
/// 只存最近 8 台，连接码用 Windows DPAPI 加密后保存（兼容读取旧版明文，下次保存自动加密）。
/// </summary>
public static class DeviceStore
{
    private const int MaxRecent = 8;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public static string FilePath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "client.json");
        }
    }

    public static ClientSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new ClientSettings();

            string json = File.ReadAllText(FilePath);
            var settings = JsonSerializer.Deserialize<ClientSettings>(json, JsonOptions);

            if (settings == null) return new ClientSettings();
            settings.Recent ??= new List<RecentDevice>();
            return settings;
        }
        catch
        {
            // 配置坏了不该阻止程序启动
            return new ClientSettings();
        }
    }

    public static void Save(ClientSettings settings)
    {
        try
        {
            if (settings.Recent.Count > MaxRecent)
            {
                settings.Recent = settings.Recent
                    .OrderByDescending(r => r.LastUsedUtc)
                    .Take(MaxRecent)
                    .ToList();
            }

            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch
        {
            // 写不进去（只读/权限）也不影响本次连接
        }
    }

    /// <summary>记一次成功连接：同一台设备（按 deviceId，其次 host:port）只保留一条。</summary>
    public static void Remember(ClientSettings settings, string? deviceId, string name, string host, int port, string token)
    {
        settings.Recent.RemoveAll(r =>
            (!string.IsNullOrEmpty(deviceId) && r.DeviceId == deviceId) ||
            (r.Host.Equals(host, StringComparison.OrdinalIgnoreCase) && r.Port == port));

        settings.Recent.Insert(0, new RecentDevice
        {
            DeviceId = deviceId ?? string.Empty,
            Name = name,
            Host = host,
            Port = port,
            Token = token,
            LastUsedUtc = DateTime.UtcNow,
        });

        Save(settings);
    }

    /// <summary>按设备 id 找已保存的连接码（自动发现里点"连接"时用）。</summary>
    public static RecentDevice? Find(ClientSettings settings, Guid deviceId)
        => settings.Recent.FirstOrDefault(r => r.DeviceId == deviceId.ToString());

    public static RecentDevice? Find(ClientSettings settings, string host, int port)
        => settings.Recent.FirstOrDefault(r =>
            r.Host.Equals(host, StringComparison.OrdinalIgnoreCase) && r.Port == port);
}
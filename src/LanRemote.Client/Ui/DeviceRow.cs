namespace LanRemote.Client.Ui;

/// <summary>设备页里"在线电脑"的一行（给 ListBox 的 DataTemplate 绑定）。</summary>
public sealed class DeviceRow
{
    public string Name { get; init; } = string.Empty;

    /// <summary>地址 + 分辨率，例如 <c>192.168.31.244:8765 · 3440×1440</c>。</summary>
    public string Detail { get; init; } = string.Empty;

    /// <summary>右侧小标签：本机 / 已保存连接码 / 双击连接。</summary>
    public string Tags { get; init; } = string.Empty;

    public string Address { get; init; } = string.Empty;

    public int Port { get; init; }

    public Guid DeviceId { get; init; }

    /// <summary>本地已经存过的连接码（没有就是空，连的时候要用户补）。</summary>
    public string Token { get; init; } = string.Empty;

    public bool IsLocal { get; init; }
}
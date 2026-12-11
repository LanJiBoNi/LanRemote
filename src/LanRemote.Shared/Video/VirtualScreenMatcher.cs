namespace LanRemote.Shared.Video;

/// <summary>
/// 虚拟屏识别纯谓词：只判"这一条显示输出像不像 MTT/VDD 虚拟屏"，不关心它在不在桌面拓扑里。
/// 之所以单独抽出来：2026-12-12 真机回归发现 FindVirtual 曾用 "必须已挂桌面" 过滤，
/// 而虚拟屏平时就是摘出桌面的（服务退出兜底/关屏都会摘），于是整条虚拟屏路径失效。
/// 判定规则逐字沿用原实现，只把"是否已挂桌面"从匹配条件降级为候选排序。
/// </summary>
public static class VirtualScreenMatcher
{
    /// <summary>
    /// 设备 ID 或设备描述里带 MTT / VDD / VIRTUAL DISPLAY DRIVER 即认为是虚拟屏候选。
    /// 注意：不能放宽到 "VIRTUAL DISPLAY"，否则会误命中 MuMu / GameViewer / Oray 这些
    /// 第三方虚拟显示适配器（MENGYAN 上共有 36 个这类输出）。
    /// </summary>
    /// <param name="deviceId">EnumDisplayDevices 的 DeviceID</param>
    /// <param name="deviceString">EnumDisplayDevices 的 DeviceString</param>
    public static bool IsVirtual(string? deviceId, string? deviceString)
    {
        string id = (deviceId ?? string.Empty).ToUpperInvariant();
        string name = (deviceString ?? string.Empty).ToUpperInvariant();
        return id.Contains("MTT", StringComparison.Ordinal)
            || id.Contains("VDD", StringComparison.Ordinal)
            || name.Contains("VDD", StringComparison.Ordinal)
            || name.Contains("VIRTUAL DISPLAY DRIVER", StringComparison.Ordinal);
    }
}

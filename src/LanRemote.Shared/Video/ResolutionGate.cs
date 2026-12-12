namespace LanRemote.Shared.Video;

/// <summary>
/// 分辨率门控判定结果：本次请求允许的拓扑路径。
/// </summary>
public enum ResolutionGateResult
{
    /// <summary>目标 == 原生像素尺寸：允许物理屏直采，不进虚拟屏、不断物理输出。</summary>
    DirectPhysical,

    /// <summary>目标 != 原生（含等比缩放档）：必须 TryEnter 虚拟屏 + 物理输出 inactive。</summary>
    VirtualRequired,

    /// <summary>无可用快照：保守按虚拟屏路径，日志标注 native=unknown。</summary>
    NativeUnknown,
}

/// <summary>
/// 会话级物理主输出原生分辨率快照（只读结构，不落协议、不写注册表）。
/// 只存像素宽高 + GDI 设备名 + 来源 + 采集时刻；DPI 缩放百分比不纳入快照。
/// </summary>
/// <param name="NativeW">原生像素宽</param>
/// <param name="NativeH">原生像素高</param>
/// <param name="NativeRefreshHz">原生刷新率（不参与门控判定，仅留档）</param>
/// <param name="DeviceName">GDI 设备名（\\.\DISPLAY1 之类）</param>
/// <param name="Source">来源：registry | current</param>
/// <param name="CapturedAtTicks">采集时刻（Environment.TickCount64）</param>
public sealed record NativeSnapshot(
    int NativeW,
    int NativeH,
    int NativeRefreshHz,
    string DeviceName,
    string Source,
    long CapturedAtTicks);

/// <summary>
/// 分辨率门控纯谓词：只决定"走哪条路径"，不直接执行 CCD；执行仍归 VirtualScreen.TryEnter/ApplyActiveMode/TryExit。
/// </summary>
public static class ResolutionGate
{
    /// <summary>
    /// 判定本次请求允许的拓扑路径。
    /// 等值判定用像素宽高严格相等，不做比例容差；刷新率、DPI 缩放百分比一律不参与判定。
    /// </summary>
    /// <param name="targetW">请求目标像素宽</param>
    /// <param name="targetH">请求目标像素高</param>
    /// <param name="native">原生快照；null 表示无快照</param>
    /// <param name="virtualActive">当前虚拟屏是否已激活（仅留作路径选择参考，不改变 gate 标签）</param>
    /// <param name="reason">判定原因，便于日志 grep</param>
    public static ResolutionGateResult Classify(
        int targetW,
        int targetH,
        NativeSnapshot? native,
        bool virtualActive,
        out string reason)
    {
        if (native is null)
        {
            reason = "no-native-snapshot";
            return ResolutionGateResult.NativeUnknown;
        }

        if (targetW == native.NativeW && targetH == native.NativeH)
        {
            reason = "target==native";
            return ResolutionGateResult.DirectPhysical;
        }

        // P1-D：放大档（目标面积大于物理屏原生）同样是 VirtualRequired——
        // 但必须在 reason 里显式标出来，否则日志里"缩小档"和"放大档"混在一起，
        // 排查时分不清这次是"把桌面缩小"还是"给超级屏撑大"。
        bool upscale = (long)targetW * targetH > (long)native.NativeW * native.NativeH;
        reason = $"target!=native({targetW}x{targetH}≠{native.NativeW}x{native.NativeH}"
                 + (upscale ? "，放大档" : "，缩小档")
                 + ")";
        return ResolutionGateResult.VirtualRequired;
    }
}

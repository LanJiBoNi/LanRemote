namespace LanRemote.Shared.Roles;

/// <summary>被控端可下放给控制端的能力项。</summary>
public enum AgentCapability
{
    /// <summary>剪贴板同步（双向）。</summary>
    Clipboard = 0,

    /// <summary>远程鼠标 / 键盘 / 手柄注入。</summary>
    Input = 1,

    /// <summary>文件传输（上传 / 下载 / 列表）。</summary>
    FileTransfer = 2,

    /// <summary>切换被控端显示模式（超级屏 / 虚拟分辨率）。</summary>
    DisplayMode = 3,

    /// <summary>关闭 / 点亮被控端显示器。</summary>
    MonitorPower = 4,

    /// <summary>静音 / 取消静音被控端系统音量。</summary>
    AudioMute = 5,

    /// <summary>结束被控端进程（远程退出 / 紧急刹车）。</summary>
    RemoteQuit = 6,

    /// <summary>被控端自更新（控制端推送原位替换）。</summary>
    SelfUpdate = 7,

    /// <summary>音频回传（会话声音）。</summary>
    Audio = 8,

    /// <summary>受控诊断靶子启动（白名单固定程序，输入判层用）。</summary>
    LaunchDiagnostic = 9,

    /// <summary>重载自有虚拟屏实例（服务身份完整重插，重建退化 IddCx 会话）。</summary>
    ReloadVirtualDisplay = 10,
}

/// <summary>
/// 被控端能力闸门（纯策略）：被控端是"能下放什么能力"的唯一决定者。
///
/// 默认全部放行，与历史行为逐项一致；只有显式 <c>--no-*</c> 才收窄。
/// 握手/发现上报的能力位与收包处理都从同一个策略取结论，
/// 避免出现"能力位说没有、处理逻辑却放行"的两套口径。
/// </summary>
public sealed class CapabilityPolicy
{
    /// <summary>默认策略：全部允许。</summary>
    public static CapabilityPolicy Default { get; } = new();

    public bool AllowClipboard { get; init; } = true;

    public bool AllowInput { get; init; } = true;

    public bool AllowFileTransfer { get; init; } = true;

    public bool AllowDisplayMode { get; init; } = true;

    public bool AllowMonitorPower { get; init; } = true;

    public bool AllowAudioMute { get; init; } = true;

    public bool AllowRemoteQuit { get; init; } = true;

    public bool AllowSelfUpdate { get; init; } = true;

    public bool AllowAudio { get; init; } = true;

    /// <summary>是否允许控制端触发接收目录里的诊断靶子（固定白名单程序）。</summary>
    public bool AllowLaunchDiagnostic { get; init; } = true;

    /// <summary>是否允许控制端触发自有虚拟屏实例的服务身份完整重插。</summary>
    public bool AllowReloadVirtualDisplay { get; init; } = true;

    /// <summary>该能力当前是否允许下放。</summary>
    public bool Allows(AgentCapability capability) => capability switch
    {
        AgentCapability.Clipboard => AllowClipboard,
        AgentCapability.Input => AllowInput,
        AgentCapability.FileTransfer => AllowFileTransfer,
        AgentCapability.DisplayMode => AllowDisplayMode,
        AgentCapability.MonitorPower => AllowMonitorPower,
        AgentCapability.AudioMute => AllowAudioMute,
        AgentCapability.RemoteQuit => AllowRemoteQuit,
        AgentCapability.SelfUpdate => AllowSelfUpdate,
        AgentCapability.Audio => AllowAudio,
        AgentCapability.LaunchDiagnostic => AllowLaunchDiagnostic,
        AgentCapability.ReloadVirtualDisplay => AllowReloadVirtualDisplay,
        _ => false,
    };

    /// <summary>被拒绝时回执给控制端的文案；允许时返回 null。</summary>
    public string? DenialReason(AgentCapability capability) => Allows(capability)
        ? null
        : capability switch
        {
            AgentCapability.Clipboard => "被控端已禁用剪贴板同步",
            AgentCapability.Input => "被控端已禁用远程输入",
            AgentCapability.FileTransfer => "被控端已禁用文件传输",
            AgentCapability.DisplayMode => "被控端已禁用显示模式切换",
            AgentCapability.MonitorPower => "被控端已禁用显示器控制",
            AgentCapability.AudioMute => "被控端已禁用音频控制",
            AgentCapability.RemoteQuit => "被控端已禁用远程退出",
            AgentCapability.SelfUpdate => "被控端已禁用自更新",
            AgentCapability.Audio => "被控端已禁用音频回传",
            AgentCapability.LaunchDiagnostic => "被控端已禁用诊断靶子启动",
            AgentCapability.ReloadVirtualDisplay => "被控端已禁用虚拟屏重载",
            _ => "被控端已禁用该能力",
        };

    /// <summary>
    /// 把策略套到能力位上：先清掉所有受策略管辖的位，再按开关置位。
    /// 默认策略下结果与"无条件置 FileTransfer/MonitorPower/AudioMute/RemoteQuit/SelfUpdate"完全一致。
    /// </summary>
    public AgentCapabilities Apply(AgentCapabilities caps)
    {
        const AgentCapabilities managed = AgentCapabilities.FileTransfer
                                          | AgentCapabilities.MonitorPower
                                          | AgentCapabilities.AudioMute
                                          | AgentCapabilities.RemoteQuit
                                          | AgentCapabilities.SelfUpdate;
        caps &= ~managed;

        if (AllowFileTransfer) caps |= AgentCapabilities.FileTransfer;
        if (AllowMonitorPower) caps |= AgentCapabilities.MonitorPower;
        if (AllowAudioMute) caps |= AgentCapabilities.AudioMute;
        if (AllowRemoteQuit) caps |= AgentCapabilities.RemoteQuit;
        if (AllowSelfUpdate) caps |= AgentCapabilities.SelfUpdate;
        return caps;
    }
}
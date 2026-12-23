using LanRemote.Agent;
using LanRemote.Shared;
using LanRemote.Shared.Roles;

namespace LanRemote.UnitTests;

/// <summary>
/// 被控端能力闸门（CapabilityPolicy）的契约单测。
///
/// 这些契约守的是"默认行为一个字都不变 + 关掉一个开关只收窄那一项"：
/// <list type="bullet">
///   <item>默认全放行，能力位与历史口径（FileTransfer/MonitorPower/AudioMute/RemoteQuit/SelfUpdate 全报）一致。</item>
///   <item>一个开关关掉后只拒这一项，其余能力与能力位原样保留。</item>
///   <item>每个 --no-* 启动参数都落到策略的对应开关上，不多关也不少关。</item>
/// </list>
/// </summary>
public static class CapabilityPolicyTests
{
    public static int Run()
    {
        int failed = 0;

        void Check(string name, bool ok, string? detail = null)
        {
            if (ok)
            {
                Console.WriteLine($"  PASS  {name}");
                return;
            }

            failed++;
            Console.WriteLine($"  FAIL  {name}{(detail == null ? "" : $"  → {detail}")}");
        }

        var all = Enum.GetValues<AgentCapability>();

        // ── 默认策略：全开 ──────────────────────────────────────────
        var def = CapabilityPolicy.Default;
        Check("默认策略允许全部能力项", all.All(def.Allows),
            string.Join(",", all.Where(c => !def.Allows(c))));
        Check("默认策略无任何拒绝文案", all.All(c => def.DenialReason(c) == null));

        // 默认能力位 = 历史口径：受管 5 位全开，非受管位不被改动。
        var baseBits = AgentCapabilities.Gamepad | AgentCapabilities.OutputScaling | AgentCapabilities.NormalizedMouse;
        var expectedBits = baseBits | AgentCapabilities.FileTransfer | AgentCapabilities.MonitorPower
                           | AgentCapabilities.AudioMute | AgentCapabilities.RemoteQuit | AgentCapabilities.SelfUpdate;
        var defBits = def.Apply(baseBits);
        Check("默认能力位与历史口径一致（5 个受管位全报）", defBits == expectedBits, defBits.ToString());
        Check("Apply 不改动非受管能力位", (def.Apply(AgentCapabilities.Hevc | AgentCapabilities.Audio)
            & (AgentCapabilities.Hevc | AgentCapabilities.Audio)) == (AgentCapabilities.Hevc | AgentCapabilities.Audio));

        // ── 单个开关关掉：只拒这一项、只清对应位 ────────────────────
        var bitCases = new (AgentCapability Cap, Func<CapabilityPolicy> Make, AgentCapabilities Bit)[]
        {
            (AgentCapability.FileTransfer, () => new CapabilityPolicy { AllowFileTransfer = false }, AgentCapabilities.FileTransfer),
            (AgentCapability.MonitorPower, () => new CapabilityPolicy { AllowMonitorPower = false }, AgentCapabilities.MonitorPower),
            (AgentCapability.AudioMute, () => new CapabilityPolicy { AllowAudioMute = false }, AgentCapabilities.AudioMute),
            (AgentCapability.RemoteQuit, () => new CapabilityPolicy { AllowRemoteQuit = false }, AgentCapabilities.RemoteQuit),
            (AgentCapability.SelfUpdate, () => new CapabilityPolicy { AllowSelfUpdate = false }, AgentCapabilities.SelfUpdate),
        };

        foreach (var (cap, make, bit) in bitCases)
        {
            var p = make();
            Check($"关 {cap}：只拒这一项", !p.Allows(cap) && all.Where(c => c != cap).All(p.Allows));
            Check($"关 {cap}：能力位清掉对应位", (p.Apply(baseBits) & bit) == 0);
            Check($"关 {cap}：其余受管能力位保留",
                (p.Apply(baseBits) & (expectedBits & ~bit)) == (expectedBits & ~bit),
                p.Apply(baseBits).ToString());
            Check($"关 {cap}：给出非空拒绝文案", !string.IsNullOrWhiteSpace(p.DenialReason(cap)));
        }

        var nonBitCases = new (AgentCapability Cap, Func<CapabilityPolicy> Make)[]
        {
            (AgentCapability.Clipboard, () => new CapabilityPolicy { AllowClipboard = false }),
            (AgentCapability.Input, () => new CapabilityPolicy { AllowInput = false }),
            (AgentCapability.DisplayMode, () => new CapabilityPolicy { AllowDisplayMode = false }),
            (AgentCapability.Audio, () => new CapabilityPolicy { AllowAudio = false }),
            (AgentCapability.LaunchDiagnostic, () => new CapabilityPolicy { AllowLaunchDiagnostic = false }),
            (AgentCapability.ReloadVirtualDisplay, () => new CapabilityPolicy { AllowReloadVirtualDisplay = false }),
        };

        foreach (var (cap, make) in nonBitCases)
        {
            var p = make();
            Check($"关 {cap}：只拒这一项", !p.Allows(cap) && all.Where(c => c != cap).All(p.Allows));
            Check($"关 {cap}：能力位不受影响（默认口径不变）", p.Apply(baseBits) == expectedBits);
            Check($"关 {cap}：给出非空拒绝文案", !string.IsNullOrWhiteSpace(p.DenialReason(cap)));
        }

        // ── AgentOptions 默认值 → 策略全开（默认行为不能变） ────────
        var defaultOptions = AgentOptions.Parse(Array.Empty<string>());
        var defaultPolicy = defaultOptions.ToCapabilityPolicy();
        Check("AgentOptions 默认 → 策略全开", all.All(defaultPolicy.Allows),
            string.Join(",", all.Where(c => !defaultPolicy.Allows(c))));
        Check("AgentOptions 默认 → 能力位与历史口径一致", defaultPolicy.Apply(baseBits) == expectedBits);

        // ── 每个 --no-* 参数只关对应开关 ────────────────────────────
        var flagCases = new (string Flag, AgentCapability Cap)[]
        {
            ("--no-clipboard", AgentCapability.Clipboard),
            ("--no-input", AgentCapability.Input),
            ("--view-only", AgentCapability.Input),
            ("--no-file-transfer", AgentCapability.FileTransfer),
            ("--no-display-mode", AgentCapability.DisplayMode),
            ("--no-monitor-power", AgentCapability.MonitorPower),
            ("--no-mute", AgentCapability.AudioMute),
            ("--no-remote-quit", AgentCapability.RemoteQuit),
            ("--no-self-update", AgentCapability.SelfUpdate),
            ("--no-audio", AgentCapability.Audio),
            ("--no-launch-diagnostic", AgentCapability.LaunchDiagnostic),
            ("--no-reload-virtual-display", AgentCapability.ReloadVirtualDisplay),
        };

        foreach (var (flag, cap) in flagCases)
        {
            var p = AgentOptions.Parse(new[] { flag }).ToCapabilityPolicy();
            Check($"{flag}：只关 {cap}", !p.Allows(cap) && all.Where(c => c != cap).All(p.Allows),
                string.Join(",", all.Where(c => !p.Allows(c))));
        }

        // 全部一起关：8 项全拒，能力位里受管位一个不剩。
        var allOff = AgentOptions.Parse(flagCases.Select(f => f.Flag).ToArray()).ToCapabilityPolicy();
        Check("全部 --no-* 一起传：各项全拒", all.All(c => !allOff.Allows(c)));
        Check("全部 --no-* 一起传：受管能力位清零", (allOff.Apply(baseBits) & (expectedBits & ~baseBits)) == 0,
            allOff.Apply(baseBits).ToString());

        return failed;
    }
}
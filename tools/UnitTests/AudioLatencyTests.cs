using LanRemote.Shared;
using LanRemote.Shared.Audio;

namespace LanRemote.UnitTests;

/// <summary>
/// 音频低延迟档位（2026-12-16 延迟攻坚）的契约单测。
///
/// 这些契约守的是"真机实测过的那几个坑"，不是纸面规则：
/// <list type="bullet">
///   <item>开关默认必须是开——否则线上默认跑回旧行为，等于白改。</item>
///   <item>关掉开关必须**逐字回到旧参数**（400/80/220/100/350/40/3），不然"一键回退"是假的。</item>
///   <item>非法取值只能"告警 + 回落默认"，不许猜。</item>
///   <item>低延迟档的舵机必须能在有限拍数内把深度拉回 target（旧档位实测会永久驻留 300ms）。</item>
/// </list>
/// </summary>
public static class AudioLatencyTests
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

        Console.WriteLine();
        Console.WriteLine("=== 音频低延迟档位（开关 / 参数 / 舵机收敛） ===");

        // ── 开关解析 ────────────────────────────────────────────────
        // 契约 1：环境变量缺失 = 默认开（线上默认必须吃到新算法）。
        var def = AudioLatencySwitch.Resolve(_ => null);
        Check("缺省时默认低延迟档", ReferenceEquals(def, AudioLatencyProfile.LowLatency), $"实际 {def.Name}");

        // 契约 2：能一键回退，且回退到的是"旧参数"，不是"低延迟档但关舵机"。
        foreach (var off in new[] { "0", "false", "off", "OFF", " no " })
        {
            var p = AudioLatencySwitch.Resolve(k => k == AudioLatencySwitch.Var ? off : null);
            Check($"'{off.Trim()}' 回退到旧档", ReferenceEquals(p, AudioLatencyProfile.Legacy), $"实际 {p.Name}");
        }

        foreach (var on in new[] { "1", "true", "on", "YES" })
        {
            var p = AudioLatencySwitch.Resolve(k => k == AudioLatencySwitch.Var ? on : null);
            Check($"'{on}' 选择低延迟档", ReferenceEquals(p, AudioLatencyProfile.LowLatency), $"实际 {p.Name}");
        }

        // 契约 3：非法值 = 告警一次 + 回落默认，绝不"猜意图"。
        int warns = 0;
        var bad = AudioLatencySwitch.Resolve(k => k == AudioLatencySwitch.Var ? "maybe" : null, _ => warns++);
        Check("非法值回落默认档", ReferenceEquals(bad, AudioLatencyProfile.LowLatency), $"实际 {bad.Name}");
        Check("非法值恰好告警一次", warns == 1, $"实际 {warns} 次");

        Check("开关名固定为 LANREMOTE_AUDIO_LOWLAT", AudioLatencySwitch.Var == "LANREMOTE_AUDIO_LOWLAT");

        // ── 低延迟档参数不变量 ─────────────────────────────────────
        var low = AudioLatencyProfile.LowLatency;
        Check("低延迟档启用舵机", low.Servo);
        Check("低延迟档目标上限不超验收线 80ms", low.MaxTargetMs <= 80, $"实际 {low.MaxTargetMs}");
        Check("低延迟档目标下限小于上限", low.MinTargetMs < low.MaxTargetMs, $"{low.MinTargetMs}/{low.MaxTargetMs}");
        Check("低延迟档容量够放下舵机带宽", low.CapacityMs >= low.MaxTargetMs + low.SlackMs,
            $"{low.CapacityMs} vs {low.MaxTargetMs}+{low.SlackMs}");
        Check("低延迟档过期窗不超过 120ms", low.StaleMs <= 120, $"实际 {low.StaleMs}");
        Check("低延迟档每拍至少削 1 帧", low.CatchUpMaxFrames >= 1, $"实际 {low.CatchUpMaxFrames}");
        Check("低延迟档降档需要连续好帧样本", low.StableGoodFrames >= 100, $"实际 {low.StableGoodFrames}");

        // ── 旧档位必须与线上旧参数逐字一致（回退的唯一凭据） ───────
        var old = AudioLatencyProfile.Legacy;
        Check("旧档容量 400ms", old.CapacityMs == 400, $"实际 {old.CapacityMs}");
        Check("旧档目标 80~220ms", old.MinTargetMs == 80 && old.MaxTargetMs == 220, $"{old.MinTargetMs}~{old.MaxTargetMs}");
        Check("旧档追赶带 100ms", old.CatchUpMs == 100, $"实际 {old.CatchUpMs}");
        Check("旧档过期窗 350ms", old.StaleMs == 350, $"实际 {old.StaleMs}");
        Check("旧档设备预填 40ms", old.PrefillMs == 40, $"实际 {old.PrefillMs}");
        Check("旧档每拍削 3 帧", old.CatchUpMaxFrames == 3, $"实际 {old.CatchUpMaxFrames}");
        Check("旧档不用舵机", !old.Servo);

        // ── 舵机收敛（规则级模拟，取真机实测的 300ms 驻留作为起点） ──
        // 真机证据：一次停顿后 buffer=300ms、target 已封顶 220ms、catchUp 带 100ms ⇒ 300 < 320，一次都不削 → 20 分钟不回落。
        int legacyDepth = 300, legacyDrops = 0;
        int guard = 0;
        while (legacyDepth > old.MaxTargetMs + old.CatchUpMs && guard++ < 1000)
        {
            int budget = old.CatchUpMaxFrames;
            while (legacyDepth > old.MaxTargetMs + old.CatchUpMs && budget-- > 0)
            {
                legacyDepth -= AudioFormat.FrameMs;
                legacyDrops++;
            }
        }
        Check("旧档位在 300ms 处合法驻留（复现缺陷）", legacyDrops == 0, $"实际削了 {legacyDrops} 帧");

        int depth = 300, ticks = 0;
        guard = 0;
        while (depth > low.MaxTargetMs + low.SlackMs && guard++ < 1000)
        {
            int budget = low.CatchUpMaxFrames;
            while (depth > low.MaxTargetMs + low.SlackMs && budget-- > 0) depth -= AudioFormat.FrameMs;
            ticks++;
        }
        Check("低延迟档把 300ms 拉回 target+slack", depth <= low.MaxTargetMs + low.SlackMs, $"实际 {depth}ms");
        Check("低延迟档收敛不超过 4 拍(80ms)", ticks <= 4, $"实际 {ticks} 拍");

        // 从更深的历史积压（容量上限 160ms 兜不住的极端值 900ms）出发，收敛拍数也必须有限且线性。
        int deep = 900, deepTicks = 0;
        guard = 0;
        while (deep > low.MaxTargetMs + low.SlackMs && guard++ < 1000)
        {
            int budget = low.CatchUpMaxFrames;
            while (deep > low.MaxTargetMs + low.SlackMs && budget-- > 0) deep -= AudioFormat.FrameMs;
            deepTicks++;
        }
        Check("900ms 极端积压也能线性收敛", deep <= low.MaxTargetMs + low.SlackMs && deepTicks <= 20, $"{deep}ms/{deepTicks} 拍");

        return failed;
    }
}

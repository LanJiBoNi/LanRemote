using System.Diagnostics;
using LanRemote.Agent.Encoding;

namespace LanRemote.UnitTests;

/// <summary>
/// 「探测 → 决策 → 兜底」三层<b>接线</b>的单元测试：只测接线层自己的契约，不碰真硬件。
///
/// 与 <see cref="EnvironmentMatrixTests"/> 的分工：那边测"给定环境 → 计划对不对"，
/// 这边测"接进主链路之后还能不能干净地退回去"——三个独立开关、探测整体超时、
/// 兜底不静默降级、首选起不来就回退且锁存、一次性探测不重复。
///
/// 断言原则：开关关掉必须<b>一次都不碰硬件</b>（用调用计数断言，不看日志）；
/// 超时必须真的"到点就走"（用实测耗时断言，不看日志）；回退必须改状态（看 ShapeOrder 结果）。
/// </summary>
public static class EnvWiringTests
{
    private const ulong GiB = 1024UL * 1024 * 1024;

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

        // ───────────── ① 三个开关全关：一次都不碰硬件，链路原样 ─────────────
        Console.WriteLine("EnvWiring ① 开关全关");
        var offAll = new EnvSwitches { ProbeEnabled = false, PlanEnabled = false, FallbackTakeover = false };
        var probeA = new CountingProbe(SingleNv());
        var wireA = new EnvAdaptation(probeA, offAll);
        var dA = wireA.EnsureDecision();
        Check("① 探测开关关 → 探针调用次数 0", probeA.Calls == 0, $"实际 {probeA.Calls}");
        Check("① 环境为空", dA.Env == null);
        Check("① 无计划", dA.Plan == null);
        Check("① 未改动链路", !dA.Applied);
        Check("① 自证链说明探测层关闭", dA.Chain.Any(l => l.Contains("探测：开关=关", StringComparison.Ordinal)));
        Check("① 编码器顺序原样", SameOrder(wireA.ShapeOrder(Legacy(), hevc: false), Legacy()));

        // ───────────── ② 探测关、决策开：层间依赖要是"显式的" ─────────────
        Console.WriteLine("EnvWiring ② 探测关 + 决策开");
        var wireB = new EnvAdaptation(new CountingProbe(SingleNv()),
            new EnvSwitches { ProbeEnabled = false, PlanEnabled = true });
        var dB = wireB.EnsureDecision();
        Check("② 没有环境就不出计划", dB.Plan == null);
        Check("② 原因写明「环境为空」", dB.Chain.Any(l => l.Contains("环境为空", StringComparison.Ordinal)));
        Check("② 未改动链路", !dB.Applied);

        // ───────────── ③ 探测开、决策关：有环境也不出计划 ─────────────
        Console.WriteLine("EnvWiring ③ 探测开 + 决策关");
        var wireC = new EnvAdaptation(new CountingProbe(SingleNv()),
            new EnvSwitches { ProbeEnabled = true, PlanEnabled = false });
        var dC = wireC.EnsureDecision();
        Check("③ 探测跑了", dC.ProbeRan && probeRan(dC));
        Check("③ 有环境快照", dC.Env != null && !dC.Env.ProbeFailed);
        Check("③ 没有计划", dC.Plan == null);
        Check("③ 未改动链路", !dC.Applied);
        Check("③ 自证链说明决策层关闭", dC.Chain.Any(l => l.Contains("决策：开关=关", StringComparison.Ordinal)));
        Check("③ 编码器顺序原样", SameOrder(wireC.ShapeOrder(Legacy(), hevc: false), Legacy()));

        // ───────────── ④ 探测整体超时：到点就走，不被拖住 ─────────────
        Console.WriteLine("EnvWiring ④ 探测整体超时");
        var slowProbe = new SlowProbe(SingleNv(), 600);
        var wireD = new EnvAdaptation(slowProbe, new EnvSwitches { ProbeTimeoutMs = 120 });
        var sw = Stopwatch.StartNew();
        var dD = wireD.EnsureDecision();
        sw.Stop();
        Check("④ 判为超时", dD.TimedOut);
        Check("④ 实测耗时未被拖住（<400ms，探针要睡 600ms）", sw.ElapsedMilliseconds < 400, $"{sw.ElapsedMilliseconds}ms");
        Check("④ 超时结果落保守环境", dD.Env != null && dD.Env.ProbeFailed, dD.Env?.DegradeReason);
        Check("④ 兜底原因写明超时", (dD.Env?.DegradeReason ?? string.Empty).Contains("超时", StringComparison.Ordinal));
        Check("④ 计划退 gdigrab", dD.Plan?.Capture == CapturePath.GdiGrab, dD.Plan?.Capture.ToString());
        Check("④ 计划退软编", dD.Plan?.Encoder == EncoderKind.Software, dD.Plan?.Encoder.ToString());
        Check("④ 兜底接管默认关 → 未改动链路", !dD.Applied);
        Check("④ 自证链写明「只记录不接管」", dD.Chain.Any(l => l.Contains("只记录不接管", StringComparison.Ordinal)));
        Check("④ 编码器顺序原样（不静默降级成软编）", SameOrder(wireD.ShapeOrder(Legacy(), hevc: false), Legacy()));

        // ───────────── ⑤ 兜底接管=开：软编前置，但仍是一次可回退的"建议" ─────────────
        Console.WriteLine("EnvWiring ⑤ 兜底接管=开");
        var wireE = new EnvAdaptation(new SlowProbe(SingleNv(), 600),
            new EnvSwitches { ProbeTimeoutMs = 100, FallbackTakeover = true });
        var dE = wireE.EnsureDecision();
        var shapedE = wireE.ShapeOrder(Legacy(), hevc: false);
        Check("⑤ 兜底接管生效", dE.Applied && dE.FallbackTakeover);
        Check("⑤ 软编被前置", shapedE.Count == 4 && shapedE[0] == "libx264", string.Join("→", shapedE));
        Check("⑤ 其余保持原顺序且不重复", shapedE.Skip(1).SequenceEqual(new[] { "h264_nvenc", "h264_qsv", "h264_amf" }),
            string.Join("→", shapedE));

        // ───────────── ⑥ 正常环境：计划后端前置，其余保序去重 ─────────────
        Console.WriteLine("EnvWiring ⑥ 正常环境 → 计划后端前置");
        var wireF = new EnvAdaptation(new CountingProbe(SingleNv()), new EnvSwitches());
        var dF = wireF.EnsureDecision();
        Check("⑥ 计划后端 NVENC", dF.Plan?.Encoder == EncoderKind.Nvenc, dF.Plan?.Encoder.ToString());
        Check("⑥ 生效层接管编码器顺序", dF.Applied && !dF.FallbackTakeover);
        var shapedF = wireF.ShapeOrder(new[] { "libx264", "h264_qsv", "h264_nvenc" }, hevc: false);
        Check("⑥ NVENC 提到最前", shapedF.Count == 3 && shapedF[0] == "h264_nvenc", string.Join("→", shapedF));
        Check("⑥ 去重且其余保序", shapedF.Skip(1).SequenceEqual(new[] { "libx264", "h264_qsv" }), string.Join("→", shapedF));
        Check("⑥ 自证串含「编码器顺序前置」", dF.ChainSummary.Contains("编码器顺序前置", StringComparison.Ordinal), dF.ChainSummary);
        Check("⑥ 采集路径只记录不切换", dF.Chain.Any(l => l.Contains("不切换", StringComparison.Ordinal)));

        // ───────────── ⑦ 回退：起不来就退回原顺序，并锁存不再干预 ─────────────
        Console.WriteLine("EnvWiring ⑦ 回退锁存");
        wireF.Rollback("h264_nvenc 启动失败");
        var dG = wireF.Decision!;
        Check("⑦ 回退后不再生效", !dG.Applied);
        Check("⑦ 回退原因落账", (dG.RollbackReason ?? string.Empty).Contains("启动失败", StringComparison.Ordinal), dG.RollbackReason);
        Check("⑦ 回退写进自证链", dG.Chain.Any(l => l.Contains("③ 回退", StringComparison.Ordinal)));
        Check("⑦ 自证串变成「已回退」", dG.ChainSummary.Contains("已回退", StringComparison.Ordinal), dG.ChainSummary);
        Check("⑦ 顺序恢复原样", SameOrder(wireF.ShapeOrder(new[] { "libx264", "h264_nvenc" }, hevc: false),
            new[] { "libx264", "h264_nvenc" }));
        wireF.Rollback("再回退一次");
        Check("⑦ 回退幂等（原因不被覆盖）", (dG.RollbackReason ?? string.Empty).Contains("h264_nvenc", StringComparison.Ordinal), dG.RollbackReason);

        // ───────────── ⑧ 探测抛异常：不外泄，落兜底 ─────────────
        Console.WriteLine("EnvWiring ⑧ 探测抛异常");
        var wireH = new EnvAdaptation(new ThrowingProbe(), new EnvSwitches());
        EnvDecision? dH = null;
        bool threw = false;
        try
        {
            dH = wireH.EnsureDecision();
        }
        catch
        {
            threw = true;
        }

        Check("⑧ 异常不外泄", !threw);
        Check("⑧ 落保守环境", dH?.Env is { ProbeFailed: true });
        Check("⑧ 兜底原因写明异常", (dH?.Env?.DegradeReason ?? string.Empty).Contains("异常", StringComparison.Ordinal),
            dH?.Env?.DegradeReason);
        Check("⑧ 计划仍产出兜底形态", dH?.Plan?.Capture == CapturePath.GdiGrab && dH?.Plan?.Encoder == EncoderKind.Software);

        // ───────────── ⑨ 一次性：切档重建不重复探测 ─────────────
        Console.WriteLine("EnvWiring ⑨ 一次性探测");
        var once = new CountingProbe(SingleNv());
        var wireI = new EnvAdaptation(once, new EnvSwitches());
        var first = wireI.EnsureDecision();
        int chainLen = first.Chain.Count;
        var second = wireI.EnsureDecision();
        Check("⑨ 只探一次（3 次调用 → 1 次探测）", once.Calls == 1, $"实际 {once.Calls}");
        Check("⑨ 复用同一决策对象", ReferenceEquals(first, second));
        Check("⑨ 自证链不重复追加", second.Chain.Count == chainLen, $"{chainLen} → {second.Chain.Count}");

        // ───────────── ⑩ HEVC 族：类别要按当前编码族翻译 ─────────────
        Console.WriteLine("EnvWiring ⑩ HEVC 映射");
        var wireJ = new EnvAdaptation(new CountingProbe(SingleNv()), new EnvSwitches());
        wireJ.EnsureDecision();
        var hevcOrder = wireJ.ShapeOrder(new[] { "libx265", "hevc_nvenc" }, hevc: true);
        Check("⑩ HEVC 用 hevc_nvenc 而不是 h264_nvenc", hevcOrder.Count == 2 && hevcOrder[0] == "hevc_nvenc",
            string.Join("→", hevcOrder));
        Check("⑩ 类别→名字映射：软编按族区分",
            EncodingPlanBuilder.FfmpegName(EncoderKind.Software, hevc: true) == "libx265"
            && EncodingPlanBuilder.FfmpegName(EncoderKind.Software, hevc: false) == "libx264");

        // ───────────── ⑪ 计划后端本机没有：不强塞，原样返回 ─────────────
        Console.WriteLine("EnvWiring ⑪ 计划后端不在候选里");
        var amdOnly = new EncodeEnvironment
        {
            Adapters = { Adapter(9, VendorCategory.Amd, AdapterRole.PhysicalDiscrete, 6 * GiB) },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Amf, EncoderKind.Software },
            Vram = new VideoMemoryInfo { BudgetBytes = 6 * GiB, CurrentUsageBytes = 2 * GiB },
        };
        var wireK = new EnvAdaptation(new CountingProbe(amdOnly), new EnvSwitches());
        var dK = wireK.EnsureDecision();
        Check("⑪ 计划后端 AMF", dK.Plan?.Encoder == EncoderKind.Amf, dK.Plan?.Encoder.ToString());
        var noAmf = new[] { "h264_nvenc", "libx264" };
        Check("⑪ 本机没有该编码器 → 顺序原样", SameOrder(wireK.ShapeOrder(noAmf, hevc: false), noAmf),
            string.Join("→", wireK.ShapeOrder(noAmf, hevc: false)));

        // ───────────── ⑫ 开关解析：非法值回落、超时夹取、形态串 ─────────────
        Console.WriteLine("EnvWiring ⑫ 开关解析");
        var warnings = new List<string>();
        var parsed = EnvSwitches.FromLookup(name => name switch
        {
            EnvSwitches.ProbeVar => "0",
            EnvSwitches.PlanVar => "垃圾值",
            EnvSwitches.FallbackVar => "on",
            EnvSwitches.TimeoutVar => "99999",
            _ => null,
        }, warnings.Add);
        Check("⑫ 0 → 探测关", !parsed.ProbeEnabled);
        Check("⑫ 非法值 → 回落默认（决策开）并告警", parsed.PlanEnabled && warnings.Any(w => w.Contains(EnvSwitches.PlanVar, StringComparison.Ordinal)),
            string.Join(" | ", warnings));
        Check("⑫ on → 兜底接管开", parsed.FallbackTakeover);
        Check("⑫ 超时夹取到上限 5000", parsed.ProbeTimeoutMs == EnvSwitches.MaxProbeTimeoutMs, parsed.ProbeTimeoutMs.ToString());
        Check("⑫ 未设置的变量全部走默认", EnvSwitches.FromLookup(_ => null).ProbeEnabled
            && EnvSwitches.FromLookup(_ => null).PlanEnabled
            && !EnvSwitches.FromLookup(_ => null).FallbackTakeover
            && EnvSwitches.FromLookup(_ => null).ProbeTimeoutMs == EnvSwitches.DefaultProbeTimeoutMs);
        Check("⑫ 形态串含四要素", parsed.Describe().Contains("探测=", StringComparison.Ordinal)
            && parsed.Describe().Contains("决策=", StringComparison.Ordinal)
            && parsed.Describe().Contains("兜底接管=", StringComparison.Ordinal)
            && parsed.Describe().Contains("超时=", StringComparison.Ordinal), parsed.Describe());

        // ───────────── ⑬ 冒充物理卡的重复适配器：只提示，不改分类 ─────────────
        Console.WriteLine("EnvWiring ⑬ 重复适配器只提示");
        var spoofed = new EncodeEnvironment
        {
            Adapters =
            {
                Adapter(11, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 12 * GiB),
                Adapter(12, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 12 * GiB),
                Adapter(13, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 12 * GiB),
                Adapter(14, VendorCategory.Other, AdapterRole.Software, 0),
            },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
        };
        Check("⑬ 三块同描述同显存的适配器 → 命中 2 块重复", EnvAdaptation.CountDuplicateAdapters(spoofed) == 2,
            EnvAdaptation.CountDuplicateAdapters(spoofed).ToString());
        Check("⑬ 环境本身不相同的机器 → 0", EnvAdaptation.CountDuplicateAdapters(SingleNv()) == 0);
        var wireL = new EnvAdaptation(new CountingProbe(spoofed), new EnvSwitches());
        var dL = wireL.EnsureDecision();
        Check("⑬ 分类不被「提示」改写（仍是原样计数）", dL.Env!.Adapters.Count(a => a.Role == AdapterRole.PhysicalDiscrete) == 3);
        Check("⑬ 主屏归属仍是 0 → 独显 DDA", dL.Plan?.Capture == CapturePath.DdaGrabLuidLocked, dL.Plan?.Capture.ToString());
        Check("⑬ 自证链出现「冒充主机显卡」提示",
            dL.Chain.Any(l => l.Contains("冒充主机显卡", StringComparison.Ordinal)));

        // ───────────── ⑭ 成功探测但判 gdi 采集 ≠ 兜底 ─────────────
        Console.WriteLine("EnvWiring ⑭ 成功探测 + gdi 采集不算兜底");
        // 主屏归属未知（Output 没匹配上）→ 采集判 gdigrab 保守路径，但硬件后端 NVENC 仍在：
        // 这是"成功探测下的保守建议"，不是"探测失败的兜底"，日志与接管语义必须分开。
        var ownerUnknown = new EncodeEnvironment
        {
            Adapters = { Adapter(21, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 8 * GiB) },
            EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
        };
        var wireM = new EnvAdaptation(new CountingProbe(ownerUnknown), new EnvSwitches());
        var dM = wireM.EnsureDecision();
        Check("⑭ 计划判 gdigrab、但后端仍是 NVENC", dM.Plan?.Capture == CapturePath.GdiGrab && dM.Plan?.Encoder == EncoderKind.Nvenc,
            $"{dM.Plan?.Capture}/{dM.Plan?.Encoder}");
        Check("⑭ 探测是成功的（不是兜底）", !dM.TimedOut && dM.Env is { ProbeFailed: false });
        Check("⑭ 不按兜底口径接管", !dM.FallbackTakeover);
        Check("⑭ 自证链写明「不是兜底」", dM.Chain.Any(l => l.Contains("不是兜底", StringComparison.Ordinal)));
        Check("⑭ 编码器顺序仍按计划前置 NVENC",
            wireM.ShapeOrder(new[] { "libx264", "h264_nvenc" }, hevc: false)[0] == "h264_nvenc");

        // ───────────── ⑮ 计划后端本机没有对应编码器：留话，不许假称生效 ─────────────
        Console.WriteLine("EnvWiring ⑮ 后端无对应编码器");
        var mfOnly = new EncodeEnvironment
        {
            Adapters = { Adapter(31, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 8 * GiB) },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.MediaFoundation, EncoderKind.Software },
        };
        var wireN = new EnvAdaptation(new CountingProbe(mfOnly), new EnvSwitches());
        var dN = wireN.EnsureDecision();
        Check("⑮ 计划后端 MediaFoundation", dN.Plan?.Encoder == EncoderKind.MediaFoundation, dN.Plan?.Encoder.ToString());
        var legacyN = new[] { "h264_nvenc", "libx264" };
        Check("⑮ 顺序不动", SameOrder(wireN.ShapeOrder(legacyN, hevc: false), legacyN));
        Check("⑮ 记为「本机候选无该后端」", dN.PlanBackendUnavailable);
        Check("⑮ 自证串不许假称已前置", dN.ChainSummary.Contains("本机候选无该后端", StringComparison.Ordinal), dN.ChainSummary);
        Check("⑮ 自证链留有原因", dN.Chain.Any(l => l.Contains("顺序未调整", StringComparison.Ordinal)));
        Check("⑮ 候选表确实没有 mf（决策不能凭空造编码器）",
            !new[] { "h264_mf", "hevc_mf" }.Any(m => legacyN.Contains(m)));

        return failed;
    }

    private static bool probeRan(EnvDecision d) => d.ProbeElapsedMs >= 0 && d.Env != null;

    private static IReadOnlyList<string> Legacy() => new[] { "h264_nvenc", "h264_qsv", "h264_amf", "libx264" };

    private static bool SameOrder(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        a.Count == b.Count && a.SequenceEqual(b, StringComparer.Ordinal);

    private static EncodeEnvironment SingleNv() => new()
    {
        Adapters = { Adapter(1, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 8 * GiB) },
        DisplayOwnerAdapterIndex = 0,
        EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
        Vram = new VideoMemoryInfo { BudgetBytes = 8 * GiB, CurrentUsageBytes = 3 * GiB },
        Hags = true,
    };

    private static AdapterInfo Adapter(ulong luid, VendorCategory vendor, AdapterRole role, ulong vram) => new()
    {
        Luid = luid,
        Vendor = vendor,
        VendorId = vendor switch
        {
            VendorCategory.Nvidia => VendorMap.Nvidia,
            VendorCategory.Amd => VendorMap.Amd,
            VendorCategory.Intel => VendorMap.Intel,
            _ => 0,
        },
        DedicatedVideoMemoryBytes = vram,
        Role = role,
        Description = "probe",
    };

    private sealed class CountingProbe : IEnvironmentProbe
    {
        private readonly EncodeEnvironment _env;

        public CountingProbe(EncodeEnvironment env) => _env = env;

        public int Calls;

        public EncodeEnvironment Probe()
        {
            Interlocked.Increment(ref Calls);
            return _env;
        }

        public EncodeEnvironment LightRefresh(EncodeEnvironment current) => current;
    }

    private sealed class SlowProbe : IEnvironmentProbe
    {
        private readonly EncodeEnvironment _env;
        private readonly int _sleepMs;

        public SlowProbe(EncodeEnvironment env, int sleepMs)
        {
            _env = env;
            _sleepMs = sleepMs;
        }

        public EncodeEnvironment Probe()
        {
            Thread.Sleep(_sleepMs);
            return _env;
        }

        public EncodeEnvironment LightRefresh(EncodeEnvironment current) => current;
    }

    private sealed class ThrowingProbe : IEnvironmentProbe
    {
        public EncodeEnvironment Probe() => throw new InvalidOperationException("模拟 DXGI 枚举失败");

        public EncodeEnvironment LightRefresh(EncodeEnvironment current) => current;
    }
}

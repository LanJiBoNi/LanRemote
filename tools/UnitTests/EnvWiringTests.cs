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
        Check("④ 默认探测阈值 ≥2000ms（真机实测 575–810ms，800ms 阈值会随机判超时）",
            EnvSwitches.DefaultProbeTimeoutMs >= 2000, EnvSwitches.DefaultProbeTimeoutMs.ToString());
        Check("④ 判为超时", dD.TimedOut);
        Check("④ 实测耗时未被拖住（<400ms，探针要睡 600ms）", sw.ElapsedMilliseconds < 400, $"{sw.ElapsedMilliseconds}ms");
        Check("④ 超时结果落保守环境", dD.Env != null && dD.Env.ProbeFailed, dD.Env?.DegradeReason);
        Check("④ 兜底原因写明超时", (dD.Env?.DegradeReason ?? string.Empty).Contains("超时", StringComparison.Ordinal));
        // 2026-12-18 硬口径：探测超时**不得**产出 GdiGrab+Software 采集决策。
        // 现场 `决策=GdiGrab+Software+Realtime` 就是超时那份"保守环境"算出来的，
        // 而它一旦真接管，DDA+NVENC 会被换成每帧 BitBlt → 虚拟屏 1800ms 无帧 → 采屏整条垮掉。
        Check("④ 超时不出采集决策（计划=空）", dD.Plan is null, dD.Plan?.Capture.ToString());
        Check("④ 自证链写明「探测未完成 → 沿用上次成功决策」",
            dD.Chain.Any(l => l.Contains("探测未完成 → 沿用上次成功决策", StringComparison.Ordinal)));
        Check("④ 自证链不再印「保守环境（gdigrab+软编）」这种像已选 GDI 的字样",
            dD.Chain.All(l => !l.Contains("保守环境（gdigrab+软编）", StringComparison.Ordinal)));
        Check("④ 未改动链路", !dD.Applied);
        Check("④ 编码器顺序原样（不静默降级成软编）", SameOrder(wireD.ShapeOrder(Legacy(), hevc: false), Legacy()));

        // ───────────── ⑤ 兜底接管=开 + 超时：同样不许接管（超时一律保持原链路） ─────────────
        Console.WriteLine("EnvWiring ⑤ 兜底接管=开 + 超时");
        var wireE = new EnvAdaptation(new SlowProbe(SingleNv(), 600),
            new EnvSwitches { ProbeTimeoutMs = 100, FallbackTakeover = true });
        var dE = wireE.EnsureDecision();
        var shapedE = wireE.ShapeOrder(Legacy(), hevc: false);
        Check("⑤ 超时即便兜底接管=开也不接管", !dE.Applied && !dE.FallbackTakeover, $"Applied={dE.Applied} Fallback={dE.FallbackTakeover}");
        Check("⑤ 计划为空（不产出 GdiGrab+软编）", dE.Plan is null);
        Check("⑤ 编码器顺序原样且不重复", SameOrder(shapedE, Legacy()), string.Join("→", shapedE));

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
            Vram = new VideoMemoryInfo { BudgetBytes = 6 * GiB, MachineUsedBytes = 2 * GiB, MachineTotalBytes = 6 * GiB, MachineUsageSource = "NVML(夹具)" },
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
        Check("⑬ 自证链出现「冒用同一套」提示",
            dL.Chain.Any(l => l.Contains("冒用同一套", StringComparison.Ordinal)));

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

        // ───────────── ⑯ 缺陷①：显存占用必须机器级，DXGI per-process 读数为 0 不许让保护失效 ─────────────
        Console.WriteLine("EnvWiring ⑯ 机器级显存读到 → high 保护真正生效");
        var vramHigh = new EncodeEnvironment
        {
            Adapters = { Adapter(41, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 12 * GiB) },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
            // 真机形态（2026-12-15 LAN 实测）：DXGI CurrentUsage=0，NVML 机器级 10.5/12GB
            Vram = new VideoMemoryInfo
            {
                BudgetBytes = 8 * GiB,
                ProcessUsageBytes = 0,
                MachineUsedBytes = 10_752UL * 1024 * 1024, // 10.5GB
                MachineTotalBytes = 12 * GiB,
                MachineUsageSource = "NVML:LUID匹配(nvmlDeviceGetMemoryInfo_v2)",
            },
            Hags = true,
        };
        var pVramHigh = new EncodingPlanBuilder().Build(vramHigh);
        Check("⑯ 机器级 0.875 > 0.85 且 HAGS → high（本进程用量为 0 不再拖死保护）",
            pVramHigh.Priority == PriorityClass.High, pVramHigh.Priority.ToString());
        Check("⑯ 理由里同时写出机器级占用比与来源",
            pVramHigh.ReasonSteps.Any(r => r.Contains("0.88", StringComparison.Ordinal)
                                            && r.Contains("NVML", StringComparison.Ordinal)),
            string.Join(" / ", pVramHigh.ReasonSteps));
        Check("⑯ 决策摘要标 high", pVramHigh.DecisionSummary.Contains("high", StringComparison.Ordinal),
            pVramHigh.DecisionSummary);

        Console.WriteLine("EnvWiring ⑰ 机器级显存读不到 → 跳过水位判断，不猜");
        var vramUnknown = new EncodeEnvironment
        {
            Adapters = { Adapter(42, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 12 * GiB) },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
            Vram = new VideoMemoryInfo
            {
                BudgetBytes = 8 * GiB,
                ProcessUsageBytes = 0,
                MachineUsageSource = "不可读:nvml.dll 缺失",
            },
            Hags = true,
        };
        var pVramUnknown = new EncodingPlanBuilder().Build(vramUnknown);
        Check("⑰ 不可读 → realtime（不把 0 当占用比，也不臆测 high）",
            pVramUnknown.Priority == PriorityClass.Realtime, pVramUnknown.Priority.ToString());
        Check("⑰ 理由写明「不可读」并带原因",
            pVramUnknown.ReasonSteps.Any(r => r.Contains("不可读", StringComparison.Ordinal)
                                               && r.Contains("nvml.dll", StringComparison.Ordinal)),
            string.Join(" / ", pVramUnknown.ReasonSteps));
        Check("⑰ 决策摘要标「未判水位」",
            pVramUnknown.DecisionSummary.Contains("未判水位", StringComparison.Ordinal), pVramUnknown.DecisionSummary);

        // ───────────── ⑱ 缺陷②：物理/虚拟只认 LUID→设备路径，Description/显存不得参与 ─────────────
        Console.WriteLine("EnvWiring ⑱ LUID 取证判物理/虚拟");
        var idRoot = AdapterIdentityClassifier.Parse(
            @"\\?\ROOT#DISPLAY#0000#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}", AdapterIdentity.AdapterNameSource);
        var idPciNv = AdapterIdentityClassifier.Parse(
            @"\\?\PCI#VEN_10DE&DEV_2F04&SUBSYS_88C81043&REV_A1#4&2b8c9d1&0&0008#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
            AdapterIdentity.AdapterNameSource);
        var idPciIntel = AdapterIdentityClassifier.Parse(
            @"\\?\PCI#VEN_8086&DEV_46A6&SUBSYS_00000000&REV_0C#3&11583659&0&10#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
            AdapterIdentity.AdapterNameSource);
        var idNone = AdapterIdentityClassifier.Parse(string.Empty, "不可读:GET_ADAPTER_NAME hr=0x80070005");

        Check("⑱ ROOT# → 根枚举设备", idRoot.Kind == AdapterIdentityKind.RootEnumerated, idRoot.Kind.ToString());
        Check("⑱ PCI# → PCI 设备且解析出 VEN_10DE",
            idPciNv.Kind == AdapterIdentityKind.PciDevice && idPciNv.PciVendorId == 0x10DE,
            $"{idPciNv.Kind}/{idPciNv.PciVendorId:X}");

        var (rootRole, rootVirtual, rootSoft) = AdapterIdentityClassifier.Classify(idRoot, VendorMap.Nvidia, false);
        Check("⑱ 根枚举 + 冒充 5070 的厂商/描述 → 仍判 Virtual（名字不参与判定）",
            rootRole == AdapterRole.Virtual && rootVirtual && !rootSoft, $"{rootRole}/{rootVirtual}/{rootSoft}");
        var (nvRole, _, nvSoft) = AdapterIdentityClassifier.Classify(idPciNv, VendorMap.Nvidia, false);
        Check("⑱ PCI + NVIDIA → 物理独显", nvRole == AdapterRole.PhysicalDiscrete && !nvSoft, nvRole.ToString());
        var (intelRole, _, _) = AdapterIdentityClassifier.Classify(idPciIntel, VendorMap.Intel, false);
        Check("⑱ PCI + Intel → 物理核显", intelRole == AdapterRole.PhysicalIntegrated, intelRole.ToString());
        var (swRole, _, swSoft) = AdapterIdentityClassifier.Classify(
            AdapterIdentityClassifier.Parse(@"\\?\ROOT#BASICRENDER#0000#{x}", AdapterIdentity.AdapterNameSource),
            0x1414, dxgiSoftwareFlag: true);
        Check("⑱ DXGI SOFTWARE 标记 → 软件适配器", swRole == AdapterRole.Software && swSoft, swRole.ToString());
        Check("⑱ 无取证 → Unknown 且来源写明不可读（不是默认物理就假装判过）",
            idNone.Kind == AdapterIdentityKind.Unknown && idNone.Source.StartsWith("不可读", StringComparison.Ordinal),
            idNone.Source);

        Console.WriteLine("EnvWiring ⑱b 1 块物理 + 2 块冒名虚拟屏 → 物理计数回到 1");
        var dedup = new EncodeEnvironment
        {
            Adapters =
            {
                AdapterEx(51, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 12 * GiB,
                    "NVIDIA GeForce RTX 5070", idPciNv),
                AdapterEx(52, VendorCategory.Nvidia, AdapterRole.Virtual, 12 * GiB,
                    "NVIDIA GeForce RTX 5070", idRoot),
                AdapterEx(53, VendorCategory.Nvidia, AdapterRole.Virtual, 12 * GiB,
                    "NVIDIA GeForce RTX 5070", AdapterIdentityClassifier.Parse(
                        @"\\?\ROOT#DISPLAY#0001#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}", AdapterIdentity.AdapterNameSource)),
            },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
            Vram = new VideoMemoryInfo { MachineUsedBytes = 3 * GiB, MachineTotalBytes = 12 * GiB, MachineUsageSource = "NVML(夹具)" },
        };
        Check("⑱b 物理适配器只算 1 块（描述与显存完全一样也不影响）",
            dedup.Adapters.Count(a => a.Role is AdapterRole.PhysicalDiscrete or AdapterRole.PhysicalIntegrated) == 1,
            dedup.Adapters.Count(a => a.Role is AdapterRole.PhysicalDiscrete or AdapterRole.PhysicalIntegrated).ToString());
        Check("⑱b 两块冒名屏被判 Virtual", dedup.Adapters.Count(a => a.Role == AdapterRole.Virtual) == 2);
        var pDedup = new EncodingPlanBuilder().Build(dedup);
        Check("⑱b 采集路径从「3 块物理→按 LUID 锁 DDA」回到「单卡同卡直采」",
            pDedup.Capture == CapturePath.SameCardDirect, pDedup.Capture.ToString());
        Check("⑱b 重复提示仍照实记账（2 块与首块一致）", EnvAdaptation.CountDuplicateAdapters(dedup) == 2,
            EnvAdaptation.CountDuplicateAdapters(dedup).ToString());

        // ───────────── ⑲ 缺陷③：启动预取 + 建流读缓存，未就绪零等待兜底 ─────────────
        Console.WriteLine("EnvWiring ⑲ 预取未就绪 → 建流零等待兜底");
        var prefetchProbe = new CountingProbe(SingleNv());
        var wireP = new EnvAdaptation(prefetchProbe, new EnvSwitches());
        var swP = Stopwatch.StartNew();
        var pending = wireP.TryGetDecision();
        swP.Stop();
        Check("⑲ 未就绪决策 50ms 内返回（零等待）", swP.ElapsedMilliseconds < 50, $"{swP.ElapsedMilliseconds}ms");
        Check("⑲ 未就绪时一次都没探", prefetchProbe.Calls == 0, $"实际 {prefetchProbe.Calls}");
        Check("⑲ 未就绪标记置位、不出计划、不改链路",
            pending.PrefetchPending && pending.Plan == null && !pending.Applied);
        Check("⑲ 自证串写明预取未就绪", pending.ChainSummary.Contains("预取未就绪", StringComparison.Ordinal),
            pending.ChainSummary);
        Check("⑲ 未就绪时候选顺序原样", SameOrder(wireP.ShapeOrder(Legacy(), hevc: false), Legacy()));

        wireP.StartPrefetch();
        bool prefetched = wireP.WaitPrefetch(3000);
        var ready = wireP.TryGetDecision();
        Check("⑲ 预取在 3s 内完成", prefetched);
        Check("⑲ 预取只探一次", prefetchProbe.Calls == 1, $"实际 {prefetchProbe.Calls}");
        Check("⑲ 缓存命中后拿到真计划",
            !ready.PrefetchPending && ready.Plan?.Encoder == EncoderKind.Nvenc, $"{ready.PrefetchPending}/{ready.Plan?.Encoder}");
        Check("⑲ 缓存命中后按计划前置 NVENC",
            wireP.ShapeOrder(new[] { "libx264", "h264_nvenc" }, hevc: false)[0] == "h264_nvenc");
        wireP.StartPrefetch();
        wireP.WaitPrefetch(500);
        Check("⑲ 重复 StartPrefetch 幂等（不重复探测）", prefetchProbe.Calls == 1, $"实际 {prefetchProbe.Calls}");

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
        Vram = new VideoMemoryInfo { BudgetBytes = 8 * GiB, MachineUsedBytes = 3 * GiB, MachineTotalBytes = 8 * GiB, MachineUsageSource = "NVML(夹具)" },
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

    /// <summary>带 LUID 取证原文的适配器夹具（缺陷② 用：描述与显存可伪造，取证不可伪造）。</summary>
    private static AdapterInfo AdapterEx(ulong luid, VendorCategory vendor, AdapterRole role, ulong vram,
        string description, AdapterIdentity identity) => new()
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
        IsVirtualDisplay = role == AdapterRole.Virtual,
        IsSoftwareAdapter = role == AdapterRole.Software,
        Description = description,
        DevicePath = identity.DevicePath,
        IdentitySource = identity.Source,
        Identity = identity.Kind,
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

using LanRemote.Agent.Encoding;

namespace LanRemote.UnitTests;

/// <summary>
/// 环境探测 → 决策 → 兜底三层的矩阵单测。全部用伪造环境 + 可注入替身，不碰真硬件。
/// 覆盖：① 单 NVIDIA ② 双 GPU 主屏挂核显 ③ 双 GPU 主屏挂独显 ④ 3+ 虚拟显示适配器
/// ⑤ 无 NVML/无 NVENC（纯 AMD/虚拟机）⑥ 显存预算 &lt;1GB；外加 ⑦ 探测直接抛异常的兜底。
///
/// 每种环境断言四件事：选出的采集路径、编码后端、优先级、降级触发行为，且全程不抛异常。
/// 本文件只提供 <see cref="Run"/> 入口；接入由主线负责，不改 Program.cs。
/// </summary>
public static class EnvironmentMatrixTests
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

        var builder = new EncodingPlanBuilder();

        // ───────────────── ① 单 NVIDIA ─────────────────
        Console.WriteLine("EnvironmentMatrix ① 单 NVIDIA");
        var singleNv = new EncodeEnvironment
        {
            Adapters = { Adapter(1, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 8 * GiB) },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
            Vram = new VideoMemoryInfo { BudgetBytes = 8 * GiB, MachineUsedBytes = 3 * GiB, MachineTotalBytes = 8 * GiB, MachineUsageSource = "NVML(夹具)", AvailableForReservationBytes = 5 * GiB },
            Hags = true,
        };
        var p1 = BuildSafe(builder, singleNv, Check);
        Check("① 单 GPU → 同卡直采直编", p1.Capture == CapturePath.SameCardDirect, p1.Capture.ToString());
        Check("① 后端选 NVENC", p1.Encoder == EncoderKind.Nvenc, p1.Encoder.ToString());
        Check("① vram 占用 0.375 < 0.85 → realtime", p1.Priority == PriorityClass.Realtime, p1.Priority.ToString());
        Check("① 健康样本不降级", p1.Degrade == DegradeLevel.None, p1.Degrade.ToString());
        Check("① NVENC 参数组按能力表出现", ArgvHas(p1, "-zerolatency") && ArgvHas(p1, "-rc-lookahead") && ArgvHas(p1, "-multipass"));

        // ───────────────── ② 双 GPU 主屏挂核显 ─────────────────
        Console.WriteLine("EnvironmentMatrix ② 双 GPU 主屏挂核显");
        var igpuOwner = new EncodeEnvironment
        {
            Adapters =
            {
                Adapter(2, VendorCategory.Intel, AdapterRole.PhysicalIntegrated, 1 * GiB),
                Adapter(3, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 8 * GiB),
            },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
            Vram = new VideoMemoryInfo { BudgetBytes = 8 * GiB, MachineUsedBytes = 2 * GiB, MachineTotalBytes = 8 * GiB, MachineUsageSource = "NVML(夹具)", AvailableForReservationBytes = 6 * GiB },
            Hags = true,
        };
        var p2 = BuildSafe(builder, igpuOwner, Check);
        Check("② 核显采集 + 共享纹理给独显编码", p2.Capture == CapturePath.SharedTextureToDiscrete, p2.Capture.ToString());
        Check("② 编码后端走独显 NVENC", p2.Encoder == EncoderKind.Nvenc, p2.Encoder.ToString());
        Check("② 共享纹理标记打开", p2.UseSharedTexture);
        Check("② vram 0.25 → realtime", p2.Priority == PriorityClass.Realtime, p2.Priority.ToString());
        Check("② 健康样本不降级", p2.Degrade == DegradeLevel.None);

        // ───────────────── ③ 双 GPU 主屏挂独显 ─────────────────
        Console.WriteLine("EnvironmentMatrix ③ 双 GPU 主屏挂独显");
        var dgpuOwner = new EncodeEnvironment
        {
            Adapters =
            {
                Adapter(4, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 8 * GiB),
                Adapter(5, VendorCategory.Intel, AdapterRole.PhysicalIntegrated, 1 * GiB),
            },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
            Vram = new VideoMemoryInfo { BudgetBytes = 8 * GiB, MachineUsedBytes = 7 * GiB, MachineTotalBytes = 8 * GiB, MachineUsageSource = "NVML(夹具)", AvailableForReservationBytes = 1 * GiB },
            Hags = true,
        };
        var p3 = BuildSafe(builder, dgpuOwner, Check);
        Check("③ 独显 DDA 按 LUID 锁定", p3.Capture == CapturePath.DdaGrabLuidLocked, p3.Capture.ToString());
        Check("③ 锁定 LUID = 主屏适配器 LUID", p3.OwnerLuid == 4UL, p3.OwnerLuid?.ToString());
        Check("③ 后端选 NVENC", p3.Encoder == EncoderKind.Nvenc, p3.Encoder.ToString());
        Check("③ vram 0.875 > 0.85 且 HAGS → high", p3.Priority == PriorityClass.High, p3.Priority.ToString());
        Check("③ high 理由写入决策摘要", p3.DecisionSummary.Contains("high", StringComparison.Ordinal), p3.DecisionSummary);

        // ───────────────── ④ 3+ 虚拟显示适配器 ─────────────────
        Console.WriteLine("EnvironmentMatrix ④ 3+ 虚拟显示适配器");
        var virtualOnly = new EncodeEnvironment
        {
            Adapters =
            {
                Adapter(6, VendorCategory.Other, AdapterRole.Virtual, 0, virt: true),
                Adapter(7, VendorCategory.Other, AdapterRole.Virtual, 0, virt: true),
                Adapter(8, VendorCategory.Other, AdapterRole.Virtual, 0, virt: true),
            },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Software },
            Vram = new VideoMemoryInfo(),
            Hags = false,
        };
        var p4 = BuildSafe(builder, virtualOnly, Check);
        Check("④ 全虚拟适配器 → gdigrab", p4.Capture == CapturePath.GdiGrab, p4.Capture.ToString());
        Check("④ 无硬件后端 → 软编", p4.Encoder == EncoderKind.Software, p4.Encoder.ToString());
        Check("④ 兜底路径 realtime", p4.Priority == PriorityClass.Realtime);
        Check("④ 不抛异常且产出 argv", p4.ToArgv(new PlanRequest { Width = 1920, Height = 1080, Fps = 60, Gop = 60 }).Count > 0);

        // ───────────────── ⑤ 无 NVML / 无 NVENC（纯 AMD） ─────────────────
        Console.WriteLine("EnvironmentMatrix ⑤ 无 NVML/无 NVENC（纯 AMD）");
        var amdOnly = new EncodeEnvironment
        {
            Adapters = { Adapter(9, VendorCategory.Amd, AdapterRole.PhysicalDiscrete, 6 * GiB) },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Amf, EncoderKind.Software },
            Vram = new VideoMemoryInfo { BudgetBytes = 6 * GiB, MachineUsedBytes = 2 * GiB, MachineTotalBytes = 6 * GiB, MachineUsageSource = "NVML(夹具)", AvailableForReservationBytes = 4 * GiB },
            Power = new PowerTelemetry { Readable = false },
            Hags = true,
        };
        var p5 = BuildSafe(builder, amdOnly, Check);
        Check("⑤ 后端选 AMF（不按厂商臆测 NVENC）", p5.Encoder == EncoderKind.Amf, p5.Encoder.ToString());
        Check("⑤ 单 GPU → 同卡直采直编", p5.Capture == CapturePath.SameCardDirect, p5.Capture.ToString());
        Check("⑤ 功耗不可读 → 跳过功耗墙",
            p5.ReasonSteps.Any(r => r.Contains("遥测不可读", StringComparison.Ordinal)),
            string.Join(" / ", p5.ReasonSteps));
        Check("⑤ AMF argv 不带 NVENC 专有参数",
            !ArgvHas(p5, "-spatial_aq") && !ArgvHas(p5, "-multipass") && !ArgvHas(p5, "-zerolatency") && !ArgvHas(p5, "-low_power"));
        Check("⑤ vram 0.33 → realtime", p5.Priority == PriorityClass.Realtime, p5.Priority.ToString());

        // ───────────────── ⑥ 显存预算 <1GB ─────────────────
        Console.WriteLine("EnvironmentMatrix ⑥ 显存预算 <1GB");
        var tightVram = new EncodeEnvironment
        {
            Adapters = { Adapter(10, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 512UL * 1024 * 1024) },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
            Vram = new VideoMemoryInfo { BudgetBytes = 512UL * 1024 * 1024, MachineUsedBytes = 300UL * 1024 * 1024, MachineTotalBytes = 512UL * 1024 * 1024, MachineUsageSource = "NVML(夹具)", AvailableForReservationBytes = 212UL * 1024 * 1024 },
            Hags = true,
        };
        var p6 = BuildSafe(builder, tightVram, Check);
        Check("⑥ 单 GPU → 同卡直采直编", p6.Capture == CapturePath.SameCardDirect, p6.Capture.ToString());
        Check("⑥ 显存款紧 → 表面数 ≤2", p6.Surfaces <= 2, p6.Surfaces.ToString());
        Check("⑥ 显存款紧 → 预设下调一档", p6.Preset != "p1", p6.Preset);
        Check("⑥ vram 0.586 < 0.85 → realtime", p6.Priority == PriorityClass.Realtime, p6.Priority.ToString());
        Check("⑥ 无功耗数据不影响其它逻辑",
            p6.ReasonSteps.Any(r => r.Contains("跳过功耗墙", StringComparison.Ordinal)));

        // ───────────────── ⑦ 探测直接抛异常的兜底 ─────────────────
        Console.WriteLine("EnvironmentMatrix ⑦ 探测抛异常兜底");
        var broken = EncodeEnvironment.Conservative("探测抛异常：模拟 NVML/DXGI 初始化失败");
        EncodingPlan p7 = Fallback();
        bool noThrow = true;
        string? throwMsg = null;
        try
        {
            p7 = builder.Build(broken);
        }
        catch (Exception ex)
        {
            noThrow = false;
            throwMsg = ex.Message;
        }

        // 断言必须放在 try/catch 之外：原先成功/失败两条分支各有一条 Check，
        // 实际只执行其中一条，导致"源码里数出 45 条、实际只跑 44 条"。
        // 回归脚本若用"实际执行条数 ≥ 预期条数"把关，这种互斥写法会造成假绿，故合并为一条。
        Check("⑦ 探测异常不向外抛", noThrow, throwMsg);

        Check("⑦ 兜底采集 = gdigrab", p7.Capture == CapturePath.GdiGrab, p7.Capture.ToString());
        Check("⑦ 兜底编码 = 软编", p7.Encoder == EncoderKind.Software, p7.Encoder.ToString());
        Check("⑦ 兜底 realtime", p7.Priority == PriorityClass.Realtime);
        Check("⑦ 降级原因进入日志条目", p7.LogEntries.Any(l => l.Contains("兜底", StringComparison.Ordinal)));
        Check("⑦ 兜底仍能渲染 argv", p7.ToArgv(new PlanRequest { Width = 1280, Height = 720, Fps = 30, Gop = 30 }).Count > 0);
        // 兜底计划不得携带任何"必须探测成功才成立"的选择（共享纹理/硬件后端/LUID 锁定）。
        Check("⑦ 兜底计划不依赖硬件探测结果",
            p7.Capture == CapturePath.GdiGrab && p7.Encoder == EncoderKind.Software && !p7.UseSharedTexture,
            $"{p7.Capture}/{p7.Encoder}/shared={p7.UseSharedTexture}");

        // ───────────────── 降级链：掉帧逐级降、稳定逐级恢复 ─────────────────
        Console.WriteLine("EnvironmentMatrix ⑧ 降级/恢复链路");
        var degradeBase = new EncodeEnvironment
        {
            Adapters = { Adapter(11, VendorCategory.Nvidia, AdapterRole.PhysicalDiscrete, 8 * GiB) },
            DisplayOwnerAdapterIndex = 0,
            EncoderBackends = { EncoderKind.Nvenc, EncoderKind.Software },
            Vram = new VideoMemoryInfo { BudgetBytes = 8 * GiB, MachineUsedBytes = 3 * GiB, MachineTotalBytes = 8 * GiB, MachineUsageSource = "NVML(夹具)", AvailableForReservationBytes = 5 * GiB },
            Hags = true,
        };

        var healthy = builder.Build(degradeBase, runtime: new RuntimeSnapshot { MeasuredFps = 60, TargetFps = 60 });
        Check("⑧ 健康帧 → None", healthy.Degrade == DegradeLevel.None);

        var drop1 = builder.Build(degradeBase, runtime: new RuntimeSnapshot { MeasuredFps = 50, TargetFps = 60, BelowTargetSeconds = 1 });
        Check("⑧ 掉帧 1s → ColorDown", drop1.Degrade == DegradeLevel.ColorDown, drop1.Degrade.ToString());
        Check("⑧ ColorDown 关掉 4:4:4", !drop1.TrueColor444);

        var drop2 = builder.Build(degradeBase, runtime: new RuntimeSnapshot { MeasuredFps = 45, TargetFps = 60, BelowTargetSeconds = 6 });
        Check("⑧ 掉帧 6s → ResolutionDown", drop2.Degrade == DegradeLevel.ResolutionDown, drop2.Degrade.ToString());

        var drop3 = builder.Build(degradeBase, runtime: new RuntimeSnapshot { MeasuredFps = 40, TargetFps = 60, BelowTargetSeconds = 9 });
        Check("⑧ 掉帧 9s → PresetDown", drop3.Degrade == DegradeLevel.PresetDown, drop3.Degrade.ToString());

        var recover = builder.Build(degradeBase, runtime: new RuntimeSnapshot { MeasuredFps = 60, TargetFps = 60, RecoverStableSeconds = 30 });
        Check("⑧ 稳定 30s → 回到 None", recover.Degrade == DegradeLevel.None, recover.Degrade.ToString());
        Check("⑧ 恢复条目写入日志", recover.LogEntries.Any(l => l.Contains("恢复", StringComparison.Ordinal)));

        // ───────────────── 替身注入：IEnvironmentProbe 可替换 ─────────────────
        Console.WriteLine("EnvironmentMatrix ⑨ 可注入替身");
        var stub = new StubProbe(amdOnly);
        var viaStub = BuildSafe(builder, stub.Probe(), Check);
        Check("⑨ 替身返回环境经决策器产出 AMF 计划", viaStub.Encoder == EncoderKind.Amf, viaStub.Encoder.ToString());
        Check("⑨ LightRefresh 沿用旧快照不炸", stub.LightRefresh(amdOnly).EncoderBackends.Contains(EncoderKind.Amf));

        return failed;
    }

    private static EncodingPlan BuildSafe(EncodingPlanBuilder builder, EncodeEnvironment env,
        Action<string, bool, string?> check)
    {
        try
        {
            return builder.Build(env);
        }
        catch (Exception ex)
        {
            check("决策器不抛异常", false, ex.Message);
            return Fallback();
        }
    }

    private static EncodingPlan Fallback() => new()
    {
        Capture = CapturePath.GdiGrab,
        Encoder = EncoderKind.Software,
        FfmpegEncoderName = "libx264",
        Priority = PriorityClass.Realtime,
    };

    private static bool ArgvHas(EncodingPlan plan, string arg) =>
        plan.ToArgv(new PlanRequest { Width = 1920, Height = 1080, Fps = 60, Gop = 60 }).Contains(arg);

    private static AdapterInfo Adapter(ulong luid, VendorCategory vendor, AdapterRole role, ulong vram,
        bool sw = false, bool virt = false, string desc = "probe") => new()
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
        IsSoftwareAdapter = sw,
        IsVirtualDisplay = virt,
        Role = role,
        Description = desc,
    };

    private sealed class StubProbe : IEnvironmentProbe
    {
        private readonly EncodeEnvironment _env;

        public StubProbe(EncodeEnvironment env) => _env = env;

        public EncodeEnvironment Probe() => _env;

        public EncodeEnvironment LightRefresh(EncodeEnvironment current) => current;
    }
}

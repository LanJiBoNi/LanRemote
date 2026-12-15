namespace LanRemote.Agent.Encoding;

/// <summary>决策可调阈值（默认值即配置基线；可被实测覆盖）。不含任何机器事实。</summary>
public sealed class PlanOptions
{
    /// <summary>显存占用比高于此值才进入 high 优先级。</summary>
    public double VramHighWatermarkRatio { get; init; } = 0.85;

    /// <summary>实测帧率低于目标的此比例即判为掉帧。</summary>
    public double BelowTargetRatio { get; init; } = 0.85;

    /// <summary>连续低于目标多少秒才触发降级第一级。</summary>
    public int BelowTargetSeconds { get; init; } = 3;

    /// <summary>回升后稳定多少秒才允许逐级恢复。</summary>
    public int RecoverStableSeconds { get; init; } = 30;

    /// <summary>功耗 draw/limit 高于此比例视为撞功耗墙。</summary>
    public double PressureRatio { get; init; } = 0.95;

    /// <summary>撞功耗墙持续多少秒才主动下调自身开销。</summary>
    public int PressureSeconds { get; init; } = 10;

    /// <summary>默认编码表面（参考帧/切片）数量。</summary>
    public int DefaultSurfaces { get; init; } = 4;

    /// <summary>显存预算低于此字节数视为显存款紧。</summary>
    public ulong SmallVramBudgetBytes { get; init; } = 1UL * 1024 * 1024 * 1024;
}

/// <summary>运行期实测快照（由主链路在运行中喂入；本阶段不接主链路）。</summary>
public sealed class RuntimeSnapshot
{
    public double MeasuredFps { get; init; }
    public double TargetFps { get; init; }

    /// <summary>已连续低于目标多少秒。</summary>
    public int BelowTargetSeconds { get; init; }

    /// <summary>已撞功耗墙多少秒。</summary>
    public int PressureSeconds { get; init; }

    /// <summary>已回升稳定多少秒。</summary>
    public int RecoverStableSeconds { get; init; }
}

/// <summary>
/// 决策器：把 <see cref="EncodeEnvironment"/> + 运行期快照翻译成 <see cref="EncodingPlan"/>。
/// 规则全部写成"如果…则…"，每条附理由字符串；后端参数只按能力表出现，
/// 绝不把 NVENC 专有参数甩给 QSV/AMF。
/// </summary>
public sealed class EncodingPlanBuilder
{
    private static readonly EncoderKind[] BackendPreference =
    {
        EncoderKind.Nvenc,
        EncoderKind.Qsv,
        EncoderKind.Amf,
        EncoderKind.MediaFoundation,
        EncoderKind.Software,
    };

    public EncodingPlan Build(EncodeEnvironment env, PlanOptions? options = null, RuntimeSnapshot? runtime = null)
    {
        options ??= new PlanOptions();
        var reasons = new List<string>();
        var logs = new List<string>();

        // ① 兜底：探测失败 / 无适配器 → gdigrab + 软编，会话照常建立。
        if (env.ProbeFailed || env.Adapters.Count == 0)
        {
            string reason = string.IsNullOrEmpty(env.DegradeReason)
                ? "探测失败或适配器枚举为空 → gdigrab + 软编保守路径"
                : env.DegradeReason!;
            reasons.Add(reason);
            logs.Add($"[兜底] {reason}");
            return FallbackPlan(reasons, logs, env);
        }

        var capture = DecideCapture(env, reasons);
        var encoder = DecideBackend(env, reasons);
        var cap = EncoderCapabilityTable.For(encoder);

        // ② 优先级：HAGS 开 且 显存占用比超阈值 → high；否则 realtime。
        // 占用比只认机器级读数（NVML）；读不到就不触发 high，并在理由里写明"不可读"，不许当 0 也不许猜。
        double? vramRatio = VramRatio(env.Vram);
        bool highPriority = env.Hags && vramRatio is double vr && vr > options.VramHighWatermarkRatio;
        var priority = highPriority ? PriorityClass.High : PriorityClass.Realtime;
        reasons.Add(highPriority
            ? $"HAGS 开启且 vram 占用比 {vramRatio!.Value:F2} > {options.VramHighWatermarkRatio:F2} → 优先级 high"
              + $"（机器级占用，来源 {env.Vram.MachineUsageSource}）"
            : vramRatio is double r
                ? $"未命中 high 条件（HAGS={env.Hags}，机器级 vram 占用比 {r:F2}，来源 {env.Vram.MachineUsageSource}）→ 优先级 realtime"
                : $"机器级 vram 占用不可读（{env.Vram.MachineUsageSource}）→ 跳过水位判断，不触发 high，优先级 realtime");

        // ③ 能力表参数：后端不支持的组一律不加；低延迟方向默认 B 帧关、lookahead=0。
        int surfaces = options.DefaultSurfaces;
        string preset = cap.PresetDefault;
        bool zeroLatency = cap.SupportsZeroLatency;
        int lookahead = cap.SupportsLookahead ? 0 : 0;
        bool bFrames = false;

        // 显存款紧：预算 <1GB → 下调表面数与预设，理由记入步骤。
        if (env.Vram.BudgetBytes > 0 && env.Vram.BudgetBytes < options.SmallVramBudgetBytes)
        {
            surfaces = Math.Min(surfaces, 2);
            preset = DowngradePreset(preset);
            reasons.Add($"显存预算 {env.Vram.BudgetBytes / (1024.0 * 1024.0):F0}MB < 1GB → 下调表面数={surfaces}、预设={preset}");
        }

        // ④ 功耗墙：可读且 draw/limit 超阈值持续 10 秒 → 主动下调自身开销；不提频、不抢电。
        ApplyPowerWall(env, options, runtime, reasons, logs, ref surfaces, ref preset);

        // ⑤ 降级/恢复：连续掉帧逐级降；回升稳定 30 秒逐级恢复。计数与日志各自独立。
        DegradeLevel level = ApplyDegrade(env, options, runtime, reasons, logs, ref preset);
        bool trueColor = level < DegradeLevel.ColorDown;

        string ffmpegName = FfmpegName(encoder, hevc: false);
        var plan = new EncodingPlan
        {
            Capture = capture.Path,
            Encoder = encoder,
            FfmpegEncoderName = ffmpegName,
            Priority = priority,
            OwnerLuid = capture.OwnerLuid,
            UseSharedTexture = capture.Path == CapturePath.SharedTextureToDiscrete,
            TrueColor444 = trueColor,
            Surfaces = surfaces,
            LookaheadFrames = lookahead,
            BFrames = bFrames,
            ZeroLatency = zeroLatency,
            Preset = preset,
            Gop = ResolveGop(runtime),
            BitrateKbps = 0,
            MaxrateKbps = 0,
            BufsizeKbps = 0,
            Degrade = level,
            DownGradeCount = (int)level,
            UpGradeCount = 0,
            ReasonSteps = reasons,
            LogEntries = logs,
        };

        plan.DecisionSummary = BuildSummary(plan, vramRatio, options);
        return plan;
    }

    private sealed record CaptureDecision(CapturePath Path, ulong? OwnerLuid);

    private CaptureDecision DecideCapture(EncodeEnvironment env, List<string> reasons)
    {
        var physical = env.Adapters
            .Where(a => !a.IsSoftwareAdapter && !a.IsVirtualDisplay)
            .ToList();

        if (env.DisplayOwnerAdapterIndex is not int ownerIdx || ownerIdx < 0 || ownerIdx >= env.Adapters.Count)
        {
            reasons.Add("主屏归属未知（DXGI Output 未匹配到主屏）→ gdigrab 保守路径");
            return new CaptureDecision(CapturePath.GdiGrab, null);
        }

        var owner = env.Adapters[ownerIdx];
        bool hasHardwareBackend = env.EncoderBackends.Any(b => b != EncoderKind.Software);

        // 单 GPU → 同卡直采直编。
        if (physical.Count == 1)
        {
            reasons.Add("只枚举到一块物理 GPU → 同卡直采直编");
            return new CaptureDecision(CapturePath.SameCardDirect, owner.Luid);
        }

        // 主屏挂独显 → 独显 DDA，按 LUID 锁适配器。
        if (owner.Role == AdapterRole.PhysicalDiscrete)
        {
            if (hasHardwareBackend)
            {
                reasons.Add("主屏归属=独显且硬件后端可用 → 独显 DDA，按 LUID 锁定适配器");
                return new CaptureDecision(CapturePath.DdaGrabLuidLocked, owner.Luid);
            }

            reasons.Add("主屏归属=独显但无可用硬件后端 → gdigrab 保守路径");
            return new CaptureDecision(CapturePath.GdiGrab, null);
        }

        // 主屏挂核显，且存在另一块物理 GPU 可借 → 核显采集 + 共享纹理给独显编码。
        if (owner.Role == AdapterRole.PhysicalIntegrated)
        {
            bool otherPhysical = physical.Any(a => a.Luid != owner.Luid);
            if (otherPhysical && hasHardwareBackend)
            {
                reasons.Add("主屏归属=核显且存在独显编码后端 → 核显采集 + 共享纹理给独显编码");
                return new CaptureDecision(CapturePath.SharedTextureToDiscrete, owner.Luid);
            }

            reasons.Add("核显归属且无可借物理 GPU → 同卡直采直编");
            return new CaptureDecision(CapturePath.SameCardDirect, owner.Luid);
        }

        reasons.Add("主屏挂在软件/虚拟显示适配器上 → gdigrab 保守路径");
        return new CaptureDecision(CapturePath.GdiGrab, null);
    }

    private static EncoderKind DecideBackend(EncodeEnvironment env, List<string> reasons)
    {
        foreach (var kind in BackendPreference)
        {
            if (env.EncoderBackends.Contains(kind))
            {
                reasons.Add($"编码后端按存在性排序取第一个：{kind} 实测可加载 → 选用 {kind}");
                return kind;
            }
        }

        reasons.Add("无任何实测可用的硬件后端 → 退软编");
        return EncoderKind.Software;
    }

    private static void ApplyPowerWall(EncodeEnvironment env, PlanOptions options, RuntimeSnapshot? runtime,
        List<string> reasons, List<string> logs, ref int surfaces, ref string preset)
    {
        var power = env.Power;
        if (!power.Readable || power.DrawWatts is not double draw || power.LimitWatts is not double limit || limit <= 0)
        {
            reasons.Add("功耗遥测不可读 → 跳过功耗墙，不影响其它逻辑");
            logs.Add("[功耗] 遥测不可读，跳过功耗墙");
            return;
        }

        double ratio = draw / limit;
        int pressureSeconds = runtime?.PressureSeconds ?? 0;
        if (ratio > options.PressureRatio && pressureSeconds >= options.PressureSeconds)
        {
            surfaces = Math.Max(2, surfaces - 1);
            preset = DowngradePreset(preset);
            reasons.Add($"功耗墙 draw/limit={ratio:F2} > {options.PressureRatio:F2} 持续 {pressureSeconds}s → "
                       + $"下调表面数={surfaces}、预设={preset}（不提频、不抢电）");
            logs.Add($"[功耗] 撞功耗墙 {ratio:F2} 持续 {pressureSeconds}s → 下调表面数/预设");
        }
        else
        {
            reasons.Add($"功耗水位正常（draw/limit={ratio:F2}，阈值 {options.PressureRatio:F2}）→ 不主动下调");
        }
    }

    private static DegradeLevel ApplyDegrade(EncodeEnvironment env, PlanOptions options, RuntimeSnapshot? runtime,
        List<string> reasons, List<string> logs, ref string preset)
    {
        if (runtime is null || runtime.TargetFps <= 0) return DegradeLevel.None;

        double ratio = runtime.MeasuredFps / runtime.TargetFps;
        if (ratio < options.BelowTargetRatio)
        {
            int seconds = runtime.BelowTargetSeconds;
            DegradeLevel level;
            if (seconds >= options.BelowTargetSeconds * 3) level = DegradeLevel.PresetDown;
            else if (seconds >= options.BelowTargetSeconds * 2) level = DegradeLevel.ResolutionDown;
            else if (seconds >= 1) level = DegradeLevel.ColorDown;
            else level = DegradeLevel.None;

            if (level > DegradeLevel.None)
            {
                preset = DowngradePreset(preset);
                reasons.Add($"实测 {runtime.MeasuredFps:F0}fps / 目标 {runtime.TargetFps:F0}fps = {ratio:F2} < {options.BelowTargetRatio:F2} "
                           + $"持续 {seconds}s → 降级到 {level}");
                logs.Add($"[降级] {level}：帧率 {ratio:F2} 持续 {seconds}s");
            }

            return level;
        }

        // 回升稳定够久 → 逐级恢复（恢复计数在计划里独立记录）。
        if (runtime.RecoverStableSeconds >= options.RecoverStableSeconds)
        {
            reasons.Add($"帧率回升到 {ratio:F2} 并稳定 {runtime.RecoverStableSeconds}s ≥ {options.RecoverStableSeconds}s → 逐级恢复");
            logs.Add("[恢复] 稳定达标，逐级恢复参数");
        }

        return DegradeLevel.None;
    }

    /// <summary>
    /// 机器级显存占用比；读不到返回 null（**不许当 0**，否则水位保护又变成永远不触发）。
    /// 只认 NVML 的机器级读数：DXGI `CurrentUsage` 是 per-process 语义，被控端进程不建 D3D 设备时恒 0。
    /// </summary>
    private static double? VramRatio(VideoMemoryInfo vram)
    {
        if (!vram.MachineUsageReadable) return null;
        double? ratio = vram.MachineUsageRatio;
        if (ratio is not double r) return null;
        if (r < 0) return 0;
        return r > 1 ? 1 : r;
    }

    private static string DowngradePreset(string preset) => preset switch
    {
        "p1" => "p2",
        "p2" => "p3",
        "veryfast" => "faster",
        "faster" => "fast",
        "speed" => "balanced",
        "balanced" => "quality",
        "superfast" => "faster",
        "ultrafast" => "superfast",
        _ => preset,
    };

    /// <summary>
    /// 后端类别 → ffmpeg 编码器名。公开给接线层用（计划里存的是类别，落到候选顺序要按当前编码族翻译）。
    /// </summary>
    public static string FfmpegName(EncoderKind kind, bool hevc) => kind switch
    {
        EncoderKind.Nvenc => hevc ? "hevc_nvenc" : "h264_nvenc",
        EncoderKind.Qsv => hevc ? "hevc_qsv" : "h264_qsv",
        EncoderKind.Amf => hevc ? "hevc_amf" : "h264_amf",
        EncoderKind.MediaFoundation => hevc ? "hevc_mf" : "h264_mf",
        _ => hevc ? "libx265" : "libx264",
    };

    private static int ResolveGop(RuntimeSnapshot? runtime) => 0;

    private static EncodingPlan FallbackPlan(List<string> reasons, List<string> logs, EncodeEnvironment env)
    {
        return new EncodingPlan
        {
            Capture = CapturePath.GdiGrab,
            Encoder = EncoderKind.Software,
            FfmpegEncoderName = "libx264",
            Priority = PriorityClass.Realtime,
            TrueColor444 = false,
            Surfaces = 2,
            LookaheadFrames = 0,
            BFrames = false,
            ZeroLatency = true,
            Preset = "superfast",
            ReasonSteps = reasons,
            LogEntries = logs,
            Degrade = DegradeLevel.None,
            DecisionSummary = reasons.Count > 0 ? reasons[^1] : "兜底：gdigrab + 软编",
        };
    }

    private static string BuildSummary(EncodingPlan plan, double? vramRatio, PlanOptions options)
    {
        string owner = plan.Capture switch
        {
            CapturePath.DdaGrabLuidLocked => "主屏归属=独显",
            CapturePath.SharedTextureToDiscrete => "主屏归属=核显",
            CapturePath.SameCardDirect => "单 GPU 同卡",
            CapturePath.GdiGrab => "全不可用",
            _ => "归属未知",
        };

        string priority = plan.Priority == PriorityClass.High
            ? $"high（vram {vramRatio:F2}>{options.VramHighWatermarkRatio:F2}）"
            : vramRatio is null ? "realtime（vram 不可读，未判水位）" : "realtime";

        return $"因为 {owner} → 选 {plan.Capture} + {plan.Encoder}，优先级 {priority}";
    }
}

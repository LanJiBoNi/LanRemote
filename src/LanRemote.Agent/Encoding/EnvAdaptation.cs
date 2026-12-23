using System.Diagnostics;
using System.Globalization;
using LanRemote.Shared;
using LanRemote.Shared.Diag;

namespace LanRemote.Agent.Encoding;

/// <summary>
/// 三层接线的三个独立开关 + 探测整体超时。
///
/// 每层各有一个开关，任一关掉都只影响自己那一层，链路整体退回接入前的样子：
/// <list type="bullet">
/// <item><c>LANREMOTE_ENV_PROBE</c>：探测层。关 = 一次 DXGI/NVML/注册表都不碰，环境为空。</item>
/// <item><c>LANREMOTE_ENV_PLAN</c>：决策层。关 = 有环境也不出计划。</item>
/// <item><c>LANREMOTE_ENV_FALLBACK</c>：兜底层。默认关 = 探测失败的"gdigrab+软编"计划<b>只记录不接管</b>。
/// 兜底一旦接管就是把在跑的好链路换成软编，那才是真正的静默降级，所以默认不接管，要显式打开。</item>
/// <item><c>LANREMOTE_ENV_TIMEOUT_MS</c>：探测整体超时（默认 2400ms，夹在 50..5000）。</item>
/// </list>
/// 非法取值一律记一条告警后回落默认值，不抛异常、不悄悄改成别的语义。
/// </summary>
public sealed class EnvSwitches
{
    public const string ProbeVar = "LANREMOTE_ENV_PROBE";
    public const string PlanVar = "LANREMOTE_ENV_PLAN";
    public const string FallbackVar = "LANREMOTE_ENV_FALLBACK";
    public const string TimeoutVar = "LANREMOTE_ENV_TIMEOUT_MS";

    // 2026-12-18 现场实测：这台机器一次完整探测要 575–810ms（8 块适配器 + NVML + DXGI），
    // 旧默认 800ms 正好压在实测耗时上 —— 同一个二进制一半概率判"超时"，
    // 决策链等于随机作废（22:29:56 / 22:31:02 / 22:31:06 连续三次 800ms 卡死）。
    // 阈值抬到 2400ms：给最坏情况 3 倍余量，探测慢不再被误判成"探测失败"。
    public const int DefaultProbeTimeoutMs = 2400;
    public const int MinProbeTimeoutMs = 50;
    public const int MaxProbeTimeoutMs = 5000;

    /// <summary>探测层开关。</summary>
    public bool ProbeEnabled { get; init; } = true;

    /// <summary>决策层开关。</summary>
    public bool PlanEnabled { get; init; } = true;

    /// <summary>兜底层接管开关（默认关：兜底计划只记录，不改在跑的链路）。</summary>
    public bool FallbackTakeover { get; init; }

    /// <summary>探测整体超时（毫秒）。</summary>
    public int ProbeTimeoutMs { get; init; } = DefaultProbeTimeoutMs;

    public static EnvSwitches Default { get; } = new();

    /// <summary>从进程环境变量读；测试用 <see cref="FromLookup"/> 喂伪造字典。</summary>
    public static EnvSwitches FromEnvironment(Action<string>? warn = null) =>
        FromLookup(Environment.GetEnvironmentVariable, warn);

    /// <summary>
    /// 按查表函数解析开关。非法值 = 告警 + 回落默认，不做"猜用户想表达什么"。
    /// </summary>
    public static EnvSwitches FromLookup(Func<string, string?> lookup, Action<string>? warn = null)
    {
        bool probe = ReadBool(lookup, ProbeVar, true, warn);
        bool plan = ReadBool(lookup, PlanVar, true, warn);
        bool fallback = ReadBool(lookup, FallbackVar, false, warn);

        int timeout = DefaultProbeTimeoutMs;
        string? rawTimeout = lookup(TimeoutVar);
        if (!string.IsNullOrWhiteSpace(rawTimeout))
        {
            if (int.TryParse(rawTimeout.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                timeout = Math.Clamp(parsed, MinProbeTimeoutMs, MaxProbeTimeoutMs);
                if (timeout != parsed)
                {
                    warn?.Invoke($"[环境] {TimeoutVar}='{rawTimeout}' 超出 {MinProbeTimeoutMs}..{MaxProbeTimeoutMs}，夹取为 {timeout}ms");
                }
            }
            else
            {
                warn?.Invoke($"[环境] {TimeoutVar}='{rawTimeout}' 非法（应为毫秒整数），回落默认 {DefaultProbeTimeoutMs}ms");
            }
        }

        return new EnvSwitches
        {
            ProbeEnabled = probe,
            PlanEnabled = plan,
            FallbackTakeover = fallback,
            ProbeTimeoutMs = timeout,
        };
    }

    private static bool ReadBool(Func<string, string?> lookup, string name, bool fallback, Action<string>? warn)
    {
        string? raw = lookup(name);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;

        switch (raw.Trim().ToLowerInvariant())
        {
            case "1":
            case "true":
            case "on":
            case "yes":
                return true;
            case "0":
            case "false":
            case "off":
            case "no":
                return false;
            default:
                warn?.Invoke($"[环境] {name}='{raw}' 非法（应为 0/1），回落默认 {(fallback ? "开" : "关")}");
                return fallback;
        }
    }

    /// <summary>开关形态一句话（写进自证日志，让人一眼看到"这次到底开了哪几层"）。</summary>
    public string Describe() =>
        $"探测={(ProbeEnabled ? "开" : "关")}/决策={(PlanEnabled ? "开" : "关")}"
        + $"/兜底接管={(FallbackTakeover ? "开" : "关")}/超时={ProbeTimeoutMs}ms";
}

/// <summary>
/// 一次接线的完整结果：三层各自的结论 + 自证链路 + 是否真的改动了链路 + 回退原因。
/// 纯数据对象（除了链路是可变列表供回退追加），不碰硬件。
/// </summary>
public sealed class EnvDecision
{
    public EnvSwitches Switches { get; init; } = EnvSwitches.Default;

    /// <summary>探测层结果；探测层关闭或探测异常时为 null。</summary>
    public EncodeEnvironment? Env { get; set; }

    /// <summary>决策层结果；探测层关闭 / 决策层关闭 / 决策异常时为 null。</summary>
    public EncodingPlan? Plan { get; set; }

    /// <summary>探测是否真的跑过（开关关闭时为 false，可用于断言"关掉就一次都不碰硬件"）。</summary>
    public bool ProbeRan { get; set; }

    /// <summary>探测是否整体超时。</summary>
    public bool TimedOut { get; set; }

    /// <summary>探测总耗时（毫秒）。</summary>
    public long ProbeElapsedMs { get; set; }

    /// <summary>生效层是否真的改动了链路（false = 完全按原链路跑）。</summary>
    public bool Applied { get; set; }

    /// <summary>兜底是否接管（计划退 gdigrab+软编并真的落到链路）。</summary>
    public bool FallbackTakeover { get; set; }

    /// <summary>回退原因（生效后起不来时写入；一旦写入，本次进程不再干预链路）。</summary>
    public string? RollbackReason { get; set; }

    /// <summary>
    /// 计划后端在本机 ffmpeg 候选表里没有对应编码器（例如 MediaFoundation → h264_mf）。
    /// 置位后自证串会如实写"未改链路"，不许出现"写着生效、其实没改"。
    /// </summary>
    public bool PlanBackendUnavailable { get; set; }

    /// <summary>
    /// 这份决策是"预取还没就绪"的兜底占位（<see cref="ProbeRan"/>=false、<see cref="Plan"/>=null）。
    /// 建流路径拿到它就该一眼知道：本次没探、没改顺序，等下一轮预取完成后才可能有计划。
    /// </summary>
    public bool PrefetchPending { get; set; }

    /// <summary>①②③ 决策链（逐行，日志与诊断文件里原样输出）。</summary>
    public List<string> Chain { get; init; } = new();

    /// <summary>一句话自证串（单行，方便 grep「[环境] 决策链」）。</summary>
    public string ChainSummary { get; set; } = string.Empty;
}

/// <summary>
/// 三层接线层：把「探测 → 决策 → 兜底」接进主链路，并且任何一步都能退回去。
///
/// 接入点只有两处（见 <c>H264Encoder</c>）：
/// <list type="number">
/// <item>启动管道时取一次决策（进程内只探一次，绝不每次切档都探）；</item>
/// <item>编码器候选顺序按计划后端前置；首选起不来就地 <see cref="Rollback"/>，退回原顺序。</item>
/// </list>
///
/// 刻意<b>不</b>接管的事：采集路径（ddagrab/gdigrab）与码率/像素参数。采集路径由会话按虚拟屏/物理屏
/// 实测决定，计划只在日志里留下"建议 vs 实际"的对照，切换留给有真机证据的下一轮；码率参数已被
/// LANREMOTE_* 实测组管着，这里再动一遍只会打架。
/// </summary>
public sealed class EnvAdaptation
{
    private static readonly object ActiveGate = new();
    private static EnvAdaptation? _active;

    private readonly IEnvironmentProbe _probe;
    private readonly EncodingPlanBuilder _builder = new();
    private readonly object _gate = new();
    private EnvDecision? _decision;
    private EnvDecision? _notReady;
    private bool _rolledBack;

    /// <summary>最近一次成功算出来的决策摘要（探测超时时日志要写明"沿用的是哪一套"）。</summary>
    private string LastGoodSummary { get; set; } =
        "尚无（按原链路：DdaGrabLuidLocked + Nvenc）";
    // 预取状态：_prefetchStarted 防重复起线程，_prefetchCompleted 供诊断/单测确认预取已收尾。
    private bool _prefetchStarted;
    private bool _prefetchCompleted;

    public EnvAdaptation(IEnvironmentProbe probe, EnvSwitches? switches = null)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        Switches = switches ?? EnvSwitches.Default;
    }

    public EnvSwitches Switches { get; }

    /// <summary>主链路用的进程级实例：真探测器 + 环境变量开关，懒建。</summary>
    public static EnvAdaptation Active
    {
        get
        {
            lock (ActiveGate)
            {
                return _active ??= new EnvAdaptation(new DxgiEnvironmentProbe(), EnvSwitches.FromEnvironment(Log.Warn));
            }
        }
        set
        {
            lock (ActiveGate)
            {
                _active = value;
            }
        }
    }

    /// <summary>本次接线的决策（未接线时为 null）。</summary>
    public EnvDecision? Decision
    {
        get
        {
            lock (_gate)
            {
                return _decision;
            }
        }
    }

    /// <summary>
    /// 进程启动时**后台预取**一次环境决策，建流时只读缓存。
    ///
    /// 缺陷背景（2026-12-15 真机）：首次探测 391ms，而它原来是在"按下连接、正在起流"那一刻同步跑的，
    /// 于是建流平白多等 0.4 秒。现在把这次探测搬到进程启动后立即开始的独立后台线程上，
    /// 与控制端连不连进来无关；建流路径上只做一次锁内字段读取（微秒级）。
    /// 重复调用是幂等的：已经预取过就什么都不做。
    /// </summary>
    public void StartPrefetch()
    {
        lock (_gate)
        {
            if (_prefetchStarted) return;
            _prefetchStarted = true;
        }

        var thread = new Thread(() =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var decision = EnsureDecision();
                sw.Stop();
                Log.Info($"[环境] 预取完成：{decision.ChainSummary} · 预取耗时 {sw.ElapsedMilliseconds}ms"
                         + $"（建流路径不再等探测）");
            }
            catch (Exception ex)
            {
                // 预取失败不是故障：建流时会拿到"未就绪"决策并走原链路兜底。
                Log.Warn($"[环境] 预取异常（建流时按未就绪兜底）：{ex.GetType().Name}：{ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _prefetchCompleted, true);
            }
        })
        {
            IsBackground = true,
            Name = "env-prefetch",
            // 探测不如 UI 重要，也不如被控端主业务重要：后台预取降优先级，别和起流抢 CPU。
            Priority = ThreadPriority.BelowNormal,
        };

        try
        {
            thread.Start();
        }
        catch (Exception ex)
        {
            // 预取起不来不许拖住被控端启动：退化成"建流时拿未就绪决策 + 原链路"。
            Volatile.Write(ref _prefetchCompleted, true);
            Log.Warn($"[环境] 预取线程启动失败（建流按原链路）：{ex.GetType().Name}：{ex.Message}");
        }
    }

    /// <summary>
    /// 非阻塞取决策，给建流路径用：缓存就绪就给缓存，没就绪立刻返回"未就绪"决策（零等待、不重探、不抛）。
    ///
    /// 关键：这里<b>不许</b>调 <see cref="EnsureDecision"/>。否则缓存没预热完时，建流又会退化成
    /// "在起流那一刻同步探一次"，缺陷原样复发。
    /// </summary>
    public EnvDecision TryGetDecision()
    {
        lock (_gate)
        {
            if (_decision != null) return _decision;
            return _notReady ??= new EnvDecision
            {
                Switches = Switches,
                PrefetchPending = true,
                Applied = false,
                FallbackTakeover = false,
                ChainSummary = $"预取未就绪（开关[{Switches.Describe()}]）→ 按原链路兜底，建流不等待探测",
                Chain = { $"开关 {Switches.Describe()}", "本进程预取尚未完成 → 本次建流不探测、不改顺序（零等待兜底）" },
            };
        }
    }

    /// <summary>等待预取完成（诊断/单测用；建流路径禁止调用）。返回是否已完成。</summary>
    public bool WaitPrefetch(int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < Math.Max(1, timeoutMs))
        {
            if (Volatile.Read(ref _prefetchCompleted)) return true;
            if (Decision != null) return true;
            Thread.Sleep(5);
        }

        return Volatile.Read(ref _prefetchCompleted) || Decision != null;
    }

    /// <summary>
    /// 取本次进程的决策：只算一次，之后直接复用（切档 / 重建管道不会重探）。
    /// 整个方法不抛异常——探测异常、超时、决策异常都在内部转成"不出计划、按原链路"。
    /// </summary>
    public EnvDecision EnsureDecision()
    {
        lock (_gate)
        {
            if (_decision != null) return _decision;

            var sw = Stopwatch.StartNew();
            var chain = new List<string>();
            chain.Add($"开关 {Switches.Describe()}");
            chain.Add("范围：本次进程只探一次、运行期不重探（后端/显存/拓扑变化不会自动刷新；要刷新只能关开关或重启进程）");

            // ── ① 探测层 ──
            EncodeEnvironment? env = null;
            bool timedOut = false;
            long probeMs = 0;
            if (!Switches.ProbeEnabled)
            {
                chain.Add($"① 探测：开关=关（{EnvSwitches.ProbeVar}=0） → 一次都不碰硬件，环境为空");
            }
            else
            {
                (env, probeMs, timedOut) = ProbeWithTimeout();
                if (timedOut)
                {
                    // 文案硬口径（2026-12-18）：这里以前写"→ 保守环境（gdigrab+软编）"，
                    // 读日志的人会以为"系统已经选了 GDI"，而事实只是探测没跑完、什么都没定。
                    chain.Add($"① 探测：未完成（阈值 {Switches.ProbeTimeoutMs}ms，实测 {probeMs}ms 未返回）"
                              + " → 不做任何采集/编码决策，也不阻塞起流（沿用上次成功决策）");
                }
                else if (env!.ProbeFailed)
                {
                    chain.Add($"① 探测：兜底（{env.DegradeReason}）用时 {probeMs}ms");
                }
                else
                {
                    chain.Add($"① 探测：{DescribeEnv(env)}，用时 {probeMs}ms"
                              + $"（阈值 {Switches.ProbeTimeoutMs}ms，余量 {Switches.ProbeTimeoutMs - probeMs}ms）");
                    // 逐块列出适配器：主屏归属/角色分类一旦判错，这一行就是唯一能复盘的原话，
                    // 不用再回去改代码重探（真机上确实出现过虚拟屏驱动冒充物理卡的形态）。
                    // 上限 12 块：虚拟屏冒充多卡的现场恰好容易超上限，超了就退成"角色计数 + 省略条数"。
                    int listed = Math.Min(env.Adapters.Count, 12);
                    for (int i = 0; i < listed; i++)
                    {
                        var a = env.Adapters[i];
                        string mark = env.DisplayOwnerAdapterIndex == i ? " ←主屏" : string.Empty;
                        chain.Add($"   适配器·#{i} {a.Vendor}/{a.Role} {a.DedicatedVideoMemoryBytes / (1024.0 * 1024.0):F0}MB"
                                  + $"{(a.IsSoftwareAdapter ? " 软件" : string.Empty)}{(a.IsVirtualDisplay ? " 虚拟" : string.Empty)}"
                                  + $" '{a.Description}' 取证={a.Identity}({a.IdentitySource}){mark}"
                                  + (string.IsNullOrEmpty(a.DevicePath) ? string.Empty : $" path={a.DevicePath}"));
                    }

                    if (env.Adapters.Count > listed)
                    {
                        chain.Add($"   …另有 {env.Adapters.Count - listed} 块未逐条列出（角色计数见上一行）");
                    }

                    int dup = CountDuplicateAdapters(env);
                    if (dup > 0)
                    {
                        chain.Add($"   提示：有 {dup} 块适配器冒用同一套「描述+厂商+显存」（IddCx 虚拟屏驱动的典型形态）；"
                                  + "物理/虚拟已改由 LUID→设备路径取证判定，不再用描述或显存大小");
                    }
                }
            }

            // ── ② 决策层 ──
            EncodingPlan? plan = null;
            if (timedOut)
            {
                // 2026-12-18 硬口径：探测超时**绝不允许**产出采集决策。
                // 超时时 ProbeWithTimeout 会给一份"保守环境"，从它算出来的计划是 gdigrab+软编；
                // 而现场日志里 `决策=GdiGrab+Software+Realtime` 就是这么来的——看着像"系统建议走 GDI"，
                // 实际只是探测没跑完。这条一旦真接管，DDA+NVENC 的好链路会被换成每帧 BitBlt，
                // 虚拟屏上还会 1800ms 不出帧 → 采屏整条垮掉。所以超时只记一行、不出计划。
                chain.Add($"② 决策：探测未完成 → 沿用上次成功决策 {LastGoodSummary}"
                          + "（无则走默认 DdaGrabLuidLocked+Nvenc；超时不出采集决策，避免 GdiGrab/Software 字样误导链路判断）");
            }
            else if (env == null)
            {
                chain.Add("② 决策：环境为空 → 不出计划（按原链路跑）");
            }
            else if (!Switches.PlanEnabled)
            {
                chain.Add($"② 决策：开关=关（{EnvSwitches.PlanVar}=0） → 有环境也不出计划（按原链路跑）");
            }
            else
            {
                try
                {
                    plan = _builder.Build(env);
                    chain.Add($"② 决策：{plan.DecisionSummary}");
                    foreach (string reason in plan.ReasonSteps) chain.Add($"   理由·{reason}");
                }
                catch (Exception ex)
                {
                    plan = null;
                    chain.Add($"② 决策：异常 {ex.GetType().Name}：{ex.Message} → 放弃计划（按原链路跑）");
                }
            }

            // ── ③ 兜底层 / 生效层 ──
            var decision = new EnvDecision
            {
                Switches = Switches,
                Env = env,
                Plan = plan,
                ProbeRan = Switches.ProbeEnabled,
                TimedOut = timedOut,
                ProbeElapsedMs = probeMs,
                Chain = chain,
            };

            ApplyThirdLayer(decision, env, plan, timedOut, chain);

            // 记下"最近一次成功决策"，供下一次探测超时时在日志里说清"沿用的是哪一套"。
            if (plan != null) LastGoodSummary = plan.DecisionSummary;

            sw.Stop();
            decision.ChainSummary = BuildSummary(decision, sw.ElapsedMilliseconds);
            chain.Add($"   （三层接线总耗时 {sw.ElapsedMilliseconds}ms）");

            foreach (string line in chain) Log.Info($"[环境] {line}");
            Log.Info($"[环境] 决策链 {decision.ChainSummary}");
            SessionDiag.Current?.Note($"[环境] 决策链 {decision.ChainSummary}");

            _decision = decision;
            return decision;
        }
    }

    private void ApplyThirdLayer(EnvDecision decision, EncodeEnvironment? env, EncodingPlan? plan,
        bool timedOut, List<string> chain)
    {
        if (plan == null)
        {
            chain.Add("③ 生效：无计划 → 完全按原链路（可回退点：无）");
            return;
        }

        // 只有"探测本身失败/超时"才算兜底。成功探测但采集判 gdi（主屏归属未知、主屏挂虚拟/软件适配器、
        // 独显无硬件后端）是**真实建议**，不是兜底——混在一起写日志会把人带偏。
        bool probeFallback = env!.ProbeFailed || timedOut;
        if (probeFallback)
        {
            if (!Switches.FallbackTakeover)
            {
                chain.Add($"③ 兜底：探测未成功 → 计划退 {plan.Capture}+{plan.Encoder}，但兜底接管=关"
                          + " → 只记录不接管（把在跑的好链路换成软编才是真降级），保持原链路");
                return;
            }

            decision.FallbackTakeover = true;
            decision.Applied = true;
            chain.Add("③ 兜底：兜底接管=开 → 编码器候选软编优先（采集路径仍由会话按虚拟屏/物理屏决定），"
                      + "软编也起不来即回退原顺序");
            return;
        }

        decision.Applied = true;
        string preferred = EncodingPlanBuilder.FfmpegName(plan.Encoder, hevc: false);
        chain.Add($"③ 生效：计划后端 {plan.Encoder} → 编码器候选预置 {preferred}（排在原顺序之前，起不来即回退）");

        if (plan.IsFallbackCapture)
        {
            chain.Add($"   采集路径：计划建议 {plan.Capture}（探测成功，但主屏归属不可用/主屏挂在虚拟或软件适配器上）——"
                      + "这是保守建议，不是兜底；实际仍由会话按虚拟屏/物理屏决定");
        }
        else
        {
            chain.Add($"   采集路径：计划建议 {plan.Capture}；实际由会话按虚拟屏/物理屏实测决定"
                      + "（本轮只记录对照，不切换，避免把跑得好的 ddagrab 换成 60Hz 上限的 gdigrab）");
        }
    }

    /// <summary>
    /// 生效失败 → 就地回退：锁存"本次进程不再干预链路"，之后 <see cref="ShapeOrder"/> 一律返回原顺序。
    /// 回退本身也是自证链的一部分（③ 回退 …），不是悄悄失效。
    /// </summary>
    public void Rollback(string reason)
    {
        lock (_gate)
        {
            if (_decision == null || _rolledBack) return;

            _rolledBack = true;
            bool wasApplied = _decision.Applied;
            _decision.Applied = false;
            _decision.FallbackTakeover = false;
            _decision.RollbackReason = reason;
            _decision.Chain.Add($"③ 回退：{reason} → 恢复原链路编码器顺序（本次进程不再改链路）");
            _decision.ChainSummary = BuildSummary(_decision, 0);

            Log.Warn($"[环境] ③ 回退：{reason} → 恢复原链路编码器顺序{(wasApplied ? string.Empty : "（本就没生效，仅记录）")}");
            Log.Info($"[环境] 决策链 {_decision.ChainSummary}");
            SessionDiag.Current?.Cut($"[环境] 回退：{reason}");
            SessionDiag.Current?.Note($"[环境] 决策链 {_decision.ChainSummary}");
        }
    }

    /// <summary>
    /// 按决策给编码器候选排序：计划后端前置，其余保持原顺序且去重。
    /// 未生效 / 已回退 / 计划后端不在原顺序里（ffmpeg 根本没这个编码器）→ 原样返回。
    ///
    /// 判定与取名字都在 `_gate` 内完成：并发回退（另一个编码器实例把 Applied 置 false）窗口里，
    /// 这里的结论必须是"回退前"或"回退后"其中之一，不能读到半新半旧的组合。
    /// </summary>
    public IReadOnlyList<string> ShapeOrder(IReadOnlyList<string> legacyOrder, bool hevc)
    {
        if (legacyOrder == null || legacyOrder.Count == 0) return legacyOrder ?? Array.Empty<string>();

        string? preferred;
        bool missing;
        lock (_gate)
        {
            if (_decision == null || _rolledBack || _decision.Plan == null || !_decision.Applied) return legacyOrder;

            preferred = EncodingPlanBuilder.FfmpegName(_decision.Plan.Encoder, hevc);
            if (string.IsNullOrEmpty(preferred)) return legacyOrder;

            missing = !legacyOrder.Any(e => e.Equals(preferred, StringComparison.OrdinalIgnoreCase));
            if (missing) _decision.PlanBackendUnavailable = true;
        }

        if (missing)
        {
            // 计划后端（例如 MediaFoundation → h264_mf）不在本机候选表里：顺序不动，但必须留一句话，
            // 否则自证链上会出现"写着生效、其实什么都没改"。
            string note = $"③ 生效失败：计划后端 {preferred} 不在本机 ffmpeg 候选表里 → 顺序未调整";
            lock (_gate)
            {
                if (!_decision!.Chain.Contains(note)) _decision.Chain.Add(note);
                _decision.ChainSummary = BuildSummary(_decision, 0);
            }

            Log.Warn($"[环境] {note}");
            return legacyOrder;
        }

        var shaped = new List<string>(legacyOrder.Count);
        shaped.Add(preferred!);
        foreach (string encoder in legacyOrder)
        {
            if (!encoder.Equals(preferred, StringComparison.OrdinalIgnoreCase)) shaped.Add(encoder);
        }

        Log.Info($"[环境] ③ 生效：编码器候选 {string.Join(" → ", legacyOrder)} 预置为 {string.Join(" → ", shaped)}");
        return shaped;
    }

    /// <summary>
    /// 统计"描述+厂商+显存"与前面的适配器完全一致的适配器数量。
    ///
    /// 用途只有一个：在真机上给出**提示**。2026-12-15 实测发现某些虚拟屏驱动（MuMu / GameViewer 这类
    /// IddCx 虚拟屏）在 DXGI 里直接冒用主机显卡的名字和显存，于是"一块 5070"被枚举成三块，
    /// 角色分类也跟着判成三块独立显卡。这里不猜、不改分类（证据还不够），只把形态写进日志，
    /// 免得下一次又要改代码重探才知道现场长什么样。
    /// </summary>
    public static int CountDuplicateAdapters(EncodeEnvironment env)
    {
        int duplicates = 0;
        for (int i = 1; i < env.Adapters.Count; i++)
        {
            var a = env.Adapters[i];
            for (int j = 0; j < i; j++)
            {
                var b = env.Adapters[j];
                if (a.VendorId == b.VendorId
                    && a.DedicatedVideoMemoryBytes == b.DedicatedVideoMemoryBytes
                    && string.Equals(a.Description, b.Description, StringComparison.OrdinalIgnoreCase))
                {
                    duplicates++;
                    break;
                }
            }
        }

        return duplicates;
    }

    private (EncodeEnvironment Env, long ElapsedMs, bool TimedOut) ProbeWithTimeout()
    {
        EncodeEnvironment? result = null;
        Exception? failure = null;
        var sw = Stopwatch.StartNew();

        // 专线程而不是线程池：探测里有 COM + 500ms AcquireNextFrame，线程池排队会污染"超时"这个判据。
        var thread = new Thread(() =>
        {
            try
            {
                result = _probe.Probe();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "env-probe",
        };
        thread.Start();

        // 超时到点就走人：探针线程是后台线程，进程退出不受它拖累；迟到的结果直接丢弃。
        bool finished = thread.Join(Math.Max(1, Switches.ProbeTimeoutMs));
        sw.Stop();

        if (!finished)
        {
            return (EncodeEnvironment.Conservative($"探测整体超时（>{Switches.ProbeTimeoutMs}ms 未返回）"), sw.ElapsedMilliseconds, true);
        }

        if (failure != null || result == null)
        {
            string why = failure == null ? "探测返回空结果" : $"探测异常：{failure.GetType().Name}：{failure.Message}";
            return (EncodeEnvironment.Conservative(why), sw.ElapsedMilliseconds, false);
        }

        return (result, sw.ElapsedMilliseconds, false);
    }

    private static string DescribeEnv(EncodeEnvironment env)
    {
        int physical = env.Adapters.Count(a => a.Role is AdapterRole.PhysicalDiscrete or AdapterRole.PhysicalIntegrated);
        int virt = env.Adapters.Count(a => a.Role == AdapterRole.Virtual);
        int soft = env.Adapters.Count(a => a.Role == AdapterRole.Software);

        string owner = env.DisplayOwnerAdapterIndex is int idx ? $"#{idx}" : "未知";
        string backends = env.EncoderBackends.Count == 0 ? "无" : string.Join(",", env.EncoderBackends);
        string vram = env.Vram.MachineUsageReadable
            ? $"{env.Vram.MachineUsedBytes / (1024.0 * 1024.0):F0}/{env.Vram.MachineTotalBytes / (1024.0 * 1024.0):F0}MB(机器级)"
              + $" 本进程 {env.Vram.ProcessUsageBytes / (1024.0 * 1024.0):F0}MB/预算 {env.Vram.BudgetBytes / (1024.0 * 1024.0):F0}MB"
            : $"不可读({env.Vram.MachineUsageSource})" + (env.Vram.BudgetBytes == 0
                ? string.Empty
                : $" 预算 {env.Vram.BudgetBytes / (1024.0 * 1024.0):F0}MB");
        string power = env.Power.Readable
            ? (env.Power.DrawWatts is double draw && env.Power.LimitWatts is double limit
                ? $"{draw:F0}/{limit:F0}W"
                : "部分可读")
            : "不可读";
        string size = env.Session.PhysicalWidth > 0 && env.Session.PhysicalHeight > 0
            ? $"{env.Session.PhysicalWidth}×{env.Session.PhysicalHeight}"
            : "未知";

        return $"适配器 {env.Adapters.Count} 块（物理 {physical}/虚拟 {virt}/软件 {soft}）、主屏归属 {owner}、"
               + $"后端 {backends}、显存 {vram}、功耗 {power}、HAGS={env.Hags}、"
               + $"会话 远程={env.Session.IsRemoteSession}/虚拟屏={env.Session.IsVirtualDisplaySession}、物理 {size}";
    }

    private static string BuildSummary(EnvDecision decision, long totalMs)
    {
        string probe = !decision.Switches.ProbeEnabled
            ? "关"
            : decision.TimedOut
                ? $"超时({decision.ProbeElapsedMs}ms)"
                : decision.Env is { ProbeFailed: true }
                    ? "兜底"
                    : $"成功({decision.ProbeElapsedMs}ms)";

        string planText = decision.Plan == null
            ? "无"
            : $"{decision.Plan.Capture}+{decision.Plan.Encoder}+{decision.Plan.Priority}";

        string applied = decision.RollbackReason != null
            ? "已回退"
            : decision.FallbackTakeover
                ? "兜底接管(软编优先)"
                : decision.Applied
                    ? (decision.PlanBackendUnavailable ? "未改链路(本机候选无该后端)" : "编码器顺序前置")
                    : "未改链路";

        string tail = totalMs > 0 ? $" · 总耗时 {totalMs}ms" : string.Empty;
        return $"探测={probe} · 决策={planText} · 生效={applied} · 开关[{decision.Switches.Describe()}]{tail}";
    }
}

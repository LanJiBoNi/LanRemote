namespace LanRemote.Shared.Audio;

/// <summary>
/// 音频抖动缓冲的参数档位（2026-12-16 延迟攻坚）。
///
/// 背景（真机实测）：旧参数下，一次进程级停顿（实测 02:01:11 音视频同秒崩、音频欠载 41）
/// 会把缓冲从 40ms 抬到 300ms，之后**永不回落**——因为
/// <list type="number">
///   <item>自适应 target 的下降分支失效（成功帧把 <c>stable</c> 归零，<c>now-stable&gt;8000</c> 恒不成立）；</item>
///   <item>追赶只在 <c>BufferedMs &gt; target + CatchUpMs</c>（220+100=320ms）时削峰，
///         深度一旦落进 <c>[220,320]</c> 带内就"合法驻留"。</item>
/// </list>
/// 实测对照（同一会话）：缓冲 40ms → <c>p50=17 p95=33</c>；缓冲 300ms → <c>p50=298 p95=313~328</c>。
/// 也就是说"≤80ms"不需要新算法骨架，只需要一条**回到目标的舵机**。
/// </summary>
/// <param name="Name">日志里显示的名字，用于现场判断跑的是哪一档。</param>
/// <param name="CapacityMs">抖动缓冲硬容量：超过即丢最旧，防滞后无限累积。</param>
/// <param name="MinTargetMs">目标缓冲下限（自适应只在这个值之上浮动）。</param>
/// <param name="MaxTargetMs">目标缓冲上限：任何情况下目标都不越过它。</param>
/// <param name="SlackMs">舵机带宽：<c>BufferedMs &gt; target + SlackMs</c> 即丢最旧，直到落回 target。</param>
/// <param name="CatchUpMs">旧档位的追赶带宽（只在 <see cref="Servo"/>=false 时使用）。</param>
/// <param name="StaleMs">超龄帧判据：相对会话最优到达时刻排队超过它就丢弃。</param>
/// <param name="PrefillMs">设备侧至少垫的深度（防播放线程被挂起一次就断流）。</param>
/// <param name="CatchUpMaxFrames">单个 20ms 节拍最多丢几帧（削峰速率，决定收敛时间上界）。</param>
/// <param name="StableGoodFrames">连续多少个好帧才允许把 target 降 20ms（0 = 旧档位按时间窗判断）。</param>
/// <param name="Servo">严格舵机模式。true = 超 <c>target+SlackMs</c> 就丢最旧；false = 旧的天花板语义。</param>
public sealed record AudioLatencyProfile(
    string Name,
    int CapacityMs,
    int MinTargetMs,
    int MaxTargetMs,
    int SlackMs,
    int CatchUpMs,
    int StaleMs,
    int PrefillMs,
    int CatchUpMaxFrames,
    int StableGoodFrames,
    bool Servo)
{
    /// <summary>
    /// 低延迟档（默认）。取值依据：
    /// <list type="bullet">
    ///   <item><c>MinTargetMs=40</c>：20ms 包间隔 ×2，吸收一次帧边界 + ≤20ms 调度抖动；实测该深度时 p50=17ms。</item>
    ///   <item><c>MaxTargetMs=80</c>：与验收线对齐，目标永不越过 80ms。</item>
    ///   <item><c>CapacityMs=160</c>：8 帧硬上限，能兜住一次 170ms 级挂起，超出立即丢最旧。</item>
    ///   <item><c>SlackMs=20</c>：舵机带宽一帧，超出即削，避免旧档位的 100ms 驻留带。</item>
    ///   <item><c>StaleMs=120</c>：滞后夹在 120ms 内。</item>
    ///   <item><c>PrefillMs=20</c>：设备只垫一帧，短抖动交 WASAPI 共享缓冲 + conceal 衰减。</item>
    ///   <item><c>CatchUpMaxFrames=6</c>：170ms 挂起形成的 ≈9 帧 backlog 两拍内追回。</item>
    ///   <item><c>StableGoodFrames=200</c>：连续 4 秒好帧才降一次 target，避免一次抖一下就压太浅。</item>
    /// </list>
    /// 收敛上界（可算，不靠运气）：生产者 50 帧/s、消费者 50 帧/s 速率守恒，
    /// 舵机每 20ms 节拍至少削 1 帧 ⇒ 300ms → target+20ms 需 10 帧 ≈ ≤200ms；按每拍 6 帧则 ≤60ms。
    /// </summary>
    public static readonly AudioLatencyProfile LowLatency = new(
        "低延迟(舵机)",
        CapacityMs: 160,
        MinTargetMs: 40,
        MaxTargetMs: 80,
        SlackMs: 20,
        CatchUpMs: 100,
        StaleMs: 120,
        PrefillMs: 20,
        CatchUpMaxFrames: 6,
        StableGoodFrames: 200,
        Servo: true);

    /// <summary>旧档位：参数与 2026-12-13~12-16 线上版本逐字一致，用于一键回退和同会话 A/B。</summary>
    public static readonly AudioLatencyProfile Legacy = new(
        "旧(带宽驻留)",
        CapacityMs: 400,
        MinTargetMs: 80,
        MaxTargetMs: 220,
        SlackMs: 0,
        CatchUpMs: 100,
        StaleMs: 350,
        PrefillMs: 40,
        CatchUpMaxFrames: 3,
        StableGoodFrames: 0,
        Servo: false);
}

/// <summary>
/// 音频低延迟开关：<c>LANREMOTE_AUDIO_LOWLAT</c>，**默认开**。
/// <c>=0</c> / <c>false</c> / <c>off</c> 关闭（回到 <see cref="AudioLatencyProfile.Legacy"/> 的全部旧参数，行为与旧版一致）；
/// 其它非法值 = 告警一次 + 回落默认，不做"猜用户想表达什么"。
/// </summary>
public static class AudioLatencySwitch
{
    public const string Var = "LANREMOTE_AUDIO_LOWLAT";

    /// <summary>默认值：开。改成 false 即整体回退旧行为（含旧参数，不只是关掉舵机）。</summary>
    public const bool DefaultEnabled = true;

    /// <summary>从进程环境变量解析（缓存一次，进程内不变）。</summary>
    public static AudioLatencyProfile Resolve(Action<string>? warn = null) =>
        Resolve(Environment.GetEnvironmentVariable, warn);

    /// <summary>可注入查表函数，便于单测喂伪造字典。</summary>
    public static AudioLatencyProfile Resolve(Func<string, string?> lookup, Action<string>? warn = null)
    {
        string? raw = lookup(Var);
        if (string.IsNullOrWhiteSpace(raw)) return DefaultEnabled ? AudioLatencyProfile.LowLatency : AudioLatencyProfile.Legacy;

        switch (raw.Trim().ToLowerInvariant())
        {
            case "1":
            case "true":
            case "on":
            case "yes":
                return AudioLatencyProfile.LowLatency;
            case "0":
            case "false":
            case "off":
            case "no":
                return AudioLatencyProfile.Legacy;
            default:
                warn?.Invoke($"音频：{Var} 的取值 '{raw}' 无法识别，按默认（{(DefaultEnabled ? "开" : "关")}）处理");
                return DefaultEnabled ? AudioLatencyProfile.LowLatency : AudioLatencyProfile.Legacy;
        }
    }
}

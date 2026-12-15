using System.Globalization;

namespace LanRemote.Agent.Encoding;

/// <summary>采集路径决策结果。</summary>
public enum CapturePath
{
    Unknown,

    /// <summary>独显 DDA：按 LUID 锁适配器（双 GPU 且主屏挂独显）。</summary>
    DdaGrabLuidLocked,

    /// <summary>核显采集 + 共享纹理给独显编码（双 GPU 且主屏挂核显）。</summary>
    SharedTextureToDiscrete,

    /// <summary>单 GPU：同卡直采直编。</summary>
    SameCardDirect,

    /// <summary>全不可用：gdigrab 保守兜底。</summary>
    GdiGrab,
}

/// <summary>编码优先级。</summary>
public enum PriorityClass
{
    Realtime,
    High,
}

/// <summary>降级档位（逐级下降，逐级恢复）。</summary>
public enum DegradeLevel
{
    None,
    ColorDown,
    ResolutionDown,
    PresetDown,
}

/// <summary>本次渲染 argv 需要的会话级请求参数。</summary>
public sealed class PlanRequest
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int Fps { get; init; }
    public bool Hevc { get; init; }
    public bool TrueColor { get; init; }
    public int BitrateKbps { get; init; }
    public int MaxrateKbps { get; init; }
    public int BufsizeKbps { get; init; }
    public int Gop { get; init; }
}

/// <summary>
/// 后端能力表：某类后端支持哪些参数组。
/// 不支持的参数一律不写进 argv；严禁把 NVENC 专有参数甩给 QSV/AMF。
/// </summary>
public sealed record EncoderCapabilities(
    bool SupportsLookahead,
    bool SupportsBFrames,
    bool SupportsZeroLatency,
    bool SupportsSpatialAq,
    bool SupportsMultipass,
    bool SupportsLowPower,
    bool SupportsAsyncDepth,
    bool SupportsSlice,
    string PresetDefault);

/// <summary>
/// 编码计划对象：采集路径、编码后端、优先级、按能力表裁剪后的参数全部从这里长出来，
/// 并可直接渲染成 ffmpeg argv。本阶段不接入 H264Encoder，仅保证计划能表达现有参数。
/// </summary>
public sealed class EncodingPlan
{
    public CapturePath Capture { get; init; }
    public EncoderKind Encoder { get; init; }

    /// <summary>ffmpeg 编码器名（h264_nvenc / hevc_qsv / libx264 …）；兜底为软编。</summary>
    public string? FfmpegEncoderName { get; init; }

    public PriorityClass Priority { get; init; }

    /// <summary>DDA 锁定的适配器 LUID；非独显 DDA 路径为 null。</summary>
    public ulong? OwnerLuid { get; init; }

    /// <summary>是否走"核显采集 + 共享纹理给独显"。</summary>
    public bool UseSharedTexture { get; init; }

    /// <summary>是否保留 4:4:4 真彩（降级第一级先关掉它）。</summary>
    public bool TrueColor444 { get; set; }

    public int Surfaces { get; init; }
    public int LookaheadFrames { get; init; }
    public bool BFrames { get; init; }
    public bool ZeroLatency { get; init; }
    public string Preset { get; init; } = string.Empty;
    public int Gop { get; init; }
    public int BitrateKbps { get; init; }
    public int MaxrateKbps { get; init; }
    public int BufsizeKbps { get; init; }

    public DegradeLevel Degrade { get; init; }
    public int DownGradeCount { get; init; }
    public int UpGradeCount { get; init; }

    /// <summary>每条决策规则的理由（"如果…则…"逐条记录）。</summary>
    public List<string> ReasonSteps { get; init; } = new();

    /// <summary>本次计划产出的日志条目（降级/恢复/功耗墙/兜底各一条）。</summary>
    public List<string> LogEntries { get; init; } = new();

    /// <summary>一句人类可读的决策结论。</summary>
    public string DecisionSummary { get; set; } = string.Empty;

    public bool IsFallbackCapture => Capture is CapturePath.GdiGrab or CapturePath.Unknown;

    /// <summary>把计划渲染成 ffmpeg argv 片段。参数只按后端能力表出现，不夹带专有参数。</summary>
    public IReadOnlyList<string> ToArgv(PlanRequest request)
    {
        var argv = new List<string>(48);
        argv.Add("-hide_banner");
        argv.Add("-loglevel");
        argv.Add("error");
        argv.Add("-nostdin");
        argv.Add("-progress");
        argv.Add("pipe:2");

        AppendCaptureArgs(argv, request);
        argv.Add("-an");

        var cap = EncoderCapabilityTable.For(Encoder);
        AppendCodecArgs(argv, request, cap);

        return argv;
    }

    private void AppendCaptureArgs(List<string> argv, PlanRequest request)
    {
        int grabFps = Math.Min(Math.Max(1, request.Fps), 60);
        switch (Capture)
        {
            case CapturePath.GdiGrab:
                argv.Add("-f");
                argv.Add("gdigrab");
                argv.Add("-framerate");
                argv.Add(grabFps.ToString(CultureInfo.InvariantCulture));
                argv.Add("-draw_mouse");
                argv.Add("0");
                argv.Add("-offset_x");
                argv.Add("0");
                argv.Add("-offset_y");
                argv.Add("0");
                argv.Add("-video_size");
                argv.Add($"{Math.Max(2, request.Width)}x{Math.Max(2, request.Height)}");
                argv.Add("-i");
                argv.Add("desktop");
                break;

            case CapturePath.DdaGrabLuidLocked:
            case CapturePath.SharedTextureToDiscrete:
            case CapturePath.SameCardDirect:
                // 不写死 output_idx：LUID 已记录在 OwnerLuid 供原生 DDA 锁适配器；
                // output_idx 到物理屏的映射由采集层按 DXGI Output 归属解析。
                argv.Add("-f");
                argv.Add("lavfi");
                argv.Add("-i");
                argv.Add($"ddagrab=framerate={request.Fps}:draw_mouse=0");
                break;

            default:
                // 未知采集路径：退回 gdigrab 保守形态，保证会话仍能出画面。
                argv.Add("-f");
                argv.Add("gdigrab");
                argv.Add("-framerate");
                argv.Add(grabFps.ToString(CultureInfo.InvariantCulture));
                argv.Add("-draw_mouse");
                argv.Add("0");
                argv.Add("-video_size");
                argv.Add($"{Math.Max(2, request.Width)}x{Math.Max(2, request.Height)}");
                argv.Add("-i");
                argv.Add("desktop");
                break;
        }
    }

    private void AppendCodecArgs(List<string> argv, PlanRequest request, EncoderCapabilities cap)
    {
        string name = FfmpegEncoderName ?? FallbackEncoderName(request);
        bool trueColor = TrueColor444 && request.TrueColor;
        string pixFmt = trueColor ? "yuv444p" : "nv12";
        string swPixFmt = trueColor ? "yuv444p" : "yuv420p";

        switch (Encoder)
        {
            case EncoderKind.Nvenc:
                argv.Add("-c:v");
                argv.Add(name);
                argv.Add("-preset");
                argv.Add(Preset);
                argv.Add("-tune");
                argv.Add("ll");
                argv.Add("-rc");
                argv.Add("vbr");
                if (cap.SupportsMultipass)
                {
                    argv.Add("-multipass");
                    argv.Add("0");
                }

                int cq = request.Hevc ? 24 : 23;
                argv.Add("-cq");
                argv.Add(cq.ToString(CultureInfo.InvariantCulture));
                if (cap.SupportsSpatialAq)
                {
                    argv.Add("-spatial_aq");
                    argv.Add("1");
                    argv.Add("-aq-strength");
                    argv.Add("4");
                }

                AppendBitrate(argv, request);
                argv.Add("-g");
                argv.Add(Gop.ToString(CultureInfo.InvariantCulture));
                argv.Add("-bf");
                argv.Add(BFrames ? "1" : "0");
                argv.Add("-delay");
                argv.Add("0");
                argv.Add("-forced-idr");
                argv.Add("1");
                argv.Add("-profile:v");
                argv.Add(request.Hevc
                    ? (trueColor ? "main444-10" : "main")
                    : (trueColor ? "high444p" : "high"));
                if (cap.SupportsLookahead)
                {
                    argv.Add("-rc-lookahead");
                    argv.Add(LookaheadFrames.ToString(CultureInfo.InvariantCulture));
                }
                if (cap.SupportsZeroLatency)
                {
                    argv.Add("-zerolatency");
                    argv.Add("1");
                }
                if (cap.SupportsSlice)
                {
                    argv.Add("-slices");
                    argv.Add(Surfaces.ToString(CultureInfo.InvariantCulture));
                }
                break;

            case EncoderKind.Qsv:
                argv.Add("-c:v");
                argv.Add(name);
                argv.Add("-preset");
                argv.Add(Preset);
                AppendBitrate(argv, request);
                argv.Add("-g");
                argv.Add(Gop.ToString(CultureInfo.InvariantCulture));
                argv.Add("-bf");
                argv.Add(BFrames ? "1" : "0");
                if (cap.SupportsLowPower)
                {
                    argv.Add("-low_power");
                    argv.Add("0");
                }
                if (cap.SupportsAsyncDepth)
                {
                    argv.Add("-look_ahead");
                    argv.Add("0");
                    argv.Add("-async_depth");
                    argv.Add("1");
                }
                break;

            case EncoderKind.Amf:
                argv.Add("-c:v");
                argv.Add(name);
                argv.Add("-quality");
                argv.Add("speed");
                argv.Add("-rc");
                argv.Add("vbr_peak");
                AppendBitrate(argv, request);
                argv.Add("-g");
                argv.Add(Gop.ToString(CultureInfo.InvariantCulture));
                argv.Add("-bf");
                argv.Add(BFrames ? "1" : "0");
                break;

            case EncoderKind.MediaFoundation:
                argv.Add("-c:v");
                argv.Add(name);
                AppendBitrate(argv, request);
                argv.Add("-g");
                argv.Add(Gop.ToString(CultureInfo.InvariantCulture));
                argv.Add("-bf");
                argv.Add("0");
                break;

            default:
                AppendSoftwareArgs(argv, request, name, swPixFmt);
                break;
        }

        argv.Add("-pix_fmt");
        argv.Add(Encoder == EncoderKind.Software ? swPixFmt : pixFmt);
    }

    private void AppendSoftwareArgs(List<string> argv, PlanRequest request, string name, string swPixFmt)
    {
        if (request.Hevc)
        {
            argv.Add("-c:v");
            argv.Add(name);
            argv.Add("-preset");
            argv.Add("ultrafast");
            argv.Add("-tune");
            argv.Add("zerolatency");
            argv.Add("-pix_fmt");
            argv.Add(swPixFmt);
            AppendBitrate(argv, request);
            argv.Add($"-x265-params=log-level=error:bframes=0:rc-lookahead=0:sync-lookahead=0:scenecut=0:slices={Surfaces}:keyint={Gop}");
        }
        else
        {
            argv.Add("-c:v");
            argv.Add(name);
            argv.Add("-preset");
            argv.Add("superfast");
            argv.Add("-tune");
            argv.Add("zerolatency");
            argv.Add("-profile:v");
            argv.Add(request.TrueColor ? "high444" : "high");
            argv.Add("-bf");
            argv.Add("0");
            argv.Add("-g");
            argv.Add(Gop.ToString(CultureInfo.InvariantCulture));
            AppendBitrate(argv, request);
            argv.Add($"-x264-params=sync-lookahead=0:rc-lookahead=0:scenecut=0:slices={Surfaces}");
        }
    }

    private static void AppendBitrate(List<string> argv, PlanRequest request)
    {
        argv.Add("-b:v");
        argv.Add($"{request.BitrateKbps}k");
        argv.Add("-maxrate");
        argv.Add($"{request.MaxrateKbps}k");
        argv.Add("-bufsize");
        argv.Add($"{request.BufsizeKbps}k");
    }

    private static string FallbackEncoderName(PlanRequest request) =>
        request.Hevc ? "libx265" : "libx264";
}

/// <summary>后端能力表：按 <see cref="EncoderKind"/> 查能力。表内是参数支持度，不含任何机器事实。</summary>
public static class EncoderCapabilityTable
{
    public static EncoderCapabilities For(EncoderKind kind) => kind switch
    {
        EncoderKind.Nvenc => new EncoderCapabilities(
            SupportsLookahead: true,
            SupportsBFrames: true,
            SupportsZeroLatency: true,
            SupportsSpatialAq: true,
            SupportsMultipass: true,
            SupportsLowPower: false,
            SupportsAsyncDepth: false,
            SupportsSlice: true,
            PresetDefault: "p1"),

        EncoderKind.Qsv => new EncoderCapabilities(
            SupportsLookahead: true,
            SupportsBFrames: true,
            SupportsZeroLatency: false,
            SupportsSpatialAq: false,
            SupportsMultipass: false,
            SupportsLowPower: true,
            SupportsAsyncDepth: true,
            SupportsSlice: false,
            PresetDefault: "veryfast"),

        EncoderKind.Amf => new EncoderCapabilities(
            SupportsLookahead: false,
            SupportsBFrames: true,
            SupportsZeroLatency: false,
            SupportsSpatialAq: false,
            SupportsMultipass: false,
            SupportsLowPower: false,
            SupportsAsyncDepth: false,
            SupportsSlice: false,
            PresetDefault: "speed"),

        EncoderKind.MediaFoundation => new EncoderCapabilities(
            SupportsLookahead: false,
            SupportsBFrames: false,
            SupportsZeroLatency: false,
            SupportsSpatialAq: false,
            SupportsMultipass: false,
            SupportsLowPower: false,
            SupportsAsyncDepth: false,
            SupportsSlice: false,
            PresetDefault: "veryfast"),

        _ => new EncoderCapabilities(
            SupportsLookahead: false,
            SupportsBFrames: false,
            SupportsZeroLatency: true,
            SupportsSpatialAq: false,
            SupportsMultipass: false,
            SupportsLowPower: false,
            SupportsAsyncDepth: false,
            SupportsSlice: true,
            PresetDefault: "superfast"),
    };
}

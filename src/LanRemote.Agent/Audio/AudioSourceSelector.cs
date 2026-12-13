using LanRemote.Shared;

namespace LanRemote.Agent.Audio;

/// <summary>
/// 一次会话选定的采集链。资源所有权一并带出来：谁选的谁不管释放，
/// 统一由 <see cref="AudioStreamer.Dispose"/> 按 Monitor → Router → Capture 的顺序收尾。
/// </summary>
internal sealed class AudioSourceSelection
{
    public required IAudioCapture Capture { get; init; }

    /// <summary>true = 采集点在音效链之前或其上游，控制端不做音色补偿。</summary>
    public bool CleanSource { get; init; }

    /// <summary>
    /// true = 采集源本身受端点静音影响，控制端静音时必须停发（否则发上去全是 0）。
    /// 进程回环采的是静音之前的数据，所以是 false —— 上游不断、被控端本机不响。
    /// </summary>
    public bool MuteStopsUpload => Capture is not ProcessLoopbackCapture;

    /// <summary>旧虚拟声卡方案的资源，仅回退路径会带出来。</summary>
    public VirtualAudioRouter? Router { get; init; }

    /// <summary>旧虚拟声卡方案下把 PCM 回放给本机物理端点的监视器，仅回退路径会带出来。</summary>
    public LocalAudioMonitor? Monitor { get; init; }
}

/// <summary>
/// 采集源策略层：只回答一个问题——这次会话走哪条采集链。
///
/// 三条链按顺序尝试，选定即止，且只在 Start 时决策一次：
///   1) 进程回环：首选。不切默认端点、不装虚拟声卡、不动任何系统状态，
///      采集点在端点静音与音效链之前，静音照传、音色不闷、立体声保留三件事同时成立（MuteStopsUpload=false）。
///   2) 虚拟声卡 + 本地回放：旧方案，只在进程回环不可用时的回退。会临时改默认播放设备，
///      所以必须配本地回放让被控端本机继续发声，并在会话结束时还原端点。
///      因为它采的就是（已被切过去的）默认端点，静音会把采集源一起变 0（MuteStopsUpload=true）。
///   3) 端点回环：最后兜底。音色过系统音效链、端点静音后会采到 0，同样 MuteStopsUpload=true。
///
/// 这一段原本嵌在 AudioStreamer.Start 里，三层 if 套着资源创建与释放，
/// 想确认"现在到底在用哪条链"要顺着缩进读到最深处。抽出来后 AudioStreamer 只拿结果，不再管选择。
/// </summary>
internal static class AudioSourceSelector
{
    /// <summary>按优先级选出本次会话的采集链。所有分支都返回一个可用的采集器（最差是端点回环）。</summary>
    public static AudioSourceSelection Select()
    {
        // 1) 进程回环
        if (ProcessLoopbackEnabled() && ProcessLoopbackCapture.IsSupported())
        {
            var plb = new ProcessLoopbackCapture();
            if (plb.Open(null, out string plbError))
            {
                Log.Ok("音频：进程回环采集已启动（48kHz/2ch/32bit float，立体声保留）"
                       + "；采集在端点静音与音效链之前，被控端静音不影响控制端，本机照常发声");
                return new AudioSourceSelection { Capture = plb, CleanSource = true };
            }

            plb.Dispose();
            Log.Warn($"音频：进程回环不可用（{plbError}），回退端点 loopback");
        }

        // 2) 虚拟声卡路由（旧方案）
        if (VirtualAudioRouter.Enabled)
        {
            var router = new VirtualAudioRouter();
            if (router.TryPrepare(out string routerError))
            {
                Log.Ok($"音频：默认输出已切到虚拟音频设备「{router.DeviceName}」"
                       + "（端点静音也照常采集；断开时自动还原）");

                // 只有在虚拟路由生效时才回放——否则采集源就是物理端点，回放会自激。
                LocalAudioMonitor? monitor = AttachMonitor(router);
                return new AudioSourceSelection
                {
                    Capture = new LoopbackCapture(),
                    CleanSource = true,
                    Router = router,
                    Monitor = monitor,
                };
            }

            router.Dispose();
            Log.Info($"音频：虚拟音频未启用（{routerError}），沿用物理端点 loopback");
        }

        // 3) 端点回环兜底
        return new AudioSourceSelection { Capture = new LoopbackCapture(), CleanSource = false };
    }

    private static LocalAudioMonitor? AttachMonitor(VirtualAudioRouter router)
    {
        if (!LocalAudioMonitor.Enabled)
        {
            Log.Info("音频：本地回放被 LANREMOTE_AUDIO_MONITOR=0 关闭");
            return null;
        }

        var monitor = new LocalAudioMonitor();
        if (monitor.Open(router.OriginalMultimediaId, out string monitorError))
        {
            Log.Ok($"音频：本地回放已挂到「{router.OriginalMultimediaName}」"
                   + "（被控端本机照常发声；静音/音量归零后本地同样不出声，控制端不受影响）");
            return monitor;
        }

        monitor.Dispose();
        Log.Warn($"音频：本地回放未启动（{monitorError}），被控端本机听不到声音");
        return null;
    }

    private static bool ProcessLoopbackEnabled()
        => !string.Equals(Environment.GetEnvironmentVariable("LANREMOTE_AUDIO_PLB"), "0",
            StringComparison.Ordinal);
}
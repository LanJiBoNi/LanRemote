using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanRemote.Agent.Capture;
using LanRemote.Agent.Diag;
using LanRemote.Agent.Encoding;
using LanRemote.Agent.Input;
using LanRemote.Agent.Input.Hid;
using LanRemote.Agent.Net;
using LanRemote.Agent.SystemTools;
using LanRemote.Shared;
using LanRemote.Shared.Diag;
using LanRemote.Shared.Roles;
using LanRemote.Shared.Video;

namespace LanRemote.Agent;

/// <summary>
/// 一次远控会话：握手 → 建立捕获/编码管线 → 发送视频 + 接收输入。
/// 一个会话独占一个线程组（接收、捕获、剪贴板）。
/// </summary>
public sealed partial class AgentSession
{
    private readonly TcpClient _client;
    private readonly AgentOptions _options;
    private readonly string? _ffmpegPath;
    private readonly string _remote;
    private readonly bool _allowStart;
    /// <summary>被控端能力闸门：能力位上报与各收包分支的放行判定只认这一份。</summary>
    private readonly CapabilityPolicy _policy;
    private List<MonitorInfo> _monitors = new();
    /// <summary>会话首次在物理屏上取到的原生分辨率快照；null 表示无快照，门控降级 NativeUnknown。</summary>
    private NativeSnapshot? _nativeSnapshot;

    private FramedConnection? _conn;
    private IScreenCapture? _capture;
    private IVideoEncoder? _encoder;
    private InputInjector? _injector;
    private InputDispatcher? _dispatcher;
    private GamepadInjector? _gamepad;
    /// <summary>当前注入器绑的是哪块显示器：换屏才需要换注入器，改视频参数不需要。</summary>
    private int _inputMonitorIndex = -1;
    private FileServe? _fileServe;
    private Thread? _captureThread;
    private Thread? _clipboardThread;

    private volatile bool _running;
    private int _monitorIndex;
    // _requestedFps：控制端会话目标帧率（握手/后续 Quality、DisplayMode 显式请求时同步），
    // 不被物理屏刷新封顶污染；_maxFps：当前屏/通道实际可达帧率，起流封顶与切档跟随。
    private int _requestedFps;
    private int _maxFps;
    private int _switchRequest = -1;
    private int _qualityFpsRequest = -1;
    private int _qualityBitrateRequest;
    private volatile bool _rebuildRequested;
    private int _outputWidth;
    private int _outputHeight;

    // ── 编码尺寸锁定（P1-E 现场修正） ──
    // 用户显式选定分辨率档并真的落到超级屏上以后，编码尺寸必须等于超级屏的真实模式。
    // 否则客户端在过渡期算出来的小尺寸（现场 2560×1600 × 0.9 = 2304×1440）会被采纳，
    // 结果是"界面写 3440×1440、状态栏写 2560×1600 → 2304×1440、实际传 2304×1440"三头不对，
    // 用户看到的就是"选了 3440×1440 画面没变、还糊了"。
    private bool _encodeLocked;
    private int _encodeLockW;
    private int _encodeLockH;

    /// <summary>虚拟屏抓屏失败后是否已经回退过一次。只回退一次，避免"回退—再失败—再回退"打转。</summary>
    private bool _virtualFallbackTried;

    /// <summary>当前那块屏的实际刷新率（虚拟屏来自 ChangeDisplaySettingsEx 读回，物理屏来自原生快照）。
    /// 帧率不再是"用户填的目标"，而是 min(目标, 本值, 抓屏实测上限)——用户口径：不许把 120 当已达成。</summary>
    private int _modeRefreshHz;
    private long _lastGeometryCheck;
    /// <summary>已按哪个桌面版本建过管线：Default ↔ 安全桌面切换时要重建。</summary>
    private long _desktopVersion = -1;
    private long _lastInputTicks;
    private long _lastPushTicks;
    private long _framesSent;
    private long _diagLastTicks;
    /// <summary>本次管线重建起点已发出的帧数（O2 复用首段出帧判定，避免二次 1.5s 等待）。</summary>
    private long _framesAtRebuild;
    /// <summary>最后一个视频包发出的时刻；看门狗用它判断编码器是否真在出流。</summary>
    private long _lastPacketTicks;
    /// <summary>最后一个关键帧（IDR）发出的时刻：P0-A 预热切换靠它判"新管道真的出图了"。</summary>
    private long _lastIdrTicks;
    /// <summary>正在做有意的切档（改分辨率/改帧率/重建）：这段时间看门狗不许插手。</summary>
    private volatile bool _switchInFlight;
    /// <summary>上一次"管道体检（ffmpeg 恒等于 1）"的时刻，看门狗每 2 秒跑一次。</summary>
    private long _lastPipeAuditTicks;
    /// <summary>当前编码器起来（或重建）的时刻，看门狗只统计这之后的包。</summary>
    private long _encoderStartedTicks;
    /// <summary>已经上报过多少次"输入被系统拦下"，避免重复刷提示。</summary>
    private long _inputBlockedReported;
    private long _inputBlockedWarnTicks;

    // ── 会话生命周期 / 鉴权闸门（先鉴权、后抢占） ──
    private readonly AuthRateLimiter? _authLimiter;
    private readonly Action<AgentSession>? _onAuthenticated;
    private readonly string _remoteKey;
    private readonly ManualResetEventSlim _exited = new(false);
    private bool _leaseAcquired;
    private bool _established;
    private volatile bool _stopRequested;

    /// <summary>管线是否已由后台初始化线程建完（抓屏/编码/输入/文件服务）。收包线程据此放行或降级回执。</summary>
    private volatile bool _pipelineReady;

    /// <summary>后台管线初始化线程；收包循环退出后先 Join 它再进 Teardown，避免并发拆正在建的编码器/抓屏。</summary>
    private Thread? _pipelineInitThread;

    /// <summary>真彩 4:4:4：控制端在 SetQuality 的 bit1 里要，改了要重建编码器。</summary>
    private bool _trueColor;
    private int _hevcAvailable = -1;

    /// <summary>GDI 抓屏只有 ~29fps。发现被挤到 GDI 时，隔几秒试一次换回 DXGI（最多 3 次）。</summary>
    private long _lastGdiHealTicks;
    private int _gdiHealAttempts;

    /// <summary>抓屏心跳：每 3 秒打一行"抓屏模式 / 出帧数 / 桌面"，用来判断卡在抓屏还是编码。</summary>
    private long _hbTicks;
    private long _hbFrames;

    // ── D9 统计口径：采集/编码墙钟耗时窗口均值 + 在途帧计数 ──
    /// <summary>已 PushFrame 喂给编码器的帧数；与 OnPacket 回包计数之差即在途积压。</summary>
    private long _pushFrameCount;
    /// <summary>本窗口采集耗时累计（μs，仅 .NET 侧抓屏可测路径）。</summary>
    private long _captureSumUs;
    private int _captureSamples;
    /// <summary>本窗口 PushFrame 墙钟耗时累计（μs）。</summary>
    private long _encodeSumUs;
    private int _encodeSamples;
    /// <summary>上一窗口对外上报的口径，心跳日志据此区分"实测均值 / 无样本 / 进程内不可测"。</summary>
    private int _lastCaptureUs;
    private int _lastEncodeUs;
    private int _lastQueuedFrames;
    private bool _lastCapturePathMeasurable;
    private bool _lastEncodePathMeasurable;
    private int _lastCaptureSamples;
    private int _lastEncodeSamples;

    // ── 分段埋点（LR_PERF_TRACE=1 才启用）：S1 采集自闭合、S2 编码靠入队序号 FIFO 配对 ──
    private readonly PerfRing _perfS1 = new();
    private readonly PerfRing _perfS2 = new();
    /// <summary>进 stdin 的时刻（S2 配对起点）。编码参数无 B 帧、无前瞻，输出顺序与输入一致，FIFO 可配对。</summary>
    private readonly Queue<long> _perfS2Start = new();
    private readonly object _perfS2Lock = new();
    private long _perfS2Lost;
    /// <summary> - 自抓自编路径下出包但 .NET 侧没喂过帧的次数：不是失败，单独计数。</summary>
    private long _perfS2NoFeed;

    /// <summary>看门狗兜底强制出来的编码（H.265 在这台机器上跑不出包时钉成 H.264）。</summary>
    private VideoCodec? _codecOverride;

    /// <summary>控制端时钟 − 本机时钟（毫秒）；0 表示控制端是旧版本、未带时钟。</summary>
    private long _clockOffsetMs;

    /// <summary>控制端是否在 Hello 里带了毫秒时钟（同机时偏移正好为 0）。</summary>
    private bool _clockAligned;


    public AgentSession(TcpClient client, AgentOptions options, string? ffmpegPath, bool allowStart,
        AuthRateLimiter? authLimiter = null, Action<AgentSession>? onAuthenticated = null)
    {
        _client = client;
        _options = options;
        _ffmpegPath = ffmpegPath;
        _allowStart = allowStart;
        _policy = options.ToCapabilityPolicy();
        _authLimiter = authLimiter;
        _onAuthenticated = onAuthenticated;
        _remoteKey = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        _remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
    }

    public string RemoteEndPoint => _remote;

    /// <summary>等待本会话线程彻底收尾（含 Teardown）；返回是否在超时前退出。</summary>
    public bool WaitExit(int millisecondsTimeout) => _exited.Wait(millisecondsTimeout);

    /// <summary>幂等标记会话已退出（供宿主线程兜底，防止 Run 未走到 finally 时无人等它）。</summary>
    internal void MarkExited()
    {
        try { _exited.Set(); } catch { /* 忽略 */ }
    }

    /// <summary>
    /// 让这个会话立刻收摊：关连接 → 读循环 break → Teardown 释放编码器与抓屏。
    /// 有新的控制端接进来时先调它，避免旧会话占着唯一的那块屏幕编码。
    /// </summary>
    public void RequestStop()
    {
        _stopRequested = true;
        _running = false;

        try { _conn?.Dispose(); } catch { /* 忽略 */ }
        try { _client.Close(); } catch { /* 忽略 */ }
    }

    public void Run()
    {
        Log.Info($"连接建立：{_remote}");

        try
        {
            _client.NoDelay = true;
            // 发送缓冲要能装下一整个关键帧：2560×1600 的 HEVC IDR 常有 1~3MB，
            // 只给 128KB 的话每次 IDR 都要"写一半被系统顶住"，跟上位机的重传定时器一撞，
            // 控制端就是"帧率掉到个位数、几十秒才爬回来"。延迟由控制端"只保留最新帧"控制，
            // 不靠把内核缓冲压到几百 KB 来换。
            _client.SendBufferSize = 2 * 1024 * 1024;
            _client.ReceiveBufferSize = 256 * 1024;
            _client.ReceiveTimeout = 10_000;

            if (!PerformHandshake())
            {
                return;
            }

            // 先鉴权、后抢占：租约与全局状态一律等鉴权通过才动。
            // 未通过鉴权的连接在 finally 里只关自己这条 socket，不碰显示/电源/编码管道。
            DisplaySessionState.Acquire();
            _leaseAcquired = true;
            _established = true;

            _client.ReceiveTimeout = 15_000;
            _running = true;

            // 鉴权已通过：通知宿主（AgentServer）此刻才收掉其它会话（"先鉴权、再抢占"）。
            _onAuthenticated?.Invoke(this);
            if (_stopRequested) return;

            // ★ 单会话铁律：握手一过就接管。以前两台控制端（或控制端断链重连没走干净）
            // 会在同一个被控端进程里各起一条 ffmpeg，而"管道体检"用的是共享台账
            // H264Encoder.LivePipes，A 会话的体检会按自己那份 _encoder 认为 B 的管道是
            // "多余的点掉"——两条管道互相点杀，每 2 秒死一条，ddagrab 的 DXGI 输出 #0 被
            // 两个进程抢帧，于是控制端"收包 60/s、解码 0.0fps、画面全黑"（22:24 现场同签名）。
            // 现在只有鉴权通过的新连接才收掉旧会话，任一瞬间只有一条编码管道。
            TakeoverPreviousSession();

            // 退出软件的收尾兜底：进程被强杀 / 服务被 Stop 时不会走 Teardown，
            // 这里挂一次 ProcessExit，把"虚拟屏摘掉 + 物理屏点亮 + 缩放还原"做完。
            HookProcessExitCleanup();

            // ④ 每个会话一份排障档案（用户点名要）：E:\Agent\diag\<yyyyMMdd-HHmmss>-session.log
            OpenSessionDiag();

            // 虚拟屏兜底到点时要回到本会话，把物理屏点亮并重建管线（轻量事件挂接，留主线程先于收包）。
            VirtualScreen.SafetyExpired -= OnVirtualSafetyExpired;
            VirtualScreen.SafetyExpired += OnVirtualSafetyExpired;

            // 有人远控期间不许系统睡眠、不许空闲关屏：显示器一关，DXGI 可能直接停帧。
            PowerControl.BeginSession();

            // 管线初始化（启动自检 / VDD 接拓扑自愈 / 起抓屏编码输入管线）整段后台化。
            // 收包线程必须在握手后尽快起来读 socket，不能被 EnsureBootModes 这类十几秒的
            // 接拓扑重试阻塞——退化场景下早期控制指令与心跳会被卡在 TCP 缓冲里，收包线程
            // 迟迟不起，控制端 15s 超时断开后报文一起丢弃。
            _pipelineInitThread = new Thread(InitializePipeline)
            {
                IsBackground = true,
                Name = "pipeline-init"
            };
            _pipelineInitThread.Start();

            ReceiveLoop();

            // 等后台管线初始化收尾：避免 Teardown 并发拆一个正在 StartPipeline 里建编码器/抓屏的线程。
            if (_pipelineInitThread?.IsAlive == true)
            {
                _pipelineInitThread.Join(3000);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"会话异常：{ex}");
        }
        finally
        {
            if (_established)
            {
                // ④ 先落"本次会话结论"再拆管道：平均有效 fps 要按会话总时长算，晚了就取不到。
                CloseSessionDiag(_running ? "控制端断开" : "被新连接接管/主动断开");
                PowerControl.EndSession();
                Teardown();
                ReleaseActiveSlot();
            }
            else
            {
                // 未通过鉴权（错码 / 超时 / 限流 / 报文错误）：只关掉自己这条连接，
                // 绝不触碰显示、电源、编码管道等任何全局状态，也不影响在线会话。
                try { _conn?.Dispose(); } catch { /* 忽略 */ }
                try { _client.Close(); } catch { /* 忽略 */ }
            }

            MarkExited();
            Log.Info($"连接结束：{_remote}");
        }
    }

    /// <summary>
    /// 后台建管线：启动自检 → 原生快照 → VDD 模式表自愈 → 起抓屏/编码/输入/文件服务。
    /// 从 Run() 拆出是为了让收包线程先于这段同步重活启动；线程内每个长步骤前都检查 _running，
    /// 会话已退出就提前返回，不继续建管线。
    /// </summary>
    private void InitializePipeline()
    {
        try
        {
            if (!_running) return;

            // 启动自检第一件事：把上次残留的虚拟屏从桌面摘掉。强杀后 Active 已在内存丢失、桌面却还留着，
            // 所以这一步不看 Active 标志。租约修正：接管/多控制端时虚拟屏原位保住，不摘。
            try
            {
                if (!DisplaySessionState.IsLastController || VirtualScreen.Active)
                {
                    Log.Info($"[租约] 跳过启动自检摘虚拟屏（控制端数={DisplaySessionState.Count} 虚拟屏={VirtualScreen.Active}）");
                }
                else
                {
                    bool dvDone = VirtualScreen.DetachVirtualIfAttached(out string dvResidual);
                    if (!string.IsNullOrEmpty(dvResidual))
                    {
                        Log.Info($"启动自检：{(dvDone ? "已清残留" : "未动")} {dvResidual}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"启动自检摘虚拟屏异常：{ex.Message}");
            }

            // 缩放（DPI）只读：只提示实读值，不改写被控端缩放。
            try
            {
                DpiReading.NotifyResidualSnapshot(out string dpiResidual);
                if (!string.IsNullOrEmpty(dpiResidual)) Log.Info($"启动自检：{dpiResidual}");
            }
            catch (Exception ex)
            {
                Log.Warn($"启动自检读取缩放异常（只读）：{ex.Message}");
            }

            // 上一次没正常退出可能把桌面留在超级屏上：单控制端且不在虚拟屏时把物理屏接回来。
            try
            {
                if (DisplaySessionState.IsLastController && !VirtualScreen.Active
                    && VirtualScreen.RestoreIfStuck(out string stuckDetail) && !string.IsNullOrEmpty(stuckDetail))
                {
                    Log.Info($"启动自检：{stuckDetail}");
                    _monitors = Monitors.Enumerate();
                    if (_monitors.Count > 0)
                    {
                        int pi = _monitors.FindIndex(m => !m.Virtual && m.Primary);
                        if (pi < 0) pi = _monitors.FindIndex(m => !m.Virtual);
                        _monitorIndex = pi >= 0 ? pi : 0;
                    }

                    DxgiOutputs.Reset();
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"启动自检异常：{ex.Message}");
            }

            // 上一次可能被强杀、物理屏停在关屏状态：无条件点一次，多点亮一次没有副作用。
            try
            {
                if (!VirtualScreen.Active && PowerControl.MonitorOn(out string onDetail))
                {
                    Log.Info($"启动自检：{onDetail}");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"点亮显示器失败：{ex.Message}");
            }

            if (!_running) return;

            // 物理屏未挂虚拟屏时取一次原生分辨率快照，供分辨率门控判定；虚拟屏路径不回写快照。
            try
            {
                if (!VirtualScreen.Active)
                {
                    _nativeSnapshot = NativeResolutionProbe.CapturePrimary();
                    if (_nativeSnapshot is null)
                        Log.Warn("原生分辨率快照：物理主输出读取失败，门控将按 native=unknown 保守走虚拟屏");
                    else
                        Log.Info($"原生分辨率快照：{_nativeSnapshot.DeviceName} "
                                 + $"{_nativeSnapshot.NativeW}×{_nativeSnapshot.NativeH}@{_nativeSnapshot.NativeRefreshHz}"
                                 + $"（来源 {_nativeSnapshot.Source}）");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"原生分辨率快照采集异常：{ex.Message}");
            }

            // 帧率基线：物理屏刷新率（进虚拟屏后会被 LastModeHz 覆盖）
            _modeRefreshHz = _nativeSnapshot?.NativeRefreshHz ?? 0;

            if (!_running) return;

            // 自建虚拟屏（MTT VDD）模式表自愈：校验高刷档，缺档补、补完重启 PnP 设备并读回确认。
            try
            {
                VddProvisioner.EnsureBootModes();
            }
            catch (Exception ex)
            {
                Log.Warn($"[VDD] 启动模式表校验异常：{ex.Message}");
            }

            // 每次连接都不继承上一次状态：从物理屏原生起步，档位由控制端本次会话显式下发。
            DisplaySessionState.ClearPreference();

            _fileServe = new FileServe(() => _conn, _options.ResolveReceiveDir());
            StartPipeline(_monitorIndex);

            if (!_running) return;

            Interlocked.Exchange(ref _encoderStartedTicks, Environment.TickCount64);

            // 要了真彩但硬编不出 4:4:4（或吞吐装不下）：立刻收回开关，别让控制端以为开着。
            if (_trueColor && _encoder is H264Encoder trueColorEncoder && !trueColorEncoder.EffectiveTrueColor)
            {
                _trueColor = false;
                Log.Warn("真彩 4:4:4 没有生效，已回到 4:2:0");
                SendControlAck(ControlAction.RestartVideo, false,
                    trueColorEncoder.ChromaNote ?? "这台被控端的显卡不支持 4:4:4 硬件编码，已自动回到 4:2:0（硬开会掉到 30fps、延迟越来越长）");
                SessionDiag.Current?.Cut($"[色度] 4:4:4 未生效 → 已回 4:2:0：{trueColorEncoder.ChromaNote ?? "硬件不支持"}");
            }

            // 把真正在跑的编码器告诉控制端：状态栏 tooltip 里能看到硬编/软编、色度。
            if (_encoder is H264Encoder runningEncoder)
            {
                SendControlAck(ControlAction.RestartVideo, true, EncoderSummary(runningEncoder));
            }

            // 编码器与协商结果不一致（硬编失败回退原始差分）时，补发一次握手结果。
            if (_encoder != null && _encoder.Codec != PlanCodec())
            {
                SendHelloAck(HelloStatus.Ok, string.Empty);
            }

            _captureThread = new Thread(CaptureLoopGuarded) { IsBackground = true, Name = "capture", Priority = ThreadPriority.AboveNormal };
            _captureThread.Start();

            var codecWatch = new Thread(CodecWatchdog) { IsBackground = true, Name = "codec-watch" };
            codecWatch.Start();

            var videoWatch = new Thread(VideoWatchdogLoop) { IsBackground = true, Name = "video-watch" };
            videoWatch.Start();

            var keyWatch = new Thread(StuckKeyWatch) { IsBackground = true, Name = "stuck-key" };
            keyWatch.Start();

            if (_clipboardEnabled)
            {
                _clipboardThread = new Thread(ClipboardLoop) { IsBackground = true, Name = "clipboard" };
                _clipboardThread.Start();
            }

            Log.Ok($"会话就绪：{_monitors[_monitorIndex]} · {_encoder?.Name} · {_maxFps}fps");
            _diag?.Cut($"[会话] 就绪：屏={_monitors[_monitorIndex].Width}×{_monitors[_monitorIndex].Height} "
                       + $"编码器={_encoder?.Name ?? "无"} 请求fps={_maxFps} 真彩={_trueColor}");
            if (_encoder is H264Encoder readyEnc)
            {
                _diag?.Note($"[会话] 实际通道={readyEnc.ScalePath} 起流={readyEnc.EffectiveFps}fps "
                            + $"色度={(readyEnc.EffectiveTrueColor ? "4:4:4" : "nv12")}");
            }
            StartDiagSampling();

            if (!InputInjector.IsElevated)
            {
                Log.Warn("被控端不是以管理员运行：任务管理器、UAC 这类提权窗口里的输入会被系统拦下（远控其余功能不受影响）");
            }

            // === AUDIO-HOOK BEGIN ===
            if (_policy.AllowAudio)
            {
                LanRemote.Agent.Audio.AudioSessionHook.Attach(() => _conn, () => (_clockOffsetMs, _clockAligned));
            }
            // === AUDIO-HOOK END ===

            _pipelineReady = true;
        }
        catch (Exception ex)
        {
            Log.Warn($"管线初始化异常：{ex.Message}");
        }
    }

    // ─────────────────────────────── 握手 ───────────────────────────────

    // 单会话铁律：同一被控端进程内，同一时刻只许有一条会话/一条编码管道。
    // 历史坑：控制端断链重连时上一条会话没走干净，两条会话各起一条 ffmpeg，而"管道体检"
    // 走的是共享台账 H264Encoder.LivePipes，各自按自己的 _encoder 判定"多余的点掉"，
    // 于是互相点杀、每 2 秒死一条，ddagrab 抢 DXGI 输出 #0 抢到 0 帧 —— 现场表现就是
    // "收包 60/s、解码 0.0fps、画面全黑"。
    private static AgentSession? _active;
    private static readonly object _activeLock = new();

    /// <summary>新连接接管：先收干净上一条会话，再登记自己。</summary>
    private void TakeoverPreviousSession()
    {
        AgentSession? old;
        lock (_activeLock)
        {
            old = _active;
            _active = this;
        }

        // 新会话从常规 GOP（1 秒）起跑：应急档是"本次会话被催到要 IDR 却没有"才升级的，
        // 不能把上一条会话的应急状态带过来，否则新会话白白多花 3 倍码率。
        H264Encoder.EmergencyGop = false;

        if (old == null || ReferenceEquals(old, this)) return;

        Log.Warn($"[会话] 新连接接管：收掉旧会话（{old._remote}），保证同一时刻只有一条编码管道");
        try
        {
            old._running = false;
            // 关连接即可：ReceiveLoop 立刻抛错 → Run 的 finally → Teardown 抬按键、收 ffmpeg、
            // 恢复虚拟屏与缩放。直接杀进程会跳过这些收尾步骤。
            old._conn?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn($"[会话] 接管旧会话异常：{ex.Message}");
        }

        // 给旧会话最多 1 秒收尾；它没干净，也不许新会话带着两条管道出生。
        for (int i = 0; i < 20; i++)
        {
            if (H264Encoder.LivePipelines.Count <= 0) break;
            Thread.Sleep(50);
        }

        if (H264Encoder.LivePipelines.Count > 0)
        {
            int[] killed = H264Encoder.KillAllExcept(null);
            Log.Warn($"[会话] 旧会话 1s 内没收干净，已强收 ffmpeg pids={string.Join(",", killed)}"
                     + $"（剩 {H264Encoder.LivePipelines.Count} 条）");
        }
    }

    /// <summary>会话结束：从"当前会话"登记里摘掉自己（不动后来接管的那一条）。</summary>
    private void ReleaseActiveSlot()
    {
        lock (_activeLock)
        {
            if (ReferenceEquals(_active, this)) _active = null;
        }
    }

    private bool PerformHandshake()
    {
        // 错码限流：同一来源连续失败过多直接拒掉，连 Challenge 都不发（省得被无限猜）。
        if (_authLimiter != null && !_authLimiter.TryAcquire(_remoteKey, Environment.TickCount64, out int retryAfterMs))
        {
            int waitSec = (int)Math.Ceiling(retryAfterMs / 1000.0);
            Log.Warn($"握手拒绝：{_remote} 连接码失败次数过多，{waitSec} 秒后再试");
            return false;
        }

        var stream = _client.GetStream();
        byte[] sessionKey;
        var challenge = new ChallengeMessage();
        RandomNumberGenerator.Fill(challenge.Nonce);
        RandomNumberGenerator.Fill(challenge.Salt);

        using (var raw = new FramedConnection(stream, null, leaveOpen: true))
        {
            if (!raw.TryWrite(MessageType.Challenge, challenge.Serialize()))
            {
                Log.Warn("握手失败：挑战发送中断");
                return false;
            }

            var buffer = new MessageBuffer();
            if (!raw.TryRead(buffer))
            {
                Log.Warn("握手失败：等待客户端超时");
                return false;
            }

            if (buffer.Type != MessageType.Hello)
            {
                Log.Warn($"握手失败：期望 Hello，实际收到 {buffer.Type}");
                return false;
            }

            HelloMessage hello;
            try
            {
                hello = HelloMessage.Parse(buffer.Span);
            }
            catch (ProtocolException ex)
            {
                Log.Warn($"握手失败：报文格式错误（{ex.Message}）");
                return false;
            }

            if (hello.Version != ProtocolInfo.Version)
            {
                SendRawAck(raw, HelloStatus.VersionMismatch, "协议版本不一致，请两端使用同一版本");
                return false;
            }

            sessionKey = Auth.DeriveKey(_options.Token, challenge.Salt);
            var expected = Auth.ComputeResponse(sessionKey, challenge.Nonce);
            if (!Auth.FixedEquals(expected, hello.Response))
            {
                int lockedMs = _authLimiter?.RecordFailure(_remoteKey, Environment.TickCount64) ?? 0;
                SendRawAck(raw, HelloStatus.BadToken, "连接码错误");
                if (lockedMs > 0)
                    Log.Warn($"连接码校验失败：{_remote}（连续失败已触发限流，锁定 {lockedMs / 1000}s）");
                else
                    Log.Warn($"连接码校验失败：{_remote}");
                return false;
            }

            // 鉴权过了才动本机设备枚举等只读探测：未鉴权连接不做任何多余工作。
            _authLimiter?.RecordSuccess(_remoteKey);
            _monitors = Monitors.Enumerate();

            // 版本不一致不在这里拦：更新由控制端点一次确认后自己完成，
            // 这里只留一条日志，事后对时间线用。
            if (!string.IsNullOrEmpty(hello.AppVersion) &&
                !VersionStamp.Same(hello.AppVersion, VersionStamp.Version))
            {
                Log.Warn($"控制端 {VersionStamp.DisplayOf(hello.AppVersion)}，本机 {VersionStamp.Display}：版本不一致");
            }

            _monitorIndex = Math.Clamp(hello.MonitorIndex, 0, _monitors.Count - 1);
            int clientFps = hello.MaxFps <= 0 ? _options.Fps : hello.MaxFps;
            // 帧率以控制端的选择为准，--fps 只是没收到请求时的默认值。
            // 以前取 Math.Min(_options.Fps, clientFps)，服务用 --fps 60 一启动，
            // 控制端就算在菜单里点 144 也会被悄悄压回 60，看起来像"帧率调不动"。
            // _requestedFps 存会话目标帧率（不被屏刷新封顶污染）；_maxFps 为当前可达帧率。
            _requestedFps = Math.Clamp(clientFps, 5, 240);
            _maxFps = _requestedFps;
            _clipboardEnabled = _policy.AllowClipboard && (hello.Flags & 1) != 0;

            // 控制端在 Hello 里带了自己的毫秒时钟，据此换算出两条时钟的偏差，
            // 之后每帧都能打上"按控制端时间轴计的采集时刻"，控制端就能量出真实端到端延迟。
            if (hello.ClientTicksMs > 0)
            {
                _clockOffsetMs = hello.ClientTicksMs - Environment.TickCount64;
                _clockAligned = true;
                Log.Info($"已对齐控制端时钟：偏差 {_clockOffsetMs} ms");
            }

            if (!_allowStart)
            {
                SendRawAck(raw, HelloStatus.Busy, "已有其他控制端正在连接这台电脑");
                return false;
            }

            // 先把连接参数告知客户端（此时仍未加密），客户端据此决定后续是否加密
            var planned = PlanCodec();
            SendRawAck(raw, HelloStatus.Ok, string.Empty, planned);
        }

        _conn = new FramedConnection(stream, _options.NoEncryption ? null : sessionKey);
        if (_options.NoEncryption)
        {
            Log.Warn("已按参数关闭加密（--no-encrypt）");
        }

        return true;
    }

    private VideoCodec PlanCodec()
    {
        // 看门狗已经判定这台机器跑不了 H.265，就别再试第二遍
        if (_codecOverride is { } forced) return forced;

        if (_options.Codec == "raw") return VideoCodec.RawBgra;
        if (_ffmpegPath == null) return VideoCodec.RawBgra;

        // hevc / h265：显式要求，或 auto 且硬件支持 HEVC 时优先（同画质省 30~40% 带宽）
        bool wantsHevc = _options.Codec is "hevc" or "h265";
        if (!wantsHevc && _options.Codec is "auto" or "h264")
        {
            if (_options.Codec == "auto" && HevcAvailable()) wantsHevc = true;
        }

        return wantsHevc ? VideoCodec.H265 : VideoCodec.H264;
    }

    /// <summary>ffmpeg 是否带 HEVC 硬件/软件编码器（结果缓存，探测一次就够）。</summary>
    private bool HevcAvailable()
    {
        if (_hevcAvailable >= 0) return _hevcAvailable == 1;

        try
        {
            var encoders = Ffmpeg.GetEncoders(_ffmpegPath!);
            _hevcAvailable = encoders.Contains("hevc_nvenc") || encoders.Contains("hevc_qsv")
                             || encoders.Contains("hevc_amf") || encoders.Contains("libx265") ? 1 : 0;
        }
        catch
        {
            _hevcAvailable = 0;
        }

        return _hevcAvailable == 1;
    }

    private AgentCapabilities Capabilities()
    {
        var caps = AgentCapabilities.Gamepad | AgentCapabilities.OutputScaling
                   | AgentCapabilities.SelfDrawnCursor
                   | AgentCapabilities.NormalizedMouse;
        if (_ffmpegPath != null && HevcAvailable()) caps |= AgentCapabilities.Hevc;

        // 真彩 4:4:4 只有硬件能出的时候才敢报：软编 4:4:4 在 1440p 上只有 ~30fps，
        // 报了"支持"反而把用户坑进 2 秒延迟。
        if (_ffmpegPath != null && H264Encoder.HardwareSupportsTrueColor(_ffmpegPath, PlanCodec() == VideoCodec.H265))
        {
            caps |= AgentCapabilities.TrueColor444;
        }
        // 受 --no-* 管辖的开关型能力位统一由能力闸门决定（默认全开时与历史口径一致）。
        caps = _policy.Apply(caps);
        // 音频回传能力：--no-audio 时不报；loopback 采集不依赖 ffmpeg，有默认渲染设备即可报。
        if (_policy.AllowAudio) caps |= AgentCapabilities.Audio;
        // e2e 帧戳：视频头尾部携带 FrameSeq 序号与采集/出包时刻；控制端按能力位门控读取，未协商不读新字段。
        caps |= AgentCapabilities.E2eFrameSeq | AgentCapabilities.E2eFrameStamp;
        // 手边有控制端包才敢说"我能反向给你升级"，否则控制端会等一个永远不来的包
        if (ClientPackage.Find(_options) != null) caps |= AgentCapabilities.ClientUpdate;
        return caps;
    }

    /// <summary>
    /// 当前生效的输入后端字节（写入 HelloAck 尾段）。注入器已创建就读它的实际后端；
    /// 握手早期注入器还没建，做一次轻量只读探测（打开即关，不保留句柄）。
    /// </summary>
    private byte CurrentInputBackend()
    {
        var injector = _injector;
        if (injector != null) return injector.HidActive ? InputBackendKind.Vhid : InputBackendKind.Msg;
        return VirtualHidDevice.IsDevicePresent() ? InputBackendKind.Vhid : InputBackendKind.Msg;
    }

    private void SendRawAck(FramedConnection conn, HelloStatus status, string message, VideoCodec? codec = null)
    {
        string? package = ClientPackage.Find(_options);
        var ack = new HelloAckMessage
        {
            Status = status,
            Encrypted = !_options.NoEncryption,
            HostName = Environment.MachineName,
            Codec = codec ?? PlanCodec(),
            ActiveMonitor = _monitorIndex,
            Fps = _maxFps <= 0 ? _options.Fps : _maxFps,
            Monitors = _monitors,
            Message = message,
            Capabilities = Capabilities(),
            DeviceId = DeviceIdentity.Get().ToString(),
            BuildTicksUtc = BuildStamp.TicksUtc,
            AppVersion = VersionStamp.Version,
            ClientPackagePath = package ?? string.Empty,
            ClientPackageSize = ClientPackage.SizeOf(package),
            // 只读：被控端系统缩放的实读值（不参与任何"把它设成多少"的动作）
            ScalePercent = DpiReading.PercentOf(_monitors.Count > 0 ? _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)].Name : null),
            ClockAligned = _clockAligned,
            ClockOffsetMs = (int)_clockOffsetMs,
            InputBackend = CurrentInputBackend(),
        };

        conn.TryWrite(MessageType.HelloAck, ack.Serialize());
    }

    private void SendHelloAck(HelloStatus status, string message)
    {
        var conn = _conn;
        if (conn == null) return;

        string? package = ClientPackage.Find(_options);
        var ack = new HelloAckMessage
        {
            Status = status,
            Encrypted = !_options.NoEncryption,
            HostName = Environment.MachineName,
            Codec = _encoder?.Codec ?? VideoCodec.RawBgra,
            ActiveMonitor = _monitorIndex,
            Fps = _maxFps,
            Monitors = _monitors,
            Message = message,
            Capabilities = Capabilities(),
            DeviceId = DeviceIdentity.Get().ToString(),
            BuildTicksUtc = BuildStamp.TicksUtc,
            AppVersion = VersionStamp.Version,
            ClientPackagePath = package ?? string.Empty,
            ClientPackageSize = ClientPackage.SizeOf(package),
            // 只读：被控端系统缩放的实读值（不参与任何"把它设成多少"的动作）
            ScalePercent = DpiReading.PercentOf(_monitors.Count > 0 ? _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)].Name : null),
            ClockAligned = _clockAligned,
            ClockOffsetMs = (int)_clockOffsetMs,
            InputBackend = CurrentInputBackend(),
        };

        conn.TryWrite(MessageType.HelloAck, ack.Serialize());
    }

    // ─────────────────────────────── 管线 ───────────────────────────────


    /// <summary>
    /// 起新管道之前把管道台账清零：同一路输出上"同时只许一个抓屏者"。
    ///
    /// 2026-12-18 MENGYAN 现场（T19/T22 确定性失败的根）：每次起管道后紧跟
    /// `[WRN] DXGI 抓屏 2.5 秒只出 0 帧（输出还没稳定），重试`，2.5 秒后才有
    /// `[ERR] 双管道（起管道）：ffmpeg 2 条 pids=…，多余的点掉`。两条 ddagrab 抢同一块
    /// LUID 输出，前一条不死透，新那条一帧都拿不到 —— 于是每档起流白丢 2.5 秒，
    /// 正好吃掉 T19 的 2 秒测量窗，也把 T22 的 20 秒平均帧率从 57 拖到 52.x。
    ///
    /// 光"发强杀信号"不够：Desktop Duplication 的句柄要等进程真死才回到系统手里。
    /// 所以这里强杀之后必须等台账归零（有上限，绝不无限等），才开始起新管道。
    /// </summary>
    private void ReapPipelinesBeforeStart(string reason)
    {
        var (count, pids) = H264Encoder.LivePipelines;
        if (count == 0) return;

        long beforeTicks = Environment.TickCount64;
        int[] killed = H264Encoder.KillAllExcept(null);
        Log.Warn($"[抓屏] {reason}：起新管道前先收掉 {killed.Length} 条遗留 ffmpeg"
                 + $" pids={(killed.Length > 0 ? string.Join(",", killed) : "无")}（台账原有 {count} 条 pids={string.Join(",", pids)}）");

        while (Environment.TickCount64 - beforeTicks < 2000)
        {
            var (left, _) = H264Encoder.LivePipelines;
            if (left == 0) break;
            Thread.Sleep(50);
        }

        var (after, afterPids) = H264Encoder.LivePipelines;
        long waited = Environment.TickCount64 - beforeTicks;
        if (after == 0)
        {
            Log.Info($"[抓屏] {reason}：遗留管道已收干净（用时 {waited}ms），开始起新管道");
        }
        else
        {
            Log.Error($"[抓屏] {reason}：遗留管道 2 秒内没收干净（剩 {after} 条 pids={string.Join(",", afterPids)}），"
                      + "仍继续起新管道（运行期体检会继续点，但前几秒可能拿不到帧）");
        }
    }

    private void StartPipeline(int monitorIndex)
    {
        monitorIndex = Math.Clamp(monitorIndex, 0, _monitors.Count - 1);
        _monitorIndex = monitorIndex;
        _desktopVersion = Desktop.SecureDesktop.Version;

        var monitor = _monitors[monitorIndex];

        // 抓屏目标自报家门：一块屏到底是物理面板还是虚拟屏驱动，必须让人一眼看出来。
        // 2026-12-16 现场排查时，日志只有"\\.\DISPLAY1 2560×1600@60（来源 registry）"，
        // 分不清抓的是 MTT1337 虚拟屏还是天马 240Hz 面板，白查了很久。
        Log.Info($"[抓屏目标] #{monitorIndex} {monitor.Name} 显示器名={(monitor.Adapter.Length > 0 ? monitor.Adapter : "?")} "
                 + $"类型={(monitor.Virtual ? "虚拟屏" : "物理屏")} {monitor.Width}×{monitor.Height}@{monitor.Hz}Hz"
                 + $"（可支持最高 {monitor.MaxHz}Hz，共 {_monitors.Count} 块输出）");

        // ③ 自愈/急救动过拓扑 → 采集层必须重建（2026-12-18 采屏垮掉的同根问题）。
        // 拓扑被 DisplaySwitch/CCD 改过之后，之前那套抓屏后端脚下的"地"已经换了：
        // DXGI 输出索引可能失效、Desktop Duplication 句柄可能 stale，继续用就是 1800ms 无帧。
        // 这里消费一次标志：清 DXGI 输出缓存 + 重新枚举显示器 + 允许再一次虚拟屏→物理屏回退。
        if (DisplaySelfHeal.ConsumeCaptureRebuild(out string rebuildWhy))
        {
            DxgiOutputs.Reset();
            _virtualFallbackTried = false;
            try
            {
                var refreshed = Monitors.Enumerate();
                if (refreshed.Count > 0)
                {
                    _monitors = refreshed;
                    monitor = _monitors[monitorIndex];
                    Log.Warn($"[自愈] 拓扑被改动过（{rebuildWhy}）→ 已清 DXGI 输出缓存并重新枚举："
                             + $"现抓 #{monitorIndex} {monitor.Name} {monitor.Width}×{monitor.Height}@{monitor.Hz}Hz"
                             + $"（共 {_monitors.Count} 块输出）");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[自愈] 重建抓屏前的显示器重枚举失败（继续按原表抓）：{ex.Message}");
            }
        }

        // 恢复拓扑后的几十~几百毫秒里，枚举表可能只剩那块刚被摘出桌面的虚拟屏。
        // 2026-12-18 现场：04:26:07 恢复物理屏，04:26:08 自愈重建时仍抓到 DISPLAY62（3440×1440），
        // 四个编码器连续报 "Capture area (0,0),(3440,1440) extends outside window area (0,0),(2560,1600)"，
        // 而键鼠也按虚拟屏几何换算 → 用户看到"画面不出来 + 键鼠失灵"。
        // 这里兜一道：不在超级屏模式却选中虚拟屏，就先等物理屏回枚举表（最多 ~1.4s）再抓。
        if (monitor.Virtual && !VirtualScreen.Active)
        {
            for (int i = 0; i < 12; i++)
            {
                Thread.Sleep(120);
                var again = Monitors.Enumerate();
                int phys = again.FindIndex(m => !m.Virtual && m.Primary);
                if (phys < 0) phys = again.FindIndex(m => !m.Virtual);
                if (phys < 0) continue;

                _monitors = again;
                monitorIndex = phys;
                _monitorIndex = phys;
                monitor = _monitors[phys];
                Log.Warn($"[抓屏目标] 不在超级屏模式却选到虚拟屏 → 已改抓物理屏 #{phys} "
                         + $"{monitor.Name} {monitor.Width}×{monitor.Height}@{monitor.Hz}Hz（等回物理屏 {i * 120}ms）");
                break;
            }
        }

        // ── 编码尺寸的唯一事实源：显示器实际像素 ──────────────────────────────
        // 用户口径（逐字）：编码尺寸必须恒等于虚拟屏的实际像素（3440×1440 就必须 encode 3440×1440），
        // 绝不允许出现 2560×1600 → 2740×1150 这类缩放产物。所以这里直接拿 monitor 的宽高，
        // 任何"客户端下发更小尺寸"的请求一律拒绝并记 FAIL（缩放不再是一条合法通路）。
        int outWidth = monitor.Width;
        int outHeight = monitor.Height;
        if (_outputWidth > 0 || _outputHeight > 0)
        {
            Log.Error($"[编码尺寸] FAIL：收到缩放请求 {_outputWidth}×{_outputHeight}（屏实际 {monitor.Width}×{monitor.Height}）"
                      + "→ 已忽略，按屏实际像素编码（改分辨率必须是真改显示模式，不是缩放）");
            SessionDiag.Current?.FailTier($"缩放请求 {_outputWidth}×{_outputHeight}");
            _outputWidth = 0;
            _outputHeight = 0;
        }

        int fps = Math.Max(5, _maxFps);
        if (_modeRefreshHz > 0 && fps > _modeRefreshHz)
        {
            Log.Warn($"[帧率] FAIL：请求 {fps}fps 高于屏幕实际刷新率 {_modeRefreshHz}Hz → 按 {_modeRefreshHz}fps 起流"
                     + "（界面按实际值显示，不把目标帧率当已达成）");
            SessionDiag.Current?.Note($"[帧率] 请求 {fps}fps > 屏刷新 {_modeRefreshHz}Hz → 起流 {_modeRefreshHz}fps");
            fps = _modeRefreshHz;
            // 只压可达帧率 _maxFps；会话目标 _requestedFps 不受封顶污染，
            // 后续建到高刷新虚拟屏时再按 Min(请求, 屏刷新) 把可达帧率抬回。
            _maxFps = fps;
        }

        int bitrate = ComputeBitrate(monitor.Width, monitor.Height, fps);

        // 这一行是"端到端到底传了多少像素"的唯一事实源：
        // 客户端界面的「编码尺寸」、状态栏的「原生 → 编码」、网络占用行都必须与它同源。
        // 出现"界面标 3440×1440、实际传 2304×1440"时，先 grep 这一行。
        Log.Info($"[编码尺寸] 屏={monitor.Width}×{monitor.Height} → 编码={outWidth}×{outHeight}"
                 + $"（锁定={_encodeLocked}，锁定档={_encodeLockW}×{_encodeLockH}，请求={_outputWidth}×{_outputHeight}，"
                 + $"屏刷新={_modeRefreshHz}Hz，起流={fps}fps）");
        SessionDiag.Current?.Cut($"[编码尺寸] 屏={monitor.Width}×{monitor.Height} → 编码={outWidth}×{outHeight} "
                                 + $"（锁定={_encodeLocked} 屏刷新={_modeRefreshHz}Hz 起流={fps}fps）");

        // 输入通道和视频管线是两条独立的路：这里只在"换显示器"时才重建注入器。
        // 之前把它挂在视频管线里，重建视频（看门狗、切桌面、改画质）就顺手拆了键鼠。
        EnsureInput(monitor, monitorIndex, outWidth, outHeight);

        // 起管道前先确认"上一批 ffmpeg 真的死透了"：见 ReapPipelinesBeforeStart 的现场说明。
        ReapPipelinesBeforeStart("起管道");

        // 端侧缩放已经彻底下线（编码尺寸只认屏实际像素），这里只留一句证据：
        // 一旦有人又把"缩小编码"加回来，日志里会立刻出现这行 FAIL。
        if (outWidth != monitor.Width || outHeight != monitor.Height)
        {
            Log.Error($"[编码尺寸] FAIL：编码 {outWidth}×{outHeight} ≠ 屏 {monitor.Width}×{monitor.Height}");
            SessionDiag.Current?.FailTier($"编码≠屏 {outWidth}×{outHeight}");
        }

        // 息屏远控期间强制走 GDI：显示器断电后，很多机器上 DXGI Desktop Duplication
        // 直接拿 ACCESS_LOST / 不再出帧，DXGI 一停就是"画面定死 + 控制端以为断流"。
        // GDI 的 BitBlt 拿的是 DWM 里的桌面位图，屏幕黑了照样能抓到。
        //
        // 安全桌面（UAC / 登录 / 锁屏）同理：DXGI 复制的是用户会话里那块 Default 桌面，
        // 切到 Winlogon 后它既不出帧也不可能抓到 UAC 窗口，只能靠 GDI 逐帧 BitBlt。
        // 安全桌面（UAC / 登录 / 锁屏）：DXGI Desktop Duplication 会被系统直接拒绝
        // （实测 Winlogon 上 12 轮 × 4 个编码器全部 "Desktop duplication access denied"，
        // 白转十几秒，客户端在这段时间就是黑屏）。安全桌面只认 GDI BitBlt，直接切过去。
        // 只有安全桌面（UAC/锁屏）才必须走 GDI。
        // 以前「息屏远控」（真关显示器）也走这里，实测是个坑：显示器断电后 DXGI 停发，
        // 退到 GDI 的 BitBlt 同样抓不到东西——不出帧、也不回包，客户端 12 秒后判定断流，
        // 把整条连接拆了重来，用户看到的就是"一点息屏就掉线"。
        bool forceGdi = Desktop.SecureDesktop.IsSecure;
        bool secure = Desktop.SecureDesktop.IsSecure;

        // 桌面判定的依据必须能一眼看到：误判成 Winlogon 就会把整条管线切到 GDI + SYSTEM 注入，
        // 而用户其实在普通桌面上 —— 键鼠全废、帧率也塌。这里把窗口站/会话号/前台桌面一起打出来。
        if (secure)
        {
            Log.Info($"当前在安全桌面（UAC/登录），改用 ffmpeg 直接在 Winlogon 上抓屏｜{Desktop.SecureDesktop.LastDiagnosis}"
                     + $"｜已自纠误判 {Desktop.SecureDesktop.SelfCorrectCount} 次");
        }

        // ffmpeg 子进程跟着调用线程的桌面走：安全桌面期间先切到 Winlogon 再启动
        H264Encoder.PrepareDesktop = () =>
        {
            if (Desktop.SecureDesktop.IsSecure) Desktop.SecureDesktop.Ensure();
        };

        // ② 抓屏无帧不许"定格在 GDI 无限重建"。
        // 2026-12-18 现场：虚拟屏 `DXGI 复制 1800ms 内未收到首帧` → `gdigrab 1050/1800ms 内没有出帧`
        // → 每个会话都重建一遍、每个会话都失败，客户端收包恒 0。正确做法是先"重挂/重建 DXGI"
        // （清输出缓存 + 重枚举 + 重取索引），给重试上限，到点就明确放弃并降级，绝不死循环。
        const int captureRebuildLimit = 3;
        bool targetIsVirtual = IsVirtualMonitor(monitor);
        string virtualFail = "未尝试";
        if (targetIsVirtual && PlanCodec() is VideoCodec.H264 or VideoCodec.H265 && _ffmpegPath != null)
        {
            for (int attempt = 1; attempt <= captureRebuildLimit; attempt++)
            {
                TryStartWgcVirtual(monitor, fps, bitrate);
                if (_encoder != null) break;

                H264Encoder? vgrab = new H264Encoder(_ffmpegPath)
                {
                    ClockOffsetMs = _clockOffsetMs,
                    ClockAligned = _clockAligned,
                    ClockSource = () => (_clockOffsetMs, _clockAligned),
                    Hevc = PlanCodec() == VideoCodec.H265,
                    TrueColor = _trueColor,
                };

                bool vFlowing = false;
                string why;
                try
                {
                    long vBefore = Interlocked.Read(ref _framesSent);
                    long vTicks = Environment.TickCount64;
                    vgrab.StartGdi(monitor.X, monitor.Y, monitor.Width, monitor.Height, fps, bitrate, OnPacket,
                        _outputWidth, _outputHeight);

                    // 判定窗口跟像素量走：4K 以下 800ms 够，8K 的 gdigrab 首帧本来就要 1~2 秒，
                    // 用 800ms 去判会把"慢"误判成"坏"，然后再断一次链。
                    long vPixels = (long)monitor.Width * monitor.Height;
                    int vWaitMs = (int)Math.Clamp(800 + vPixels / 2_000_000 * 250, 800, 3000);
                    while (Environment.TickCount64 - vTicks < vWaitMs)
                    {
                        if (Interlocked.Read(ref _framesSent) - vBefore >= 3) { vFlowing = true; break; }
                        if (!vgrab.IsAlive) break;
                        Thread.Sleep(40);
                    }

                    why = vgrab.LastStartError is { Length: > 0 } e2 ? e2 : $"{vWaitMs}ms 内没有出帧";
                }
                catch (Exception ex)
                {
                    why = ex.Message;
                }

                if (vFlowing)
                {
                    _encoder = vgrab;
                    Log.Info($"抓屏后端：gdigrab 虚拟屏 {monitor.Width}×{monitor.Height} @({monitor.X},{monitor.Y})"
                             + $"（避开 ddagrab 行跨距错位；第 {attempt} 次尝试成功）");
                    break;
                }

                try { vgrab.Dispose(); } catch { /* 忽略 */ }
                virtualFail = why;
                Log.Error($"虚拟屏 gdigrab 第 {attempt}/{captureRebuildLimit} 次启动失败：{why}");
                SessionDiag.Current?.FailTier($"虚拟屏抓屏失败 {monitor.Width}×{monitor.Height} 第{attempt}次");

                if (attempt >= captureRebuildLimit) break;

                // 重挂/重建 DXGI：不是"再起一次同一个 ffmpeg"，而是把可能 stale 的抓屏前提清掉。
                Log.Warn($"[视频自愈] 虚拟屏连续无帧 → 重挂/重建 DXGI 第 {attempt} 次（清输出缓存 + 重新枚举 + 重取输出索引）");
                DxgiOutputs.Reset();
                try
                {
                    var again = Monitors.Enumerate();
                    int vm = again.FindIndex(m => IsVirtualMonitor(m));
                    if (vm < 0) vm = again.FindIndex(m => m.Name == monitor.Name);
                    if (vm >= 0)
                    {
                        _monitors = again;
                        _monitorIndex = vm;
                        monitor = _monitors[vm];
                        Log.Warn($"[视频自愈] 重枚举后抓 #{vm} {monitor.Name} {monitor.Width}×{monitor.Height}@{monitor.Hz}Hz"
                                 + $"（共 {again.Count} 块输出）");
                    }
                    else
                    {
                        Log.Warn($"[视频自愈] 重枚举后找不到原虚拟屏 {monitor.Name}（共 {again.Count} 块输出），按原几何重试");
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"[视频自愈] 重枚举失败（按原几何重试）：{ex.Message}");
                }

                Thread.Sleep(600);
            }
        }

        if (targetIsVirtual && _encoder == null)
        {
            // 走到这里 = 有明确的终点，不再无限重建：日志必须写明"重建几次、放弃、开始降级"。
            Log.Error($"[视频自愈] 重建 {captureRebuildLimit} 次后放弃并降级（虚拟屏 {monitor.Width}×{monitor.Height} 抓不到帧：{virtualFail}）");
            SessionDiag.Current?.FailTier($"虚拟屏抓屏 {captureRebuildLimit} 次重建后放弃");

            // 2026-12-13 硬口径：这里以前是直接抛异常，结果"抓不到 8K 虚拟屏"变成
            // "整个会话拆掉"→控制端重连→再抓一次→再拆，无限循环，画面一帧都不出。
            // 抓屏失败是可恢复的局部故障：退回物理屏、清掉这条坏档位偏好、重建管线，
            // 会话保住，控制端看到的是"按物理屏接着传"，而不是断链。
            if (!_virtualFallbackTried)
            {
                _virtualFallbackTried = true;
                DisplaySessionState.ClearPreference();
                try
                {
                    if (VirtualScreen.TryExit(out string exitDetail) && _monitors.Count > 0)
                    {
                        Log.Warn($"[回退] 已退回物理屏：{exitDetail}");
                        PowerControl.SetScreenOff(false);
                        _encodeLocked = false;
                        _encodeLockW = 0;
                        _encodeLockH = 0;
                        _modeRefreshHz = _nativeSnapshot?.NativeRefreshHz ?? 0;
                        _monitors = Monitors.Enumerate();
                        if (_monitors.Count > 0)
                        {
                            int physIdx = _monitors.FindIndex(m => m.Primary);
                            if (physIdx < 0) physIdx = 0;
                            StartPipeline(physIdx);
                            return;
                        }
                        Log.Error("[回退] 退回物理屏后枚举不到显示器");
                    }
                    else
                    {
                        Log.Error("[回退] 退回物理屏失败，本次会话改为报错退出");
                    }
                }
                catch (Exception ex3)
                {
                    Log.Error($"[回退] 退回物理屏异常：{ex3.Message}");
                }
            }

            throw new InvalidOperationException($"虚拟屏抓屏失败（重建 {captureRebuildLimit} 次后放弃）：{virtualFail}");
        }

        // 抓的是 IddCx 虚拟屏就必须避开 ddagrab（ddagrab 在虚拟屏上读出的是错位帧）——
        // 这条规则已经并到上面的"虚拟屏抓屏 + 重建上限"循环里，这里不再留第二份实现。

        if (_encoder == null && !targetIsVirtual && !forceGdi && PlanCodec() is VideoCodec.H264 or VideoCodec.H265 && _ffmpegPath != null && _options.Capture != "gdi")
        {
            // ② 同一根问题（2026-12-18 现场）：DXGI 输出探测失败一次就直接掉到 GDI，
            // 而 GDI 在虚拟屏/合成被拔掉时永远抓不到帧 → 整个会话定格在 GdiGrab 上无限重建。
            // 探测失败先重探（重置缓存 + 短间隔），给上限，仍失败才降级，并明确写日志。
            int dxgiIndex = -1;
            for (int probe = 1; probe <= 3; probe++)
            {
                dxgiIndex = DxgiOutputs.Resolve(_ffmpegPath, monitor);
                if (dxgiIndex >= 0) break;
                if (probe < 3)
                {
                    Log.Warn($"[抓屏] DXGI 输出探测失败（第 {probe}/3 次，{monitor.Name}）→ 重置缓存后重探");
                    DxgiOutputs.Reset();
                    Thread.Sleep(500);
                }
            }

            if (dxgiIndex < 0)
            {
                Log.Error($"[抓屏] DXGI 输出重探 3 次仍不可用（{monitor.Name} {monitor.Width}×{monitor.Height}）"
                          + "→ 降级 gdigrab（GDI 每帧 BitBlt；虚拟屏/合成被拔掉时通常抓不到帧，见 [视频自愈]）");
            }

            if (dxgiIndex < 0 && secure)
            {
                // 安全桌面下 Default 上的探测必然失败（缓存里只剩空表），
                // 直接按显示器序号猜一个，抓错了 2.5 秒后会被出帧检测淘汰，不会卡住。
                DxgiOutputs.Reset();
                dxgiIndex = 0;
                var m = System.Text.RegularExpressions.Regex.Match(monitor.Name ?? string.Empty, @"DISPLAY(\d+)$");
                if (m.Success && int.TryParse(m.Groups[1].Value, out int disp)) dxgiIndex = Math.Max(0, disp - 1);
                Log.Warn($"安全桌面下 DXGI 输出探测不可用，先按显示器序号 #{dxgiIndex} 尝试");
            }
            if (dxgiIndex >= 0)
            {
                // 桌面复制同一路输出上同时只允许一个抓屏者。上一次会话的 ffmpeg 刚被杀掉时，
                // 系统还没完全收回句柄，紧接着连回来就会拿到 "Desktop duplication access denied"。
                // 这种情况重试几次就好，不必直接掉到 GDI（GDI 只有 ~29fps）。
                // 切真彩会重建整条管道，实测旧抓屏者的句柄要一两秒才放开，所以耐心等到 ~5 秒。
                const int attempts = 12;
                for (int i = 0; i < attempts; i++)
                {
                    var grab = new H264Encoder(_ffmpegPath)
                    {
                        ClockOffsetMs = _clockOffsetMs,
                        ClockAligned = _clockAligned,
                        ClockSource = () => (_clockOffsetMs, _clockAligned),
                        Hevc = PlanCodec() == VideoCodec.H265,
                        TrueColor = _trueColor,
                    };
                    try
                    {
                        long beforeFrames = Interlocked.Read(ref _framesSent);
                        long beforePackets = grab.PacketsOut;
                        long beforeTicks = Environment.TickCount64;
                        grab.StartGrab(dxgiIndex, monitor.Width, monitor.Height, fps, bitrate, OnPacket,
                            _outputWidth, _outputHeight,
                            // 物理屏刷新率：ddagrab 的出帧节奏跟着屏刷新走，
                            // 比它更高的档只能是重复帧（现场 120fps 档就是这么把配对/关键帧节奏搅乱的）
                            captureCapHz: _nativeSnapshot?.NativeRefreshHz ?? 0);
                        Log.Info($"[抓屏] DXGI 第 {i + 1}/{attempts} 次起流：ffmpeg pid={grab.ProcessId} "
                                 + $"输出#{dxgiIndex} {monitor.Width}×{monitor.Height}@{fps}fps");

                        // "起得来但不出帧 / 只出很少帧"是最坑的一种失败：新的 Desktop Duplication
                        // 在屏幕模式刚变过时会反复拿 ACCESS_LOST，ffmpeg 正常启动却只吐零星几帧
                        // （实测 10fps、画面延迟固定 1 秒）。光看进程在不在完全看不出来，
                        // 所以这里要求"2.5 秒内至少 3 帧"，否则当失败重试。
                        // 2026-12-12 真机修正：桌面上没有任何变化时 DXGI 本来就只在变化时给帧，
                        // 静止桌面 2.5 秒内只出 1~2 帧是正常现象，不是故障。旧口径把这种情况
                        // 当失败重试（MENGYAN 实测连重试 3 次、起流白等 7.4 秒：03:05:25.8 起
                        // 第一次、03:05:32.3 才成功）。改为"只要出过帧且进程还活着就算起流"，
                        // 0 帧仍判定失败并重试。
                        bool flowing = false;
                        while (Environment.TickCount64 - beforeTicks < 2500)
                        {
                            long pkt = grab.PacketsOut - beforePackets;
                            long onWire = Interlocked.Read(ref _framesSent) - beforeFrames;
                            if (pkt >= 3 || onWire >= 3) { flowing = true; break; }
                            // P0-A：静止桌面上 DXGI 本来就不爱出帧，等满 2.5 秒纯属浪费切档时间。
                            // 只要已经出过帧、且撑过了 900ms（证明不是"起得来但立刻死"），就按起流处理。
                            if (Environment.TickCount64 - beforeTicks > 900 && (pkt >= 1 || onWire >= 1))
                            {
                                flowing = true;
                                break;
                            }
                            if (!grab.IsAlive) break;
                            Thread.Sleep(40);
                        }
                        if (!flowing && grab.IsAlive)
                        {
                            // 出帧判据用"本管道吐了几个包"（grab.PacketsOut），不是会话层的 _framesSent。
                            // 2026-12-18 MENGYAN 现场：管道 360ms 就打出首帧 IDR（编码完全正常），
                            // 而会话层计数是 0（那些帧没被写进连接），旧判据据此判"只出 0 帧"，
                            // 把一条好管道硬收掉、重试、最后掉到 GDI —— "每次起流白丢 2.5 秒"就是这条。
                            // 编码出包 ≠ 上网成功：上网通不通由看门狗（_lastPacketTicks）负责。
                            long pkt = grab.PacketsOut - beforePackets;
                            long onWire = Interlocked.Read(ref _framesSent) - beforeFrames;
                            if (pkt > 0 || onWire > 0)
                            {
                                flowing = true;
                                Log.Info($"DXGI 抓屏 {Environment.TickCount64 - beforeTicks}ms 出 编码包={pkt} 上线={onWire}"
                                         + $"（静止桌面，按起流处理）");
                            }
                        }

                        if (!flowing)
                        {
                            long got = Interlocked.Read(ref _framesSent) - beforeFrames;
                            long gotPkt = grab.PacketsOut - beforePackets;
                            long waited = Environment.TickCount64 - beforeTicks;
                            int deadPid = grab.ProcessId;

                            // 硬收，不走 1.5 秒优雅等待：ddagrab 抓屏时不吃 stdin EOF，
                            // 优雅等只会让"上一批抓屏者"多占 1.5 秒同一块输出，
                            // 下一条管道照样拿不到帧（现场就是这条把 2.5 秒拖成 4 秒）。
                            try { grab.DisposeImmediate(); } catch { /* 忽略 */ }

                            // 只重起抓屏、不整条重建：这类"起得来但 0 帧"绝大多数是上一批
                            // 抓屏句柄还没放手，等台账归零再试一次比重建整条管线快得多。
                            var (leftNow, leftPids) = H264Encoder.LivePipelines;
                            if (leftNow > 0)
                            {
                                Log.Warn($"[抓屏] 失败管道 pid={deadPid} 收掉后台账仍有 {leftNow} 条"
                                         + $" pids={string.Join(",", leftPids)}，先收干净再重试");
                                ReapPipelinesBeforeStart("DXGI 重试前");
                            }

                            bool lastFail = i == attempts - 1;
                            if (lastFail)
                            {
                                Log.Error($"DXGI 抓屏 {waited}ms 出 编码包={gotPkt} 上线={got}（pid={deadPid} 已收），回退 GDI");
                                break;
                            }

                            Log.Warn($"DXGI 抓屏 {waited}ms 出 编码包={gotPkt} 上线={got}（输出还没稳定），重试");
                            Thread.Sleep(300);
                            continue;
                        }

                        _encoder = grab;
                        Log.Info("抓屏后端：DXGI Desktop Duplication（GPU 内完成，不占 CPU）");
                        break;
                    }
                    catch (Exception ex)
                    {
                        int deadPid = grab.ProcessId;
                        // 同上：异常路径也不许把"半条 ffmpeg"留在同一块输出上，
                        // 否则下一次尝试必然又是 0 帧。
                        try { grab.DisposeImmediate(); } catch { /* 忽略 */ }
                        bool last = i == attempts - 1;
                        if (last)
                        {
                            Log.Error($"DXGI 抓屏不可用（pid={deadPid} 已收），回退 GDI：{ex.Message}");
                            break;
                        }

                        if (i == 0) Log.Warn($"DXGI 抓屏暂时占用（pid={deadPid} 已收），稍后重试：{ex.Message}");
                        Thread.Sleep(300);
                    }
                }
            }
            else if (_options.Capture == "dxgi")
            {
                Log.Warn("无法把所选显示器映射到 DXGI 输出，回退 GDI（多屏同分辨率时请用 --capture gdi）");
            }
        }

        // GDI 通路：CPU 抓屏 + 管道喂帧，兼容性最好，但 1440p 以上到不了高帧率
        if (_encoder == null && PlanCodec() is VideoCodec.H264 or VideoCodec.H265 && _ffmpegPath != null)
        {
            _capture = new GdiCaptureSource(monitor);
            var h264 = new H264Encoder(_ffmpegPath)
            {
                ClockOffsetMs = _clockOffsetMs,
                ClockAligned = _clockAligned,
                ClockSource = () => (_clockOffsetMs, _clockAligned),
                Hevc = PlanCodec() == VideoCodec.H265,
                TrueColor = _trueColor,
            };
            try
            {
                h264.Start(_capture.Width, _capture.Height, fps, bitrate, OnPacket);
                _encoder = h264;
            }
            catch (Exception ex)
            {
                Log.Error($"H.264 硬件编码不可用，回退到原始差分：{ex.Message}");
                h264.Dispose();
            }
        }

        if (_encoder == null)
        {
            _capture ??= new GdiCaptureSource(monitor);
            var raw = new RawDiffEncoder();
            raw.Start(_capture.Width, _capture.Height, fps, bitrate, OnPacket);
            _encoder = raw;
            if (_options.Codec != "raw")
            {
                Log.Warn("当前使用未压缩差分通路，全屏动画会占用较多带宽（建议安装 ffmpeg 启用 H.264）");
            }
        }

        // 起管道这一下最容易"起两条"：上面的 DXGI 重试循环每失败一次都可能留下一个 ffmpeg。
        // 出口处统一体检一次，异常点掉并留 [ERR] 双管道 日志。
        AuditPipelines("起管道");
    }

    /// <summary>
    /// 保证键鼠通道可用。注入器只跟"显示器 + 画面尺寸"有关，与视频管线无关：
    /// 视频重建（看门狗、切桌面、改画质）绝不该把注入线程和按压状态一起拆掉，
    /// 否则重建那一两秒的点击全部丢失、按住的键被抬起来，用户看到的就是"画面一断键鼠失灵"。
    /// </summary>
    private void EnsureInput(MonitorInfo monitor, int monitorIndex, int outWidth, int outHeight)
    {
        if (_injector == null || _inputMonitorIndex != monitorIndex)
        {
            var oldDispatcher = _dispatcher;
            var oldInjector = _injector;

            _injector = new InputInjector(monitor);
            _inputMonitorIndex = monitorIndex;

            // 上一条连接可能是崩掉/被强断的，修饰键的 key-up 永远等不到了。
            // 只在真的换注入器时清一次，不能每次重建视频都清——那等于把用户按住的键抢走。
            try { _injector.ReleaseSystemModifiers(); } catch { /* 忽略 */ }

            _dispatcher = new InputDispatcher(_injector);
            _dispatcher.ClickDiag += ReportClickDiag;

            // 注入彻底死了（UAC 走一圈后进程级状态坏掉，换线程也救不回来）：
            // 重开被控端进程是唯一确定能恢复的办法，服务会把它拉起来。
            _dispatcher.InputDead += () =>
            {
                Log.Error("输入通道失效，2 秒后重启被控端进程以恢复键鼠");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000);
                    Environment.Exit(3);
                });
            };
            _gamepad = new GamepadInjector(_injector);

            // 先把新通道接上再拆旧的，中间不留空档
            oldDispatcher?.Dispose();
            oldInjector?.Dispose();
        }

        // 控制端发的是"画面流坐标"：编码缩放时这里换算回显示器坐标，
        // 否则缩小过的画面点哪儿都偏（越往右下偏得越多）。
        _injector!.SetStreamSize(outWidth, outHeight);

        // === INPUT-HOOK BEGIN ===
        // 把被控端当前系统缩放百分比（只读实读）下发给注入器：相对鼠标增量按 DPI 折算屏幕物理位移。
        // 注意：这里只是"读来参与坐标换算"，绝不反过来去设它。
        try { _injector!.SetInputDpiPercent(DpiReading.PercentOf(monitor.Name)); } catch { /* 注入器未就绪 */ }
        // === INPUT-HOOK END ===
    }

    /// <summary>
    /// 只停抓屏/编码，保留注入器。切显示器模式前必须先做：
    /// 关掉 Desktop Duplication 会话，让系统把这块输出的复制资源收回去。
    /// </summary>
    private void StopPipelineForModeSwitch()
    {
        // 这一档旧管道的最后一帧没人在等（新管道马上起来，控制端保帧），
        // 不等体面退出，直接收进程：ddagrab 抓屏时不吃 stdin EOF，等它自己退要 1.5 秒。
        try { if (_encoder is H264Encoder e) e.DisposeImmediate(); else _encoder?.Dispose(); } catch { /* 忽略 */ }
        _encoder = null;
        try { _capture?.Dispose(); } catch { /* 忽略 */ }
        _capture = null;
        _rebuildRequested = false;
        _gdiHealAttempts = 0;
        Interlocked.Exchange(ref _lastGdiHealTicks, 0);
        ResetStatsCounters();
    }

    /// <summary>管线重建/停摆时清空统计窗口样本与在途计数，避免旧管线的均值和积压带到新管线。</summary>
    private void ResetStatsCounters()
    {
        Interlocked.Exchange(ref _pushFrameCount, 0);
        _captureSumUs = 0;
        _captureSamples = 0;
        _encodeSumUs = 0;
        _encodeSamples = 0;
        _lastCaptureUs = 0;
        _lastEncodeUs = 0;
        _lastQueuedFrames = 0;
        _lastCapturePathMeasurable = false;
        _lastEncodePathMeasurable = false;
        _lastCaptureSamples = 0;
        _lastEncodeSamples = 0;

        // 埋点缓冲跟着管线一起清：重建后旧序号的配对已经没有意义，留着会把后帧配到前帧。
        _perfS1.Clear();
        _perfS2.Clear();
        lock (_perfS2Lock) _perfS2Start.Clear();
        Interlocked.Exchange(ref _perfS2Lost, 0);
        Interlocked.Exchange(ref _perfS2NoFeed, 0);
    }

    /// <summary>
    /// P0-A 预热式帧率切换：新管道先起、拿到"它自己"的第一帧 IDR 后再停旧管道切流。
    ///
    /// 原来的做法是 StopProcessLocked → StartProcessLocked：旧 ffmpeg 停掉到新 ffmpeg 吐出 IDR
    /// 之间有一个几百毫秒到一秒多的"没有任何帧"的窗口，控制端在这段里只能对着上一帧不动或被清空，
    /// 用户看到的就是"切一下帧率像断了一次链"。
    ///
    /// 上一轮半成品有两个会让它白干的问题，这里一并修掉：
    ///   1) 判定用的是全局 _lastIdrTicks——旧管道自己在出 IDR（GOP≈1 秒），随便一帧就被当成
    ///      "新管道出 IDR 了"，于是新管道还没吐任何东西就被切上来，正好又变成黑屏。现在只认新管道
    ///      自己的回调（Sink 里闭包记账），与旧管道彻底隔离。
    ///   2) 两路管道并存期间新旧包交替进通路，控制端的解码器会在 A 流的参考帧上解 B 流的 P 帧，
    ///      花屏/冻结到下一个 IDR。现在新管道切流前**只缓存不发送**（流的首包就是 IDR，缓存起点
    ///      天然可解码），切流时先静音旧管道（H264Encoder.Mute），再把缓存按序一次补发，之后转直通。
    /// </summary>
    /// <param name="newFps">目标帧率</param>
    /// <param name="newBitrate">目标码率</param>
    /// <param name="detail">结果说明（写日志用）</param>
    private bool ApplyQualityWarm(int newFps, int newBitrate, out string detail)
    {
        detail = string.Empty;
        var old = _encoder as H264Encoder;
        if (old == null || !old.IsGrabMode || _ffmpegPath == null || _monitorOff)
        {
            detail = "不是抓屏管道/关屏中，走整条重建";
            return false;
        }

        // 参数没变就别重建。控制端"50→50fps"这种重复下发以前会白起一条新管道、再收掉一条旧管道，
        // 这是双管道/花屏最常见的触发点。码率差 200kbps 以内按"没变"算（与 TryUpdateQuality 同口径）。
        var oldParams = old.Params;
        if (newFps == oldParams.Fps && Math.Abs(newBitrate - oldParams.BitrateKbps) < 200)
        {
            detail = $"参数未变（{newFps}fps/{newBitrate}kbps 与当前一致），跳过重建";
            return true;
        }

        var sw = Stopwatch.StartNew();

        // 首帧 IDR 的等待预算：像素越多，gdigrab 第一帧越慢（4K 实测 200~700ms）
        var p = old.Params;
        long px = (long)p.Width * p.Height;
        int waitMs = (int)Math.Clamp(700 + px / 12_000, 700, 2000);

        // 新管道的"首包起缓存"：流的首包一定 IDR，所以缓存起点就是可解码起点。
        // 上限按包数而不是字节数——切流发生在 IDR 之后 10~30ms，正常只缓存 1~3 包；
        // 24 包只是防止极端情况下把内存吃满，真溢出就丢掉多出的尾部（最多多花屏一帧）。
        const int pendingCap = 24;
        var pending = new List<(byte[] Data, bool Key)>(pendingCap);
        bool overflow = false;

        // 0=缓存（切流前） 1=直通（已切流） 2=丢弃（预热失败/已收尾，此时旧管道是唯一的合法来源）
        int mode = 0;
        long firstIdrTicks = 0;

        void Sink(EncodedPacket packet)
        {
            lock (pending)
            {
                if (mode == 2) return;

                if (mode == 1)
                {
                    WriteVideoPacket(packet.Span, packet.Keyframe);
                    return;
                }

                if (packet.Keyframe) Interlocked.Exchange(ref firstIdrTicks, Environment.TickCount64);

                if (pending.Count >= pendingCap)
                {
                    overflow = true;
                    return;
                }

                var copy = new byte[packet.Length];
                packet.Span.CopyTo(copy);
                pending.Add((copy, packet.Keyframe));
            }
        }

        // 整个预热切档独占 _pipelineGate。
        // 现场（2026-12-12 21:43:30~41）就是这么坏掉的：预热在飞的时候，控制端连催关键帧触发了
        // H264Encoder.RequestKeyframe 的"重启编码管道"（同一条旧管道内部 Stop+Start），
        // 于是旧管道多出一个 ffmpeg、预热又多出一个，收尾时谁都没把对方收干净 →
        // 两条流同时往同一个会话里塞（控制端收包≈目标×2、参考帧交错成块花屏）。
        // 现在预热、重建、重启都串在同一把锁上，同一时刻只可能有一条管道在动。
        lock (_pipelineGate)
        {
            _switchInFlight = true;
            H264Encoder? fresh = null;
            try
            {
                // 先死后生（2026-12-12 v6 定案）：任何时刻被控端 ffmpeg 必须恒等于 1。
                // 上一版是"新管道先起、拿到 IDR 再收旧管道"，那必然有 0.25~0.7s 两条管道并存——
                // 现场 100ms 采样在每一档切档都抓到了 ffmpeg=2（就是用户说的"比之前任何一次都差"）。
                // 现在这条路径上：静音旧管道 → DisposeImmediate（内含 WaitForExit 等到进程真消失）
                // → 断言台账 0 条 → 再起新管道。切换期画面停在最后一帧（控制端保帧），
                // 但不会再有任何一刻两条编码器同时在跑。
                old.Mute();
                try { old.DisposeImmediate(); } catch { /* 忽略 */ }
                AuditPipelines("切档先收旧管道");

                fresh = StartGrabEncoderLike(old, newFps, newBitrate, Sink, out string how);
                if (fresh == null)
                {
                    // 旧管道已经收了，新管道又起不来：必须立刻按旧参数把画面拉回来，
                    // 否则控制端会一直停在最后一帧，比"切档失败"更糟。
                    var restore = StartGrabEncoderLike(old, oldParams.Fps, oldParams.BitrateKbps, Sink, out string how2);
                    if (restore != null)
                    {
                        lock (pending) { mode = 1; pending.Clear(); }
                        _encoder = restore;
                        // 顶住恢复的是旧档管道：节拍/后续重建必须跟着旧档走，不能把 _maxFps 留在新请求档，
                        // 否则喂帧节拍按新档、编码器却是旧档管道，口径脱节（D1 修复）。
                        _maxFps = FpsPlan.ResolveWarmRollback(newFps, oldParams.Fps, recoveredOnOldParams: true, warmSucceeded: true);
                        _encoderStartedTicks = Environment.TickCount64;
                        AuditPipelines("切档失败已按旧参数恢复");
                        detail = $"新管道起不来（{how}），已按旧参数 {oldParams.Fps}fps 恢复（{how2}）";
                        return true;
                    }

                    detail = $"预热起管道失败（{how}），旧管道已硬收且按旧参数恢复也失败（{how2}）";
                    AuditPipelines("预热起管道失败");
                    return false;
                }

                bool sawIdr = false;
                while (sw.ElapsedMilliseconds < waitMs)
                {
                    if (Interlocked.Read(ref firstIdrTicks) != 0) { sawIdr = true; break; }
                    if (!fresh.IsAlive) break;
                    Thread.Sleep(10);
                }

                if (!sawIdr)
                {
                    // 新管道没拿到首帧 IDR：旧管道已经收了，不能把控制端晾在最后一帧上，
                    // 立刻按旧参数起一条能出帧的管道顶上，再如实记下"这一档没切成"。
                    lock (pending) { mode = 2; pending.Clear(); }
                    try { fresh.DisposeImmediate(); } catch { /* 忽略 */ }
                    AuditPipelines("预热失败收新管道");
                    var back = StartGrabEncoderLike(old, oldParams.Fps, oldParams.BitrateKbps, Sink, out string howBack);
                    if (back != null)
                    {
                        lock (pending) { mode = 1; pending.Clear(); }
                        _encoder = back;
                        // 同上面 restore 分支：旧参数管道顶住，_maxFps 一并回旧档（D1 修复）。
                        _maxFps = FpsPlan.ResolveWarmRollback(newFps, oldParams.Fps, recoveredOnOldParams: true, warmSucceeded: true);
                        _encoderStartedTicks = Environment.TickCount64;
                        AuditPipelines("预热失败已按旧参数恢复");
                        detail = $"预热 {sw.ElapsedMilliseconds}ms 未拿到首帧 IDR（{how}），已退回旧参数 {oldParams.Fps}fps（{howBack}）";
                        return true;
                    }

                    detail = $"预热 {sw.ElapsedMilliseconds}ms 未拿到首帧 IDR（{how}），且按旧参数恢复也失败（{howBack}）";
                    AuditPipelines("预热失败且无法恢复");
                    return false;
                }

                // 切流：旧管道在上面已经硬收并等死透，这里只剩「把缓存补发 + 切指针 + 断言只剩 1 条」。
                long flipTicks;
                lock (pending)
                {
                    foreach (var (data, key) in pending) WriteVideoPacket(data, key);
                    pending.Clear();
                    mode = 1;
                    flipTicks = Environment.TickCount64;
                }

                _encoder = fresh;
                _encoderStartedTicks = flipTicks;
                _maxFps = newFps;

                var (cnt, pids) = H264Encoder.LivePipelines;
                bool single = AuditPipelines("预热切流");
                detail = $"预热成功 {how} @ {newFps}fps {newBitrate}kbps，切流用时 {sw.ElapsedMilliseconds}ms"
                         + $"（旧管道已硬收，ffmpeg={cnt} 条{(single ? "，断言=1" : "，多的已点掉")}"
                         + $"{(cnt > 0 ? $" pids={string.Join(",", pids)}" : string.Empty)}）"
                         + (overflow ? "（缓存曾溢出，尾部有丢包）" : string.Empty);
                return true;
            }
            catch (Exception ex)
            {
                lock (pending) { mode = 2; pending.Clear(); }
                try { fresh?.DisposeImmediate(); } catch { /* 忽略 */ }
                detail = $"预热异常：{ex.Message}";
                AuditPipelines("预热异常");
                return false;
            }
            finally
            {
                // 失败路径上从这里起新管道的包一律丢弃：此时旧管道才是控制端正在解的那条，
                // 让失败的新管道继续往通路里塞包，等于把两路流混在一起。
                lock (pending)
                {
                    if (mode == 0) mode = 2;
                    pending.Clear();
                }

                _switchInFlight = false;
            }
        }
    }

    /// <summary>
    /// 管道体检：本进程里 ffmpeg 必须恒等于 1 条。
    /// 数不对就打 <c>[ERR] 双管道</c>（带完整 pid 集合留档），再把台账里"不是当前管道"的那些精确点掉。
    /// 只点自家台账（H264Encoder.LivePipes）里的进程，绝不按进程名乱杀——用户机器上自己的 ffmpeg 不能误伤。
    /// </summary>
    private bool AuditPipelines(string reason)
    {
        var current = _encoder as H264Encoder;
        int curPid = current?.ProcessId ?? 0;
        var (count, pids) = H264Encoder.LivePipelines;

        if (count <= 1) return true;

        Log.Error($"[ERR] 双管道（{reason}）：ffmpeg {count} 条 pids={string.Join(",", pids)}，"
                  + $"当前管道 pid={curPid}，多余的点掉");
        int[] killed = H264Encoder.KillAllExcept(current);
        var (after, afterPids) = H264Encoder.LivePipelines;
        Log.Warn($"[ERR] 双管道已收（{reason}）：kill pids={string.Join(",", killed)}，"
                 + $"剩 {after} 条{(after > 0 ? $" pids={string.Join(",", afterPids)}" : string.Empty)}");
        return after <= 1;
    }

    /// <summary>按"和模板同一种抓屏方式"起一条新管道（预热切换专用），包一律交给 <paramref name="sink"/>。</summary>
    private H264Encoder? StartGrabEncoderLike(H264Encoder template, int fps, int bitrate,
        Action<EncodedPacket> sink, out string how)
    {
        how = "unknown";
        if (_ffmpegPath == null) return null;
        var monitor = _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)];
        var fresh = new H264Encoder(_ffmpegPath)
        {
            ClockOffsetMs = _clockOffsetMs,
            ClockAligned = _clockAligned,
            ClockSource = () => (_clockOffsetMs, _clockAligned),
            Hevc = PlanCodec() == VideoCodec.H265,
            TrueColor = _trueColor,
        };

        try
        {
            if (template.IsGdi)
            {
                var (gx, gy) = template.GdiOrigin;
                fresh.StartGdi(gx, gy, monitor.Width, monitor.Height, fps, bitrate, sink, _outputWidth, _outputHeight);
                how = $"gdigrab {monitor.Width}×{monitor.Height}";
            }
            else
            {
                fresh.StartGrab(template.GrabOutputIndex, monitor.Width, monitor.Height, fps, bitrate, sink,
                    _outputWidth, _outputHeight,
                    captureCapHz: _nativeSnapshot?.NativeRefreshHz ?? 0);
                how = $"ddagrab #{template.GrabOutputIndex}";
            }

            return fresh;
        }
        catch (Exception ex)
        {
            Log.Warn($"[切档] 预热起管道失败：{ex.Message}");
            try { fresh.Dispose(); } catch { /* 忽略 */ }
            return null;
        }
    }

    /// <summary>管线重建的互斥：切档线程、捕获线程、视频看门狗都可能要求重建，串起来别互相拆。</summary>
    private readonly object _pipelineGate = new();

    private void RebuildPipeline(int monitorIndex, int flowWaitMs = 1500)
    {
        lock (_pipelineGate)
        {
            RebuildPipelineLocked(monitorIndex, flowWaitMs);
        }
    }

    private void RebuildPipelineLocked(int monitorIndex, int flowWaitMs = 1500)
    {
        // 拆旧管道一律"硬收 + 等死透"（DisposeImmediate 内部: 关 stdin → WaitForExit(150) →
        // Kill(整棵树) → WaitForExit(2500)）。优雅等待那 1.5 秒里旧 ffmpeg 还活着，
        // 一旦这段时间又起了一条新管道，就是"两条流同时进一个会话"的花屏现场。
        try
        {
            if (_encoder is H264Encoder oldPipe) oldPipe.DisposeImmediate();
            else _encoder?.Dispose();
        }
        catch { /* 忽略 */ }

        _encoder = null;
        _capture?.Dispose();
        _capture = null;
        AuditPipelines("重建前拆旧管道");
        _framesAtRebuild = Interlocked.Read(ref _framesSent);

        // 注入器/调度线程不在这里拆：视频重建和键鼠是两件事，
        // 拆掉注入线程会让重建窗口内的点击丢失、按住的键被抬起。

        // 每次重建都重新给"从 GDI 爬回 DXGI"的机会：上一次是坏在分辨率刚变、
        // DXGI 还没腾出来的窗口期，不代表这次也没戏。
        _gdiHealAttempts = 0;
        Interlocked.Exchange(ref _lastGdiHealTicks, 0);
        ResetStatsCounters();

        StartPipeline(monitorIndex);
        // 重建成功就等于管线可用：_pipelineReady 原来只在初始化那一次置位，一旦初始化异常过
        // （2026-12-21 现场：息屏卡死恢复后 _pipelineReady 仍是 false，视频明明在出帧），
        // MonitorOn / DisplayMode 这类依赖管线的动作会被永久挡在"管线初始化中"，
        // 连点亮屏幕都做不到，只能物理去按键盘。这里补上恢复点。
        _pipelineReady = true;
        Interlocked.Exchange(ref _encoderStartedTicks, Environment.TickCount64);
        AuditPipelines("重建后起新管道");
        SendHelloAck(HelloStatus.Ok, string.Empty);

        // 重建后编码器可能换了（真彩开关会换像素格式），重新汇报一次真值
        if (_trueColor && _encoder is H264Encoder rebuilt && !rebuilt.EffectiveTrueColor)
        {
            _trueColor = false;
            Log.Warn("真彩 4:4:4 重建后仍未生效，已回到 4:2:0");
            SendControlAck(ControlAction.RestartVideo, false,
                rebuilt.ChromaNote ?? "这台被控端的显卡不支持 4:4:4 硬件编码，已自动回到 4:2:0（硬开会掉到 30fps、延迟越来越长）");
            SessionDiag.Current?.Cut($"[色度] 重建后 4:4:4 仍未生效 → 已回 4:2:0：{rebuilt.ChromaNote ?? "硬件不支持"}");
        }
        else if (_encoder is H264Encoder rebuiltEncoder)
        {
            SendControlAck(ControlAction.RestartVideo, true, EncoderSummary(rebuiltEncoder),
                rebuiltEncoder.EffectiveFps > 0 ? rebuiltEncoder.EffectiveFps : _maxFps);
        }
        Log.Ok($"已切换显示器：{_monitors[_monitorIndex]}");

        // 虚拟屏增强档：拓扑在 VirtualScreen.TryEnter 里已经用 CCD 一次提交完
        // （虚拟屏 active + 物理屏 inactive，原子操作，没有"零活动输出"的空窗）。
        // 但"拓扑切过去了"不等于"画面出来了"：必须真的看到出帧，才撤掉 25 秒兜底；
        // 否则兜底到点会把物理屏点亮，用户至少不会对着一块永远黑的屏。
        if (VirtualScreen.Active)
        {
            // O2：首段出帧判定已达 3 帧就不再等第二个 1.5s；否则再走一次兜底。
            // P0-A：判定必须落到"**这条**新管道"上——切档时旧管道还在出帧，
            // 用会话级 _framesSent 差值会被旧帧直接骗过去（上一版就是这样在新管道还没吐包时
            // 就宣布"已确认"）。所以优先问新编码器自己要包数。
            var freshEncoder = _encoder as H264Encoder;
            bool flowing = freshEncoder != null
                ? freshEncoder.WaitPackets(freshEncoder.PacketsOut + 3, flowWaitMs)
                : WaitFrames(flowWaitMs, 3);
            if (flowing)
            {
                VirtualScreen.Confirm();
                Log.Info($"虚拟屏模式已确认：{VirtualScreen.VirtualDeviceName}，物理输出已在拓扑里置为 inactive");
            }
            else
            {
                Log.Warn("虚拟屏管线 2.5 秒没出帧，保留 25 秒兜底：到点自动点亮物理屏并重建抓屏");
            }
        }
    }

    /// <summary>
    /// O1 条件等待：轮询枚举到尺寸就绪的输出（宽高 &gt; 0），上限 timeoutMs，就绪即返回。
    /// </summary>
    private void WaitForMonitorsReady(int timeoutMs)
    {
        var sw = Environment.TickCount64;
        while (Environment.TickCount64 - sw < timeoutMs)
        {
            try
            {
                var latest = Monitors.Enumerate();
                if (latest.Count > 0 && latest.Any(m => m.Width > 0 && m.Height > 0)) return;
            }
            catch
            {
                // 枚举偶发异常：继续等下一轮
            }
            Thread.Sleep(50);
        }
    }

    /// <summary>等编码器真的吐出至少 need 个包，最多等 timeoutMs。</summary>
    private bool WaitFrames(int timeoutMs, int need)

    {
        long before = Interlocked.Read(ref _framesSent);
        long start = Environment.TickCount64;
        while (Environment.TickCount64 - start < timeoutMs)
        {
            if (Interlocked.Read(ref _framesSent) - before >= need) return true;
            Thread.Sleep(50);
        }

        return Interlocked.Read(ref _framesSent) - before >= need;
    }

    /// <summary>虚拟屏兜底到点：物理屏已经自己点亮，这里把管线搬回物理屏并如实告诉控制端。</summary>
    private void OnVirtualSafetyExpired()
    {
        if (!_running) return;

        try
        {
            PowerControl.SetScreenOff(false);
            _monitorOff = false;
            VirtualScreen.TryExit(out string safetyExit);
            ApplyPhysicalDisplayState();
            if (safetyExit.Length > 0) Log.Info($"虚拟屏兜底退出：{safetyExit}");

            DxgiOutputs.Reset();
            _rebuildRequested = true;
            SendControlAck(ControlAction.MonitorOff, false,
                "虚拟屏没出画面，已自动点亮物理屏并把画面接回来");
            Log.Warn("虚拟屏兜底已生效：物理屏重新点亮，管线重建到物理屏");
        }
        catch (Exception ex)
        {
            Log.Error($"虚拟屏兜底恢复失败：{ex.Message}");
        }
    }

    private int ComputeBitrate(int width, int height, int fps)
    {
        if (_options.BitrateKbps > 0) return _options.BitrateKbps;

        // 码率策略见 BitratePlan（纯函数 + 单测）：60fps 以内按 0.08 bpp 全额，
        // 超过 60 的帧率按 15%/倍 折算，不再随 fps 线性翻倍（120fps 47.5Mbps → 27.4Mbps）。
        int clamped = BitratePlan.Compute(width, height, fps);

        // 一行证据：码率怎么算出来的，现场复核不用再猜。
        if (fps != _lastBitrateLoggedFps || width != _lastBitrateLoggedW || height != _lastBitrateLoggedH)
        {
            _lastBitrateLoggedFps = fps;
            _lastBitrateLoggedW = width;
            _lastBitrateLoggedH = height;
            Log.Info($"[码率] {width}×{height}@{fps}fps → 目标 {clamped}kbps，编码器上限 {clamped * 11 / 10}kbps(1.1×)"
                     + $"（0.080 bpp × 计费等效 {BitratePlan.EffectiveFps(fps):F0}fps；"
                     + (fps > 60 ? "60fps 以上每倍只加 15%，未按 fps 线性翻倍" : "60fps 以内全额")
                     + $"，夹取 {BitratePlan.MinKbps}~{BitratePlan.MaxKbps}）");
        }
        return clamped;
    }

    private int _lastBitrateLoggedFps = -1;
    private int _lastBitrateLoggedW = -1;
    private int _lastBitrateLoggedH = -1;

    /// <summary>S2 配对起点：记下这一帧进 stdin 的时刻。环形上限 256 帧，超了丢最旧（不扩队列）。</summary>
    private void PerfMarkEncodeStart()
    {
        lock (_perfS2Lock)
        {
            _perfS2Start.Enqueue(Stopwatch.GetTimestamp());
            while (_perfS2Start.Count > 256) _perfS2Start.Dequeue();
        }
    }

    /// <summary>
    /// S2 配对终点：出一个访问单元（AU）就取最旧一条入队时刻，差值即"入 stdin → 出 AU"。
    /// 注意这不是单帧编码耗时——流水线下多帧并行，出包间隔会被摊平；管道深度看"在途"。
    /// </summary>
    private void PerfMarkPacketOut()
    {
        long start;
        lock (_perfS2Lock)
        {
            if (_perfS2Start.Count == 0)
            {
                // DXGI/ddagrab 是 ffmpeg 自己在显存里抓屏+编码，.NET 侧从来不 PushFrame ⇒ 这条 FIFO 必然空。
                // 以前这里无条件记"配对失败"，于是 30fps 就稳定 30 次/秒全量失败（2026-12-16 现场），
                // 既把 e2e 永远钉成 N/A，也让"真的配对丢了"这种故障被淹没在噪声里。
                // 现在分开记：近 1 秒内确实喂过帧却配不上 = 真失败；没喂过 = 自抓自编，不算失败。
                if (Environment.TickCount64 - Interlocked.Read(ref _lastPushTicks) < 1000)
                    Interlocked.Increment(ref _perfS2Lost);
                else
                    Interlocked.Increment(ref _perfS2NoFeed);
                return;
            }
            start = _perfS2Start.Dequeue();
        }
        _perfS2.Add(PerfTrace.Us(Stopwatch.GetTimestamp() - start));
    }

    private void OnPacket(EncodedPacket packet) => WriteVideoPacket(packet.Span, packet.Keyframe);

    /// <summary>
    /// 真正把一包视频写进通路。单独拆出来是为了让"预热切换的补发"能直接复用同一套记账，
    /// 不用为了补发去伪造 EncodedPacket（那个类的缓冲区是 ArrayPool 借来的，伪造成本高且容易还错池）。
    /// </summary>
    private void WriteVideoPacket(ReadOnlySpan<byte> payload, bool keyframe)
    {
        var conn = _conn;
        if (conn == null || !_running) return;

        // 视频帧走可丢流通道（有界队列 + 独立排空线程）：出口拥塞时队列满 / 写超时丢帧计数，
        // 不再同步阻塞编码回调，也就不会把编码器子进程的 stdout/stderr 管道顶堵。
        if (conn.TryWriteStream(MessageType.Video, payload, keyframe))
        {
            // 真的在出帧 == 管线可用。_pipelineReady 只用来给"依赖拓扑/抓屏的控制动作"做降级判定，
            // 它一旦因为某次初始化异常没置位，就会永久挡住点亮屏幕这类救急动作（2026-12-21 现场）。
            if (!_pipelineReady) _pipelineReady = true;
            if (PerfTrace.Enabled) PerfMarkPacketOut();
            long sentNow = Interlocked.Increment(ref _framesSent);
            if (VirtualScreen.Active && !VirtualScreen.Confirmed && sentNow - _framesAtRebuild >= 3)
            {
                VirtualScreen.Confirm();
                Log.Info($"虚拟屏已由持续出帧确认（重建后 {sentNow - _framesAtRebuild} 帧），撤掉 25 秒兜底");
            }
            Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);
            if (keyframe) Interlocked.Exchange(ref _lastIdrTicks, Environment.TickCount64);
            WarnIfInputBlocked(conn);
        }
    }

    private long _clickDiagCount;

    /// <summary>
    /// 把"左键按下之后被控端的现场"原样告诉控制端。用户反复说"点了没反应"，
    /// 但控制端只知道自己发了什么，不知道被控端收没收到、系统认没认——这份快照就是缺的那一半证据。
    /// 前 8 次每次都报，之后每 20 次报一次。
    /// </summary>
    private void ReportClickDiag(string diag)
    {
        long n = Interlocked.Increment(ref _clickDiagCount);
        if (n > 8 && n % 20 != 0) return;

        Log.Info($"[点击诊断] {diag}");
        _conn?.TryWrite(MessageType.ControlAck, new ControlAckMessage
        {
            Ok = true,
            Action = ControlAction.ClickDiag,
            Detail = "[点击诊断] " + diag,
        }.Serialize());
    }

    /// <summary>
    /// 注入被系统挡下来时主动告诉控制端一句：任务管理器、UAC 提示这类提权窗口，
    /// 低权限进程的 SendInput 会被 UIPI 静默吞掉。用户看到的是"点不动"，只说一句总比让人猜好。
    /// </summary>
    private void WarnIfInputBlocked(FramedConnection conn)
    {
        long blocked = _dispatcher?.Blocked ?? 0;
        if (blocked == 0 || blocked <= Interlocked.Read(ref _inputBlockedReported)) return;

        // 一分钟最多提醒一次，避免刷屏
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _inputBlockedWarnTicks) < 60_000) return;

        Interlocked.Exchange(ref _inputBlockedReported, blocked);
        Interlocked.Exchange(ref _inputBlockedWarnTicks, now);
        string hint = InputInjector.IsElevated
            ? $"有 {blocked} 个输入事件被系统拒绝（目标窗口可能开启了更高完整性级别）"
            : $"有 {blocked} 个输入事件被系统吞掉：被控端不是管理员，点不动任务管理器/UAC 这类提权窗口";
        Log.Warn(hint);
        conn.TryWrite(MessageType.ControlAck, new ControlAckMessage { Ok = false, Detail = hint }.Serialize());
    }

    /// <summary>
    /// 编码看门狗：H.265（以及真彩 4:4:4）在这台机器的显卡上不一定真能出流。
    /// 一旦编码器起了却 4 秒一包都吐不出来，就地钉回 H.264 重建，绝不让控制端对着黑屏干等。
    /// </summary>
    private void CodecWatchdog()
    {
        while (_running)
        {
            Thread.Sleep(1000);
            if (!_running || _codecOverride != null) continue;
            // 有意切档（改分辨率/帧率/重建）飞行态不插手，避免看门狗回退 H.264 与正在进行的切档互拆管道；
            // 对齐 VideoWatchdogLoop 的 _switchInFlight 跳过口径。4 秒超时兜底与空闲重建保留不变。
            if (_switchInFlight) continue;

            var encoder = _encoder;
            if (encoder == null || encoder.Codec != VideoCodec.H265) continue;

            long started = Interlocked.Read(ref _encoderStartedTicks);
            if (started == 0 || Environment.TickCount64 - started < 4000) continue;

            long lastPacket = Interlocked.Read(ref _lastPacketTicks);
            if (lastPacket >= started) continue;

            Log.Error("H.265 编码器 4 秒没有产出任何视频包，回退 H.264 并重建管道");
            _codecOverride = VideoCodec.H264;
            Interlocked.Exchange(ref _switchRequest, _monitorIndex);
        }
    }

    // ─────────────────────────── 视频看门狗（P0-C） ───────────────────────────

    /// <summary>
    /// "有连接、点击有效、但画面不显示"的自愈看门狗。
    ///
    /// 现场症状就是这个典型的"假活"：输入通道（键鼠）还在工作，视频通道已经不出帧，
    /// 用户的感受是"点了有反应，就是看不见画面"。以前没有任何一方主动发现这件事：
    /// 控制端看到的是"画面静止"（和真正静止的桌面分不开），被控端则认为"会话还在"。
    ///
    /// 判定与动作：
    ///   会话在线 + 出过帧 + 连续 &gt; 2s 没有新的视频包 → 立刻重建采集/编码管道，日志打 [视频自愈]（含耗时与原因）；
    ///   重建期间最后一帧不撤（控制端本地保帧），连续 3 次自愈都失败才断会话，并明确告诉控制端"画面中断，正在重连"。
    /// 有意切档（改分辨率/改帧率/重建）期间 _switchInFlight 为真，看门狗不插手，避免和切档互相拆管道。
    /// </summary>
    private void VideoWatchdogLoop()
    {
        const int idleThresholdMs = 2000;
        const int maxConsecutiveFailures = 3;
        int failures = 0;
        long lastFailTicks = 0;

        while (_running)
        {
            Thread.Sleep(400);
            if (!_running) break;

            try
            {
                // 每 2 秒一次的管道体检：ffmpeg 恒等于 1 条。异常留档 + 精确点掉多余的，
                // 这是"双管道"问题的最后一道保险（切档/重启路径上已经各自断言过一次）。
                long auditNow = Environment.TickCount64;
                if (auditNow - _lastPipeAuditTicks >= 2000)
                {
                    _lastPipeAuditTicks = auditNow;
                    if (!_switchInFlight)
                    {
                        AuditPipelines("看门狗2s");
                        if (_encoder is H264Encoder cur && cur.ProcessId != 0 && !cur.IsAlive)
                        {
                            Log.Warn($"[管道体检] 当前管道 pid={cur.ProcessId} 已不存活（进程已退出），交给重建");
                        }
                    }
                }

                if (_switchInFlight || _monitorOff) continue;
                if (_encoder == null) continue;

                // 发送侧判死（连续超时达阈值或硬 IO 错误）：走既有自愈重建 → 仍不恢复则断会话让控制端重连，
                // 不在通道内静默等死。判死状态由 FramedConnection 状态机给出，这里只负责上报与拆建。
                if (_conn is { IsStreamBroken: true })
                {
                    int brokenSec = _conn.StreamBrokenSeconds;
                    long tBroken = Environment.TickCount64;
                    Log.Warn($"[视频自愈] 触发：发送通道判死（已持续 {brokenSec}s），按既有路径重建采集/编码管道");
                    bool recoveredBroken;
                    long costBroken;
                    _switchInFlight = true;
                    try
                    {
                        RebuildPipeline(_monitorIndex);
                        recoveredBroken = WaitFrames(2500, 3) && !_conn.IsStreamBroken;
                        costBroken = Environment.TickCount64 - tBroken;
                    }
                    finally
                    {
                        _switchInFlight = false;
                    }

                    if (recoveredBroken)
                    {
                        failures = 0;
                        Log.Ok($"[视频自愈] 完成：重建用时 {costBroken}ms，发送通道恢复出帧");
                        Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);
                        continue;
                    }

                    failures++;
                    lastFailTicks = Environment.TickCount64;
                    Log.Error($"[视频自愈] 失败 {failures}/{maxConsecutiveFailures}：重建后发送通道仍判死（{costBroken}ms）");
                    if (failures >= maxConsecutiveFailures)
                    {
                        Log.Error("[视频自愈] 连续失败，判定发送通道不可恢复，断开会话让控制端重连");
                        try { SendControlAck(ControlAction.RestartVideo, false, "画面中断，正在重连"); } catch { }
                        RequestStop();
                        break;
                    }
                    Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);
                    continue;
                }

                // 控制端连催关键帧仍无 IDR：由看门狗在管道门外做**一次**受控重建。
                // 以前这一步在收包线程里就地 StopProcessLocked→StartProcessLocked，
                // 句柄失效时异常直接把会话打死；现在重建失败也只是一次失败的重建，会话继续。
                if (_encoder is H264Encoder enc && enc.KeyframeStarvedTicks != 0)
                {
                    enc.ClearKeyframeStarved();
                    long t1 = Environment.TickCount64;
                    Log.Warn($"[视频自愈] 触发：控制端连催关键帧仍无 IDR（编码管道 pid={enc.ProcessId}），开始受控重建");
                    bool okIdr;
                    _switchInFlight = true;
                    try
                    {
                        try
                        {
                            RebuildPipeline(_monitorIndex);
                            okIdr = WaitFrames(1500, 2);
                        }
                        catch (Exception ex)
                        {
                            okIdr = false;
                            Log.Error($"[视频自愈] FAIL：饿 IDR 受控重建失败：{ex.Message}");
                        }
                    }
                    finally
                    {
                        _switchInFlight = false;
                    }

                    Log.Ok($"[视频自愈] 饿 IDR 受控重建完成：结果={(okIdr ? "成功" : "失败")} 用时={Environment.TickCount64 - t1}ms");
                    if (!okIdr)
                    {
                        failures++;
                        lastFailTicks = Environment.TickCount64;
                    }

                    continue;
                }

                // 应急 GOP 回退（P0-1）：安静期内没再被催 IDR、且真 IDR 一直正常 → 门外做一次
                // 受控重建，把 -g 从 200ms/IDR 退回常规 1s/IDR。判定在编码器内，这里只取请求标记。
                if (_encoder is H264Encoder encRoll)
                {
                    encRoll.CheckGopRollback();
                    if (encRoll.GopRollbackTicks != 0)
                    {
                        encRoll.ClearGopRollback();
                        long t1 = Environment.TickCount64;
                        Log.Warn($"[视频自愈] 触发：应急 GOP 回退常规 GOP（编码管道 pid={encRoll.ProcessId}），开始受控重建");
                        bool okRollback;
                        _switchInFlight = true;
                        try
                        {
                            try
                            {
                                RebuildPipeline(_monitorIndex);
                                okRollback = WaitFrames(1500, 2);
                            }
                            catch (Exception ex)
                            {
                                okRollback = false;
                                Log.Error($"[视频自愈] FAIL：应急 GOP 回退重建失败：{ex.Message}");
                            }
                        }
                        finally
                        {
                            _switchInFlight = false;
                        }

                        Log.Ok($"[视频自愈] 应急 GOP 回退重建完成：结果={(okRollback ? "成功" : "失败")} 用时={Environment.TickCount64 - t1}ms");
                        continue;
                    }
                }

                long last = Interlocked.Read(ref _lastPacketTicks);
                if (last == 0) continue;   // 还没出过第一帧：交给握手/起流的正常等待

                long idle = Environment.TickCount64 - last;
                if (idle < idleThresholdMs)
                {
                    // P0-C 修正：只有"失败之后又稳定出帧满 2 秒"才算真恢复、才清零。
                    // 旧写法只要有一帧进来就清零，连杀时重建链路偶尔挤出一帧就把计数抹掉，
                    // 「连续 3 次失败才断会话」这条兜底在真机几乎永远到不了（实测最高只到 2/3，
                    // 而控制端已经静止 150~212 秒，用户看到的就是假活）。
                    if (failures != 0 && (lastFailTicks == 0 || Environment.TickCount64 - lastFailTicks >= 2000))
                    {
                        failures = 0;
                        lastFailTicks = 0;
                    }

                    continue;
                }

                long t0 = Environment.TickCount64;
                Log.Warn($"[视频自愈] 触发：{idle}ms 无新帧（会话仍在线、编码器进程 "
                         + $"{(_encoder is H264Encoder { IsAlive: var alive } && alive ? "在" : "已退出")}, 原因=视频通道不出帧），开始重建采集/编码管道");

                bool recovered;
                long cost;
                _switchInFlight = true;
                try
                {
                    RebuildPipeline(_monitorIndex);
                    recovered = WaitFrames(2500, 3);
                    cost = Environment.TickCount64 - t0;
                }
                finally
                {
                    _switchInFlight = false;
                }

                if (recovered)
                {
                    failures = 0;
                    Log.Ok($"[视频自愈] 完成：重建用时 {cost}ms，管道已恢复出帧（画面继续，保帧未清）");
                    Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);
                    continue;
                }

                failures++;
                lastFailTicks = Environment.TickCount64;
                Log.Error($"[视频自愈] 失败 {failures}/{maxConsecutiveFailures}：重建后 {cost}ms 内仍无新帧");

                if (failures >= maxConsecutiveFailures)
                {
                    // 3 次都不成：不再静默黑屏，明确告诉控制端这次是真的断了，让它重连
                    Log.Error($"[视频自愈] 连续 {failures} 次失败，判定视频通道不可恢复，断开会话让控制端重连");
                    try
                    {
                        SendControlAck(ControlAction.RestartVideo, false, "画面中断，正在重连");
                    }
                    catch { /* 忽略 */ }
                    RequestStop();
                    break;
                }

                Interlocked.Exchange(ref _lastPacketTicks, Environment.TickCount64);
            }
            catch (Exception ex)
            {
                Log.Warn($"[视频自愈] 看门狗异常：{ex.Message}");
            }
        }
    }

    // ─────────────────────────────── 捕获循环 ───────────────────────────────

    private void CaptureLoop()
    {
        ulong lastHash = 0;
        long lastStatsMs = Environment.TickCount64;
        long lastFrames = 0;
        long lastBytes = 0;

        while (_running)
        {
            int requested = Interlocked.Exchange(ref _switchRequest, -1);
            if (requested >= 0)
            {
                if (_monitorOff)
                {
                    // 关屏期间绝不重建抓屏：实测关屏时新起的 DXGI 会话永远等不到第一帧（进程卡死）。
                    // 已经建立的会话才是唯一能活下来的那个，点亮后由控制端重新触发即可。
                    Log.Warn("关屏状态下收到抓屏切换请求，已忽略（关屏期间重建会话必卡死）");
                }
                else
                {
                    try
                    {
                        RebuildPipeline(requested);
                        lastHash = 0;
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"切换显示器失败：{ex.Message}");
                    }
                }
            }

            // 自适应画质：控制端按链路状况下发的帧率/码率，这里即时生效
            int qualityFps = Interlocked.Exchange(ref _qualityFpsRequest, -1);
            if (qualityFps > 0)
            {
                int newFps = Math.Clamp(qualityFps, 5, 240);
                // 控制端 Quality 下发的目标帧率同步到会话请求值；可达值仍由下面通道/屏刷新封顶。
                _requestedFps = newFps;
                // 控制端原始请求值：后面会被"屏刷新/抓屏通道上限"压下来，
                // 日志里必须把"请求多少、实际多少"分开写，别把 90 请求写成 60→60 成功。
                int reqFps = newFps;
                string reqCapNote = string.Empty;
                int requestedBitrate = Interlocked.Exchange(ref _qualityBitrateRequest, 0);
                var monitorNow = _monitors[_monitorIndex];
                int newBitrate = requestedBitrate > 0
                    ? requestedBitrate
                    : ComputeBitrate(monitorNow.Width, monitorNow.Height, newFps);

                int oldFps = _maxFps;

                // ── 帧率要"真切"，不是把数字改掉就完事 ──────────────────────────
                // 抓屏只能抓到"屏幕真实刷新的次数"：屏是 60Hz，请求 120fps 也只能拿到 60 张。
                // 而且两条抓屏通道都有自己的上限：DXGI/ddagrab 跟屏刷新走；
                // gdigrab（虚拟屏、安全桌面走的那条）输入被钉死在 ≤60Hz（给 90/120 直接 EINVAL）。
                // 所以"把虚拟屏切成 120Hz 再抓"根本拿不到 120 张真帧——那只是抓 60 张、
                // 再用 fps 滤镜补成 120 帧，白烧码率还顺手把物理屏断信号（用户：切 120 就黑屏、
                // 越切越卡）。现在只做真正有收益的升级（把低刷新屏抬到 60 以内），
                // 超出真实能力的一律按能到的最高档起流，并在回执里把真实值告诉控制端。
                // 对 30/50/60/90/120/144/165/240 一视同仁，不写死某一档。
                bool fpsNeedsRebuild = false;
                bool wasVirtualActive = VirtualScreen.Active;
                bool virtualTarget = IsVirtualMonitor(monitorNow);
                bool gdiPath = !IsWgcActive && (virtualTarget || Desktop.SecureDesktop.IsSecure);
                int captureCeiling = _modeRefreshHz > 0 ? _modeRefreshHz : 60;
                if (gdiPath) captureCeiling = Math.Min(captureCeiling, 60);

                // 2026-12-21 现场（用户原话「虚拟屏无法改变…帧率」，E:\Agent\agent.log 16:33:21 起
                // 连续四条 `请求 120fps 未达成，实际 60fps（本机抓屏通道上限 60Hz）`）：
                // 老条件写死了 newFps <= 60，进了虚拟屏就再也抬不动这块屏的刷新率 —— 虚拟屏停在 60Hz，
                // 抓屏通道只出 60 张，用户点 120 必然被打回 60，看起来就是"帧率改了不生效"。
                // 虚拟屏是本软件自己造的屏，刷新率由我们说了算（模式表每一档都有 60/90/120/144/165/240），
                // 所以只要"抓的这块屏已经是/正是虚拟屏"，就按请求帧率把刷新率抬上去，不再卡 60。
                bool canRaiseHz = wasVirtualActive || virtualTarget;
                if (newFps > _modeRefreshHz && _modeRefreshHz > 0 && (newFps <= 60 || canRaiseHz))
                {
                    string hzDetail = string.Empty;
                    bool hzOk = wasVirtualActive
                        ? VirtualScreen.ApplyActiveMode(monitorNow.Width, monitorNow.Height, newFps, out hzDetail)
                        : (VirtualScreen.HasVirtual()
                           && VirtualScreen.TryEnter(monitorNow.Width, monitorNow.Height, newFps, out hzDetail));

                    if (hzOk && VirtualScreen.LastModeHz > 0)
                    {
                        _modeRefreshHz = VirtualScreen.LastModeHz;
                        // 刷新率抬上去以后能不能真出这么多帧，取决于抓屏通道：
                        // WGC/DXGI 跟屏刷新走（虚拟屏 120Hz 就能出 120 帧），gdigrab 被 ffmpeg 钉死在 60。
                        gdiPath = !IsWgcActive && (virtualTarget || Desktop.SecureDesktop.IsSecure);
                        captureCeiling = _modeRefreshHz > 0 ? _modeRefreshHz : 60;
                        if (gdiPath) captureCeiling = Math.Min(captureCeiling, 60);
                        Log.Ok($"[帧率] 屏刷新不足 {newFps}fps → 屏已切到 "
                               + $"{VirtualScreen.LastModeWidth}×{VirtualScreen.LastModeHeight}@{VirtualScreen.LastModeHz}Hz"
                               + (VirtualScreen.LastModeDegraded ? $"（{VirtualScreen.LastModeNote}）" : string.Empty)
                               + $"｜{hzDetail}");

                        // 从物理屏搬进虚拟屏：抓的那块屏换了，必须整条管线按新显示器重建，
                        // 不能拿旧显示器上的编码器硬改参数（那会喂错尺寸，画面直接花）。
                        if (!wasVirtualActive)
                        {
                            PowerControl.SetScreenOff(true);
                            _monitors = Monitors.Enumerate();
                            int vi = _monitors.FindIndex(IsVirtualMonitor);
                            if (vi >= 0)
                            {
                                _monitorIndex = vi;
                                monitorNow = _monitors[vi];
                            }
                            _encodeLocked = true;
                            _encodeLockW = VirtualScreen.LastModeWidth;
                            _encodeLockH = VirtualScreen.LastModeHeight;
                            fpsNeedsRebuild = true;
                        }
                        else if (gdiPath)
                        {
                            // 已经在虚拟屏里、但抓的是 gdigrab（被 60Hz 卡住）：原地重建管线，
                            // 让它重新走 WGC/DXGI 抓屏。虚拟屏本身不摘、拓扑不动，只是换抓屏后端。
                            _encodeLocked = true;
                            _encodeLockW = VirtualScreen.LastModeWidth;
                            _encodeLockH = VirtualScreen.LastModeHeight;
                            fpsNeedsRebuild = true;
                            Log.Info("[帧率] 当前抓屏是 gdigrab（60Hz 上限），原地重建管线改走 WGC/DXGI，虚拟屏保持不动");
                        }
                    }
                    else
                    {
                        Log.Warn($"[帧率] 想要 {newFps}fps，但屏刷新切不过去（当前 {_modeRefreshHz}Hz）：{hzDetail}"
                                 + " → 按能到的刷新率起流，不虚标");
                    }
                }
                else if (newFps > 60 && (gdiPath || captureCeiling < newFps))
                {
                    Log.Warn($"[帧率] 请求 {newFps}fps：抓屏真实上限 {(gdiPath ? "60Hz（gdigrab 通道）" : $"{captureCeiling}Hz（屏刷新）")}"
                             + "，超过的部分只能是重复帧 → 不切虚拟屏、不补帧，按真实上限起流");
                }

                // 帧率最终不能超过"屏真实刷新率"和"抓屏吞吐预算"，两个上限取小。
                int attainable = newFps;
                if (captureCeiling > 0 && attainable > captureCeiling) attainable = captureCeiling;
                if (attainable != newFps)
                {
                    string why = gdiPath
                        ? $"本机抓屏通道上限 60Hz"
                        : $"本机屏刷新 {_modeRefreshHz}Hz";
                    Log.Warn($"[帧率] 请求 {newFps}fps → 本机实际能到 {attainable}fps（{why}）");
                    reqCapNote = $"请求 {reqFps}fps 未达成，实际 {attainable}fps（{why}）";
                    SendControlAck(ControlAction.RestartVideo, true,
                        $"请求 {newFps}fps，{why} → 已按 {attainable}fps 起流", attainable);
                    newFps = attainable;
                }

                if (newFps != _maxFps)
                {
                    _maxFps = newFps;
                    Log.Info(reqCapNote.Length > 0
                        ? $"控制端请求帧率 {reqFps}fps → 生效 {newFps}fps（{reqCapNote}）"
                        : $"控制端请求帧率 {newFps}fps");
                }

                if (fpsNeedsRebuild)
                {
                    // 抓的那块屏刚换过：交给下面的 RebuildPipeline 整条重建。
                    _rebuildRequested = true;
                    Log.Info($"[帧率] 屏已换成虚拟屏 {monitorNow.Width}×{monitorNow.Height}，按新显示器整条重建管线");
                }
                else if (_encoder is H264Encoder h264 && h264.IsGrabMode)
                {
                    // P0-A：预热式切档。新管道先起、拿到 IDR 再停旧的，中间没有"没有帧"的窗口。
                    var swSwitch = Stopwatch.StartNew();
                    bool warm = ApplyQualityWarm(newFps, newBitrate, out string warmDetail);
                    // 请求被上限压过时，成功行也必须带上"请求 X 未达成，实际 Y"，
                    // 不能出现"请求 90fps，日志写 帧率 60→60 完成"这种自相矛盾的记录。
                    string capSuffix = reqCapNote.Length > 0 ? "；" + reqCapNote : string.Empty;
                    // 请求值被上限压过时，箭头后面直接标出控制端到底要的是多少：
                    // 只写"帧率 60→60fps 切换完成"会让人以为 90 的请求已经生效。
                    string reqTag = reqCapNote.Length > 0 ? $"（请求 {reqFps}fps）" : string.Empty;
                    if (warm)
                    {
                        // 旧参数顶住恢复时：管道是旧档、_maxFps 已回滚旧档，日志如实写明"没切成"，
                        // 不冒充预热成功；沿用既有 [切档] 行格式与 Ok 级别，不打乱 run-bench 正则。
                        bool heldOnOldParams = warmDetail.Contains("旧参数");
                        string heldNote = heldOnOldParams ? "；请求未切成，旧档顶住" : string.Empty;
                        Log.Ok($"[切档] 帧率 {oldFps}→{newFps}fps{reqTag} 预热式切换完成：{warmDetail}{heldNote}{capSuffix}"
                               + $"（请求到切流 {swSwitch.ElapsedMilliseconds}ms，切换期无黑屏）");
                    }
                    else
                    {
                        Log.Warn($"[切档] 帧率 {oldFps}→{newFps}fps{reqTag} 预热未成：{warmDetail}{capSuffix}，退回顺序切换");
                        _switchInFlight = true;
                        try { h264.TryUpdateQuality(newFps, newBitrate); }
                        finally { _switchInFlight = false; }
                        Log.Info($"[切档] 帧率 {newFps}fps 顺序切换已提交（生效编码器 {h264.EffectiveFps}fps，"
                                 + $"控制端请求 {reqFps}fps，总耗时 {swSwitch.ElapsedMilliseconds}ms）{capSuffix}");
                    }
                }
                else if (_encoder is H264Encoder h264Plain)
                {
                    h264Plain.TryUpdateQuality(newFps, newBitrate);
                }
                else
                {
                    _rebuildRequested = true;
                }

                lastHash = 0;
            }

            // 输出尺寸（虚拟分辨率）变更：需要重建编码器
            if (_rebuildRequested)
            {
                _rebuildRequested = false;
                if (_monitorOff)
                {
                    // 同上：关屏期间任何重建都会把唯一活着的会话换成一个永远起不来的会话。
                    // 请求丢弃即可，点亮后控制端会重新下发。
                    Log.Warn("关屏状态下需要重建管线，已推迟到点亮显示器之后");
                }
                else
                {
                    try
                    {
                        RebuildPipeline(_monitorIndex);
                        lastHash = 0;
                        Log.Ok("视频管线已按新参数重建");
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"重建管线失败：{ex.Message}");
                    }
                }
            }

            // 分辨率跟随：被控端换分辨率 / 插拔显示器时自动重建，不需要人工重连
            long nowTicks = Environment.TickCount64;

            // 桌面切换（弹 UAC / 锁屏 / 输密码 / 回到桌面）：DXGI 只认 Default 桌面，
            // 安全桌面必须换 GDI 逐帧 BitBlt，所以整体重建一次管线。
            long desktopVersion = Desktop.SecureDesktop.Version;
            if (desktopVersion != _desktopVersion)
            {
                _desktopVersion = desktopVersion;
                Log.Info($"桌面变化（当前「{Desktop.SecureDesktop.CurrentName}」），重建视频管线");
                _rebuildRequested = true;
                continue;
            }

            // P0-A：切档（进超级屏 / 换分辨率 / 帧率预热）在飞的时候，这一段的几何检查必须让路。
            // 现场证据（2026-12-12 19:49:54）：进超级屏的过程中，物理屏已被改成 2560×1440（还没摘出拓扑），
            // 这里抢先看到"分辨率变了"，就按瞬时快照（\\.\DISPLAY1 2560×1440）重建了一轮管道——
            // 结果先白起了一个 DXGI 抓屏，1.5 秒后才发现该抓的是虚拟屏、再重建 gdigrab；
            // 客户端那段黑屏 3.45s 里有一半就是这么白等的。切档入口自己会枚举+重建，这里不掺和。
            if (!_switchInFlight && nowTicks - _lastGeometryCheck >= 2000)
            {
                _lastGeometryCheck = nowTicks;
                try
                {
                    if (VirtualScreen.Active && TryRepairVirtualMode(out int vrep))
                    { _monitorIndex = vrep; _outputWidth = 0; _outputHeight = 0; _rebuildRequested = true; continue; }
                    var latest = Monitors.Enumerate();
                    bool changed = latest.Count != _monitors.Count;
                    if (!changed && _monitorIndex < latest.Count && _monitorIndex < _monitors.Count)
                    {
                        var a = latest[_monitorIndex];
                        var b = _monitors[_monitorIndex];
                        changed = a.Width != b.Width || a.Height != b.Height || a.X != b.X || a.Y != b.Y;
                        if (changed)
                        {
                            _monitors[_monitorIndex] = a;
                            // 注入器的显示器原点/尺寸也一起换：否则改完分辨率鼠标点哪偏哪
                            try { _injector?.SetMonitor(a); } catch { /* 忽略 */ }
                            Log.Info($"显示器分辨率变化：{b.Width}×{b.Height} → {a.Width}×{a.Height}");
                        }
                    }

                    if (changed)
                    {
                        _monitors = latest;
                        _outputWidth = 0;
                        _outputHeight = 0;
                        _rebuildRequested = true;
                        continue;
                    }
                }
                catch
                {
                    // 枚举失败不影响主流程
                }
            }

            var capture = _capture;
            var encoder = _encoder;
            if (encoder == null)
            {
                Thread.Sleep(20);
                continue;
            }

            if (capture == null)
            {
                // DXGI 模式：抓屏与编码都在 ffmpeg 里完成，这里只做切屏和统计
                Thread.Sleep(50);
            }
            else
            {
                long startTicks = Stopwatch.GetTimestamp();

                // D9：采集耗时只在 .NET 侧抓屏（GDI）可测；Stopwatch 计墙钟，按 1s 窗口取均值。
                long capTicks = Stopwatch.GetTimestamp();
                ReadOnlySpan<byte> frame = capture.Capture();
                long capElapsed = Stopwatch.GetTimestamp() - capTicks;
                _captureSumUs += (long)(capElapsed * 1_000_000.0 / Stopwatch.Frequency);
                _captureSamples++;
                if (PerfTrace.Enabled) _perfS1.Add(PerfTrace.Us(capElapsed));

                // e2e 帧戳：采集完成时刻落对齐轴 ms（未对齐写 0）；同机差值由编码器用本机 QPC 折算。
                // DXGI/gdigrab 路径 _capture==null 走不到这里，帧戳写 0 并在聚合里标 N/A。
                long capDoneQpc = Stopwatch.GetTimestamp();
                uint captureMs = _clockAligned ? unchecked((uint)(Environment.TickCount64 + _clockOffsetMs)) : 0u;
                encoder.CaptureStamp(captureMs, capDoneQpc);

                bool inProc = IsWgcActive;
                ulong hash = inProc ? 0 : SampleHash(frame);
                bool changed = inProc || hash != lastHash;
                bool active = Environment.TickCount64 - Interlocked.Read(ref _lastInputTicks) < 1500;

                // 进程内抓屏（WGC / DXGI Desktop Duplication）按请求帧率恒定送帧：
                // 桌面静止或源程序渲染慢时用上一帧补齐节拍，否则 120 档会被"静止降到 4fps"
                // 与"只在桌面更新时出帧"压到 40–55fps，控制端看到的帧率数字随场景乱跳。
                bool push;
                if (inProc || changed || active)
                {
                    push = true;
                }
                else
                {
                    // 画面静止且无操作：降到 4fps 保活，省 CPU 和带宽
                    push = Environment.TickCount64 - Interlocked.Read(ref _lastPushTicks) >= 250;
                }

                if (push)
                {
                    try
                    {
                        // D9：编码口径 = PushFrame 墙钟耗时（喂帧到 stdin / 同步差分编码），窗口取均值。
                        long encTicks = Stopwatch.GetTimestamp();
                        if (PerfTrace.Enabled) PerfMarkEncodeStart();
                        encoder.PushFrame(capture.Bits, capture.Stride, capture.Width, capture.Height);
                        long encElapsed = Stopwatch.GetTimestamp() - encTicks;
                        _encodeSumUs += (long)(encElapsed * 1_000_000.0 / Stopwatch.Frequency);
                        _encodeSamples++;
                        Interlocked.Increment(ref _pushFrameCount);
                        Interlocked.Exchange(ref _lastPushTicks, Environment.TickCount64);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                }

                lastHash = hash;

                int fps = Math.Max(5, _maxFps);
                PaceFrame(startTicks, fps);
            }

            long now = Environment.TickCount64;
            if (now - _hbTicks >= 3000)
            {
                long sent = Interlocked.Read(ref _framesSent);
                string mode = _capture == null ? "DXGI" : (_capture is GdiCaptureSource ? "GDI" : "其它");
                string capInfo = !_lastCapturePathMeasurable ? "进程内不可测"
                    : _lastCaptureSamples > 0 ? $"{_lastCaptureUs} μs" : "无样本";
                string encInfo = !_lastEncodePathMeasurable ? "进程内不可测"
                    : _lastEncodeSamples > 0 ? $"{_lastEncodeUs} μs" : "无样本";
                // ffmpeg 进度上报的编码器真实出帧率与累计帧数：配合"3秒出帧/在途"一眼区分
                // "编码慢"还是"发不出去"；累计帧停滞而 fps 有值，是编码器假活/只出帧头不出数据的证据。
                string encFpsInfo;
                if (_encoder is H264Encoder encHb && encHb.EncoderFps > 0)
                {
                    encFpsInfo = $" 编码出帧={encHb.EncoderFps:0.#}fps 累计帧={encHb.EncoderFrames}";
                }
                else
                {
                    encFpsInfo = " 编码出帧=无样本 累计帧=无样本";
                }
                // 发送侧丢帧分类计数：队列满（挤掉最旧非关键帧）/ 写超时（排空线程写出失败）分开报，
                // 一眼区分"出口拥塞丢流"还是"编码不出帧"。窗口计数在此处取走清零。
                long dropFull = _conn?.TakeDroppedQueueFull() ?? 0;
                long dropTimeout = _conn?.TakeDroppedWriteTimeout() ?? 0;
                long dropKeyframe = _conn?.TakeDroppedKeyframeTimeout() ?? 0;
                long dropRejected = _conn?.TakeDroppedRejected() ?? 0;
                bool streamBroken = _conn?.IsStreamBroken ?? false;
                int brokenSeconds = _conn?.StreamBrokenSeconds ?? 0;
                string dropInfo = (dropFull > 0 || dropTimeout > 0 || dropKeyframe > 0 || dropRejected > 0)
                    ? $" 发送队列满 丢帧 {dropFull} 写超时 丢帧 {dropTimeout}"
                      + (dropKeyframe > 0 ? $" 关键帧超时 丢帧 {dropKeyframe}" : string.Empty)
                      + (dropRejected > 0 ? $" 通道拒绝 丢帧 {dropRejected}" : string.Empty)
                    : string.Empty;
                if (streamBroken)
                {
                    Log.Warn($"[心跳] 视频通道异常 已持续 {brokenSeconds}s（发送侧判死，走既有重建 / 重连路径）");
                }
                string dupInfo = _capture is DxgiDupScreenCapture dupCap ? $" DXGI抓取={dupCap.Frames}" : string.Empty;
                Log.Info($"[心跳] 抓屏={mode} 3秒出帧={sent - _hbFrames} 采集={capInfo} 编码={encInfo}{encFpsInfo}{dupInfo} 在途={_lastQueuedFrames}{dropInfo} 输入桌面={Desktop.SecureDesktop.CurrentName} 线程桌面={Desktop.SecureDesktop.ThreadName()}");
                _hbTicks = now;
                _hbFrames = sent;
            }

            if (now - lastStatsMs >= 1000)
            {
                // GDI 兜底只有 ~29fps：切真彩、换显示器时 DXGI 那一路可能暂时还被上一个抓屏者占着，
                // 一旦腾出来就立刻重建回 DXGI，别让用户一直停在 30fps。
                // 这里不能设"最多试 3 次就放弃"：改分辨率后 DXGI 常常要十几秒才腾出来，
                // 3 次用完就永久停在 GDI，用户看到的就是"改完分辨率一半帧率，只有重启被控端才好"。
                // 安全桌面/息屏期间绝对不能"爬回 DXGI"：DXGI 在这两种状态下根本抓不到东西。
                // DxgiOutputs 有进程级缓存，UAC 期间它照样说"可用"，
                // 于是重建→又被 forceGdi 打回 GDI→计数清零→下一秒再重建，
                // 编码器每秒重启一次，控制端看到的就是一直黑屏。
                bool canHeal = !Desktop.SecureDesktop.IsSecure;
                if (canHeal && _capture is GdiCaptureSource && _gdiHealAttempts < 40
                    && now - Interlocked.Read(ref _lastGdiHealTicks) > 6000)
                {
                    Interlocked.Exchange(ref _lastGdiHealTicks, now);
                    int healIndex = _monitorIndex >= 0 && _monitorIndex < _monitors.Count
                        ? DxgiOutputs.Resolve(_ffmpegPath!, _monitors[_monitorIndex])
                        : -1;
                    if (healIndex >= 0)
                    {
                        _gdiHealAttempts++;
                        Log.Warn($"当前是 GDI 抓屏（约 29fps），DXGI 已可用，尝试重建第 {_gdiHealAttempts} 次");
                        Interlocked.Exchange(ref _switchRequest, _monitorIndex);
                    }
                }

                // ③ 会话侧消费"需重建抓屏"标志：急救/启动自愈在另一个进程里动过拓扑，
                // 本会话脚下的抓屏后端已经不可信。这里主动清 DXGI 缓存并请求重建一次
                // （标志被消费后自动删除，不会反复重建；安全桌面期间不重建，避免和 UAC 抢）。
                if (canHeal && DisplaySelfHeal.CaptureRebuildPending())
                {
                    if (DisplaySelfHeal.ConsumeCaptureRebuild(out string rebuildWhy))
                    {
                        DxgiOutputs.Reset();
                        Log.Warn($"[自愈] 会话内收到「需重建抓屏」标志（{rebuildWhy}）→ 清 DXGI 输出缓存并请求重建抓屏");
                        Interlocked.Exchange(ref _gdiHealAttempts, 0);
                        Interlocked.Exchange(ref _switchRequest, _monitorIndex);
                    }
                }

                // 活跃会话心跳：急救入口（另一个进程）靠 state\active-sessions.json 的新鲜度判断
                // "有没有人在用虚拟屏"。这里每秒过一次，节流到 15s 落盘一次。
                DisplaySessionState.Heartbeat();

                long frames = Interlocked.Read(ref _framesSent);
                long bytes = _conn?.BytesSent ?? 0;
                double seconds = Math.Max(0.001, (now - lastStatsMs) / 1000.0);
                int fpsThisTick = (int)((frames - lastFrames) / seconds);

                // D9 口径：
                // 采集/编码只在 .NET 侧喂帧路径（GDI 抓屏 + stdin/差分编码器）可测；
                // DXGI/gdigrab 抓屏与编码都在 ffmpeg 进程内完成，.NET 取不到真值。
                // 线上格式是 U32、负哨兵会被序列化夹成 0，所以不可测路径线上值同样为 0，
                // 但由心跳日志标注"进程内不可测"，绝不拿 0 冒充实测均值。
                bool pathMeasurable = _capture != null;
                int captureUs = _captureSamples > 0 ? (int)(_captureSumUs / _captureSamples) : 0;
                int encodeUs = _encodeSamples > 0 ? (int)(_encodeSumUs / _encodeSamples) : 0;
                long queued = Math.Max(0, Interlocked.Read(ref _pushFrameCount) - frames);

                var stats = new StatsMessage
                {
                    Fps = fpsThisTick,
                    BitrateKbps = (int)((bytes - lastBytes) * 8 / 1000.0 / seconds),
                    CaptureUs = captureUs,
                    EncodeUs = encodeUs,
                    QueuedFrames = (int)Math.Min(ushort.MaxValue, queued),
                };

                if (PerfTrace.Enabled)
                {
                    // 分段行独立一条，不改动上面心跳与画面统计的既有字段，避免 run-bench 的正则被打乱。
                    // S1 只在 .NET 侧抓屏（GDI）路径有样本；DXGI/gdigrab 的采集与编码都在 ffmpeg 进程内，只能 N/A。
                    var s1 = _perfS1.TakeWindow();
                    var s2 = _perfS2.TakeWindow();
                    int lost = (int)Interlocked.Exchange(ref _perfS2Lost, 0);
                    int noFeed = (int)Interlocked.Exchange(ref _perfS2NoFeed, 0);
                    string modeText = _capture == null ? "DXGI" : (_capture is GdiCaptureSource ? "GDI" : "其它");
                    Log.Info($"[分段] 端=被控端 窗口={seconds:F1}s 抓屏={modeText} " +
                             $"S1采集={s1.Text}us 样本={s1.Count} S2编码={s2.Text}us 样本={s2.Count} " +
                             $"配对失败={lost} 自抓自编={noFeed} 在途={queued}");
                }

                _conn?.TryWrite(MessageType.Stats, stats.Serialize());

                // 记录本窗口口径供心跳标注；窗口样本清空，不沿用旧假均值。
                _lastCaptureUs = captureUs;
                _lastEncodeUs = encodeUs;
                _lastQueuedFrames = (int)Math.Min(ushort.MaxValue, queued);
                _lastCapturePathMeasurable = pathMeasurable;
                _lastEncodePathMeasurable = pathMeasurable;
                _lastCaptureSamples = _captureSamples;
                _lastEncodeSamples = _encodeSamples;
                _captureSumUs = 0;
                _captureSamples = 0;
                _encodeSumUs = 0;
                _encodeSamples = 0;

                lastFrames = frames;
                lastBytes = bytes;
                lastStatsMs = now;
            }
        }
    }


    private void CaptureLoopGuarded()
    {
        // 抓屏线程绝不能死：它一抛异常，.NET 会直接结束整个进程，
        // 控制端看到的就是"连不上、点了没反应"，而用户只能跑到那台电脑前手动重启。
        while (_running)
        {
            try
            {
                CaptureLoop();
                return;
            }
            catch (Exception ex)
            {
                Log.Error($"抓屏线程异常，3 秒后重建：{ex.GetType().Name} {ex.Message}");
                try { _encoder?.Dispose(); } catch { }
                try { _capture?.Dispose(); } catch { }
                _encoder = null;
                _capture = null;
                ResetStatsCounters();
                Thread.Sleep(3000);
            }
        }
    }


    // ─────────────────────────────── 接收循环 ───────────────────────────────

    private void ReceiveLoop()
    {
        var conn = _conn;
        if (conn == null) return;

        // 进循环先把链路时间戳立起来：否则 _lastLinkTicks=0 会让卡键看门狗以为"从开机起就没报文"。
        Interlocked.Exchange(ref _lastLinkTicks, Environment.TickCount64);

        var buffer = new MessageBuffer();

        while (_running)
        {
            try
            {
                if (!conn.TryRead(buffer)) break;
            }
            catch (ProtocolException ex)
            {
                Log.Warn($"读取中断：{ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                // 对端断开时底层解密可能抛（BCrypt 在 socket 关闭后会抛），别让被控端进程跟着崩。
                Log.Warn($"读取异常，按断线处理：{ex.Message}");
                break;
            }

            // P0-4：任何报文（含每秒一次的心跳）都算"链路还活着"。卡键看门狗靠它判断对端没了没有。
            Interlocked.Exchange(ref _lastLinkTicks, Environment.TickCount64);

            switch (buffer.Type)
            {
                case MessageType.InputMouse:
                    if (!_policy.AllowInput) break;
                    Interlocked.Exchange(ref _lastInputTicks, Environment.TickCount64);
                    var mouse = MouseEvent.Parse(buffer.Span);
                    TrackMouse(mouse);
                    // 不在收包线程里注入：交给注入线程合并后统一 SendInput，
                    // 否则高回报率鼠标会把这里堵成几百毫秒的队列
                    _dispatcher?.EnqueueMouse(mouse, mouse.Seq, mouse.ClientTicksMs,
                        (s, t) => EchoInput(conn, s, t));
                    KeepMonitorOff();
                    break;

                case MessageType.InputKey:
                    if (!_policy.AllowInput) break;
                    Interlocked.Exchange(ref _lastInputTicks, Environment.TickCount64);
                    var key = KeyEvent.Parse(buffer.Span);
                    TrackKey(key);
                    _dispatcher?.EnqueueKey(key, key.Seq, key.ClientTicksMs,
                        (s, t) => EchoInput(conn, s, t));
                    KeepMonitorOff();
                    break;

                case MessageType.Ping:
                    // 心跳里带着控制端此刻的毫秒时钟：稳态下拿它校准偏移，
                    // 比握手那一下准得多（握手时被控端还在起编码器，误差能有十几毫秒）。
                    if (buffer.Span.Length >= 8)
                    {
                        long clientNow = BinaryPrimitives.ReadInt64LittleEndian(buffer.Span);
                        long candidate = clientNow - Environment.TickCount64;

                        // 心跳偶尔会被读线程卡住几百毫秒才处理，那样算出来的偏移是错的，
                        // 一用就会让画面延迟虚高（实测出现过 547ms 的假峰值）。跳变太大就丢掉这次样本。
                        if (!_clockAligned || Math.Abs(candidate - _clockOffsetMs) < 200)
                        {
                            _clockOffsetMs = candidate;
                            _clockAligned = true;
                        }
                    }

                    conn.TryWrite(MessageType.Pong, buffer.Span);
                    break;

                case MessageType.RequestKeyframe:
                    // 收包线程里只做计数与留档，绝不在这条线程上重启/杀编码进程：
                    // RequestKeyframe 一旦在这里抛（句柄已被别处 Dispose），异常会冒到 ReceiveLoop
                    // 直接把会话打死（2026-12-12 22:09:07 现场：客户端只剩 5 包/s、解码 0.2fps）。
                    _encoder?.RequestKeyframe();
                    break;

                case MessageType.SelectMonitor:
                    var reader = new SpanReader(buffer.Span);
                    Interlocked.Exchange(ref _switchRequest, reader.I32());
                    break;

                case MessageType.SetQuality:
                    var quality = SetQualityMessage.Parse(buffer.Span);
                    Interlocked.Exchange(ref _qualityBitrateRequest, quality.BitrateKbps);
                    Interlocked.Exchange(ref _qualityFpsRequest, quality.Fps);

                    // 真彩 4:4:4 改的是像素格式，编码器必须重建（没法热切）
                    if (quality.TrueColor && _ffmpegPath != null
                        && !H264Encoder.HardwareSupportsTrueColor(_ffmpegPath, PlanCodec() == VideoCodec.H265))
                    {
                        // 硬件出不了 4:4:4，别硬开：软编 4:4:4 会把 1440p 打成 30fps + 2 秒延迟
                        if (_trueColor)
                        {
                            _trueColor = false;
                            _rebuildRequested = true;
                        }
                        SendControlAck(ControlAction.RestartVideo, false,
                            "这台被控端的显卡不支持 4:4:4 硬件编码，已保持 4:2:0");
                        break;
                    }

                    if (quality.TrueColor != _trueColor)
                    {
                        _trueColor = quality.TrueColor;
                        _rebuildRequested = true;
                        Log.Ok($"真彩 4:4:4：{(_trueColor ? "开（色度不抽样）" : "关（4:2:0）")}");
                    }
                    break;

                case MessageType.SetOutputSize:
                    var size = SetOutputSizeMessage.Parse(buffer.Span);
                    int w = size.Width & ~1;
                    int h = size.Height & ~1;

                    // 0×0 = "跟随真实屏"：唯一合法的尺寸指令（客户端选「跟随被控端」时发）。
                    if (w <= 0 || h <= 0)
                    {
                        if (_encodeLocked || _outputWidth != 0 || _outputHeight != 0)
                        {
                            _encodeLocked = false;
                            _outputWidth = 0;
                            _outputHeight = 0;
                            _rebuildRequested = true;
                            Log.Info("[尺寸] 编码解锁：跟随显示器真实尺寸（收到 SetOutputSize 0×0）");
                        }
                        break;
                    }

                    // 非 0×0 的尺寸一律拒绝：编码尺寸只能等于屏的实际像素（用户口径：改分辨率 = 真改显示模式）。
                    // 之前这里会把 2304×1440 / 2740×1150 这类"缩放产物"当真，导致界面标 3440×1440、实际传别的。
                    Log.Error($"[尺寸] FAIL：拒绝 SetOutputSize {w}×{h} —— 编码尺寸只认屏实际像素"
                              + $"（当前锁定={_encodeLocked} 锁定档={_encodeLockW}×{_encodeLockH}，虚拟屏={VirtualScreen.Active}）"
                              + "；要改分辨率请发 SetDisplayMode（真改显示模式）");
                    SessionDiag.Current?.FailTier($"拒绝缩放 {w}×{h}");
                    break;

                case MessageType.SetDisplayMode:
                    if (!_policy.AllowDisplayMode)
                    {
                        SendControlAck(ControlAction.DisplayMode, false,
                            _policy.DenialReason(AgentCapability.DisplayMode) ?? "被控端已禁用显示模式切换");
                        break;
                    }

                    if (!_pipelineReady)
                    {
                        SendControlAck(ControlAction.DisplayMode, false, "管线初始化中，请稍后重试");
                        break;
                    }

                    // 这条要改系统显示模式，耗时几百毫秒，不能占着收包线程：
                    // 丢到线程池里做完再回执 + 重建管线。
                    var modeReq = DisplayModeMessage.Parse(buffer.Span);
                    ThreadPool.QueueUserWorkItem(_ => ApplyDisplayMode(modeReq));
                    break;

                case MessageType.Gamepad:
                    if (!_policy.AllowInput) break;
                    Interlocked.Exchange(ref _lastInputTicks, Environment.TickCount64);
                    _gamepad?.Apply(GamepadState.Parse(buffer.Span));
                    break;

                case MessageType.FileXfer:
                    if (!_policy.AllowFileTransfer) break;
                    _fileServe?.Handle(buffer.Span);
                    break;

                case MessageType.Control:
                    HandleControl(ControlMessage.Parse(buffer.Span));
                    break;

                case MessageType.QueryDisplay:
                    ReplyDisplayInfo();
                    break;

                case MessageType.Clipboard:
                    // 入站写本机剪贴板也必须受剪贴板开关约束：以前 --no-clipboard 只停了出站线程，
                    // 对端发来的内容仍会改写本机剪贴板（能力闸门补上这个缺口）。
                    if (!_clipboardEnabled) break;
                    var text = ClipboardPayload.Parse(buffer.Span);
                    _lastClipboard = text;
                    NativeClipboard.SetText(text);
                    break;

                case MessageType.Bye:
                    Log.Info("客户端主动断开");
                    _running = false;
                    break;
            }
        }

        _running = false;
    }

    private bool _monitorOff;
    private bool _displayModeChanged;
    private long _lastMonitorOffResend;

    // ─────────────────────────── 系统控制 ───────────────────────────

    /// <summary>
    /// 改分辨率 = 改超级屏（虚拟显示器）的模式，物理显示器一个像素都不动。
    /// 0×0 表示"跟随被控端"：退出超级屏，把物理屏接回来。
    ///
    /// 2026-12-11 用户实测反馈的两条，这里都针对处理了：
    ///   1) 以前是直接 ChangeDisplaySettingsEx 改物理屏，等于把用户桌上那块屏也改了；
    ///   2) 模式重置 + 拓扑提交 + 等 2.5 秒 DXGI 回收，加起来好几秒冻结，切完帧率还抖。
    /// 现在只做一次显示提交（已在超级屏上时连拓扑都不碰），并且抓屏走 gdigrab，
    /// 不依赖 DXGI 复制会话，所以不需要那段长等待。
    /// </summary>
    private void ApplyDisplayMode(DisplayModeMessage req)
    {
        // ── 重写版（对齐用户口径 + RustDesk / CrossDesk 参考实现）─────────────────────────
        // 用户口径逐条：
        //   a) 改分辨率 = 真实改变被控端显示模式（ChangeDisplaySettingsEx 真设宽高），不是缩放、不是拉比例；
        //   b) 非原生档 → 自动建虚拟屏 + 物理屏 inactive，不需要用户手动勾「关闭屏幕」；
        //   c) 落下的档不等于请求时，不许"回滚成物理屏再重来"，要保持虚拟屏在位、物理屏关闭，
        //      在同一块虚拟屏上重试或退到同宽高比最近档，并如实回执「请求 X 实际 Y 原因」；
        //   d) 编码尺寸恒等于虚拟屏实际像素（3440×1440 就编 3440×1440），不许出现缩放产物；
        //   e) 帧率按虚拟屏实际刷新率 + 抓屏实测封顶，界面显示实际值。
        // 参考：RustDesk 的 plug_in_monitor 是"先 update_monitor_modes 把模式塞进模式表、再切"，
        //       CrossDesk 的官方口径是"最后一个控制端断开后才恢复原显示模式"。
        bool wantVirtual = req.Width > 0 && req.Height > 0;
        int w = req.Width & ~1;
        int h = req.Height & ~1;
        int fps = Math.Max(30, _maxFps > 0 ? _maxFps : _options.Fps); // 跟随会话目标帧率，别被默认值覆盖

        // 帧率驱动的虚拟屏（2026-12-18）：控制端选了面板做不到的帧率时，要求"同分辨率 + 所选帧率"建虚拟屏。
        // 必须在算 toVirtual 之前把帧率并进来：虚拟屏的刷新率就是按这个 fps 建的，建完抓屏才真能出这么多帧。
        bool forceVirtual = req.ForceVirtual != 0;
        if (forceVirtual && req.Fps > 0)
        {
            int wantFps = Math.Clamp((int)req.Fps, 5, 240);
            if (wantFps > _maxFps)
            {
                Log.Info($"[切档] 控制端要求 {wantFps}fps（高于当前 {_maxFps}fps，面板 {_modeRefreshHz}Hz）"
                         + " → 按该帧率建虚拟屏，不再压回面板刷新率");
                _requestedFps = wantFps;
                _maxFps = wantFps;
            }
            fps = Math.Max(fps, wantFps);
        }

        int natW = _nativeSnapshot?.NativeW ?? (0);
        int natH = _nativeSnapshot?.NativeH ?? (0);
        if ((natW <= 0 || natH <= 0) && _monitors.Count > 0)
        {
            var cur = _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)];
            natW = cur.Width;
            natH = cur.Height;
        }

        // 请求严格等于物理原生 = 用户显式切回原生（允许还原物理屏）；其余任何档都走虚拟屏。
        bool nativeTier = wantVirtual && natW > 0 && natH > 0 && w == natW && h == natH;
        // forceVirtual：宽高即使等于物理原生也走虚拟屏——面板刷不出来这个帧率，只有虚拟屏能。
        bool toVirtual = wantVirtual && (!nativeTier || forceVirtual);

        var sw = Stopwatch.StartNew();
        SessionDiag.Current?.Cut($"[切档] 请求={req.Width}×{req.Height} 跟随={req.Follow} "
                                  + $"虚拟屏={VirtualScreen.Active} 物理原生={natW}×{natH} "
                                  + $"控制端数={DisplaySessionState.Count} 判定={(toVirtual ? "走虚拟屏" : "回物理屏")}");

        // 模式已与请求一致：不拆管、不重建管线（防二次 Ack 重发的 DisplayMode 指令造成管线乒乓），
        // 只刷新编码锁定/偏好并如实回执。仅在虚拟屏在位且读回宽高与请求完全一致时走这条短路。
        // 短路除宽高外比对刷新率：@144 撞上已是同宽高 @120 的屏不能跳过重建；读回 Hz 缺失(<=0)则保持原短路。
        bool alreadyActive = toVirtual && VirtualScreen.Active && VirtualScreen.LastModeWidth == w && VirtualScreen.LastModeHeight == h && (VirtualScreen.LastModeHz <= 0 || VirtualScreen.LastModeHz == fps);
        bool alreadyPhysical = !toVirtual && !VirtualScreen.Active;
        if (alreadyActive || alreadyPhysical)
        {
            if (alreadyActive)
            {
                _encodeLocked = true;
                _encodeLockW = w;
                _encodeLockH = h;
                if (VirtualScreen.LastModeHz > 0) _modeRefreshHz = VirtualScreen.LastModeHz;
                // 不落盘：档位只在本次会话内有效，断开就还原，下次连上从物理原生起步。
                DisplaySessionState.ClearPreference();
                Log.Ok($"[切档] 模式已是 {w}×{h}@{VirtualScreen.LastModeHz}Hz，跳过重复拆管/重建");
                SendControlAck(ControlAction.DisplayMode, true,
                    $"已在超级屏 {w}×{h}@{VirtualScreen.LastModeHz}Hz（{VirtualScreen.VirtualDeviceName}，物理屏已关）");
            }
            else
            {
                ResetEncodeLockToPhysical();
                DisplaySessionState.ClearPreference();
                Log.Ok($"[切档] 已在物理原生 {natW}×{natH}，跳过重复还原");
                SendControlAck(ControlAction.DisplayMode, true, $"已回到物理屏原生 {natW}×{natH}");
            }
            ReplyDisplayInfo();
            return;
        }

        _switchInFlight = true;
        Monitor.Enter(_pipelineGate);
        try
        {
            var oldEncoder = _encoder as H264Encoder;
            // 帧率/Hz 对账来源：失败/回退日志都带这一组，便于两端核对"回退 60"走的是哪条路径。
            string fpsSource = $"请求fps={_maxFps} 屏刷新={_modeRefreshHz}Hz "
                               + $"切换前编码器={(oldEncoder != null ? oldEncoder.EffectiveFps + "fps" : "无管道")}";
            StopPipelineForModeSwitch();

            bool ok;
            bool exact;
            string detail = string.Empty;

            if (toVirtual)
            {
                // ① 确保虚拟屏在位：没进就 TryEnter（内部先"校验/补模式 → 套模式 → 一次拓扑提交"），
                //    已经在就只换模式（一次 ChangeDisplaySettingsEx + 读回），拓扑不动。
                if (VirtualScreen.Active)
                {
                    ok = VirtualScreen.ApplyActiveMode(w, h, fps, out detail);
                }
                else
                {
                    ok = VirtualScreen.TryEnter(w, h, fps, out detail);
                    if (ok)
                    {
                        // 超级屏起来就等于物理屏没信号：压住系统休眠/息屏，别让物理屏自己又亮
                        PowerControl.SetScreenOff(true);
                        Log.Info($"[超级屏] 已自动切换到超级屏（原因：所选档 {w}×{h} 非物理原生 {natW}×{natH}）"
                                 + "→ 物理屏保持无信号（等价于自动打开「关闭屏幕」）");
                        SendControlAck(ControlAction.MonitorOff, true,
                            $"已自动切换到超级屏（原因：所选档 {w}×{h} 非物理原生 {natW}×{natH}）");
                    }
                    else
                    {
                        Log.Error($"[切档] FAIL：进虚拟屏失败（{w}×{h}）：{detail}（{fpsSource}）");
                        SessionDiag.Current?.FailTier($"切档 {w}×{h}");
                    }
                }

                // ② 读回校验：实际虚拟模式是唯一事实源
                int aw = VirtualScreen.LastModeWidth;
                int ah = VirtualScreen.LastModeHeight;
                exact = ok && aw == w && ah == h;

                // ③ 没落下：保持虚拟屏 + 物理屏关闭，重试一次（绝不回滚物理屏）
                if (ok && !exact)
                {
                    Log.Error($"[切档] FAIL：请求 {w}×{h}，实际 {aw}×{ah} —— {VirtualScreen.LastModeNote}"
                              + "；保持虚拟屏与物理屏关闭，不还原物理屏，重试一次");
                    Thread.Sleep(300);
                    ok = VirtualScreen.Active
                        ? VirtualScreen.ApplyActiveMode(w, h, fps, out detail)
                        : VirtualScreen.TryEnter(w, h, fps, out detail);
                    aw = VirtualScreen.LastModeWidth;
                    ah = VirtualScreen.LastModeHeight;
                    exact = ok && aw == w && ah == h;
                    SessionDiag.Current?.Note($"[切档] 重试后 设模式 rc={VirtualScreen.LastSubmitRc} 读回={VirtualScreen.LastModeReadback} "
                                              + $"模式存在={(VirtualScreen.LastModeExisted ? "是" : "否")}");
                }

                // ③.5 还不是请求尺寸：吸附到支持表里最接近的一档，绝不因为"这一档没有"而整档失败。
                // 2026-12-21 现场：客户端「其他分辨率」里有按原生等比 0.75 派生的 2576×1080，
                // 虚拟屏建不出这个精确模式 → 整档判失败 → 客户端看门狗把输出模式打回「跟随被控端」
                // → 虚拟屏被摘，用户「一改分辨率就退出虚拟屏、没办法继续」。吸附后保持虚拟屏在位。
                string snapNote = string.Empty;
                if (ok && !exact && VirtualScreen.Active)
                {
                    if (VirtualScreen.TrySnapNearest(w, h, fps, out int snapW, out int snapH, out string snapDetail))
                    {
                        aw = VirtualScreen.LastModeWidth > 0 ? VirtualScreen.LastModeWidth : snapW;
                        ah = VirtualScreen.LastModeHeight > 0 ? VirtualScreen.LastModeHeight : snapH;
                        exact = true;
                        snapNote = snapDetail;
                        SessionDiag.Current?.Note("[切档] 吸附 " + snapDetail);
                    }
                    else
                    {
                        SessionDiag.Current?.Note("[切档] 吸附失败：" + snapDetail);
                    }
                }

                if (ok && aw > 0 && ah > 0)
                {
                    // ④ 编码尺寸 = 实际虚拟模式：这是"三处尺寸显示同源"的唯一来源
                    _encodeLocked = true;
                    _encodeLockW = aw;
                    _encodeLockH = ah;
                    _outputWidth = 0;
                    _outputHeight = 0;
                    if (VirtualScreen.LastModeHz > 0) _modeRefreshHz = VirtualScreen.LastModeHz;
                    // 建到高刷新虚拟屏后，可达帧率按 会话请求值 与 屏刷新 取小抬回；
                    // 物理屏封顶只压了 _maxFps，_requestedFps 未被污染，这里据此还原。
                    _maxFps = FpsPlan.AttainableAfterScreen(_requestedFps, _modeRefreshHz);

                    // ⑤ 不落盘：本次会话切到哪一档就是哪一档，断开由会话收尾还原并清空，
                    // 下次连上绝不带着这次的档位起步（用户口径：连接时被控端一切数据实时对接）。
                    DisplaySessionState.ClearPreference();

                    SessionDiag.Current?.Cut($"[切档] 请求 {w}×{h} → 模式存在={(VirtualScreen.LastModeExisted ? "是" : "否")} "
                                              + $"→ 设模式 rc={VirtualScreen.LastSubmitRc} → 读回 {VirtualScreen.LastModeReadback} "
                                              + $"→ 拓扑只留 {VirtualScreen.VirtualDeviceName}（物理屏 inactive） "
                                              + $"→ 编码 {aw}×{ah} → 结果={(exact ? "成功" : "FAIL：" + VirtualScreen.LastModeNote)}");
                    if (VirtualScreen.LastModeEnsureNote.Length > 0)
                    {
                        SessionDiag.Current?.Note($"[补档] {VirtualScreen.LastModeEnsureNote}");
                    }

                    detail = exact
                        ? $"已切到 {aw}×{ah}@{VirtualScreen.LastModeHz}Hz（虚拟屏 {VirtualScreen.VirtualDeviceName}，物理屏已关）" + (VirtualScreen.LastModeDegraded && VirtualScreen.LastModeNote.Length > 0 ? $"；{VirtualScreen.LastModeNote}" : string.Empty)
                          + (snapNote.Length > 0 ? $"；{snapNote}" : string.Empty)
                        : $"请求 {w}×{h} 未落下，实际 {aw}×{ah}（{VirtualScreen.LastModeNote}）；物理屏保持关闭";
                }
                else if (ok)
                {
                    // ok 但读不到实际模式：按失败上报，绝不假装成功
                    ok = false;
                    exact = false;
                    detail = $"设模式成功但读回失败（{VirtualScreen.LastModeReadback}），按失败上报";
                }
                else
                {
                    exact = false;
                }
            }
            else
            {
                // 跟随被控端 / 显式切回原生：这一条允许还原物理屏（用户口径里唯一允许回滚的入口）
                if (VirtualScreen.Active)
                {
                    Log.Info($"[跟随] 切回物理原生（{natW}×{natH}）→ 退出虚拟屏、物理屏接回");
                    ok = VirtualScreen.TryExit(out detail);
                    if (ok)
                    {
                        PowerControl.SetScreenOff(false);
                        SendControlAck(ControlAction.MonitorOff, false, "已自动还原物理屏（切回原生/跟随被控端）");
                        Log.Info("[超级屏] 已自动还原物理屏（切回原生/跟随被控端）");
                    }
                }
                else
                {
                    ok = natW > 0 && natH > 0
                        ? VirtualScreen.RestorePhysicalToNative(natW, natH, out detail)
                        : true;
                    if (!ok) Log.Warn($"[切档] 物理屏拉回原生失败：{detail}");
                }

                ResetEncodeLockToPhysical();
                DisplaySessionState.ClearPreference();
                exact = true;
                detail = ok ? $"已回到物理屏原生 {natW}×{natH}" : $"回原生失败：{detail}";
            }

            // 拓扑/模式都变了：以真实枚举结果为准刷新显示器表，并把 _monitorIndex 指到该采的那块屏
            if (ok) WaitForMonitorsReady(toVirtual ? 350 : 700);
            try
            {
                if (toVirtual)
                {
                    var latest = Monitors.Enumerate();
                    if (latest.Count > 0)
                    {
                        _monitors = latest;
                        int idx = _monitors.FindIndex(IsVirtualMonitor);
                        if (idx >= 0) _monitorIndex = idx;
                    }
                }
                else
                {
                    // 回物理屏：抓屏目标和注入器必须一起指回**物理**屏。
                    // 2026-12-18 现场：恢复拓扑后这里按 "m.Primary" 选，结果挑中了刚被摘出桌面的 DISPLAY62
                    // （它还留着 0,0 的主屏位记），于是编码器拿 3440×1440 去抓 2560×1600 的桌面
                    // （四个编码器连报 Capture area extends outside window area），键鼠也按虚拟屏几何换算、
                    // 落点整体偏移 —— 用户看到的就是"画面不出来 + 键鼠失灵"。
                    ApplyPhysicalDisplayState();
                }
            }
            catch
            {
                // 枚举失败交给 CaptureLoop 的几何检查兜底
            }

            DxgiOutputs.Reset();

            // 重建编码管线：编码尺寸只认显示器实际像素（StartPipeline 里有 [编码尺寸] 一行证据）
            if (ok)
            {
                _rebuildRequested = false;
                try
                {
                    RebuildPipeline(_monitorIndex);
                    if (_encoder is H264Encoder newEnc)
                    {
                        SessionDiag.Current?.Note($"[切档] 抓屏后端={newEnc.Name} gdi={newEnc.IsGdi} "
                                                  + $"起流={newEnc.EffectiveFps}fps（请求 {newEnc.Params.Fps}） "
                                                  + $"色度={(newEnc.EffectiveTrueColor ? "4:4:4" : "nv12")} 通道={newEnc.ScalePath}");
                    }
                }
                catch (Exception ex)
                {
                    ok = false;
                    exact = false;
                    Log.Error($"[切档] FAIL：{w}×{h} 建屏后重建管线失败：{ex.Message}（{fpsSource}）");
                    detail = $"建屏后管线起不来：{ex.Message}";
                    SessionDiag.Current?.FailTier($"管线 {w}×{h}");
                    // 半套状态（虚拟屏在、管道没有）比没切更糟：这里只重试一次同一条路，仍失败才退回物理屏
                    try
                    {
                        RebuildPipeline(_monitorIndex);
                        ok = true;
                    }
                    catch (Exception ex2)
                    {
                        Log.Error($"[切档] FAIL 二次重建仍失败：{ex2.Message}；退回物理屏以避免黑屏（{fpsSource}）");
                        if (VirtualScreen.Active && VirtualScreen.TryExit(out string backTxt))
                        {
                            PowerControl.SetScreenOff(false);
                            ResetEncodeLockToPhysical();
                            _rebuildRequested = true;
                            detail += $"；已退回物理屏（{backTxt}）";
                        }
                        else
                        {
                            ResetEncodeLockToPhysical();
                            _rebuildRequested = true;
                        }
                    }
                }
            }
            else
            {
                ResetEncodeLockToPhysical();
                _rebuildRequested = true;
            }

            bool reportedOk = ok && exact;
            Log.Ok($"[切档] 分辨率 {req.Width}×{req.Height} → 用时 {sw.ElapsedMilliseconds}ms "
                   + $"（切换前管道={oldEncoder?.Name ?? "无"}，结果={(reportedOk ? "成功" : "失败")}"
                   + $"{(exact ? string.Empty : $"，实际 {VirtualScreen.LastModeWidth}×{VirtualScreen.LastModeHeight}")}"
                   + $"{(toVirtual ? $"，编码锁定 {_encodeLockW}×{_encodeLockH}，物理屏=关闭" : string.Empty)}"
                   + $"，{fpsSource}）");

            SendControlAck(ControlAction.DisplayMode, reportedOk, detail);
            ReplyDisplayInfo();
        }
        finally
        {
            _switchInFlight = false;
            Monitor.Exit(_pipelineGate);
        }
    }

    /// <summary>
    /// 失败/回退到物理屏时复位编码锁定与采集节拍口径：锁标记/锁定宽高/残留输出尺寸清 0，
    /// 采集 Hz 回到物理屏快照口径（不沿用上一次虚拟屏的 Hz）。toPhysical 成功分支与各失败/回退
    /// 分支共用这一处，避免两处拷贝漂移（D4 修复）。
    /// </summary>
    private void ResetEncodeLockToPhysical()
    {
        _encodeLocked = false;
        _encodeLockW = 0;
        _encodeLockH = 0;
        _outputWidth = 0;
        _outputHeight = 0;
        _modeRefreshHz = _nativeSnapshot?.NativeRefreshHz ?? 0;
    }

    private void HandleControl(ControlMessage message)
    {
        bool ok;
        string detail;
        // 管线未就绪时，依赖当前拓扑/抓屏的动作先降级回执；静态能力动作（静音/锁屏/退出/更新/诊断/重载虚拟屏）不受影响。
        bool pipelineReady = _pipelineReady;

        switch (message.Action)
        {
            case ControlAction.MonitorOff:
                if (!_policy.AllowMonitorPower)
                {
                    ok = false;
                    detail = _policy.DenialReason(AgentCapability.MonitorPower) ?? "被控端已禁用显示器控制";
                    break;
                }

                if (!pipelineReady)
                {
                    SendControlAck(message.Action, false, "管线初始化中，请稍后重试");
                    return;
                }

                // 优先走"虚拟屏增强档"（对标 UU 第三档）：桌面搬到虚拟显示器、物理输出摘出拓扑。
                // 这是唯一能满足"物理屏真的没信号 + 画面照常流畅"的做法：
                // SC_MONITORPOWER 那一档熄屏后 DWM 停止合成，DXGI 只能重复最后一帧（实测 2fps）。
                int vw = _monitors.Count > 0 && _monitorIndex >= 0 && _monitorIndex < _monitors.Count ? _monitors[_monitorIndex].Width : 0;
                int vh = _monitors.Count > 0 && _monitorIndex >= 0 && _monitorIndex < _monitors.Count ? _monitors[_monitorIndex].Height : 0;
                if (vw <= 0 || vh <= 0)
                {
                    // 拿不到当前屏尺寸时不能直接传 0×0：那会让 SwitchToSingle 拿不到模式而失败，
                    // 一路掉到 SC_MONITORPOWER（屏还亮着、帧率掉到 1fps）。退回虚拟屏自己的当前模式。
                    var vddNow = VirtualScreen.CurrentMode();
                    vw = vddNow.Width > 0 ? vddNow.Width : 1920;
                    vh = vddNow.Height > 0 ? vddNow.Height : 1080;
                    Log.Warn($"关闭屏幕：没有读到当前屏尺寸，退回超级屏模式 {vw}×{vh}");
                }
                // 关屏天然要走虚拟屏（物理输出要断信号），门控在此只做判定与留档，不改变行为。
                var offGate = ResolutionGate.Classify(vw, vh, _nativeSnapshot, VirtualScreen.Active, out string offReason);
                var offSnap = _nativeSnapshot;
                string offNativeTxt = offSnap is null ? "unknown" : $"{offSnap.NativeW}×{offSnap.NativeH}";
                // 这条路径无论分辨率是否等于原生都必须进虚拟屏，所以对外报的门控结论恒为 VirtualRequired，
                // 判定原始值挂在 reason 后面：否则日志里会出现"gate=DirectPhysical 却进了虚拟屏"的自相矛盾，
                // 排查时读不出到底是门控放行了还是被关屏强制覆盖。
                string offGateTxt = offGate == ResolutionGateResult.VirtualRequired
                    ? "VirtualRequired"
                    : $"VirtualRequired(覆盖{offGate})";
                Log.Info($"[门控] native={offNativeTxt} target={vw}×{vh} virtualActive={VirtualScreen.Active} "
                         + $"gate={offGateTxt} path=TryEnter device={(offSnap?.DeviceName ?? "unknown")} "
                         + $"refresh={(offSnap?.NativeRefreshHz ?? 0)} elapsedMs=0 reason={offReason}(关屏强制虚拟屏)");
                int fps = Math.Max(30, _maxFps > 0 ? _maxFps : _options.Fps);
                Log.Info($"关闭屏幕：准备进入超级屏 {vw}×{vh}@{fps}");
                if (VirtualScreen.TryEnter(vw, vh, fps, out string virtualDetail))
                {
                    SendControlAck(message.Action, true, "已切到超级屏：" + virtualDetail);
                    Log.Info($"系统控制：{message.Action} → 超级屏：{virtualDetail}");
                    PowerControl.SetScreenOff(true);
                    _monitorOff = false;
                    ApplyVirtualDisplayState(fps, VirtualScreen.VirtualDeviceName);
                    DxgiOutputs.Reset();
                    _rebuildRequested = true;
                    StartDisplayOffWatchdog();
                    return;
                }

                // 超级屏没进去就不要再退到 SC_MONITORPOWER 那一档：
                // 那一档是"屏还亮着但没画面"+"DWM 停合成，DXGI 掉到 1fps"，用户已经明确否掉了。
                // 老老实实把原因回给控制端，界面不会误显示成"已关闭屏幕"。
                Log.Warn($"关闭屏幕失败：超级屏没进去（{virtualDetail}），不退回熄屏");
                SendControlAck(message.Action, false, $"超级屏没进去：{virtualDetail}");
                return;

            case ControlAction.MonitorOn:
                if (!_policy.AllowMonitorPower)
                {
                    ok = false;
                    detail = _policy.DenialReason(AgentCapability.MonitorPower) ?? "被控端已禁用显示器控制";
                    break;
                }

                if (!pipelineReady)
                {
                    SendControlAck(message.Action, false, "管线初始化中，请稍后重试");
                    return;
                }

                if (VirtualScreen.Active)
                {
                    VirtualScreen.TryExit(out string exitDetail);
                    SendControlAck(message.Action, true, exitDetail);
                    Log.Info($"系统控制：{message.Action} → 退出虚拟屏：{exitDetail}");
                    PowerControl.SetScreenOff(false);
                    _monitorOff = false;
                    ApplyPhysicalDisplayState();
                    DxgiOutputs.Reset();
                    _rebuildRequested = true;
                    return;
                }

                SendControlAck(message.Action, true, "正在点亮显示器");
                ok = PowerControl.MonitorOn(out detail);
                _monitorOff = false;
                PowerControl.SetScreenOff(false);
                if (ok)
                {
                    Log.Info($"系统控制：{message.Action} → {detail}（保持抓屏会话）");
                    // 同上：关屏期间我们根本没换过抓屏后端，点亮后会话仍然有效，不需要重建。
                    // 重建反而是唯一会失败的路径（关屏瞬间调用必 ACCESS_LOST），所以直接跳过。
                    return;
                }

                break;

            case ControlAction.DisplayScale:
                // 口径（用户 2026-12-13）：被控端物理屏的系统缩放只读，不许由控制端强制改。
                // 口径（用户 2026-12-21）：虚拟屏是「我们自己的屏」，它的参数可以改 ——
                // 用户在虚拟屏里点缩放必须生效，所以走虚拟屏专用的写入路径（只写虚拟屏那块屏的键）。
                if (VirtualScreen.Active)
                {
                    ok = DisplayScaleApply.TrySetVirtualScale(message.Value, out detail);
                    // 注册表落地不等于立刻肉眼可见：per-monitor 缩放只在「显示器重接 / 重新登录」时由 Windows 重排。
                    // 2026-12-21 实测：同一档模式重提（ChangeDisplaySettingsEx）会被短路成「超级屏已是 …，跳过重复换模式」，
                    // DPI 根本不会重算（日志里写前写后都是 100%）。真正有效的是把这块屏从拓扑里摘下来再挂回去 ——
                    // 实测 17:58 一次重挂就把 DpiValue=4 变成生效 225%。
                    // 所以这里做「原地摘挂」：物理屏点亮一下兜底 → 虚拟屏摘下 → 按原档挂回，全程不退出虚拟屏模式。
                    if (ok && VirtualScreen.LastModeWidth > 0 && VirtualScreen.LastModeHeight > 0)
                    {
                        int rw = VirtualScreen.LastModeWidth;
                        int rh = VirtualScreen.LastModeHeight;
                        int rhz = VirtualScreen.LastModeHz > 0 ? VirtualScreen.LastModeHz : 60;
                        bool replugged = false;
                        string reDetail = "未执行";
                        try
                        {
                            VirtualScreen.TryExit(out string exitTxt);          // 先点亮物理屏、把虚拟屏摘下
                            replugged = VirtualScreen.TryEnter(rw, rh, rhz, out reDetail);
                            Log.Info($"[DPI] 原地摘挂虚拟屏（为让 per-monitor 缩放重排）：摘下={exitTxt}；挂回={reDetail}");
                        }
                        catch (Exception ex)
                        {
                            reDetail = "原地摘挂异常：" + ex.Message;
                            Log.Warn("[DPI] " + reDetail);
                        }

                        int effective = 0;
                        try
                        {
                            foreach (var d in Capture.DisplayDevices.Enumerate())
                            {
                                if (!d.Virtual) continue;
                                effective = DpiReading.PercentOf(d.DeviceName);
                                break;
                            }
                        }
                        catch
                        {
                            // 读不到保持 0，如实报
                        }

                        Log.Info($"[DPI] 原地摘挂重挂 {rw}×{rh}@{rhz}Hz → {(replugged ? "成功" : "失败")}"
                                 + $"；重挂后该屏生效缩放={effective}%");
                        detail += replugged
                            ? $"；已原地摘挂虚拟屏让新缩放生效，当前生效 {effective}%（虚拟屏仍在，物理屏已关）"
                            : $"；原地摘挂失败（{reDetail}），已点亮物理屏兜底，虚拟屏已退出，请再点一次虚拟屏";
                        if (replugged)
                        {
                            // 重挂后编码锁定尺寸不变（同一档），只把刷新率事实同步过去
                            if (VirtualScreen.LastModeHz > 0) _modeRefreshHz = VirtualScreen.LastModeHz;
                            ReplyDisplayInfo();
                        }
                    }

                    Log.Warn($"系统控制：{message.Action} {message.Value}% → 虚拟屏 {(ok ? "已设置" : "失败")}：{detail}");
                }
                else
                {
                    ok = DpiReading.RefuseSet(message.Value, out detail);
                    Log.Warn($"系统控制：{message.Action} {message.Value}% → 拒绝：{detail}");
                }
                break;

            case ControlAction.MuteOn:
            case ControlAction.MuteOff:
                if (!_policy.AllowAudioMute)
                {
                    ok = false;
                    detail = _policy.DenialReason(AgentCapability.AudioMute) ?? "被控端已禁用音频控制";
                    break;
                }
                bool muteOn = message.Action == ControlAction.MuteOn;
                // === AUDIO-HOOK BEGIN ===
                // MuteOff 必须先解锁再解除静音（否则静音锁的事件回调会立刻把静音按回去）；
                // MuteOn 先上锁再置静音，静音与锁之间不留漏音窗口。
                if (muteOn) LanRemote.Agent.Audio.MuteLatch.Arm();
                else LanRemote.Agent.Audio.MuteLatch.Disarm(restore: false);
                ok = AudioControl.SetMute(muteOn, out detail);
                LanRemote.Agent.Audio.AudioSessionHook.SetMuted(muteOn);
                // === AUDIO-HOOK END ===
                break;

            case ControlAction.LockSession:
                ok = PowerControl.LockSession(out detail);
                break;

            case ControlAction.RestartVideo:
                // 2026-12-11 MENGYAN 实测：熄屏状态下重建抓屏必定卡死（DXGI 新会话永远等不到第一帧），
                // worker 心跳 60 秒后被杀 → 整机失联。所以老熄屏档位开着的期间一律拒绝重建请求，
                // 只回执说明原因；想重建请先关掉"关闭显示屏"。
                if (_monitorOff && !VirtualScreen.Active)
                {
                    ok = false;
                    detail = "熄屏期间不能重建抓屏（会死锁），请先关闭「关闭显示屏」";
                    break;
                }

                _rebuildRequested = true;
                ok = true;
                detail = "正在重建视频管线";
                break;


            case ControlAction.QuitAgent:
                if (!_policy.AllowRemoteQuit)
                {
                    ok = false;
                    detail = _policy.DenialReason(AgentCapability.RemoteQuit) ?? "被控端已禁用远程退出";
                    break;
                }

                SendControlAck(message.Action, true, "被控端即将退出");
                Log.Warn($"控制端请求结束被控端进程：{_remote}");
                _running = false;
                PowerControl.QuitSelf(() =>
                {
                    try { _encoder?.Dispose(); } catch { /* 忽略 */ }
                    _fileServe?.CloseAll();
                });
                return;

            case ControlAction.InstallUpdate:
                {
                    if (!_policy.AllowSelfUpdate)
                    {
                        ok = false;
                        detail = _policy.DenialReason(AgentCapability.SelfUpdate) ?? "被控端已禁用自更新";
                        break;
                    }

                    // 先把回执发出去：脚本一启动本进程马上就没命了，回执晚一步就发不出去
                    if (!SelfUpdater.TryBegin(_options, out string why))
                    {
                        ok = false;
                        detail = why;
                        break;
                    }

                    SendControlAck(message.Action, true, why);
                    Log.Warn($"自更新：{why}");
                    _running = false;

                    // 给回执与视频收尾留 400ms，再退（避免控制端看到"断线没回执"）
                    var quitting = _options;
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(400);
                        try { _encoder?.Dispose(); } catch { /* 忽略 */ }
                        _fileServe?.CloseAll();
                        PowerControl.QuitSelf(() => { });
                    });
                    return;
                }

            case ControlAction.LaunchDiagnostic:
            {
                if (!_policy.AllowLaunchDiagnostic)
                {
                    ok = false;
                    detail = _policy.DenialReason(AgentCapability.LaunchDiagnostic) ?? "被控端已禁用诊断靶子启动";
                    break;
                }

                var diag = DiagnosticLauncher.TryStart(_options.ResolveReceiveDir(), message.Value);
                ok = diag.Ok;
                detail = diag.Detail;
                break;
            }

            case ControlAction.ReloadVirtualDisplay:
            {
                if (!_policy.AllowReloadVirtualDisplay)
                {
                    ok = false;
                    detail = _policy.DenialReason(AgentCapability.ReloadVirtualDisplay) ?? "被控端已禁用虚拟屏重载";
                    break;
                }

                // 以服务身份（LocalSystem）对自有 VDD 实例完整重插，重建退化/禁用的 IddCx 会话；
                // 只动自有实例，不碰物理屏与旁支 Idd。重插纳入 VDD 串行锁，与启动自愈不并发重插同一实例。
                // 重插含两次 pnputil + 等待，丢线程池执行，不占收包线程；完成后回回执。
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    bool replugOk = VddModeSource.ReplugFull(out string replugDetail);
                    if (replugOk) _rebuildRequested = true;
                    SendControlAck(ControlAction.ReloadVirtualDisplay, replugOk, replugDetail);
                    if (!replugOk) Log.Warn($"系统控制失败（{ControlAction.ReloadVirtualDisplay}）：{replugDetail}");
                    else Log.Info($"系统控制：{ControlAction.ReloadVirtualDisplay} → {replugDetail}");
                });
                return;
            }

            default:
                ok = false;
                detail = $"不支持的控制动作：{message.Action}";
                break;
        }

        SendControlAck(message.Action, ok, detail);

        if (!ok) Log.Warn($"系统控制失败（{message.Action}）：{detail}");
        else Log.Info($"系统控制：{message.Action} → {detail}");
    }

    /// <summary>
    /// 回答控制端的 QueryDisplay：现场枚举一次显示器，把当前真实的宽高回过去。
    /// 不缓存、不轮询——控制端点开下拉才问一次。
    /// </summary>
    private void ReplyDisplayInfo()
    {
        List<MonitorInfo> list;
        try
        {
            list = Monitors.Enumerate();
            if (list.Count == 0) list = _monitors;
        }
        catch
        {
            list = _monitors;
        }

        int active = list.Count == 0 ? -1 : Math.Clamp(_monitorIndex, 0, list.Count - 1);

        // DPI 实读证据：每块屏一行，客户端面板直接显示这里的值（不由控制端自己算）。
        foreach (var m in list)
        {
            string line = m.ScalePercent > 0
                ? $"[DPI] {m.Name} 实读 scale={m.ScalePercent}%（每屏 DPI={m.Dpi}，来源=GetDpiForMonitor/注册表）"
                : $"[DPI] FAIL：{m.Name} 缩放读不到";
            Log.Info(line);
            SessionDiag.Current?.Note(line);
        }

        _conn?.TryWrite(MessageType.DisplayInfo, new DisplayInfoMessage
        {
            ActiveMonitor = Math.Max(active, 0),
            Monitors = list,
        }.Serialize());
    }

    /// <summary>一行说清这台被控端到底在用哪个编码器、什么色度、哪条抓屏通路、起流多少帧。</summary>
    private string EncoderSummary(H264Encoder encoder)
    {
        string back = _capture is GdiCaptureSource ? "GDI 抓屏（约 29fps 上限）" : "DXGI 抓屏（GPU 内）";
        string chroma = encoder.EffectiveTrueColor ? "4:4:4" : "4:2:0";
        // ① 如实回报：4:4:4 被降成 nv12、帧率被像素预算封顶，必须在回执里说清楚，
        // 界面上的「真彩 4:4:4」与「目标 120」都据此改成实际值，不许让用户以为还开着。
        string extra = string.Empty;
        if (!encoder.EffectiveTrueColor && encoder.ChromaNote != null) extra += $"（{encoder.ChromaNote}）";
        if (encoder.EffectiveFps > 0 && encoder.EffectiveFps < encoder.Params.Fps)
            extra += $"（帧率按实测可持续值 {encoder.EffectiveFps}fps，请求 {encoder.Params.Fps}fps）";
        return $"{encoder.Name}{(encoder.IsSoftwareEncoder ? "（软件编码）" : "（硬件编码）")} · "
               + $"{chroma} · {back}"
               + (encoder.ScalePath.Length > 0 ? $" · {encoder.ScalePath}" : string.Empty)
               + extra;
    }

    private void SendControlAck(ControlAction action, bool ok, string detail)
        => SendControlAck(action, ok, detail, 0);

    /// <summary>
    /// 带"实际帧率"的回执：被控端把请求帧率往下压（屏刷新不够/抓屏上限）时必须用它，
    /// 控制端据此把界面上的数字改成真实值，并提示原因——不能一边标着 120、
    /// 一边只跑 60，用户会以为"切了没反应"。
    /// </summary>
    private void SendControlAck(ControlAction action, bool ok, string detail, int actualFps)
    {
        _conn?.TryWrite(MessageType.ControlAck, new ControlAckMessage
        {
            Action = action,
            Ok = ok,
            Detail = detail,
            Fps = actualFps,
        }.Serialize());
    }

    /// <summary>
    /// 息屏远控的坑：注入键鼠会让 Windows 主动点亮显示器。
    /// 所以息屏状态下每次注入后补一次关屏请求（限流，避免刷屏）。
    /// </summary>
    /// <summary>
    /// 输入回执：把控制端给的序号与发送时刻原样退回去。
    /// 控制端据此算出"这一下点击从发出到真被注入"用了多久，也能核对有没有事件丢失。
    /// </summary>
    private static void EchoInput(FramedConnection conn, uint seq, long clientTicksMs)
    {
        if (seq == 0) return;

        var w = new SpanWriter(12);
        w.U32(seq);
        w.I64(clientTicksMs);
        conn.TryWrite(MessageType.InputEcho, w.Span);
    }

    /// <summary>关屏兜底看门狗的互斥位，避免连点开关堆线程。</summary>
    private int _displayOffWatchdog;

    /// <summary>
    /// 开关屏之后盯 3.5 秒出帧数：有些机器（尤其独显直连/部分笔记本面板）关屏后
    /// DXGI Desktop Duplication 会直接停出帧，此时控制端就会看到黑屏。
    /// 宁可回退成亮屏，也不能让远控本身断画面。
    /// </summary>
    private void StartDisplayOffWatchdog()
    {
        if (Interlocked.CompareExchange(ref _displayOffWatchdog, 1, 0) != 0) return;

        var thread = new Thread(() =>
        {
            try
            {
                long before = Interlocked.Read(ref _framesSent);
                Thread.Sleep(3500);
                long got = Interlocked.Read(ref _framesSent) - before;

                // P1-5：虚拟屏已 Confirm() 稳定出帧后，不再用 3.5s/<5 帧把链路回拉物理屏二次重建；
                // 假活场景仍由 VirtualScreen 的 25s 安全定时器兜底接住。
                if (got < 5 && !VirtualScreen.Confirmed && !VirtualScreen.Active)
                {
                    Log.Warn($"关屏兜底看门狗：关屏后 3.5 秒只出 {got} 帧，这台机器关屏即停帧，自动点亮显示器并重建抓屏");
                    PowerControl.MonitorOn(out _);
                    PowerControl.SetScreenOff(false);
                    _monitorOff = false;
                    Thread.Sleep(800);                             // 等显示输出恢复后再重建，否则又是 ACCESS_LOST
                    Interlocked.Exchange(ref _switchRequest, _monitorIndex);
                }
            }
            catch
            {
                // 看门狗是兜底逻辑，任何异常都不该影响会话
            }
            finally
            {
                Interlocked.Exchange(ref _displayOffWatchdog, 0);
            }
        })
        {
            IsBackground = true,
            Name = "displayoff-watchdog",
        };
        thread.Start();
    }

    private void KeepMonitorOff()
    {
        if (!_monitorOff) return;

        // 任何一次输入都会把显示器叫醒，所以息屏期间要补发。
        // 1.5 秒一次足够（广播本身在后台线程发，不会卡收包）。
        long now = Environment.TickCount64;
        if (now - _lastMonitorOffResend < 1500) return;
        _lastMonitorOffResend = now;
        PowerControl.MonitorOff(out _);
    }



    // ─────────────────────────────── 收尾 ───────────────────────────────


    private void Teardown()
    {
        _running = false;
        try { VirtualScreen.SafetyExpired -= OnVirtualSafetyExpired; } catch { /* 忽略 */ }

        // 释放残留按键，避免被控端“卡键”
        try
        {
            // 先取计数再释放：>0 说明控制端走的时候真有键按着，现场 grep 这一行就能定性
            int held = PressedInputCount();
            ReleaseAllInputs();
            if (held > 0)
            {
                Log.Warn($"[WRN] Teardown 抬起 {held} 项残留输入（会话收摊，控制端未补 key-up）");
            }
            // 记账里没有、但系统里可能还被按着的修饰键也一起抬掉
            _injector?.ReleaseSystemModifiers();
            // 鼠标三键/侧键幂等全抬并复位相对设备状态位，避免会话收尾后远端视角/按键残留
            _injector?.ReleaseRemoteButtons();
        }
        catch
        {
            // 忽略
        }

        try
        {
            _gamepad?.ReleaseAll();
        }
        catch
        {
            // 忽略
        }

        _fileServe?.CloseAll();

        // 会话收尾：强制结束遗留的诊断靶子，避免采样进程残留
        DiagnosticLauncher.StopIfRunning();

        // === AUDIO-HOOK BEGIN ===
        // --no-audio 时从未 Attach，这里也不 Detach：避免 Detach 里的"恢复系统静音"动到用户的音量状态。
        if (_policy.AllowAudio) LanRemote.Agent.Audio.AudioSessionHook.Detach();
        // 会话收尾：静音锁必须解开，并把我方造成的静音恢复回"不静音"，
        // 不能因为一次远控把人家机器永久静音。
        LanRemote.Agent.Audio.MuteLatch.Disarm(restore: true);
        // === AUDIO-HOOK END ===

        if (_monitorOff && DisplaySessionState.IsLastController)
        {
            PowerControl.MonitorOn(out _);
            PowerControl.SetScreenOff(false);
            _monitorOff = false;
        }

        // 每次退出都必须把"这次会话改过的显示状态"清干净：不留档位偏好，
        // 下次连上从物理原生起步（用户口径：退出即恢复原状）。
        DisplaySessionState.ClearPreference();

        // 断开时如果还停在虚拟屏模式，必须把物理输出恢复，否则用户回到机器前是一块黑屏。
        // 但"接管/还有别的控制端"时不许动：用户口径是虚拟屏 + 物理屏关闭要保持，不许启动再关。
        if (VirtualScreen.Active && DisplaySessionState.IsLastController)
        {
            try
            {
                VirtualScreen.TryExit(out string exitDetail);
                Log.Info($"断开会话：退出虚拟屏 {exitDetail}");
            }
            catch (Exception ex)
            {
                Log.Warn($"退出虚拟屏异常：{ex.Message}");
            }

            PowerControl.SetScreenOff(false);
        }

        // 不管刚才是不是虚拟屏模式，退出软件都必须把虚拟屏从桌面上摘掉。
        // 这条是硬要求：软件不跑了，桌面就不该多出一块看不见的屏。
        // 租约例外：接管/还有别的控制端时保住虚拟屏（用户口径：不是切回原生就保持显示器关闭）。
        try
        {
            if (DisplaySessionState.IsLastController)
            {
                if (VirtualScreen.DetachVirtualIfAttached(out string dvExitCleanup))
                {
                    Log.Info($"退出收尾：{dvExitCleanup}");
                }
            }
            else
            {
                Log.Info($"[租约] 跳过摘虚拟屏（控制端数={DisplaySessionState.Count}，新控制端接管中）");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"退出收尾摘虚拟屏异常：{ex.Message}");
        }

        // 分辨率是我们改的，就得我们还原：不然被控端会一直停在远控时的模式上
        // （同 CrossDesk 口径：最后一个控制端断开才还原）
        if (_displayModeChanged && DisplaySessionState.IsLastController)
        {
            try
            {
                var device = _monitors.Count > 0
                    ? _monitors[Math.Clamp(_monitorIndex, 0, _monitors.Count - 1)].Name
                    : @"\\.\DISPLAY1";
                if (DisplayModeControl.HasPendingChange)
                {
                    var (ok, detail) = DisplayModeControl.Restore(device);
                    Log.Info($"断开还原分辨率：{(ok ? "成功" : "失败")} · {detail}");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"还原分辨率异常：{ex.Message}");
            }

            _displayModeChanged = false;
        }

        // 系统缩放：本版本一次都没改过（硬口径：被控端 DPI 只读），所以这里没有"还原"动作。
        // 只留一行实读，方便排查"用户说缩放不对"的现场到底是多少。
        try
        {
            Log.Info("[DPI] 断开时实读：" + DpiReading.DescribeAll().Replace(Environment.NewLine, " ｜ "));
        }
        catch { /* 只读失败不影响收尾 */ }

        try
        {
            if (_encoder is H264Encoder finalPipe) finalPipe.DisposeImmediate();
            else _encoder?.Dispose();
        }
        catch { /* 忽略 */ }
        _encoder = null;

        // 台账里可能还有"被换掉却漏收"的管道：会话收摊必须让 ffmpeg 归 0，否则下一个控制端接进来
        // 就是两条流（上一轮现场 2 个 ffmpeg 就是这么留下来的）。
        int[] stray = H264Encoder.KillAllExcept(null);
        if (stray.Length > 0)
        {
            Log.Warn($"[管道体检] 会话收尾点掉漏网管道 pids={string.Join(",", stray)}");
        }

        _capture?.Dispose();
        _capture = null;

        // P0-B：会话收尾的最后一道——把本进程名下的 ffmpeg 全清一遍。
        // Dispose 已经把当前管道收掉了，这里兜"重建过程中被换掉、句柄丢了"的那种漏网进程。
        try
        {
            int swept = ChildProcessJob.SweepOrphans(_ffmpegPath);
            if (swept > 0) Log.Ok($"会话收尾：回收 {swept} 个残留 ffmpeg");
            var (left, leftPids) = H264Encoder.LivePipelines;
            Log.Info($"会话收尾：ffmpeg 台账 {left} 条{(left > 0 ? $" pids={string.Join(",", leftPids)}" : string.Empty)}");
        }
        catch (Exception ex)
        {
            Log.Warn($"会话收尾清理 ffmpeg 异常：{ex.Message}");
        }

        _captureThread?.Join(500);
        _clipboardThread?.Join(500);

        try
        {
            _conn?.TryWrite(MessageType.Bye, ReadOnlySpan<byte>.Empty);
        }
        catch
        {
            // 忽略
        }

        _conn?.Dispose();
        _conn = null;

        try { _client.Close(); } catch { /* 忽略 */ }

        // 租约释放必须是 Teardown 的最后一步：前面所有"要不要还原显示"的判断都依赖这个计数。
        // 只有真正拿过租约的会话才释放，绝不误减其它在线会话的计数。
        if (_leaseAcquired)
        {
            _leaseAcquired = false;
            DisplaySessionState.Release();
        }
    }

}


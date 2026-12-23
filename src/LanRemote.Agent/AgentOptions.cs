namespace LanRemote.Agent;

using LanRemote.Shared.Roles;

/// <summary>被控端启动参数。</summary>
public sealed class AgentOptions
{
    public int Port { get; set; } = 8765;

    /// <summary>本进程声明的角色。当前构建只装配被控端能力，默认被控端。</summary>
    public PeerRole Role { get; set; } = PeerRole.Controlled;

    /// <summary>角色参数有问题时的提示（由 Program 打日志，不中断启动）。</summary>
    public string? RoleWarning { get; set; }

    /// <summary>连接口令（连接码）。为空时自动生成。</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>ffmpeg 路径，留空自动查找。</summary>
    public string? FfmpegPath { get; set; }

    /// <summary>编码策略：auto / h264 / raw。</summary>
    public string Codec { get; set; } = "auto";

    public int Fps { get; set; } = 60;

    /// <summary>抓屏后端：auto（默认，优先 DXGI）/ dxgi / gdi。</summary>
    public string Capture { get; set; } = "auto";

    /// <summary>目标码率（kbps），0 表示按分辨率自动计算。</summary>
    public int BitrateKbps { get; set; }

    /// <summary>关闭 AES 加密（仅排障用）。</summary>
    public bool NoEncryption { get; set; }

    /// <summary>默认显示器序号。</summary>
    public int MonitorIndex { get; set; }

    public bool Verbose { get; set; }

    public bool ClipboardSync { get; set; } = true;

    public string? LogFile { get; set; }

    /// <summary>是否允许控制端关闭显示器（息屏远控）。</summary>
    public bool AllowMonitorPower { get; set; } = true;

    /// <summary>是否允许控制端静音系统音量。</summary>
    public bool AllowMute { get; set; } = true;

    /// <summary>是否允许控制端结束被控端进程（远程退出 / 紧急刹车）。</summary>
    public bool AllowRemoteQuit { get; set; } = true;

    /// <summary>是否允许控制端注入鼠标 / 键盘 / 手柄输入（只看远控画面时关掉）。</summary>
    public bool AllowInput { get; set; } = true;

    /// <summary>是否允许控制端收发文件。</summary>
    public bool AllowFileTransfer { get; set; } = true;

    /// <summary>是否允许控制端切换被控端显示模式（虚拟屏 / 改分辨率）。</summary>
    public bool AllowDisplayMode { get; set; } = true;

    /// <summary>是否允许控制端触发被控端自更新。</summary>
    public bool AllowSelfUpdate { get; set; } = true;

    /// <summary>是否允许回传被控端系统声音（AudioSessionHook / Audio 能力位）。</summary>
    public bool AllowAudio { get; set; } = true;

    /// <summary>是否允许控制端触发接收目录里的诊断靶子（固定白名单程序，输入判层用）。</summary>
    public bool AllowLaunchDiagnostic { get; set; } = true;

    /// <summary>是否允许控制端触发自有虚拟屏实例的服务身份完整重插。</summary>
    public bool AllowReloadVirtualDisplay { get; set; } = true;

    /// <summary>允许公网来源连接（默认拒绝；仅端口映射/特殊网络排障时打开）。</summary>
    public bool AllowPublicSource { get; set; }

    /// <summary>把启动参数汇总成被控端能力闸门；能力位上报与收包判定都只认这一份。</summary>
    public CapabilityPolicy ToCapabilityPolicy() => new()
    {
        AllowClipboard = ClipboardSync,
        AllowInput = AllowInput,
        AllowFileTransfer = AllowFileTransfer,
        AllowDisplayMode = AllowDisplayMode,
        AllowMonitorPower = AllowMonitorPower,
        AllowAudioMute = AllowMute,
        AllowRemoteQuit = AllowRemoteQuit,
        AllowSelfUpdate = AllowSelfUpdate,
        AllowAudio = AllowAudio,
        AllowLaunchDiagnostic = AllowLaunchDiagnostic,
        AllowReloadVirtualDisplay = AllowReloadVirtualDisplay,
    };

    /// <summary>接收文件的目录；为空时用"下载\LanRemote"。</summary>
    public string? ReceiveDir { get; set; }

    /// <summary>局域网发现里显示的电脑名（默认用机器名）。</summary>
    public string? DisplayName { get; set; }

    /// <summary>是否广播"我在线"（控制端自动发现就靠它）。</summary>
    public bool Discovery { get; set; } = true;

    /// <summary>由 SCM 调起的服务宿主（内部使用）。</summary>
    public bool Service { get; set; }

    /// <summary>服务拉起的会话内 worker（内部使用）：它是真正干活的 Agent 进程。</summary>
    public bool ServiceWorker { get; set; }

    /// <summary>运行在 Winlogon 安全桌面上的注入代理（内部使用）：专门点 UAC / 登录界面。</summary>
    public bool SecureInputAgent { get; set; }

    /// <summary>安装为系统服务。</summary>
    public bool Install { get; set; }

    /// <summary>卸载系统服务。</summary>
    public bool Uninstall { get; set; }

    /// <summary>本次是被提权复跑的子进程（避免无限提权）。</summary>
    public bool Elevated { get; set; }

    /// <summary>不自动申请管理员权限（排障用）。</summary>
    public bool NoElevate { get; set; }

    public string ResolveReceiveDir()
    {
        if (!string.IsNullOrWhiteSpace(ReceiveDir)) return ReceiveDir!;

        // 服务模式下本进程是 SYSTEM，UserProfile 指向 C:\Windows\system32\config\systemprofile，
        // 控制端传上来的更新包会落进那个隐藏目录，人和自更新都难核对。
        // 统一放到程序旁边的 recv：路径固定、可写、用户点得开。
        if (Service || ServiceWorker)
        {
            string? exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(exeDir)) return Path.Combine(exeDir!, "recv");
        }

        string downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LanRemote");
        return downloads;
    }

    public static AgentOptions Parse(string[] args)
    {
        var options = new AgentOptions();

        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;

            switch (key.ToLowerInvariant())
            {
                case "--port":
                case "-p":
                    if (int.TryParse(Next(), out int port)) options.Port = port;
                    break;

                case "--role":
                    // 身份对齐：本 exe 只装配被控能力，但 --role 仍然要能解析，
                    // 否则"同一份软件、角色可切换"这条从命令行层面就是假的。
                    // 认不出来的值不静默接受，直接写进 RoleWarning 由 Program 打日志。
                    string? roleText = Next();
                    if (PeerRoles.TryParse(roleText, out var role))
                    {
                        options.Role = role;
                        if (role != PeerRole.Controlled) options.RoleWarning = "当前构建只装配了被控端能力，主控请运行 LanRemote.Client.exe";
                    }
                    else
                    {
                        options.RoleWarning = $"无法识别的角色 '{roleText}'，按被控端运行";
                    }
                    break;

                case "--token":
                case "-t":
                    options.Token = Next() ?? string.Empty;
                    break;

                case "--ffmpeg":
                    options.FfmpegPath = Next();
                    break;

                case "--codec":
                    options.Codec = (Next() ?? "auto").ToLowerInvariant();
                    break;

                case "--fps":
                    if (int.TryParse(Next(), out int fps)) options.Fps = Math.Clamp(fps, 5, 240);
                    break;

                case "--capture":
                    string mode = (Next() ?? "auto").ToLowerInvariant();
                    if (mode is "auto" or "dxgi" or "gdi") options.Capture = mode;
                    break;

                case "--bitrate":
                    if (int.TryParse(Next(), out int bitrate)) options.BitrateKbps = bitrate;
                    break;

                case "--monitor":
                    if (int.TryParse(Next(), out int monitor)) options.MonitorIndex = monitor;
                    break;

                case "--no-encrypt":
                    options.NoEncryption = true;
                    break;

                case "--no-clipboard":
                    options.ClipboardSync = false;
                    break;

                case "--recv-dir":
                    options.ReceiveDir = Next();
                    break;

                case "--no-monitor-power":
                    options.AllowMonitorPower = false;
                    break;

                case "--no-mute":
                    options.AllowMute = false;
                    break;

                case "--no-remote-quit":
                    options.AllowRemoteQuit = false;
                    break;

                case "--no-input":
                    options.AllowInput = false;
                    break;

                case "--view-only":
                    // 只读观看：对标向日葵 desktop_view / RockDesk --view-only / WatchItAI --permission view。
                    // 只关输入注入，画面与控制端交互不受影响。
                    options.AllowInput = false;
                    break;

                case "--no-file-transfer":
                    options.AllowFileTransfer = false;
                    break;

                case "--no-display-mode":
                    options.AllowDisplayMode = false;
                    break;

                case "--no-self-update":
                    options.AllowSelfUpdate = false;
                    break;

                case "--no-audio":
                    options.AllowAudio = false;
                    break;

                case "--no-launch-diagnostic":
                    options.AllowLaunchDiagnostic = false;
                    break;

                case "--no-reload-virtual-display":
                    options.AllowReloadVirtualDisplay = false;
                    break;

                case "--allow-public-source":
                    options.AllowPublicSource = true;
                    break;

                case "--verbose":
                case "-v":
                    options.Verbose = true;
                    break;

                case "--log":
                    options.LogFile = Next();
                    break;

                case "--name":
                    options.DisplayName = Next();
                    break;

                case "--no-discovery":
                    options.Discovery = false;
                    break;

                case "--service":
                    options.Service = true;
                    break;

                case "--service-worker":
                    options.ServiceWorker = true;
                    break;

                case "--secure-input-agent":
                    options.SecureInputAgent = true;
                    break;

                case "--install":
                    options.Install = true;
                    break;

                case "--uninstall":
                    options.Uninstall = true;
                    break;

                case "--elevated":
                    options.Elevated = true;
                    break;

                case "--no-elevate":
                    options.NoElevate = true;
                    break;

                case "--help":
                case "-h":
                    PrintHelp();
                    Environment.Exit(0);
                    break;
            }
        }

        return options;
    }

    public static void PrintHelp()
    {
        Console.WriteLine("""
            局域网远控 · 被控端

            用法：LanRemote.Agent.exe [选项]

              -p, --port <端口>      监听端口，默认 8765
              -t, --token <口令>     连接口令；不填则每次启动随机生成
                  --fps <帧率>       最大帧率 5-240，默认 60
                  --capture <模式>   auto | dxgi | gdi，默认 auto（优先 DXGI，高刷必选）
                  --bitrate <kbps>   目标码率，默认按分辨率自动计算
                  --codec <模式>     auto | h264 | hevc | raw，默认 auto（支持 HEVC 时优先 H.265）
                  --monitor <序号>   默认捕获的显示器，默认 0（主屏）
                  --ffmpeg <路径>    指定 ffmpeg.exe，默认自动查找
                  --no-encrypt       关闭 AES 加密（仅排障）
                  --no-clipboard     关闭剪贴板同步
                  --recv-dir <目录>  接收文件的保存目录（默认 下载\LanRemote）
                  --no-monitor-power 禁止控制端息屏（关闭显示器）
                  --no-mute          禁止控制端静音
                  --no-remote-quit   禁止控制端结束本进程（防止误操作）
                  --no-input         禁止控制端注入鼠标/键盘/手柄（只看画面）
                  --view-only        同 --no-input：仅观看，不可操作
                  --no-file-transfer 禁止控制端收发文件
                  --no-display-mode  禁止控制端切换显示模式（虚拟屏/改分辨率）
                  --no-self-update   禁止控制端触发被控端自更新
                  --no-audio         禁止回传被控端系统声音
                  --no-launch-diagnostic 禁止控制端启动诊断靶子（输入判层用）
                  --allow-public-source 允许公网来源连接（默认仅接受局域网/本机/组网来源，排障时再用）
                  --name <名字>      局域网发现里显示的电脑名（默认用机器名）
                  --no-discovery     不广播"我在线"（控制端就搜不到这台）

                  --install          安装为系统服务（SYSTEM、开机自启，UAC/锁屏/管理员窗口都能控）
                  --uninstall        停止并卸载系统服务
                  --no-elevate       不自动申请管理员权限，就用当前权限跑

              -v, --verbose          输出调试日志
                  --log <文件>       同时写入日志文件
              -h, --help             显示帮助
            """);
    }
}

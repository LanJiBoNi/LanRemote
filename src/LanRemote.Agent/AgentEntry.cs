using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using LanRemote.Agent;
using LanRemote.Agent.Capture;
using LanRemote.Agent.Desktop;
using LanRemote.Agent.Discovery;
using LanRemote.Agent.Encoding;
using LanRemote.Agent.Service;
using LanRemote.Agent.SystemTools;
using LanRemote.Shared;

namespace LanRemote.Agent;

/// <summary>
/// 被控端入口。放在类里而不是顶层语句，是为了让同一个 exe（LanRemote.exe）
/// 能按角色装配能力：主控端跑 WPF，被控端直接调用这里。
/// 返回值即进程退出码。
/// </summary>
public static class AgentEntry
{
    public static int Run(string[] args)
    {
        // 服务 worker 由宿主用 CREATE_NO_WINDOW 拉起，不能给它开控制台
        if (!Array.Exists(args, a => a.Contains("service-worker", StringComparison.OrdinalIgnoreCase)))
        {
            ConsoleSupport.Ensure();
        }

        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.InputEncoding = System.Text.Encoding.UTF8;
        }
        catch
        {
            // 服务模式下没有控制台，设编码会抛异常，忽略即可
        }

        // 显示提交代理：服务/worker 是 SYSTEM，CCD 的 APPLY 只认登录用户（详见 CcdSessionBridge 注释）。
        // 由 SYSTEM 侧用登录用户令牌拉起本进程，跑完一次提交就退出，不监听端口、不装服务、不提权。
        if (Array.IndexOf(args, SystemTools.CcdSessionBridge.HelperSwitch) >= 0)
        {
            return SystemTools.CcdSessionBridge.RunHelper(args);
        }

        // 只读体检：不切模式、不改配置、不监听端口，打印可 grep 的分辨率链路日志。
        // 必须在提权/服务分流之前返回，避免"只想看一份日志"却把被控端服务拉起来。
        if (Array.IndexOf(args, "--probe-display") >= 0)
        {
            return DisplayProbe.Run(args);
        }

        // 显示急救入口：断电/强杀后物理屏全黑时，用户或开机任务直接跑这一条。
        // 不连控制端、不读配置、不装服务、不提权——只做"物理屏挂回 + 虚拟屏摘下 + 物理屏设主屏"。
        if (Array.IndexOf(args, "--restore-display") >= 0)
        {
            // --force：覆盖"物理屏正常 + 有活跃会话 → 跳过"的分级（供现场人工强制）。
            return DisplaySelfHeal.RunRestoreCli(force: Array.IndexOf(args, "--force") >= 0);
        }

        var options = AgentOptions.Parse(args);

        // 身份先声明再干活：本机是被控机（MENGYAN）还是主控机，必须能从日志一眼确认，
        // 否则多机测试时最容易"连错机器、看不出错在哪"。
        Log.Info($"身份：{LanRemote.Shared.Roles.PeerRoles.DisplayName(options.Role)}（{Environment.MachineName}，端口 {options.Port}）");
        if (!string.IsNullOrEmpty(options.RoleWarning)) Log.Warn(options.RoleWarning);

        // 安全桌面的一次性点击助手：由主进程在 UAC/锁屏时拉起，绑 Winlogon 用界面自动化点按钮，
        // 干完就退出。它被桌面绑定"污染"没有关系——主进程永远不碰 SetThreadDesktop。
        if (Array.IndexOf(args, "--uia-click") >= 0)
        {
            return SecureInputAgent.RunUiaHelper(args);
        }

        // ── 服务相关的入口先分流，它们不该启动监听 ──
        if (options.Install) return ServiceInstaller.Install(args);
        if (options.Uninstall) return ServiceInstaller.Uninstall(args);

        if (options.Service)
        {
            // 服务宿主：Log 必须先就绪，SCM 拉起时没有控制台
            Log.Init(options.LogFile, "LanRemote.Agent");
            return AgentService.Run(args);
        }

        if (!options.ServiceWorker)
        {
            var state = ServiceInstaller.Query();

            if (state == ServiceInstaller.State.Running)
            {
                Console.WriteLine("被控端已作为系统服务在后台运行（SYSTEM 身份），不需要再手动启动。");
                Console.WriteLine("  卸载服务：LanRemote.Agent.exe --uninstall");
                return 0;
            }

            // 默认以管理员身份运行：普通权限下，管理员窗口、UAC 界面、锁屏全都点不动，
            // 这类"点了没反应"的投诉基本都是权限造成的。提权一次后这些都不再是问题。
            if (!ServiceInstaller.IsElevated && !options.NoElevate && !options.Elevated)
            {
                Console.WriteLine("正在以管理员身份重新启动…（会弹一次 UAC）");
                return ServiceInstaller.SelfElevate(args);
            }
        }

        RunAgent(options);
        return 0;

        static void RunAgent(AgentOptions options)
        {
            Log.Init(options.LogFile, "LanRemote.Agent");
            Log.Verbose = options.Verbose;

            // 环境自适应（探测→决策）改在**进程启动**时后台预取一次，建流时只读缓存。
            // 缺陷背景（2026-12-15 真机）：首次探测 391ms，原来是在"按下连接、正在起流"那一刻同步跑的，
            // 建流平白多等 0.4 秒。这里是独立低优先级后台线程，与控制端是否连入无关；
            // 预取没跑完时建流走"未就绪"兜底，绝不在建流路径上等探测。
            EnvAdaptation.Active.StartPrefetch();

            // 上次被强杀/蓝屏会把默认输出留在虚拟音频设备上（走不到 Dispose），
            // 这里先把默认端点拨回去，再开始干活。
            Audio.VirtualAudioRouter.RecoverStale();

            // 兜底：任何后台线程抛出未处理异常，都只记日志、不让整个被控端退出。
            // 否则一次抓屏/编码异常就会把进程带走——控制端表现为"连不上、点了没反应"，
            // 而用户只能跑到那台电脑前面手动重启。
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                try { Log.Error($"未处理异常（进程继续）：{e.ExceptionObject}"); } catch { }
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                try { Log.Error($"未观察的任务异常：{e.Exception}"); } catch { }
                e.SetObserved();
            };

            if (string.IsNullOrWhiteSpace(options.Token))
            {
                options.Token = Auth.GenerateCode(8);
            }

            if (options.ServiceWorker)
            {
                // 兜底：worker 是控制台子系统程序，一旦它的黑框出现在用户桌面上，
                // 那个窗口会成为前台窗口，把远程注入的键鼠全部接走（远程点哪都没反应）。
                // 宿主那边已经用 CREATE_NO_WINDOW 创建，这里再主动藏一次。
                HideConsoleWindow();

                Log.Info($"以服务身份运行（SYSTEM，会话内 worker，pid {Environment.ProcessId}）");
                StartWorkerHeartbeat();
            }

            // 进程一起来就先清残留，不等控制端连进来：
            // 上次被强杀（Kill/TerminateProcess）不会触发任何收尾，桌面可能还挂着虚拟屏、
            // 物理屏被摘、缩放停在远程值。用户看到的就是"没连就被拉成 2926×1646 / 界面变小"。
            //
            // 2026-12-18 现场（MENGYAN 强制关机后重启 → 物理屏全黑，用户在机器前什么都看不到）：
            // 这里必须先判"上次有没有正常收尾 / 桌面还有没有物理屏"，再决定怎么摘虚拟屏。
            // 原来的顺序是直接 DetachVirtualIfAttached（非 force）→ 被白名单挡死
            // （日志「拒绝摘虚拟屏 \\.\DISPLAY36：它是本软件的抓屏目标（白名单保护）」）→
            // 残留虚拟屏正好是上次的抓屏目标 → 一块物理屏都没挂回来 → 物理屏永远黑着。
            try
            {
                if (DisplaySelfHeal.RecoverOnStartup(out string healDetail))
                {
                    Log.Ok($"启动自愈：{healDetail}");
                }
                else if (!string.IsNullOrEmpty(healDetail))
                {
                    Log.Info(healDetail);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("启动自愈异常：" + ex.Message);
            }

            try
            {
                // 只读口径：本版本不再"按快照把缩放写回去"，只把历史快照改名并如实提示当前实读值
                DpiReading.NotifyResidualSnapshot(out string dpiResidual);
                if (!string.IsNullOrEmpty(dpiResidual)) Log.Info($"启动自检：{dpiResidual}");
                Log.Info(DpiReading.DescribeAll());
            }
            catch (Exception ex)
            {
                Log.Warn("启动自检读取缩放异常（只读）：" + ex.Message);
            }

            // 跟踪当前输入桌面：UAC / 锁屏时前台会切到 Winlogon，抓屏和注入都得跟过去
            SecureDesktop.StartWatcher();
            Log.Info($"进程权限={(ServiceInstaller.IsElevated ? "管理员" : "普通权限")}，当前输入桌面「{SecureDesktop.CurrentName}」");

            var monitors = Monitors.Enumerate();
            var ffmpegPath = Ffmpeg.Locate(options.FfmpegPath);

            // P0-B：进程一起来先把上一轮遗留的 ffmpeg 孤儿清掉。
            // 现场证据：服务名下挂了 9 个 ffmpeg（201MB×4 / 380MB / 45MB / 42MB / 17MB / 16MB，CPU 全 0），
            // 普通权限清不掉，还握着 DXGI 复制会话——不清就轮到新管道起流慢、只剩 10fps。
            // 两档判定：父==自己（本轮泄漏）＋ 父已消失且 exe 路径==我们的 ffmpeg（历史孤儿）。
            try
            {
                int swept = ChildProcessJob.SweepOrphans(ffmpegPath);
                if (swept > 0) Log.Ok($"启动自检：回收 {swept} 个遗留 ffmpeg 子进程");
            }
            catch (Exception ex)
            {
                Log.Warn("启动自检清理 ffmpeg 孤儿异常：" + ex.Message);
            }
            var addresses = GetLocalAddresses();

            if (!options.ServiceWorker) PrintBanner(options, addresses, monitors, ffmpegPath);

            if (ffmpegPath == null)
            {
                Log.Warn("未找到 ffmpeg，将使用未压缩差分通路（带宽占用高）。");
                Log.Warn(@"安装 ffmpeg 后放到 PATH，或用 --ffmpeg D:\path\ffmpeg.exe 指定。");
            }

            var server = new AgentServer(options, ffmpegPath);
            server.Start();

            BeaconService? beacon = null;
            if (options.Discovery)
            {
                beacon = new BeaconService(options);
                beacon.Start();
                Log.Ok($"局域网发现已开启：每 1 秒广播一次（电脑名「{beacon.Name}」，控制端会自动列出这台）");
            }

            Log.Ok($"监听 0.0.0.0:{options.Port}，等待控制端连接…");

            var exitEvent = new ManualResetEventSlim(false);

            if (options.ServiceWorker)
            {
                // 服务模式下没有控制台，退出由服务宿主结束进程
                exitEvent.Wait();
            }
            else
            {
                Log.Info("按 Ctrl+C 退出。");
                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;
                    exitEvent.Set();
                };

                exitEvent.Wait();
            }

            beacon?.Dispose();
            server.Stop();
            Log.Info("已退出。");
        }

        static List<string> GetLocalAddresses()
        {
            var list = new List<string>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    foreach (var info in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (info.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var text = info.Address.ToString();
                        if (text.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                        if (!list.Contains(text)) list.Add(text);
                    }
                }
            }
            catch
            {
                // 取不到就留空
            }

            if (list.Count == 0) list.Add("127.0.0.1");
            return list;
        }

        static void PrintBanner(AgentOptions options, List<string> addresses, List<MonitorInfo> monitors, string? ffmpegPath)
        {
            string token = FormatToken(options.Token);

            Console.WriteLine();
            Console.WriteLine("  ╔══════════════════════════════════════════════════╗");
            Console.WriteLine("  ║        局域网远控 · 被控端  LanRemote            ║");
            Console.WriteLine("  ╚══════════════════════════════════════════════════╝");
            Console.WriteLine();
            Console.WriteLine($"   监听端口   {options.Port}");
            Console.WriteLine($"   连 接 码   {token}");
            Console.WriteLine($"   电脑名     {(string.IsNullOrWhiteSpace(options.DisplayName) ? Environment.MachineName : options.DisplayName)}");
            Console.WriteLine($"   运行权限   {(ServiceInstaller.IsElevated ? "管理员（可控制管理员窗口）" : "普通权限（管理员窗口/UAC 点不动）")}");
            Console.WriteLine();

            foreach (var address in addresses)
            {
                Console.WriteLine($"   本机地址   {address}:{options.Port}");
                Console.WriteLine($"   连接串     {LanRemote.Shared.Discovery.BuildShareCode(address, options.Port, options.Token)}");
            }

            Console.WriteLine();
            Console.WriteLine("   显示器：");
            for (int i = 0; i < monitors.Count; i++)
            {
                Console.WriteLine($"     [{i}] {monitors[i]}");
            }

            Console.WriteLine();
            Console.WriteLine($"   编码器    {(ffmpegPath == null ? "raw（未找到 ffmpeg）" : "H.264 硬件编码（ffmpeg）")}");
            Console.WriteLine($"   最大帧率  {options.Fps} fps");
            Console.WriteLine($"   码率      {(options.BitrateKbps > 0 ? options.BitrateKbps + " kbps" : "自动")}");
            Console.WriteLine($"   加密      {(options.NoEncryption ? "已关闭" : "AES-256-CTR")}");
            Console.WriteLine();
            Console.WriteLine("   想连 UAC 弹窗、锁屏、管理员窗口都能控：LanRemote.Agent.exe --install");
            Console.WriteLine();
        }

        // worker 心跳：每 2 秒把时间戳写进 worker.hb。
        // 服务宿主（session 0）靠这个文件判断 worker 是"活着"还是"卡死了"——
        // 光看进程在不在会被 2026-12-11 01:06 那种死锁骗过去：进程还活着，但抓屏、日志、控制全都停了。
        // 把 worker 自己的控制台窗口藏起来：那个黑框一旦显示在用户桌面上，
        // 就会成为前台窗口，把远程注入的鼠标键盘全部接走，远程就"点哪都没反应"。
        static void HideConsoleWindow()
        {
            ConsoleHider.Hide();
        }

        static void StartWorkerHeartbeat()
        {
            string path = Path.Combine(AppContext.BaseDirectory, "worker.hb");
            string stopPath = Path.Combine(AppContext.BaseDirectory, "worker.stop");

            var thread = new Thread(() =>
            {
                while (true)
                {
                    // 服务宿主发的"收尾后退出"信号：正常 Stop-Service 走这里，
                    // 先把虚拟屏/关闭屏幕/缩放还原，再让进程退，避免桌面留下看不见的超级屏。
                    try
                    {
                        if (File.Exists(stopPath))
                        {
                            try { File.Delete(stopPath); } catch { }
                            Log.Info("收到服务停止信号，开始退出收尾");
                            AgentSession.RunExitCleanup("服务停止");
                            Environment.Exit(0);
                        }
                    }
                    catch
                    {
                        // 忽略：收尾失败也不能卡住心跳
                    }

                    try
                    {
                        File.WriteAllText(path, DateTime.UtcNow.Ticks.ToString());
                    }
                    catch
                    {
                        // 心跳写不进去也不影响主流程，宿主那边超时会当成卡死处理
                    }

                    Thread.Sleep(2000);
                }
            })
            {
                IsBackground = true,
                Name = "worker-heartbeat",
            };

            thread.Start();
        }

        static string FormatToken(string token)
        {
            // 先归一化（去掉连字符、转大写）再排版，否则传 "KIT-1234" 会显示成 "KIT--1234"
            string clean = new string(token.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
            if (clean.Length == 8) return $"{clean[..4]}-{clean[4..]}";
            return clean.Length > 0 ? clean : token;
        }

    }
}

/// <summary>
/// 隐藏 worker 自己的控制台窗口。
/// 顶层语句文件里不能直接写 DllImport 局部函数，所以单独放一个类型。
/// </summary>
internal static class ConsoleHider
{
    private const int SW_HIDE = 0;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public static void Hide()
    {
        try
        {
            IntPtr hwnd = GetConsoleWindow();
            if (hwnd != IntPtr.Zero) ShowWindow(hwnd, SW_HIDE);
        }
        catch
        {
            // 没有控制台（CREATE_NO_WINDOW 已经生效）时就没事可做
        }
    }
}


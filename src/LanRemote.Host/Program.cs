using System.IO;
using System.Windows;
using LanRemote.Agent;
using LanRemote.Client;
using LanRemote.Shared;
using LanRemote.Shared.Roles;

namespace LanRemote.Host;

/// <summary>
/// 唯一入口（薄壳）。LanRemote 是一个软件，主控/被控只是启动时装配的能力不同：
/// <c>--role=controller</c> 起 WPF 界面，<c>--role=controlled</c> 起被控服务（无窗口）。
/// 宿主只做身份解析与装配，控制端/被控端实现分别留在 LanRemote.Client 与 LanRemote.Agent。
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // 身份先落地：命令行 --role 优先，其次 %LOCALAPPDATA%\LanRemote\role.json，最后按机器默认。
        var profile = RoleProfile.Resolve(args, out string? warning);

        if (profile.Role == PeerRole.Controlled)
        {
            // 被控端：整条链路都不碰 WPF，直接跑 AgentEntry（与老 LanRemote.Agent.exe 同一份实现）。
            int exit = AgentEntry.Run(args);

            // --remember-role：把这次的身份写进档案，下次双击就是被控端（给 MENGYAN 那台用）
            if (Array.Exists(args, a => a.Equals("--remember-role", StringComparison.OrdinalIgnoreCase)))
            {
                profile.Save();
            }

            return exit;
        }

        try
        {
            Log.Init(Path.Combine(AppContext.BaseDirectory, "LanRemote.log"), "LanRemote");
        }
        catch
        {
            // 日志不可写不影响使用
        }

        if (!string.IsNullOrEmpty(warning)) Log.Warn(warning);
        Log.Info($"身份：{PeerRoles.DisplayName(profile.Role)}（{profile.Name}，端口 {profile.Port}，档案 {profile.Path}）");

        if (Array.Exists(args, a => a.Equals("--remember-role", StringComparison.OrdinalIgnoreCase)))
        {
            profile.Save();
        }

        try
        {
            // 上次若是崩溃/被强杀退出，任务栏可能还停在「自动隐藏」，先还原再开界面
            TaskbarAutohide.RecoverOnStartup();

            var app = new Application
            {
                ShutdownMode = ShutdownMode.OnMainWindowClose,
            };

            var window = new MainWindow();

            // --no-autoconnect：启动停在设备页，不自动连上次的电脑（多开/测试用）
            if (Array.Exists(args, a => a.Equals("--no-autoconnect", StringComparison.OrdinalIgnoreCase)))
            {
                window.SuppressAutoConnect = true;
            }

            // --click 2119,1273：连上后自动在远端画面这个流像素点按一下（桌面自动化验收用）
            int clickIndex = Array.FindIndex(args, a => a.Equals("--click", StringComparison.OrdinalIgnoreCase));
            if (clickIndex >= 0 && clickIndex + 1 < args.Length)
            {
                window.TestClickSpec = args[clickIndex + 1];
            }

            // 可选命令行种子：--mode=native|client|custom --res=WxH。仅在参数给出时覆盖
            // UI 默认输出模式/自定义分辨率；不写持久化、不改协议线格式。
            string? modeSeed = null;
            string? resSeed = null;
            foreach (var a in args)
            {
                if (a.StartsWith("--mode=", StringComparison.OrdinalIgnoreCase)) modeSeed = a["--mode=".Length..];
                else if (a.StartsWith("--res=", StringComparison.OrdinalIgnoreCase)) resSeed = a["--res=".Length..];
            }

            // 支持命令行直接连接：LanRemote.exe 192.168.1.10 8765 TEST-2345，也接受 host:port
            if (args.Length > 0 && !args[0].StartsWith("-"))
            {
                string host = args[0];
                int port = 8765;
                int index = 1;

                int colon = host.LastIndexOf(':');
                if (colon > 0 && int.TryParse(host[(colon + 1)..], out int inlinePort))
                {
                    port = inlinePort;
                    host = host[..colon];
                }

                if (index < args.Length && int.TryParse(args[index], out int argPort))
                {
                    port = argPort;
                    index++;
                }

                string? token = index < args.Length ? args[index] : null;
                int fps = index + 1 < args.Length && int.TryParse(args[index + 1], out int argFps) ? argFps : 0;
                window.Prefill(host, port, token, fps, modeSeed, resSeed);
            }

            app.Run(window);
            // 关窗退出兜底：全屏期间被关掉也要把任务栏还原
            TaskbarAutohide.Exit();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error($"启动失败：{ex}");
            MessageBox.Show(ex.ToString(), "局域网远控 · 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }
}
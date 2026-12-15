using System;
using System.IO;
using LanRemote.Shared.Roles;

namespace LanRemote.Agent;

public sealed class AgentOptions
{
	public int Port { get; set; } = 8765;


	public PeerRole Role { get; set; } = PeerRole.Controlled;


	public string? RoleWarning { get; set; }

	public string Token { get; set; } = string.Empty;


	public string? FfmpegPath { get; set; }

	public string Codec { get; set; } = "auto";


	public int Fps { get; set; } = 60;


	public string Capture { get; set; } = "auto";


	public int BitrateKbps { get; set; }

	public bool NoEncryption { get; set; }

	public int MonitorIndex { get; set; }

	public bool Verbose { get; set; }

	public bool ClipboardSync { get; set; } = true;


	public string? LogFile { get; set; }

	public bool AllowMonitorPower { get; set; } = true;


	public bool AllowMute { get; set; } = true;


	public bool AllowRemoteQuit { get; set; } = true;


	public string? ReceiveDir { get; set; }

	public string? DisplayName { get; set; }

	public bool Discovery { get; set; } = true;


	public bool Service { get; set; }

	public bool ServiceWorker { get; set; }

	public bool SecureInputAgent { get; set; }

	public bool Install { get; set; }

	public bool Uninstall { get; set; }

	public bool Elevated { get; set; }

	public bool NoElevate { get; set; }

	public string ResolveReceiveDir()
	{
		if (!string.IsNullOrWhiteSpace(ReceiveDir))
		{
			return ReceiveDir;
		}
		if (Service || ServiceWorker)
		{
			string directoryName = Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty);
			if (!string.IsNullOrWhiteSpace(directoryName))
			{
				return Path.Combine(directoryName, "recv");
			}
		}
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LanRemote");
	}

	public static AgentOptions Parse(string[] args)
	{
		string[] args2 = args;
		AgentOptions agentOptions = new AgentOptions();
		int i;
		for (i = 0; i < args2.Length; i++)
		{
			switch (args2[i].ToLowerInvariant())
			{
			case "--port":
			case "-p":
			{
				if (int.TryParse(Next(), out var result4))
				{
					agentOptions.Port = result4;
				}
				break;
			}
			case "--role":
			{
				string text2 = Next();
				if (PeerRoles.TryParse(text2, out var role))
				{
					agentOptions.Role = role;
					if (role != PeerRole.Controlled)
					{
						agentOptions.RoleWarning = "当前构建只装配了被控端能力，主控请运行 LanRemote.Client.exe";
					}
				}
				else
				{
					agentOptions.RoleWarning = "无法识别的角色 '" + text2 + "'，按被控端运行";
				}
				break;
			}
			case "-t":
			case "--token":
				agentOptions.Token = Next() ?? string.Empty;
				break;
			case "--ffmpeg":
				agentOptions.FfmpegPath = Next();
				break;
			case "--codec":
				agentOptions.Codec = (Next() ?? "auto").ToLowerInvariant();
				break;
			case "--fps":
			{
				if (int.TryParse(Next(), out var result2))
				{
					agentOptions.Fps = Math.Clamp(result2, 5, 240);
				}
				break;
			}
			case "--capture":
			{
				string text = (Next() ?? "auto").ToLowerInvariant();
				bool flag;
				switch (text)
				{
				case "auto":
				case "dxgi":
				case "gdi":
					flag = true;
					break;
				default:
					flag = false;
					break;
				}
				if (flag)
				{
					agentOptions.Capture = text;
				}
				break;
			}
			case "--bitrate":
			{
				if (int.TryParse(Next(), out var result3))
				{
					agentOptions.BitrateKbps = result3;
				}
				break;
			}
			case "--monitor":
			{
				if (int.TryParse(Next(), out var result))
				{
					agentOptions.MonitorIndex = result;
				}
				break;
			}
			case "--no-encrypt":
				agentOptions.NoEncryption = true;
				break;
			case "--no-clipboard":
				agentOptions.ClipboardSync = false;
				break;
			case "--recv-dir":
				agentOptions.ReceiveDir = Next();
				break;
			case "--no-monitor-power":
				agentOptions.AllowMonitorPower = false;
				break;
			case "--no-mute":
				agentOptions.AllowMute = false;
				break;
			case "--no-remote-quit":
				agentOptions.AllowRemoteQuit = false;
				break;
			case "-v":
			case "--verbose":
				agentOptions.Verbose = true;
				break;
			case "--log":
				agentOptions.LogFile = Next();
				break;
			case "--name":
				agentOptions.DisplayName = Next();
				break;
			case "--no-discovery":
				agentOptions.Discovery = false;
				break;
			case "--service":
				agentOptions.Service = true;
				break;
			case "--service-worker":
				agentOptions.ServiceWorker = true;
				break;
			case "--secure-input-agent":
				agentOptions.SecureInputAgent = true;
				break;
			case "--install":
				agentOptions.Install = true;
				break;
			case "--uninstall":
				agentOptions.Uninstall = true;
				break;
			case "--elevated":
				agentOptions.Elevated = true;
				break;
			case "--no-elevate":
				agentOptions.NoElevate = true;
				break;
			case "--help":
			case "-h":
				PrintHelp();
				Environment.Exit(0);
				break;
			}
		}
		return agentOptions;
		string? Next()
		{
			if (i + 1 >= args2.Length)
			{
				return null;
			}
			return args2[++i];
		}
	}

	public static void PrintHelp()
	{
		Console.WriteLine("局域网远控 · 被控端\r\n\r\n用法：LanRemote.Agent.exe [选项]\r\n\r\n  -p, --port <端口>      监听端口，默认 8765\r\n  -t, --token <口令>     连接口令；不填则每次启动随机生成\r\n      --fps <帧率>       最大帧率 5-240，默认 60\r\n      --capture <模式>   auto | dxgi | gdi，默认 auto（优先 DXGI，高刷必选）\r\n      --bitrate <kbps>   目标码率，默认按分辨率自动计算\r\n      --codec <模式>     auto | h264 | hevc | raw，默认 auto（支持 HEVC 时优先 H.265）\r\n      --monitor <序号>   默认捕获的显示器，默认 0（主屏）\r\n      --ffmpeg <路径>    指定 ffmpeg.exe，默认自动查找\r\n      --no-encrypt       关闭 AES 加密（仅排障）\r\n      --no-clipboard     关闭剪贴板同步\r\n      --recv-dir <目录>  接收文件的保存目录（默认 下载\\LanRemote）\r\n      --no-monitor-power 禁止控制端息屏（关闭显示器）\r\n      --no-mute          禁止控制端静音\r\n      --no-remote-quit   禁止控制端结束本进程（防止误操作）\r\n      --name <名字>      局域网发现里显示的电脑名（默认用机器名）\r\n      --no-discovery     不广播\"我在线\"（控制端就搜不到这台）\r\n\r\n      --install          安装为系统服务（SYSTEM、开机自启，UAC/锁屏/管理员窗口都能控）\r\n      --uninstall        停止并卸载系统服务\r\n      --no-elevate       不自动申请管理员权限，就用当前权限跑\r\n\r\n  -v, --verbose          输出调试日志\r\n      --log <文件>       同时写入日志文件\r\n  -h, --help             显示帮助");
	}
}

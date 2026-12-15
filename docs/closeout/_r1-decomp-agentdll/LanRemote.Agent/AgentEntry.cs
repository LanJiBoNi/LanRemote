using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LanRemote.Agent.Capture;
using LanRemote.Agent.Desktop;
using LanRemote.Agent.Discovery;
using LanRemote.Agent.Encoding;
using LanRemote.Agent.Service;
using LanRemote.Agent.SystemTools;
using LanRemote.Shared;
using LanRemote.Shared.Roles;

namespace LanRemote.Agent;

public static class AgentEntry
{
	public static int Run(string[] args)
	{
		if (!Array.Exists(args, (string a) => a.Contains("service-worker", StringComparison.OrdinalIgnoreCase)))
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
		}
		if (Array.IndexOf(args, "--probe-display") >= 0)
		{
			return DisplayProbe.Run(args);
		}
		AgentOptions agentOptions = AgentOptions.Parse(args);
		Log.Info($"身份：{PeerRoles.DisplayName(agentOptions.Role)}（{Environment.MachineName}，端口 {agentOptions.Port}）");
		if (!string.IsNullOrEmpty(agentOptions.RoleWarning))
		{
			Log.Warn(agentOptions.RoleWarning);
		}
		if (Array.IndexOf(args, "--uia-click") >= 0)
		{
			return SecureInputAgent.RunUiaHelper(args);
		}
		if (agentOptions.Install)
		{
			return ServiceInstaller.Install(args);
		}
		if (agentOptions.Uninstall)
		{
			return ServiceInstaller.Uninstall(args);
		}
		if (agentOptions.Service)
		{
			Log.Init(agentOptions.LogFile, "LanRemote.Agent");
			return AgentService.Run(args);
		}
		if (!agentOptions.ServiceWorker)
		{
			if (ServiceInstaller.Query() == ServiceInstaller.State.Running)
			{
				Console.WriteLine("被控端已作为系统服务在后台运行（SYSTEM 身份），不需要再手动启动。");
				Console.WriteLine("  卸载服务：LanRemote.Agent.exe --uninstall");
				return 0;
			}
			if (!ServiceInstaller.IsElevated && !agentOptions.NoElevate && !agentOptions.Elevated)
			{
				Console.WriteLine("正在以管理员身份重新启动…（会弹一次 UAC）");
				return ServiceInstaller.SelfElevate(args);
			}
		}
		RunAgent(agentOptions);
		return 0;
		static string FormatToken(string token)
		{
			string text = new string(token.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
			if (text.Length == 8)
			{
				string text2 = text.Substring(0, 4);
				string text3 = text;
				return text2 + "-" + text3.Substring(4, text3.Length - 4);
			}
			if (text.Length <= 0)
			{
				return token;
			}
			return text;
		}
		static List<string> GetLocalAddresses()
		{
			List<string> list = new List<string>();
			try
			{
				NetworkInterface[] allNetworkInterfaces = NetworkInterface.GetAllNetworkInterfaces();
				foreach (NetworkInterface networkInterface in allNetworkInterfaces)
				{
					if (networkInterface.OperationalStatus == OperationalStatus.Up && networkInterface.NetworkInterfaceType != NetworkInterfaceType.Loopback)
					{
						foreach (UnicastIPAddressInformation unicastAddress in networkInterface.GetIPProperties().UnicastAddresses)
						{
							if (unicastAddress.Address.AddressFamily == AddressFamily.InterNetwork)
							{
								string text5 = unicastAddress.Address.ToString();
								if (!text5.StartsWith("169.254.", StringComparison.Ordinal) && !list.Contains(text5))
								{
									list.Add(text5);
								}
							}
						}
					}
				}
			}
			catch
			{
			}
			if (list.Count == 0)
			{
				list.Add("127.0.0.1");
			}
			return list;
		}
		static void HideConsoleWindow()
		{
			ConsoleHider.Hide();
		}
		static void PrintBanner(AgentOptions options, List<string> addresses, List<MonitorInfo> monitors, string? ffmpegPath)
		{
			string text4 = FormatToken(options.Token);
			Console.WriteLine();
			Console.WriteLine("  ╔══════════════════════════════════════════════════╗");
			Console.WriteLine("  ║        局域网远控 · 被控端  LanRemote            ║");
			Console.WriteLine("  ╚══════════════════════════════════════════════════╝");
			Console.WriteLine();
			Console.WriteLine($"   监听端口   {options.Port}");
			Console.WriteLine("   连 接 码   " + text4);
			Console.WriteLine("   电脑名     " + (string.IsNullOrWhiteSpace(options.DisplayName) ? Environment.MachineName : options.DisplayName));
			Console.WriteLine("   运行权限   " + (ServiceInstaller.IsElevated ? "管理员（可控制管理员窗口）" : "普通权限（管理员窗口/UAC 点不动）"));
			Console.WriteLine();
			foreach (string address in addresses)
			{
				Console.WriteLine($"   本机地址   {address}:{options.Port}");
				Console.WriteLine("   连接串     " + LanRemote.Shared.Discovery.BuildShareCode(address, options.Port, options.Token));
			}
			Console.WriteLine();
			Console.WriteLine("   显示器：");
			for (int i = 0; i < monitors.Count; i++)
			{
				Console.WriteLine($"     [{i}] {monitors[i]}");
			}
			Console.WriteLine();
			Console.WriteLine("   编码器    " + ((ffmpegPath == null) ? "raw（未找到 ffmpeg）" : "H.264 硬件编码（ffmpeg）"));
			Console.WriteLine($"   最大帧率  {options.Fps} fps");
			Console.WriteLine("   码率      " + ((options.BitrateKbps > 0) ? (options.BitrateKbps + " kbps") : "自动"));
			Console.WriteLine("   加密      " + (options.NoEncryption ? "已关闭" : "AES-256-CTR"));
			Console.WriteLine();
			Console.WriteLine("   想连 UAC 弹窗、锁屏、管理员窗口都能控：LanRemote.Agent.exe --install");
			Console.WriteLine();
		}
		static void RunAgent(AgentOptions options)
		{
			Log.Init(options.LogFile, "LanRemote.Agent");
			Log.Verbose = options.Verbose;
			AppDomain.CurrentDomain.UnhandledException += delegate(object _, UnhandledExceptionEventArgs e)
			{
				try
				{
					Log.Error($"未处理异常（进程继续）：{e.ExceptionObject}");
				}
				catch
				{
				}
			};
			TaskScheduler.UnobservedTaskException += delegate(object? _, UnobservedTaskExceptionEventArgs e)
			{
				try
				{
					Log.Error($"未观察的任务异常：{e.Exception}");
				}
				catch
				{
				}
				e.SetObserved();
			};
			if (string.IsNullOrWhiteSpace(options.Token))
			{
				options.Token = Auth.GenerateCode();
			}
			if (options.ServiceWorker)
			{
				HideConsoleWindow();
				Log.Info($"以服务身份运行（SYSTEM，会话内 worker，pid {Environment.ProcessId}）");
				StartWorkerHeartbeat();
			}
			try
			{
				VirtualScreen.DetachVirtualIfAttached(out string detail);
				if (!string.IsNullOrEmpty(detail))
				{
					Log.Info("启动自检：" + detail);
				}
			}
			catch (Exception ex)
			{
				Log.Warn("启动自检摘虚拟屏异常：" + ex.Message);
			}
			try
			{
				DpiReading.NotifyResidualSnapshot(out string detail2);
				if (!string.IsNullOrEmpty(detail2))
				{
					Log.Info("启动自检：" + detail2);
				}
				Log.Info(DpiReading.DescribeAll());
			}
			catch (Exception ex2)
			{
				Log.Warn("启动自检读取缩放异常（只读）：" + ex2.Message);
			}
			SecureDesktop.StartWatcher();
			Log.Info($"进程权限={(ServiceInstaller.IsElevated ? "管理员" : "普通权限")}，当前输入桌面「{SecureDesktop.CurrentName}」");
			List<MonitorInfo> monitors2 = Monitors.Enumerate();
			string text6 = Ffmpeg.Locate(options.FfmpegPath);
			try
			{
				int num = ChildProcessJob.SweepOrphans(text6);
				if (num > 0)
				{
					Log.Ok($"启动自检：回收 {num} 个遗留 ffmpeg 子进程");
				}
			}
			catch (Exception ex3)
			{
				Log.Warn("启动自检清理 ffmpeg 孤儿异常：" + ex3.Message);
			}
			List<string> localAddresses = GetLocalAddresses();
			if (!options.ServiceWorker)
			{
				PrintBanner(options, localAddresses, monitors2, text6);
			}
			if (text6 == null)
			{
				Log.Warn("未找到 ffmpeg，将使用未压缩差分通路（带宽占用高）。");
				Log.Warn("安装 ffmpeg 后放到 PATH，或用 --ffmpeg D:\\path\\ffmpeg.exe 指定。");
			}
			AgentServer agentServer = new AgentServer(options, text6);
			agentServer.Start();
			BeaconService beaconService = null;
			if (options.Discovery)
			{
				beaconService = new BeaconService(options);
				beaconService.Start();
				Log.Ok("局域网发现已开启：每 1 秒广播一次（电脑名「" + beaconService.Name + "」，控制端会自动列出这台）");
			}
			Log.Ok($"监听 0.0.0.0:{options.Port}，等待控制端连接…");
			ManualResetEventSlim exitEvent = new ManualResetEventSlim(initialState: false);
			if (options.ServiceWorker)
			{
				exitEvent.Wait();
			}
			else
			{
				Log.Info("按 Ctrl+C 退出。");
				Console.CancelKeyPress += delegate(object? _, ConsoleCancelEventArgs e)
				{
					e.Cancel = true;
					exitEvent.Set();
				};
				exitEvent.Wait();
			}
			beaconService?.Dispose();
			agentServer.Stop();
			Log.Info("已退出。");
		}
		static void StartWorkerHeartbeat()
		{
			string path = Path.Combine(AppContext.BaseDirectory, "worker.hb");
			string stopPath = Path.Combine(AppContext.BaseDirectory, "worker.stop");
			Thread thread = new Thread((ThreadStart)delegate
			{
				while (true)
				{
					try
					{
						if (File.Exists(stopPath))
						{
							try
							{
								File.Delete(stopPath);
							}
							catch
							{
							}
							Log.Info("收到服务停止信号，开始退出收尾");
							AgentSession.RunExitCleanup("服务停止");
							Environment.Exit(0);
						}
					}
					catch
					{
					}
					try
					{
						File.WriteAllText(path, DateTime.UtcNow.Ticks.ToString());
					}
					catch
					{
					}
					Thread.Sleep(2000);
				}
			});
			thread.IsBackground = true;
			thread.Name = "worker-heartbeat";
			thread.Start();
		}
	}
}

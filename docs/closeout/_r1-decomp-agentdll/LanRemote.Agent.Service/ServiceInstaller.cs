using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace LanRemote.Agent.Service;

public static class ServiceInstaller
{
	private struct SERVICE_STATUS
	{
		public int dwServiceType;

		public int dwCurrentState;

		public int dwControlsAccepted;

		public int dwWin32ExitCode;

		public int dwServiceSpecificExitCode;

		public int dwCheckPoint;

		public int dwWaitHint;
	}

	public enum State
	{
		NotInstalled,
		Installed,
		Running
	}

	private const uint SC_MANAGER_ALL_ACCESS = 983103u;

	private const uint SC_MANAGER_CONNECT = 1u;

	private const uint SERVICE_ALL_ACCESS = 983551u;

	private const uint SERVICE_QUERY_STATUS = 4u;

	private const uint SERVICE_STOP = 32u;

	private const uint SERVICE_START = 16u;

	private const uint SERVICE_NO_CHANGE = uint.MaxValue;

	private const uint SERVICE_AUTO_START = 2u;

	private const uint SERVICE_WIN32_OWN_PROCESS = 16u;

	private const uint SERVICE_ERROR_NORMAL = 1u;

	private const uint SERVICE_CONTROL_STOP = 1u;

	private const int SERVICE_STOPPED = 1;

	private const int SERVICE_RUNNING = 4;

	public static bool IsElevated
	{
		get
		{
			try
			{
				using WindowsIdentity ntIdentity = WindowsIdentity.GetCurrent();
				return new WindowsPrincipal(ntIdentity).IsInRole(WindowsBuiltInRole.Administrator);
			}
			catch
			{
				return false;
			}
		}
	}

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint OpenSCManagerW(string? machine, string? database, uint access);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint CreateServiceW(nint manager, string name, string displayName, uint access, uint serviceType, uint startType, uint errorControl, string binPath, string? loadOrderGroup, nint tagId, string? dependencies, string? account, string? password);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint OpenServiceW(nint manager, string name, uint access);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool StartServiceW(nint service, int argCount, nint args);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool ControlService(nint service, uint control, ref SERVICE_STATUS status);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool DeleteService(nint service);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool QueryServiceStatus(nint service, ref SERVICE_STATUS status);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool ChangeServiceConfigW(nint service, uint serviceType, uint startType, uint errorControl, string? binPath, string? loadOrderGroup, nint tagId, string? dependencies, string? account, string? password, string? displayName);

	[DllImport("advapi32.dll")]
	private static extern bool CloseServiceHandle(nint handle);

	public static State Query()
	{
		nint num = OpenSCManagerW(null, null, 1u);
		if (num == IntPtr.Zero)
		{
			return State.NotInstalled;
		}
		nint num2 = IntPtr.Zero;
		try
		{
			num2 = OpenServiceW(num, "LanRemoteAgent", 4u);
			if (num2 == IntPtr.Zero)
			{
				return State.NotInstalled;
			}
			SERVICE_STATUS status = default(SERVICE_STATUS);
			if (!QueryServiceStatus(num2, ref status))
			{
				return State.Installed;
			}
			return (status.dwCurrentState != 4) ? State.Installed : State.Running;
		}
		catch
		{
			return State.NotInstalled;
		}
		finally
		{
			if (num2 != IntPtr.Zero)
			{
				CloseServiceHandle(num2);
			}
			CloseServiceHandle(num);
		}
	}

	public static int SelfElevate(string[] args)
	{
		string fileName = Environment.ProcessPath ?? string.Empty;
		ProcessStartInfo processStartInfo = new ProcessStartInfo
		{
			FileName = fileName,
			UseShellExecute = true,
			Verb = "runas"
		};
		int i;
		for (i = 0; i < args.Length; i++)
		{
			string item = args[i];
			processStartInfo.ArgumentList.Add(item);
		}
		processStartInfo.ArgumentList.Add("--elevated");
		try
		{
			using Process process = Process.Start(processStartInfo);
			if (process == null)
			{
				i = 1;
			}
			else
			{
				process.WaitForExit();
				i = process.ExitCode;
			}
		}
		catch (Exception ex)
		{
			Console.WriteLine("提权被取消或失败：" + ex.Message);
			i = 1;
		}
		return i;
	}

	public static int Install(string[] args)
	{
		if (!IsElevated)
		{
			Console.WriteLine("安装服务需要管理员权限，正在请求 UAC…");
			return SelfElevate(args.Where((string a) => !a.Equals("--install", StringComparison.OrdinalIgnoreCase)).ToArray().Append("--install")
				.ToArray());
		}
		string text = Environment.ProcessPath ?? string.Empty;
		if (!File.Exists(text))
		{
			Console.Error.WriteLine("找不到自身可执行文件");
			return 2;
		}
		Process[] processesByName = Process.GetProcessesByName("LanRemote.Agent");
		int i;
		for (i = 0; i < processesByName.Length; i++)
		{
			Process process = processesByName[i];
			if (process.Id != Environment.ProcessId)
			{
				try
				{
					process.Kill(entireProcessTree: true);
					process.WaitForExit(3000);
				}
				catch
				{
				}
			}
		}
		List<string> list = new List<string>();
		foreach (string text2 in args)
		{
			if (!text2.Equals("--install", StringComparison.OrdinalIgnoreCase) && !text2.Equals("--elevated", StringComparison.OrdinalIgnoreCase))
			{
				list.Add(text2);
			}
		}
		if (!list.Any((string a) => a.StartsWith("--log", StringComparison.OrdinalIgnoreCase)))
		{
			list.Add("--log");
			list.Add(Path.Combine(Path.GetDirectoryName(text), "agent.log"));
		}
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.Append('"').Append(text).Append('"')
			.Append(" --service");
		foreach (string item in list)
		{
			stringBuilder.Append(' ').Append(item.Contains(' ') ? ("\"" + item + "\"") : item);
		}
		nint num = OpenSCManagerW(null, null, 983103u);
		if (num == IntPtr.Zero)
		{
			Console.Error.WriteLine($"打开服务管理器失败（{Marshal.GetLastWin32Error()}）");
			return 3;
		}
		nint num2 = IntPtr.Zero;
		try
		{
			num2 = OpenServiceW(num, "LanRemoteAgent", 983551u);
			if (num2 != IntPtr.Zero)
			{
				if (!ChangeServiceConfigW(num2, uint.MaxValue, 2u, uint.MaxValue, stringBuilder.ToString(), null, IntPtr.Zero, null, null, null, null))
				{
					Console.Error.WriteLine($"更新服务配置失败（{Marshal.GetLastWin32Error()}）");
				}
				else
				{
					Console.WriteLine("服务已存在，配置已更新");
				}
				goto IL_0342;
			}
			num2 = CreateServiceW(num, "LanRemoteAgent", "LanRemote 被控端", 983551u, 16u, 2u, 1u, stringBuilder.ToString(), null, IntPtr.Zero, null, null, null);
			if (num2 != IntPtr.Zero)
			{
				Console.WriteLine("服务已创建（开机自启，LocalSystem）");
				goto IL_0342;
			}
			Console.Error.WriteLine($"创建服务失败（{Marshal.GetLastWin32Error()}）");
			i = 4;
			goto end_IL_0230;
			IL_0342:
			SERVICE_STATUS status = default(SERVICE_STATUS);
			if (QueryServiceStatus(num2, ref status) && status.dwCurrentState == 4)
			{
				ControlService(num2, 1u, ref status);
				for (int k = 0; k < 20; k++)
				{
					Thread.Sleep(250);
					if (QueryServiceStatus(num2, ref status) && status.dwCurrentState == 1)
					{
						break;
					}
				}
			}
			if (StartServiceW(num2, 0, IntPtr.Zero))
			{
				goto IL_03f9;
			}
			int lastWin32Error = Marshal.GetLastWin32Error();
			if (lastWin32Error == 1056)
			{
				goto IL_03f9;
			}
			Console.Error.WriteLine($"启动服务失败（{lastWin32Error}）");
			i = 5;
			goto end_IL_0230;
			IL_03f9:
			Console.WriteLine("服务已启动");
			goto IL_041e;
			end_IL_0230:;
		}
		finally
		{
			if (num2 != IntPtr.Zero)
			{
				CloseServiceHandle(num2);
			}
			CloseServiceHandle(num);
		}
		return i;
		IL_041e:
		AddFirewallRule(text);
		Thread.Sleep(1500);
		Console.WriteLine();
		Console.WriteLine("完成：被控端已作为系统服务在后台运行（SYSTEM 身份，开机自启，不需要再手动开）。");
		Console.WriteLine("  · UAC 确认框、登录界面、锁屏、管理员权限窗口都能抓能点");
		Console.WriteLine("  · 卸载：LanRemote.Agent.exe --uninstall");
		return 0;
	}

	public static int Uninstall(string[] args)
	{
		if (!IsElevated)
		{
			Console.WriteLine("卸载服务需要管理员权限，正在请求 UAC…");
			return SelfElevate(args.Where((string a) => !a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)).ToArray().Append("--uninstall")
				.ToArray());
		}
		nint num = OpenSCManagerW(null, null, 983103u);
		if (num == IntPtr.Zero)
		{
			Console.Error.WriteLine($"打开服务管理器失败（{Marshal.GetLastWin32Error()}）");
			return 3;
		}
		nint num2 = IntPtr.Zero;
		try
		{
			num2 = OpenServiceW(num, "LanRemoteAgent", 983551u);
			if (num2 == IntPtr.Zero)
			{
				Console.WriteLine("服务未安装");
				return 0;
			}
			SERVICE_STATUS status = default(SERVICE_STATUS);
			if (QueryServiceStatus(num2, ref status) && status.dwCurrentState == 4)
			{
				ControlService(num2, 1u, ref status);
				Thread.Sleep(1200);
			}
			if (!DeleteService(num2))
			{
				Console.Error.WriteLine($"删除服务失败（{Marshal.GetLastWin32Error()}）");
				return 4;
			}
			Console.WriteLine("服务已停止并删除");
		}
		finally
		{
			if (num2 != IntPtr.Zero)
			{
				CloseServiceHandle(num2);
			}
			CloseServiceHandle(num);
		}
		Process[] processesByName = Process.GetProcessesByName("LanRemote.Agent");
		foreach (Process process in processesByName)
		{
			if (process.Id != Environment.ProcessId)
			{
				try
				{
					process.Kill(entireProcessTree: true);
				}
				catch
				{
				}
			}
		}
		return 0;
	}

	private static void AddFirewallRule(string exe)
	{
		try
		{
			ProcessStartInfo processStartInfo = new ProcessStartInfo
			{
				FileName = "netsh",
				CreateNoWindow = true,
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};
			string[] array = new string[10]
			{
				"advfirewall",
				"firewall",
				"add",
				"rule",
				"name=LanRemote Agent",
				"dir=in",
				"action=allow",
				"program=" + exe,
				"enable=yes",
				"profile=private,domain"
			};
			foreach (string item in array)
			{
				processStartInfo.ArgumentList.Add(item);
			}
			using Process process = Process.Start(processStartInfo);
			process?.WaitForExit(5000);
		}
		catch
		{
		}
	}
}

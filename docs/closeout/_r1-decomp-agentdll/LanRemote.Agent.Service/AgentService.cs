using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LanRemote.Agent.Encoding;
using LanRemote.Shared;

namespace LanRemote.Agent.Service;

public static class AgentService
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

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct SERVICE_TABLE_ENTRY
	{
		public nint lpServiceName;

		public nint lpServiceProc;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct STARTUPINFO
	{
		public int cb;

		public string? lpReserved;

		public string? lpDesktop;

		public string? lpTitle;

		public int dwX;

		public int dwY;

		public int dwXSize;

		public int dwYSize;

		public int dwXCountChars;

		public int dwYCountChars;

		public int dwFillAttribute;

		public int dwFlags;

		public short wShowWindow;

		public short cbReserved2;

		public nint lpReserved2;

		public nint hStdInput;

		public nint hStdOutput;

		public nint hStdError;
	}

	private struct PROCESS_INFORMATION
	{
		public nint hProcess;

		public nint hThread;

		public int dwProcessId;

		public int dwThreadId;
	}

	private struct LUID
	{
		public uint LowPart;

		public int HighPart;
	}

	private struct TOKEN_PRIVILEGES
	{
		public int PrivilegeCount;

		public LUID Luid;

		public int Attributes;
	}

	private delegate void ServiceMainDelegate(int argc, nint argv);

	private delegate int HandlerExDelegate(int control, int eventType, nint eventData, nint context);

	public const string ServiceName = "LanRemoteAgent";

	public const string ServiceDisplayName = "LanRemote 被控端";

	private const int SERVICE_WIN32_OWN_PROCESS = 16;

	private const int SERVICE_ACCEPT_STOP = 1;

	private const int SERVICE_ACCEPT_SHUTDOWN = 4;

	private const int SERVICE_ACCEPT_SESSIONCHANGE = 128;

	private const int SERVICE_STOPPED = 1;

	private const int SERVICE_START_PENDING = 2;

	private const int SERVICE_STOP_PENDING = 3;

	private const int SERVICE_RUNNING = 4;

	private const int SERVICE_CONTROL_STOP = 1;

	private const int SERVICE_CONTROL_INTERROGATE = 4;

	private const int SERVICE_CONTROL_SHUTDOWN = 5;

	private const int SERVICE_CONTROL_SESSIONCHANGE = 14;

	private const uint TOKEN_ALL_ACCESS = 983551u;

	private const uint MAXIMUM_ALLOWED = 33554432u;

	private const int SecurityImpersonation = 2;

	private const int TokenPrimary = 1;

	private const int TokenSessionId = 12;

	private const uint CREATE_UNICODE_ENVIRONMENT = 1024u;

	private const uint CREATE_NEW_PROCESS_GROUP = 512u;

	private const uint CREATE_NO_WINDOW = 134217728u;

	private const int STARTF_USESHOWWINDOW = 1;

	private const short SW_HIDE = 0;

	private static readonly ManualResetEventSlim StopEvent = new ManualResetEventSlim(initialState: false);

	private static readonly ManualResetEventSlim RestartEvent = new ManualResetEventSlim(initialState: false);

	private static nint _statusHandle = IntPtr.Zero;

	private static string[] _workerArgs = Array.Empty<string>();

	private static int _workerPid;

	private const string GuardScript = "$ErrorActionPreference = 'SilentlyContinue'\r\n$log = __LOG__\r\n$svc = __SVC__\r\n$port = __PORT__\r\nfunction W($m) { \"$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $m\" | Out-File -LiteralPath $log -Append -Encoding utf8 }\r\n\r\n$healthy = $false\r\n$state = (& sc.exe query $svc | Out-String)\r\nif ($state -match 'RUNNING') {\r\n    # 只看端口有没有在 LISTEN，绝对不要去 connect：\r\n    # 被控端是单控端的，任何一次 TCP 连上来都会被当成\"新控制端接入\"，\r\n    # 把真人正在用的那条会话顶掉（之前每 2 分钟踢一次人就是这个体检查干的）。\r\n    $portOk = $false\r\n    try {\r\n        $ns = (& netstat.exe -ano | Select-String \":$port\\s+.*LISTENING\")\r\n        if ($ns) { $portOk = $true }\r\n    } catch { }\r\n\r\n    # worker 每 2 秒写一次心跳文件；120 秒没更新就是卡死了。\r\n    # 早期版本看 agent.log 的修改时间，被控端闲着没事件时日志会静默，\r\n    # 会被误判成卡死然后每小时重启两次服务（纯属自伤）。\r\n    $fresh = $false\r\n    $f = Get-Item -LiteralPath __HB__\r\n    if ($f -and ((Get-Date) - $f.LastWriteTime).TotalSeconds -lt 120) { $fresh = $true }\r\n\r\n    if ($portOk -and $fresh) { $healthy = $true } else { W \"unhealthy: port=$portOk hbFresh=$fresh\" }\r\n} else {\r\n    W \"service state not RUNNING\"\r\n}\r\n\r\nif (-not $healthy) {\r\n    & sc.exe stop $svc | Out-Null\r\n    Start-Sleep -Seconds 2\r\n    Get-Process -Name 'LanRemote.Agent' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue\r\n    Start-Sleep -Seconds 1\r\n    & sc.exe start $svc | Out-Null\r\n    Start-Sleep -Seconds 3\r\n    W \"restart attempted\"\r\n}";

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool StartServiceCtrlDispatcherW([In] SERVICE_TABLE_ENTRY[] table);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint RegisterServiceCtrlHandlerExW(string name, HandlerExDelegate handler, nint context);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool SetServiceStatus(nint handle, ref SERVICE_STATUS status);

	[DllImport("kernel32.dll")]
	private static extern int WTSGetActiveConsoleSessionId();

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool OpenProcessToken(nint process, uint access, out nint token);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool DuplicateTokenEx(nint token, uint access, nint attributes, int impersonationLevel, int tokenType, out nint newToken);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool SetTokenInformation(nint token, int infoClass, ref int info, int infoLength);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool LookupPrivilegeValueW(string? system, string name, out LUID luid);

	[DllImport("advapi32.dll", SetLastError = true)]
	private static extern bool AdjustTokenPrivileges(nint token, bool disableAll, ref TOKEN_PRIVILEGES newState, int bufferLength, nint previousState, nint returnLength);

	[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool CreateProcessAsUserW(nint token, string? appName, string commandLine, nint processAttributes, nint threadAttributes, bool inheritHandles, uint flags, nint environment, string? currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInfo);

	[DllImport("kernel32.dll")]
	private static extern nint GetCurrentProcess();

	[DllImport("kernel32.dll")]
	private static extern bool CloseHandle(nint handle);

	public static int Run(string[] originalArgs)
	{
		_workerArgs = originalArgs;
		ServiceMainDelegate serviceMainDelegate = ServiceMain;
		if (!StartServiceCtrlDispatcherW(new SERVICE_TABLE_ENTRY[2]
		{
			new SERVICE_TABLE_ENTRY
			{
				lpServiceName = Marshal.StringToHGlobalUni("LanRemoteAgent"),
				lpServiceProc = Marshal.GetFunctionPointerForDelegate(serviceMainDelegate)
			},
			new SERVICE_TABLE_ENTRY
			{
				lpServiceName = IntPtr.Zero,
				lpServiceProc = IntPtr.Zero
			}
		}))
		{
			int lastWin32Error = Marshal.GetLastWin32Error();
			Console.Error.WriteLine($"StartServiceCtrlDispatcher 失败（{lastWin32Error}）。这个入口只能由服务控制管理器调用。");
			return lastWin32Error;
		}
		GC.KeepAlive(serviceMainDelegate);
		return 0;
	}

	private static void ServiceMain(int argc, nint argv)
	{
		HandlerExDelegate handlerExDelegate = Handler;
		_statusHandle = RegisterServiceCtrlHandlerExW("LanRemoteAgent", handlerExDelegate, IntPtr.Zero);
		ReportStatus(2, 3000);
		ReportStatus(4, 0);
		Log.Ok($"服务已启动（SYSTEM，pid {Environment.ProcessId}），准备拉起会话内 worker");
		try
		{
			int num = ChildProcessJob.SweepOrphans(FfmpegLocator.Locate(null));
			if (num > 0)
			{
				Log.Ok($"服务启动自检：回收 {num} 个遗留 ffmpeg");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("服务启动清理 ffmpeg 孤儿异常：" + ex.Message);
		}
		Thread thread = new Thread(SupervisorLoop);
		thread.IsBackground = true;
		thread.Name = "worker-supervisor";
		thread.Start();
		Thread thread2 = new Thread((ThreadStart)delegate
		{
			EnsureGuardTask();
		});
		thread2.IsBackground = true;
		thread2.Name = "guard-installer";
		thread2.Start();
		StopEvent.Wait();
		Log.Info("服务收到停止请求，通知 worker 收尾后退出");
		RequestWorkerGracefulStop();
		KillWorker();
		ReportStatus(1, 0);
		GC.KeepAlive(handlerExDelegate);
	}

	private static void RequestWorkerGracefulStop(int waitMs = 8000)
	{
		if (_workerPid == 0)
		{
			return;
		}
		try
		{
			File.WriteAllText(Path.Combine(BaseDir(), "worker.stop"), DateTime.UtcNow.Ticks.ToString());
			if (Process.GetProcessById(_workerPid).WaitForExit(waitMs))
			{
				Log.Ok("worker 已收尾退出");
				_workerPid = 0;
			}
			else
			{
				Log.Warn("worker 收尾超时，转为强制结束");
			}
		}
		catch
		{
		}
	}

	private static string BaseDir()
	{
		string text = Environment.ProcessPath ?? string.Empty;
		string text2;
		if (!string.IsNullOrEmpty(text))
		{
			text2 = Path.GetDirectoryName(text);
			if (text2 == null)
			{
				return AppContext.BaseDirectory;
			}
		}
		else
		{
			text2 = AppContext.BaseDirectory;
		}
		return text2;
	}

	private static int Handler(int control, int eventType, nint eventData, nint context)
	{
		switch (control)
		{
		case 1:
		case 5:
			ReportStatus(3, 5000);
			StopEvent.Set();
			return 0;
		case 4:
			ReportStatus(4, 0);
			return 0;
		case 14:
			if (((uint)(eventType - 1) <= 1u || (uint)(eventType - 5) <= 3u) ? true : false)
			{
				Log.Info($"会话变化（事件 {eventType}），worker 将重建");
				RestartEvent.Set();
			}
			return 0;
		default:
			return 0;
		}
	}

	private static void ReportStatus(int state, int waitHint)
	{
		if (_statusHandle != IntPtr.Zero)
		{
			SERVICE_STATUS sERVICE_STATUS = default(SERVICE_STATUS);
			sERVICE_STATUS.dwServiceType = 16;
			sERVICE_STATUS.dwCurrentState = state;
			sERVICE_STATUS.dwControlsAccepted = ((state == 4) ? 133 : 0);
			sERVICE_STATUS.dwWin32ExitCode = 0;
			sERVICE_STATUS.dwWaitHint = waitHint;
			SERVICE_STATUS status = sERVICE_STATUS;
			SetServiceStatus(_statusHandle, ref status);
		}
	}

	private static void SupervisorLoop()
	{
		while (!StopEvent.IsSet)
		{
			try
			{
				int num = WTSGetActiveConsoleSessionId();
				if (num == -1 || num == 0)
				{
					Thread.Sleep(1000);
					continue;
				}
				KillWorker();
				RestartEvent.Reset();
				if (LaunchWorker(num))
				{
					WaitWorker();
				}
			}
			catch (Exception ex)
			{
				Log.Error("worker 守护异常：" + ex.Message);
				Thread.Sleep(2000);
			}
		}
	}

	private static void WaitWorker()
	{
		long num = 0L;
		while (!StopEvent.IsSet && !RestartEvent.IsSet)
		{
			if (_workerPid != 0)
			{
				try
				{
					if (Process.GetProcessById(_workerPid).HasExited)
					{
						break;
					}
				}
				catch
				{
					break;
				}
				long tickCount = Environment.TickCount64;
				if (tickCount - num >= 10000)
				{
					num = tickCount;
					if (IsWorkerStuck())
					{
						Log.Error("worker 心跳停了 60 秒以上（疑似死锁），强制结束并重建");
						KillWorker();
						break;
					}
				}
			}
			Thread.Sleep(500);
		}
	}

	private static bool IsWorkerStuck()
	{
		try
		{
			string text = Environment.ProcessPath ?? string.Empty;
			string path = Path.Combine(string.IsNullOrEmpty(text) ? AppContext.BaseDirectory : (Path.GetDirectoryName(text) ?? AppContext.BaseDirectory), "worker.hb");
			if (!File.Exists(path))
			{
				return false;
			}
			return (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalSeconds > 60.0;
		}
		catch
		{
			return false;
		}
	}

	private static bool LaunchWorker(int session)
	{
		string text = Environment.ProcessPath ?? string.Empty;
		if (string.IsNullOrEmpty(text) || !File.Exists(text))
		{
			Log.Error("找不到自身可执行文件，无法拉起 worker");
			return false;
		}
		string text2 = Path.GetDirectoryName(text) ?? AppContext.BaseDirectory;
		try
		{
			File.Delete(Path.Combine(text2, "worker.stop"));
		}
		catch
		{
		}
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.Append('"').Append(text).Append('"')
			.Append(" --service-worker");
		string[] workerArgs = _workerArgs;
		foreach (string text3 in workerArgs)
		{
			if (!text3.Equals("--service", StringComparison.OrdinalIgnoreCase))
			{
				stringBuilder.Append(' ').Append(text3.Contains(' ') ? ("\"" + text3 + "\"") : text3);
			}
		}
		nint token = IntPtr.Zero;
		nint newToken = IntPtr.Zero;
		try
		{
			if (!OpenProcessToken(GetCurrentProcess(), 983551u, out token))
			{
				Log.Error($"打开自身令牌失败（{Marshal.GetLastWin32Error()}）");
				return false;
			}
			if (!DuplicateTokenEx(token, 33554432u, IntPtr.Zero, 2, 1, out newToken))
			{
				Log.Error($"复制令牌失败（{Marshal.GetLastWin32Error()}）");
				return false;
			}
			EnablePrivilege(newToken, "SeTcbPrivilege");
			int info = session;
			if (!SetTokenInformation(newToken, 12, ref info, 4))
			{
				Log.Error($"把令牌切到会话 {session} 失败（{Marshal.GetLastWin32Error()}）");
				return false;
			}
			STARTUPINFO sTARTUPINFO = default(STARTUPINFO);
			sTARTUPINFO.cb = Marshal.SizeOf<STARTUPINFO>();
			sTARTUPINFO.lpDesktop = "winsta0\\default";
			sTARTUPINFO.dwFlags = 1;
			sTARTUPINFO.wShowWindow = 0;
			STARTUPINFO startupInfo = sTARTUPINFO;
			if (!CreateProcessAsUserW(newToken, text, stringBuilder.ToString(), IntPtr.Zero, IntPtr.Zero, inheritHandles: false, 134219264u, IntPtr.Zero, text2, ref startupInfo, out var processInfo))
			{
				Log.Error($"在会话 {session} 拉起 worker 失败（{Marshal.GetLastWin32Error()}）");
				return false;
			}
			_workerPid = processInfo.dwProcessId;
			CloseHandle(processInfo.hThread);
			CloseHandle(processInfo.hProcess);
			Log.Ok($"worker 已拉起：pid {_workerPid}，会话 {session}，SYSTEM 身份");
			return true;
		}
		catch (Exception ex)
		{
			Log.Error("拉起 worker 异常：" + ex.Message);
			return false;
		}
		finally
		{
			if (newToken != IntPtr.Zero)
			{
				CloseHandle(newToken);
			}
			if (token != IntPtr.Zero)
			{
				CloseHandle(token);
			}
		}
	}

	private static void EnablePrivilege(nint token, string name)
	{
		if (LookupPrivilegeValueW(null, name, out var luid))
		{
			TOKEN_PRIVILEGES tOKEN_PRIVILEGES = default(TOKEN_PRIVILEGES);
			tOKEN_PRIVILEGES.PrivilegeCount = 1;
			tOKEN_PRIVILEGES.Luid = luid;
			tOKEN_PRIVILEGES.Attributes = 2;
			TOKEN_PRIVILEGES newState = tOKEN_PRIVILEGES;
			AdjustTokenPrivileges(token, disableAll: false, ref newState, 0, IntPtr.Zero, IntPtr.Zero);
		}
	}

	private static void EnsureGuardTask()
	{
		try
		{
			string text = Environment.ProcessPath ?? string.Empty;
			string path = (string.IsNullOrEmpty(text) ? AppContext.BaseDirectory : (Path.GetDirectoryName(text) ?? AppContext.BaseDirectory));
			int num = 8765;
			string value = Path.Combine(path, "agent.log");
			for (int i = 0; i < _workerArgs.Length; i++)
			{
				if (_workerArgs[i] == "--port" && i + 1 < _workerArgs.Length && int.TryParse(_workerArgs[i + 1], out var result))
				{
					num = result;
				}
				if (_workerArgs[i] == "--log" && i + 1 < _workerArgs.Length)
				{
					value = _workerArgs[i + 1];
				}
			}
			string text2 = Path.Combine(path, "guard.ps1");
			string contents = "$ErrorActionPreference = 'SilentlyContinue'\r\n$log = __LOG__\r\n$svc = __SVC__\r\n$port = __PORT__\r\nfunction W($m) { \"$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $m\" | Out-File -LiteralPath $log -Append -Encoding utf8 }\r\n\r\n$healthy = $false\r\n$state = (& sc.exe query $svc | Out-String)\r\nif ($state -match 'RUNNING') {\r\n    # 只看端口有没有在 LISTEN，绝对不要去 connect：\r\n    # 被控端是单控端的，任何一次 TCP 连上来都会被当成\"新控制端接入\"，\r\n    # 把真人正在用的那条会话顶掉（之前每 2 分钟踢一次人就是这个体检查干的）。\r\n    $portOk = $false\r\n    try {\r\n        $ns = (& netstat.exe -ano | Select-String \":$port\\s+.*LISTENING\")\r\n        if ($ns) { $portOk = $true }\r\n    } catch { }\r\n\r\n    # worker 每 2 秒写一次心跳文件；120 秒没更新就是卡死了。\r\n    # 早期版本看 agent.log 的修改时间，被控端闲着没事件时日志会静默，\r\n    # 会被误判成卡死然后每小时重启两次服务（纯属自伤）。\r\n    $fresh = $false\r\n    $f = Get-Item -LiteralPath __HB__\r\n    if ($f -and ((Get-Date) - $f.LastWriteTime).TotalSeconds -lt 120) { $fresh = $true }\r\n\r\n    if ($portOk -and $fresh) { $healthy = $true } else { W \"unhealthy: port=$portOk hbFresh=$fresh\" }\r\n} else {\r\n    W \"service state not RUNNING\"\r\n}\r\n\r\nif (-not $healthy) {\r\n    & sc.exe stop $svc | Out-Null\r\n    Start-Sleep -Seconds 2\r\n    Get-Process -Name 'LanRemote.Agent' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue\r\n    Start-Sleep -Seconds 1\r\n    & sc.exe start $svc | Out-Null\r\n    Start-Sleep -Seconds 3\r\n    W \"restart attempted\"\r\n}".Replace("__LOG__", Quoted(Path.Combine(path, "guard.log"))).Replace("__SVC__", Quoted("LanRemoteAgent")).Replace("__HB__", Quoted(Path.Combine(path, "worker.hb")))
				.Replace("__AGENTLOG__", Quoted(value))
				.Replace("__PORT__", num.ToString());
			File.WriteAllText(text2, contents, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			string value2 = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell\\v1.0\\powershell.exe");
			string text3 = $"\"{value2}\" -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{text2}\"";
			string text4 = RunTool("schtasks.exe", "/Create /TN LanRemoteGuard /TR \"" + text3 + "\" /SC MINUTE /MO 2 /RU SYSTEM /RL HIGHEST /F", 15000);
			if (text4.Contains("成功", StringComparison.OrdinalIgnoreCase) || text4.Contains("SUCCESS", StringComparison.OrdinalIgnoreCase))
			{
				Log.Ok("自愈守护任务已就绪：LanRemoteGuard（每 2 分钟体检，卡死自动重启服务）");
			}
			else
			{
				Log.Warn("自愈守护任务可能没装上：" + text4.Trim());
			}
		}
		catch (Exception ex)
		{
			Log.Warn("安装自愈守护任务失败：" + ex.Message);
		}
	}

	private static string Quoted(string value)
	{
		return "'" + value.Replace("'", "''") + "'";
	}

	private static string RunTool(string file, string args, int timeoutMs)
	{
		try
		{
			using Process process = Process.Start(new ProcessStartInfo(file, args)
			{
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true
			});
			if (process == null)
			{
				return "无法启动进程";
			}
			string result = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
			if (!process.WaitForExit(timeoutMs))
			{
				try
				{
					process.Kill(entireProcessTree: true);
				}
				catch
				{
				}
			}
			return result;
		}
		catch (Exception ex)
		{
			return "执行失败：" + ex.Message;
		}
	}

	private static void KillWorker()
	{
		if (_workerPid == 0)
		{
			return;
		}
		try
		{
			Process processById = Process.GetProcessById(_workerPid);
			processById.Kill();
			if (!processById.WaitForExit(3000))
			{
				Log.Warn("worker 3 秒内没有退出，强制结束整棵进程树");
				try
				{
					processById.Kill(entireProcessTree: true);
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		_workerPid = 0;
		try
		{
			string text = Environment.ProcessPath ?? string.Empty;
			string path = (string.IsNullOrEmpty(text) ? AppContext.BaseDirectory : (Path.GetDirectoryName(text) ?? AppContext.BaseDirectory));
			File.Delete(Path.Combine(path, "worker.hb"));
			File.Delete(Path.Combine(path, "worker.stop"));
		}
		catch
		{
		}
	}
}

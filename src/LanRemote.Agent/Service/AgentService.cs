using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LanRemote.Agent.Encoding;
using LanRemote.Shared;

namespace LanRemote.Agent.Service;

/// <summary>
/// Windows 服务宿主（自己跟 SCM 对话，不依赖 ServiceBase / 额外 NuGet 包）。
///
/// 为什么要服务：UAC 确认框、登录界面、锁屏都在安全桌面（Winlogon）上，
/// 普通权限进程连那块桌面的句柄都拿不到。只有 LocalSystem 才有权限。
///
/// 但服务本身跑在 Session 0，抓不到用户桌面，所以它只干一件事：
/// 以 SYSTEM 身份、把会话内 worker（就是正常的 Agent）拉起到当前登录会话的桌面上，
/// 然后盯着它——崩了重启、切换用户重启、服务停止时收尸。
///
/// 于是链路变成：
///   服务(LocalSystem, Session 0)
///     └─ worker(SYSTEM, Session 1, WinSta0\Default)  ← 抓屏 / 注入 / 监听端口都在这
/// </summary>
public static class AgentService
{
    public const string ServiceName = "LanRemoteAgent";
    public const string ServiceDisplayName = "LanRemote 被控端";

    private const int SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const int SERVICE_ACCEPT_STOP = 0x00000001;
    private const int SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    private const int SERVICE_ACCEPT_SESSIONCHANGE = 0x00000080;

    private const int SERVICE_STOPPED = 1;
    private const int SERVICE_START_PENDING = 2;
    private const int SERVICE_STOP_PENDING = 3;
    private const int SERVICE_RUNNING = 4;

    private const int SERVICE_CONTROL_STOP = 1;
    private const int SERVICE_CONTROL_INTERROGATE = 4;
    private const int SERVICE_CONTROL_SHUTDOWN = 5;
    private const int SERVICE_CONTROL_SESSIONCHANGE = 0x0E;

    private const uint TOKEN_ALL_ACCESS = 0xF01FF;
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const int TokenSessionId = 12;

    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    // 关键：worker 是控制台程序，不加这个标志它会在用户桌面上弹一个黑框，
    // 而且那个黑框会变成前台窗口，把远程注入的键鼠全部吃走 ——
    // 表现就是"桌面上点得动、游戏/正常窗口里点不动、键鼠像没反应"。
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const short SW_HIDE = 0;

    [StructLayout(LayoutKind.Sequential)]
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
        public IntPtr lpServiceName;
        public IntPtr lpServiceProc;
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
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public int PrivilegeCount;
        public LUID Luid;
        public int Attributes;
    }

    private delegate void ServiceMainDelegate(int argc, IntPtr argv);
    private delegate int HandlerExDelegate(int control, int eventType, IntPtr eventData, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceCtrlDispatcherW([In] SERVICE_TABLE_ENTRY[] table);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(string name, HandlerExDelegate handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr handle, ref SERVICE_STATUS status);

    [DllImport("kernel32.dll")]
    private static extern int WTSGetActiveConsoleSessionId();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes,
        int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr token, int infoClass, ref int info, int infoLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState,
        int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string? appName, string commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment,
        string? currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInfo);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static readonly ManualResetEventSlim StopEvent = new(false);
    private static readonly ManualResetEventSlim RestartEvent = new(false);
    private static IntPtr _statusHandle = IntPtr.Zero;
    private static string[] _workerArgs = Array.Empty<string>();
    private static int _workerPid;

    /// <summary>由 SCM 调起的入口；阻塞到服务停止。</summary>
    public static int Run(string[] originalArgs)
    {
        _workerArgs = originalArgs;

        var mainDelegate = new ServiceMainDelegate(ServiceMain);
        var table = new[]
        {
            new SERVICE_TABLE_ENTRY
            {
                lpServiceName = Marshal.StringToHGlobalUni(ServiceName),
                lpServiceProc = Marshal.GetFunctionPointerForDelegate(mainDelegate),
            },
            new SERVICE_TABLE_ENTRY { lpServiceName = IntPtr.Zero, lpServiceProc = IntPtr.Zero },
        };

        if (!StartServiceCtrlDispatcherW(table))
        {
            int err = Marshal.GetLastWin32Error();
            Console.Error.WriteLine($"StartServiceCtrlDispatcher 失败（{err}）。这个入口只能由服务控制管理器调用。");
            return err;
        }

        GC.KeepAlive(mainDelegate);
        return 0;
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        var handler = new HandlerExDelegate(Handler);
        _statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, handler, IntPtr.Zero);

        ReportStatus(SERVICE_START_PENDING, 3000);
        ReportStatus(SERVICE_RUNNING, 0);

        Log.Ok($"服务已启动（SYSTEM，pid {Environment.ProcessId}），准备拉起会话内 worker");

        // P0-B：服务启动这一路径也要清孤儿 ffmpeg。
        // 服务被 Stop/重启时上一轮的 worker 与 ffmpeg 可能还在（强杀不触发任何收尾），
        // 不清的话它们会一直握着 DXGI 复制会话。
        // 服务是 SYSTEM：能读别的进程的 MainModule，所以"父已消失 + exe 是我们的 ffmpeg"这一档在这里才真正生效。
        try
        {
            string? ffmpeg = FfmpegLocator.Locate(null);
            int swept = ChildProcessJob.SweepOrphans(ffmpeg);
            if (swept > 0) Log.Ok($"服务启动自检：回收 {swept} 个遗留 ffmpeg");
        }
        catch (Exception ex)
        {
            Log.Warn("服务启动清理 ffmpeg 孤儿异常：" + ex.Message);
        }

        var supervisor = new Thread(SupervisorLoop)
        {
            IsBackground = true,
            Name = "worker-supervisor",
        };
        supervisor.Start();

        // 自愈守护：每 2 分钟由 SYSTEM 计划任务体检一次（服务卡死/没起来都能拉回来）。
        // 有了它，服务再卡死也不用人工点 UAC 来 sc start。
        var guard = new Thread(() => EnsureGuardTask())
        {
            IsBackground = true,
            Name = "guard-installer",
        };
        guard.Start();

        StopEvent.Wait();

        Log.Info("服务收到停止请求，通知 worker 收尾后退出");
        RequestWorkerGracefulStop();
        KillWorker();
        ReportStatus(SERVICE_STOPPED, 0);
        GC.KeepAlive(handler);
    }

    /// <summary>
    /// 停服务前先给 worker 一个"体面退出"的机会：写 worker.stop 让它把虚拟屏、关闭屏幕、系统缩放还原，
    /// 超时才硬杀。硬杀会把桌面留在"超级屏挂在上面但没信号"的状态（关屏不还原就是这么来的）。
    /// </summary>
    private static void RequestWorkerGracefulStop(int waitMs = 8000)
    {
        if (_workerPid == 0) return;
        try
        {
            string dir = BaseDir();
            File.WriteAllText(Path.Combine(dir, "worker.stop"), DateTime.UtcNow.Ticks.ToString());
            var process = Process.GetProcessById(_workerPid);
            if (process.WaitForExit(waitMs))
            {
                Log.Ok("worker 已收尾退出");
                _workerPid = 0;
                return;
            }

            Log.Warn("worker 收尾超时，转为强制结束");
        }
        catch
        {
            // 进程已经自己退了
        }
    }

    private static string BaseDir()
    {
        string exe = Environment.ProcessPath ?? string.Empty;
        return string.IsNullOrEmpty(exe) ? AppContext.BaseDirectory : (Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory);
    }

    private static int Handler(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                ReportStatus(SERVICE_STOP_PENDING, 5000);
                StopEvent.Set();
                return 0;

            case SERVICE_CONTROL_INTERROGATE:
                ReportStatus(SERVICE_RUNNING, 0);
                return 0;

            case SERVICE_CONTROL_SESSIONCHANGE:
                // 登录/注销/切换用户/锁屏解锁：worker 绑的是旧会话的桌面，必须重建
                // 1=console connect 2=console disconnect 5=logon 6=logoff 7=lock 8=unlock
                if (eventType is 1 or 2 or 5 or 6 or 7 or 8)
                {
                    Log.Info($"会话变化（事件 {eventType}），worker 将重建");
                    RestartEvent.Set();
                }

                return 0;
        }

        return 0;
    }

    private static void ReportStatus(int state, int waitHint)
    {
        if (_statusHandle == IntPtr.Zero) return;

        var status = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = state == SERVICE_RUNNING
                ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_SESSIONCHANGE
                : 0,
            dwWin32ExitCode = 0,
            dwWaitHint = waitHint,
        };

        SetServiceStatus(_statusHandle, ref status);
    }

    private static void SupervisorLoop()
    {
        while (!StopEvent.IsSet)
        {
            try
            {
                int session = WTSGetActiveConsoleSessionId();
                if (session == -1 || session == 0)
                {
                    // 没有已登录的交互会话（刚开机还没人登录）：等
                    Thread.Sleep(1000);
                    continue;
                }

                KillWorker();
                RestartEvent.Reset();

                if (LaunchWorker(session))
                {
                    WaitWorker();
                }
            }
            catch (Exception ex)
            {
                Log.Error($"worker 守护异常：{ex.Message}");
                Thread.Sleep(2000);
            }
        }
    }

    private static void WaitWorker()
    {
        long lastCheck = 0;
        while (!StopEvent.IsSet && !RestartEvent.IsSet)
        {
            if (_workerPid != 0)
            {
                try
                {
                    var process = Process.GetProcessById(_workerPid);
                    if (process.HasExited) break;
                }
                catch
                {
                    break; // 进程已经没了
                }

                // 进程还在 ≠ 还能干活。worker 死锁时进程活着、端口还听着，
                // 但抓屏/日志/控制全停（2026-12-11 01:06 就是这种），只能靠心跳文件识破。
                long now = Environment.TickCount64;
                if (now - lastCheck >= 10_000)
                {
                    lastCheck = now;
                    if (IsWorkerStuck())
                    {
                        Log.Error("worker 心跳停了 60 秒以上（疑似死锁），强制结束并重建");
                        KillWorker();
                        return;
                    }
                }
            }

            Thread.Sleep(500);
        }
    }

    /// <summary>worker 心跳文件超过 60 秒没更新就算卡死；文件还没生成时不判死（刚启动）。</summary>
    private static bool IsWorkerStuck()
    {
        try
        {
            string exe = Environment.ProcessPath ?? string.Empty;
            string dir = string.IsNullOrEmpty(exe)
                ? AppContext.BaseDirectory
                : (Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory);
            string hb = Path.Combine(dir, "worker.hb");

            if (!File.Exists(hb)) return false;
            return (DateTime.UtcNow - File.GetLastWriteTimeUtc(hb)).TotalSeconds > 60;
        }
        catch
        {
            return false;
        }
    }

    private static bool LaunchWorker(int session)
    {
        string exe = Environment.ProcessPath ?? string.Empty;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            Log.Error("找不到自身可执行文件，无法拉起 worker");
            return false;
        }

        string workDir = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;

        // 上一次停服务可能留下 worker.stop（比如 worker 没撑到处理就退出了）：
        // 不清掉的话，新 worker 起来两秒内就会自己退出，服务看上去"起来了但没画面"。
        try { File.Delete(Path.Combine(workDir, "worker.stop")); } catch { }

        var cmd = new StringBuilder();
        cmd.Append('"').Append(exe).Append('"').Append(" --service-worker");
        foreach (string arg in _workerArgs)
        {
            if (arg.Equals("--service", StringComparison.OrdinalIgnoreCase)) continue;
            cmd.Append(' ').Append(arg.Contains(' ') ? $"\"{arg}\"" : arg);
        }

        IntPtr token = IntPtr.Zero;
        IntPtr sessionToken = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ALL_ACCESS, out token))
            {
                Log.Error($"打开自身令牌失败（{Marshal.GetLastWin32Error()}）");
                return false;
            }

            if (!DuplicateTokenEx(token, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out sessionToken))
            {
                Log.Error($"复制令牌失败（{Marshal.GetLastWin32Error()}）");
                return false;
            }

            EnablePrivilege(sessionToken, "SeTcbPrivilege");

            int sid = session;
            if (!SetTokenInformation(sessionToken, TokenSessionId, ref sid, sizeof(int)))
            {
                Log.Error($"把令牌切到会话 {session} 失败（{Marshal.GetLastWin32Error()}）");
                return false;
            }

            var startup = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
                // 双保险：就算 CREATE_NO_WINDOW 被忽略，也让窗口以隐藏状态创建
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = SW_HIDE,
            };

            if (!CreateProcessAsUserW(sessionToken, exe, cmd.ToString(), IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW, IntPtr.Zero, workDir,
                    ref startup, out PROCESS_INFORMATION info))
            {
                Log.Error($"在会话 {session} 拉起 worker 失败（{Marshal.GetLastWin32Error()}）");
                return false;
            }

            _workerPid = info.dwProcessId;
            CloseHandle(info.hThread);
            CloseHandle(info.hProcess);
            Log.Ok($"worker 已拉起：pid {_workerPid}，会话 {session}，SYSTEM 身份");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"拉起 worker 异常：{ex.Message}");
            return false;
        }
        finally
        {
            if (sessionToken != IntPtr.Zero) CloseHandle(sessionToken);
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    private static void EnablePrivilege(IntPtr token, string name)
    {
        if (!LookupPrivilegeValueW(null, name, out LUID luid)) return;

        var privileges = new TOKEN_PRIVILEGES
        {
            PrivilegeCount = 1,
            Luid = luid,
            Attributes = 0x00000002, // SE_PRIVILEGE_ENABLED
        };

        AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// 装一个"自愈守护"计划任务（SYSTEM 身份、每 2 分钟一次）：
    /// 服务没起来 / 端口不应答 / 日志 5 分钟没动静（典型卡死），就 sc stop + 杀残留 + sc start。
    /// 这样服务卡死不再需要人工点 UAC 才能救回来，自更新也不会因为这一步卡住。
    /// </summary>
    private static void EnsureGuardTask()
    {
        try
        {
            string exe = Environment.ProcessPath ?? string.Empty;
            string dir = string.IsNullOrEmpty(exe)
                ? AppContext.BaseDirectory
                : (Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory);

            int port = 8765;
            string agentLog = Path.Combine(dir, "agent.log");
            for (int i = 0; i < _workerArgs.Length; i++)
            {
                if (_workerArgs[i] == "--port" && i + 1 < _workerArgs.Length && int.TryParse(_workerArgs[i + 1], out int p)) port = p;
                if (_workerArgs[i] == "--log" && i + 1 < _workerArgs.Length) agentLog = _workerArgs[i + 1];
            }

            string ps1 = Path.Combine(dir, "guard.ps1");
            string body = GuardScript
                .Replace("__LOG__", Quoted(Path.Combine(dir, "guard.log")))
                .Replace("__SVC__", Quoted(ServiceName))
                .Replace("__HB__", Quoted(Path.Combine(dir, "worker.hb")))
                .Replace("__AGENTLOG__", Quoted(agentLog))
                .Replace("__EXE__", Quoted(exe))
                .Replace("__PORT__", port.ToString());

            File.WriteAllText(ps1, body, new UTF8Encoding(false));

            string ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            string action = $"\"{ps}\" -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ps1}\"";
            string result = RunTool("schtasks.exe",
                $"/Create /TN LanRemoteGuard /TR \"{action}\" /SC MINUTE /MO 2 /RU SYSTEM /RL HIGHEST /F", 15000);

            if (result.Contains("成功", StringComparison.OrdinalIgnoreCase) || result.Contains("SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                Log.Ok("自愈守护任务已就绪：LanRemoteGuard（每 2 分钟体检，卡死自动重启服务）");
            }
            else
            {
                Log.Warn($"自愈守护任务可能没装上：{result.Trim()}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"安装自愈守护任务失败：{ex.Message}");
        }
    }

    private static string Quoted(string value) => "'" + value.Replace("'", "''") + "'";

    private static string RunTool(string file, string args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi);
            if (proc == null) return "无法启动进程";

            string output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(true); } catch { }
            }

            return output;
        }
        catch (Exception ex)
        {
            return "执行失败：" + ex.Message;
        }
    }

    /// <summary>体检脚本（纯 ASCII，避免 Windows PowerShell 读中文乱码）。</summary>
    private const string GuardScript = """
$ErrorActionPreference = 'SilentlyContinue'
$log = __LOG__
$svc = __SVC__
$port = __PORT__
function W($m) { "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $m" | Out-File -LiteralPath $log -Append -Encoding utf8 }

$healthy = $false
$state = (& sc.exe query $svc | Out-String)
if ($state -match 'RUNNING') {
    # 只看端口有没有在 LISTEN，绝对不要去 connect：
    # 被控端是单控端的，任何一次 TCP 连上来都会被当成"新控制端接入"，
    # 把真人正在用的那条会话顶掉（之前每 2 分钟踢一次人就是这个体检查干的）。
    $portOk = $false
    try {
        $ns = (& netstat.exe -ano | Select-String ":$port\s+.*LISTENING")
        if ($ns) { $portOk = $true }
    } catch { }

    # worker 每 2 秒写一次心跳文件；120 秒没更新就是卡死了。
    # 早期版本看 agent.log 的修改时间，被控端闲着没事件时日志会静默，
    # 会被误判成卡死然后每小时重启两次服务（纯属自伤）。
    $fresh = $false
    $f = Get-Item -LiteralPath __HB__
    if ($f -and ((Get-Date) - $f.LastWriteTime).TotalSeconds -lt 120) { $fresh = $true }

    if ($portOk -and $fresh) { $healthy = $true } else { W "unhealthy: port=$portOk hbFresh=$fresh" }
} else {
    W "service state not RUNNING"
}

if (-not $healthy) {
    # First path taken after a power loss: restore the physical panel BEFORE restarting the
    # service. Without this the box can come back with every panel detached (virtual screen
    # left in the topology) and the user sees a black screen with a perfectly healthy service.
    $rd = (& __EXE__ --restore-display 2>&1 | Out-String).Trim()
    W "restore-display: exit=$LASTEXITCODE $rd"
    & sc.exe stop $svc | Out-Null
    Start-Sleep -Seconds 2
    Get-Process -Name 'LanRemote.Agent' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
    & sc.exe start $svc | Out-Null
    Start-Sleep -Seconds 3
    W "restart attempted"
}
""";

    private static void KillWorker()
    {
        if (_workerPid == 0) return;
        try
        {
            var process = Process.GetProcessById(_workerPid);
            // 只杀 worker 自身，绝对不要 Kill(true)：
            // 自更新脚本是 worker 的子进程，整棵树一起杀会把"覆盖 + sc start"的执行者也带走，
            // 服务就永久停在 STOPPED（2026-12-11 00:51 的事故就是这么来的）。
            process.Kill();
            if (!process.WaitForExit(3000))
            {
                Log.Warn("worker 3 秒内没有退出，强制结束整棵进程树");
                try { process.Kill(true); } catch { }
            }
        }
        catch
        {
            // 已经退出
        }

        _workerPid = 0;

        // 心跳文件清掉，否则新 worker 刚起来时读到旧的旧时间戳会误判成卡死
        try
        {
            string exe = Environment.ProcessPath ?? string.Empty;
            string dir = string.IsNullOrEmpty(exe)
                ? AppContext.BaseDirectory
                : (Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory);
            File.Delete(Path.Combine(dir, "worker.hb"));
            File.Delete(Path.Combine(dir, "worker.stop"));
        }
        catch
        {
            // 忽略
        }
    }
}

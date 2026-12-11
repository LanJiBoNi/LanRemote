using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LanRemote.Agent.Service;

/// <summary>把被控端装成 / 卸载成 Windows 服务（需要管理员）。</summary>
public static class ServiceInstaller
{
    private const uint SC_MANAGER_ALL_ACCESS = 0xF003F;
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_ALL_ACCESS = 0xF01FF;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    private const uint SERVICE_AUTO_START = 0x00000002;
    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_ERROR_NORMAL = 0x00000001;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;

    private const int SERVICE_STOPPED = 1;
    private const int SERVICE_RUNNING = 4;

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

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateServiceW(IntPtr manager, string name, string displayName, uint access,
        uint serviceType, uint startType, uint errorControl, string binPath, string? loadOrderGroup,
        IntPtr tagId, string? dependencies, string? account, string? password);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartServiceW(IntPtr service, int argCount, IntPtr args);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ChangeServiceConfigW(IntPtr service, uint serviceType, uint startType,
        uint errorControl, string? binPath, string? loadOrderGroup, IntPtr tagId, string? dependencies,
        string? account, string? password, string? displayName);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);

    public enum State
    {
        NotInstalled,
        Installed,
        Running,
    }

    public static State Query()
    {
        IntPtr manager = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (manager == IntPtr.Zero) return State.NotInstalled;

        IntPtr service = IntPtr.Zero;
        try
        {
            service = OpenServiceW(manager, AgentService.ServiceName, SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero) return State.NotInstalled;

            var status = new SERVICE_STATUS();
            if (!QueryServiceStatus(service, ref status)) return State.Installed;
            return status.dwCurrentState == SERVICE_RUNNING ? State.Running : State.Installed;
        }
        catch
        {
            return State.NotInstalled;
        }
        finally
        {
            if (service != IntPtr.Zero) CloseServiceHandle(service);
            CloseServiceHandle(manager);
        }
    }

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                return new System.Security.Principal.WindowsPrincipal(identity)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>用管理员权限重新跑一遍自己（会弹 UAC），并把结果等回来。</summary>
    public static int SelfElevate(string[] args)
    {
        string exe = Environment.ProcessPath ?? string.Empty;
        var info = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = true,
            Verb = "runas",
        };

        foreach (string arg in args) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--elevated");

        try
        {
            using var process = Process.Start(info);
            if (process == null) return 1;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"提权被取消或失败：{ex.Message}");
            return 1;
        }
    }

    public static int Install(string[] args)
    {
        if (!IsElevated)
        {
            Console.WriteLine("安装服务需要管理员权限，正在请求 UAC…");
            var forwarded = args.Where(a => !a.Equals("--install", StringComparison.OrdinalIgnoreCase)).ToArray();
            return SelfElevate(forwarded.Append("--install").ToArray());
        }

        string exe = Environment.ProcessPath ?? string.Empty;
        if (!File.Exists(exe))
        {
            Console.Error.WriteLine("找不到自身可执行文件");
            return 2;
        }

        // 先收掉手动跑的实例，否则端口被占、服务里的 worker 起不来
        foreach (var process in Process.GetProcessesByName("LanRemote.Agent"))
        {
            if (process.Id == Environment.ProcessId) continue;
            try { process.Kill(true); process.WaitForExit(3000); } catch { /* 忽略 */ }
        }

        var binArgs = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--install", StringComparison.OrdinalIgnoreCase)) continue;
            if (a.Equals("--elevated", StringComparison.OrdinalIgnoreCase)) continue;
            binArgs.Add(a);
        }

        // 默认参数：服务跑起来后这些就是 worker 的命令行
        if (!binArgs.Any(a => a.StartsWith("--log", StringComparison.OrdinalIgnoreCase)))
        {
            binArgs.Add("--log");
            binArgs.Add(Path.Combine(Path.GetDirectoryName(exe)!, "agent.log"));
        }

        var binPath = new System.Text.StringBuilder();
        binPath.Append('"').Append(exe).Append('"').Append(" --service");
        foreach (string arg in binArgs)
        {
            binPath.Append(' ').Append(arg.Contains(' ') ? $"\"{arg}\"" : arg);
        }

        IntPtr manager = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (manager == IntPtr.Zero)
        {
            Console.Error.WriteLine($"打开服务管理器失败（{Marshal.GetLastWin32Error()}）");
            return 3;
        }

        IntPtr service = IntPtr.Zero;
        try
        {
            service = OpenServiceW(manager, AgentService.ServiceName, SERVICE_ALL_ACCESS);
            bool exists = service != IntPtr.Zero;

            if (exists)
            {
                if (!ChangeServiceConfigW(service, SERVICE_NO_CHANGE, SERVICE_AUTO_START, SERVICE_NO_CHANGE,
                        binPath.ToString(), null, IntPtr.Zero, null, null, null, null))
                {
                    Console.Error.WriteLine($"更新服务配置失败（{Marshal.GetLastWin32Error()}）");
                }
                else
                {
                    Console.WriteLine("服务已存在，配置已更新");
                }
            }
            else
            {
                service = CreateServiceW(manager, AgentService.ServiceName, AgentService.ServiceDisplayName,
                    SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START, SERVICE_ERROR_NORMAL,
                    binPath.ToString(), null, IntPtr.Zero, null, null, null);

                if (service == IntPtr.Zero)
                {
                    Console.Error.WriteLine($"创建服务失败（{Marshal.GetLastWin32Error()}）");
                    return 4;
                }

                Console.WriteLine("服务已创建（开机自启，LocalSystem）");
            }

            // 停掉旧实例再启动，保证跑的是刚更新的配置
            var status = new SERVICE_STATUS();
            if (QueryServiceStatus(service, ref status) && status.dwCurrentState == SERVICE_RUNNING)
            {
                ControlService(service, SERVICE_CONTROL_STOP, ref status);
                for (int i = 0; i < 20; i++)
                {
                    Thread.Sleep(250);
                    if (QueryServiceStatus(service, ref status) && status.dwCurrentState == SERVICE_STOPPED) break;
                }
            }

            if (!StartServiceW(service, 0, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 1056) // 已在运行
                {
                    Console.Error.WriteLine($"启动服务失败（{err}）");
                    return 5;
                }
            }

            Console.WriteLine("服务已启动");
        }
        finally
        {
            if (service != IntPtr.Zero) CloseServiceHandle(service);
            CloseServiceHandle(manager);
        }

        AddFirewallRule(exe);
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
            var forwarded = args.Where(a => !a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)).ToArray();
            return SelfElevate(forwarded.Append("--uninstall").ToArray());
        }

        IntPtr manager = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (manager == IntPtr.Zero)
        {
            Console.Error.WriteLine($"打开服务管理器失败（{Marshal.GetLastWin32Error()}）");
            return 3;
        }

        IntPtr service = IntPtr.Zero;
        try
        {
            service = OpenServiceW(manager, AgentService.ServiceName, SERVICE_ALL_ACCESS);
            if (service == IntPtr.Zero)
            {
                Console.WriteLine("服务未安装");
                return 0;
            }

            var status = new SERVICE_STATUS();
            if (QueryServiceStatus(service, ref status) && status.dwCurrentState == SERVICE_RUNNING)
            {
                ControlService(service, SERVICE_CONTROL_STOP, ref status);
                Thread.Sleep(1200);
            }

            if (!DeleteService(service))
            {
                Console.Error.WriteLine($"删除服务失败（{Marshal.GetLastWin32Error()}）");
                return 4;
            }

            Console.WriteLine("服务已停止并删除");
        }
        finally
        {
            if (service != IntPtr.Zero) CloseServiceHandle(service);
            CloseServiceHandle(manager);
        }

        foreach (var process in Process.GetProcessesByName("LanRemote.Agent"))
        {
            if (process.Id == Environment.ProcessId) continue;
            try { process.Kill(true); } catch { /* 忽略 */ }
        }

        return 0;
    }

    private static void AddFirewallRule(string exe)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = "netsh",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string arg in new[]
                     {
                         "advfirewall", "firewall", "add", "rule",
                         "name=LanRemote Agent", "dir=in", "action=allow",
                         $"program={exe}", "enable=yes", "profile=private,domain",
                     })
            {
                info.ArgumentList.Add(arg);
            }

            using var process = Process.Start(info);
            process?.WaitForExit(5000);
        }
        catch
        {
            // 防火墙规则加不上不致命，局域网通常已放行
        }
    }
}

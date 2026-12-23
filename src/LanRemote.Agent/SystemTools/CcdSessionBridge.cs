using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 把「改显示拓扑」这次提交，交给登录用户会话里的同名进程去做（一次性、跑完就退）。
///
/// 为什么必须有它（2026-12-21 MENGYAN 实测，见 docs/review/LanRemote-虚拟屏rc87-会话0根因-20261221.md）：
///   同一台机、同一组 flags，会话 1 里的登录用户 23108 调 SetDisplayConfig：APPLY+EXTEND/CLONE/INTERNAL 全 rc=0，
///   虚拟屏真的挂上了桌面（DISPLAY36 4128×1728）；
///   SYSTEM 身份（服务本身，以及服务用 SetTokenInformation 塞进会话 1 的 worker pid 768）同一时刻同一组 flags：一律 rc=87。
/// 所以 87 既不是"参数不合法"（VALIDATE 全过），也不是"设备坏了"（重建后一样），
/// 也不是"会话 0"（worker 已经在会话 1 里），而是**调用者身份**：CCD 的 APPLY 只认登录用户。
///
/// 补一条同日定案的并列原因：**空数组不能当 NULL 传**。用 SDC_TOPOLOGY_* 让系统自己造拓扑时，
/// pathArray / modeArray 必须真的是 NULL；传 Array.Empty&lt;T&gt;() 封送出来是非空指针，一律 87。
/// 所以"身份对了"只是必要条件，ExtendAll 还必须走 <see cref="DisplayTopology"/> 里的
/// SetDisplayConfigRaw(0, IntPtr.Zero, 0, IntPtr.Zero, flags)。
///
/// 做法：SYSTEM 侧把命令写成文件，用登录用户令牌拉起自己的 exe（--ccd-apply）跑一次，读结果文件。
/// 失败就如实降级回本地提交（还是 87），绝不谎报成功。
/// </summary>
internal static class CcdSessionBridge
{
    internal const string HelperSwitch = "--ccd-apply";

    private static readonly object Sync = new();

    /// <summary>helper 进程里必须为 true，否则它会再拉起自己，无限套娃。</summary>
    internal static bool InHelper { get; set; }

    /// <summary>最近一次代理失败的原因（供调用方写进 detail）。</summary>
    internal static string LastError { get; private set; } = string.Empty;

    private static DateTime _lastWarnUtc = DateTime.MinValue;

    /// <summary>
    /// 试着把这条件交给登录用户执行。
    /// 返回 true 表示"代理真的跑了"：ok/detail 就是结果，调用方必须直接返回、不要再本地跑一遍。
    /// 返回 false 表示"这次没代成"（非 SYSTEM、没人登录、拉起失败……），调用方照旧本地执行。
    /// </summary>
    internal static bool TryProxy(string command, out bool ok, out string detail)
    {
        ok = false;
        detail = string.Empty;
        if (InHelper) return false;
        if (!IsSystemContext()) return false;

        lock (Sync)
        {
            try
            {
                return ProxyLocked(command, out ok, out detail);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                WarnThrottled($"[CCD代理] 异常，回退本地提交：{ex.Message}");
                return false;
            }
        }
    }

    private static bool ProxyLocked(string command, out bool ok, out string detail)
    {
        ok = false;
        detail = string.Empty;

        string exe = Environment.ProcessPath ?? string.Empty;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            LastError = "找不到自身可执行文件";
            WarnThrottled($"[CCD代理] {LastError}，回退本地提交");
            return false;
        }

        uint session = WTSGetActiveConsoleSessionId();
        if (session == 0 || session == 0xFFFFFFFF)
        {
            LastError = "没有已登录的控制台会话";
            WarnThrottled($"[CCD代理] {LastError}，回退本地提交");
            return false;
        }

        string dir = EnsureExchangeDir(exe);
        string tag = Guid.NewGuid().ToString("N")[..12];
        string cmdPath = Path.Combine(dir, $"ccd-{tag}.cmd");
        string resPath = Path.Combine(dir, $"ccd-{tag}.res");

        try
        {
            File.WriteAllText(cmdPath, command, new System.Text.UTF8Encoding(false));

            if (!LaunchAsConsoleUser(session, exe, cmdPath, resPath, out string launchError))
            {
                LastError = launchError;
                WarnThrottled($"[CCD代理] {launchError}，回退本地提交");
                return false;
            }

            var deadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(resPath))
                {
                    string text = File.ReadAllText(resPath, System.Text.Encoding.UTF8).Trim();
                    if (text.Length > 0)
                    {
                        detail = CcdProxyResponse.Parse(text, out ok);
                        return true;
                    }
                }

                System.Threading.Thread.Sleep(60);
            }

            LastError = "代理超时（25s 没回结果）";
            WarnThrottled($"[CCD代理] {LastError}，回退本地提交");
            return false;
        }
        finally
        {
            try { File.Delete(cmdPath); } catch { }
            try { File.Delete(resPath); } catch { }
        }
    }

    /// <summary>结果协议见 <see cref="CcdProxyResponse"/>（Shared 层，单测钉住）。</summary>

    // 2026-12-21 真机教训：第一版用 Environment.UserName 判身份，结果代理一次都没被触发
    // （worker 明明是 LocalSystem 令牌，日志里却只有本地提交的 rc=87）。改按令牌 SID 判，
    // 并把真实身份打进日志——判据本身可核对，不再靠猜。
    private static bool? _isSystemContext;

    private static bool IsSystemContext()
    {
        if (_isSystemContext.HasValue) return _isSystemContext.Value;

        bool result;
        string identity;
        try
        {
            using var win = System.Security.Principal.WindowsIdentity.GetCurrent();
            string? sid = win.User?.Value;
            // S-1-5-18 SYSTEM / S-1-5-19 LOCAL SERVICE / S-1-5-20 NETWORK SERVICE
            result = win.IsSystem
                || string.Equals(sid, "S-1-5-18", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sid, "S-1-5-19", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sid, "S-1-5-20", StringComparison.OrdinalIgnoreCase);
            identity = $"{win.Name}({sid})";
        }
        catch (Exception ex)
        {
            // 读不到令牌才退回名字判断（名字可能被环境块影响，只作兜底）
            result = string.Equals(Environment.UserName, "SYSTEM", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Environment.UserName, "LOCAL SERVICE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Environment.UserName, "NETWORK SERVICE", StringComparison.OrdinalIgnoreCase);
            identity = $"读令牌失败({ex.Message})，退回名字 {Environment.UserName}";
        }

        _isSystemContext = result;
        Log.Info($"[CCD代理] 进程身份 {identity} → {(result ? "走登录会话代理" : "本地直接提交")}");
        return result;
    }

    private static string EnsureExchangeDir(string exe)
    {
        string baseDir = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
        string dir = Path.Combine(baseDir, "ccd");
        try
        {
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch
        {
            return baseDir;
        }
    }

    private static bool LaunchAsConsoleUser(uint session, string exe, string cmdPath, string resPath, out string error)
    {
        error = string.Empty;
        IntPtr token = IntPtr.Zero;
        IntPtr primary = IntPtr.Zero;

        try
        {
            if (!WTSQueryUserToken(session, out token))
            {
                error = $"取会话 {session} 的用户令牌失败（exit={Marshal.GetLastWin32Error()}）";
                return false;
            }

            if (!DuplicateTokenEx(token, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primary))
            {
                error = $"复制令牌失败（exit={Marshal.GetLastWin32Error()}）";
                return false;
            }

            var cmd = new StringBuilder();
            cmd.Append('"').Append(exe).Append('"')
               .Append(' ').Append(HelperSwitch)
               .Append(" \"").Append(cmdPath).Append('"')
               .Append(" \"").Append(resPath).Append('"');

            var startup = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = SW_HIDE,
            };

            if (!CreateProcessAsUserW(primary, exe, cmd.ToString(), IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW, IntPtr.Zero,
                    Path.GetDirectoryName(exe), ref startup, out PROCESS_INFORMATION info))
            {
                error = $"在会话 {session} 拉起代理进程失败（exit={Marshal.GetLastWin32Error()}）";
                return false;
            }

            CloseHandle(info.hThread);
            CloseHandle(info.hProcess);
            return true;
        }
        finally
        {
            if (primary != IntPtr.Zero) CloseHandle(primary);
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    private static void WarnThrottled(string message)
    {
        // 显示切换失败会被上层重试好几轮，这里 30 秒最多喊一次，别把日志刷满。
        if ((DateTime.UtcNow - _lastWarnUtc).TotalSeconds < 30) return;
        _lastWarnUtc = DateTime.UtcNow;
        Log.Warn(message);
    }

    // ────────────────────────── helper 侧 ──────────────────────────

    /// <summary>
    /// 代理进程入口：读命令 → 本地执行（此时身份是登录用户，CCD 提交能过）→ 写结果 → 退出。
    /// </summary>
    internal static int RunHelper(string[] args)
    {
        InHelper = true;
        if (args.Length < 3)
        {
            Console.Error.WriteLine("用法：LanRemote.Agent.exe --ccd-apply <命令文件> <结果文件>");
            return 2;
        }

        string cmdPath = args[1];
        string resPath = args[2];
        string result;

        try
        {
            string command = File.ReadAllText(cmdPath, System.Text.Encoding.UTF8).Trim();
            (bool ok, string detail) = Execute(command);
            result = CcdProxyResponse.Format(ok, detail);
        }
        catch (Exception ex)
        {
            result = CcdProxyResponse.Format(false, "代理执行异常：" + ex.Message);
        }

        try
        {
            File.WriteAllText(resPath, result, new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("写结果失败：" + ex.Message);
            return 3;
        }

        return 0;
    }

    private static (bool ok, string detail) Execute(string command)
    {
        string[] f = command.Split('|');
        string verb = f.Length > 0 ? f[0].Trim().ToUpperInvariant() : string.Empty;

        switch (verb)
        {
            case "SWITCH":
                return (DisplayTopology.SwitchToSingle(f[1], int.Parse(f[2]), int.Parse(f[3]), int.Parse(f[4]), out string s1), s1);

            case "ACTIVATE":
                return (DisplayTopology.ActivateVirtual(f[1], int.Parse(f[2]), int.Parse(f[3]), out string s2), s2);

            case "DETACH":
                return (DisplayTopology.DetachVirtual(f[1], out string s3), s3);

            case "RESTORE":
                return (DisplayTopology.RestorePhysical(out string s4), s4);

            case "ENSURE":
                return (DisplayTopology.EnsurePhysicalActive(out string s5), s5);

            case "EXTEND":
                return (DisplayTopology.ExtendAllLocal(out string s6), s6);

            default:
                return (false, "未知命令：" + command);
        }
    }

    // ────────────────────────── Win32 ──────────────────────────

    private const uint TOKEN_ALL_ACCESS = 0xF01FF;
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const short SW_HIDE = 0;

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

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess, IntPtr tokenAttributes,
        int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string? applicationName, string commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags,
        IntPtr environment, string? currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInfo);
}

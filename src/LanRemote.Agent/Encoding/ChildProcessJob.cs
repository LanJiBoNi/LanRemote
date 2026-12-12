using System.Diagnostics;
using System.Runtime.InteropServices;
using LanRemote.Shared;

namespace LanRemote.Agent.Encoding;

/// <summary>
/// ffmpeg 子进程的"收尸绳"（P0-B）。
///
/// 现场证据（2026-12-12 MENGYAN 13:55）：服务 21224 名下同时挂着 9 个 ffmpeg，
/// 工作集 201MB×4 / 380MB / 45MB / 42MB / 17MB / 16MB，CPU 全 0，普通权限清不掉。
/// 这就是"会话/管道收尾没回收子进程"的直接后果：每重建一次管道就可能漏掉一个抓屏者，
/// 漏下来的进程还握着 DXGI 复制会话，新管道于是拿不到干净的输出（起流慢、只剩 10fps）。
///
/// 两层兜底：
///   1) Job Object：子进程一启动就塞进一个开了 JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE 的 Job。
///      只要这个 Job 的句柄被关掉（正常 Dispose、进程被杀导致句柄关闭、服务停止），
///      内核就会把 Job 里所有进程一起收掉——不需要代码里"记得"去 Kill。
///   2) 孤儿扫描：服务/进程启动时，按"父进程 = 自己"把上一轮遗留的 ffmpeg 清掉。
/// </summary>
public static class ChildProcessJob
{
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpInfo, uint cbInfoLength);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    /// <summary>
    /// 把刚起的子进程塞进"随句柄关闭一起死"的 Job。
    /// 返回 Job 句柄（调用方必须保存，Dispose 时 CloseHandle）；失败返回 <see cref="IntPtr.Zero"/>，
    /// 此时只是少了内核级兜底，不影响正常出帧。
    /// </summary>
    public static IntPtr Attach(Process proc)
    {
        IntPtr job = IntPtr.Zero;
        try
        {
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                Log.Warn($"Job Object 创建失败（Win32 {Marshal.GetLastWin32Error()}），子进程只靠显式 Kill 收尸");
                return IntPtr.Zero;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info,
                    (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                Log.Warn($"Job Object 限制设置失败（Win32 {Marshal.GetLastWin32Error()}），退化为显式 Kill");
                CloseHandle(job);
                return IntPtr.Zero;
            }

            if (!AssignProcessToJobObject(job, proc.Handle))
            {
                Log.Warn($"子进程 pid={proc.Id} 绑定 Job 失败（Win32 {Marshal.GetLastWin32Error()}），退化为显式 Kill");
                CloseHandle(job);
                return IntPtr.Zero;
            }

            return job;
        }
        catch (Exception ex)
        {
            Log.Warn($"Job Object 绑定异常：{ex.Message}");
            if (job != IntPtr.Zero) CloseHandle(job);
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// 关掉 Job 句柄：内核会把 Job 内所有进程一起收掉。幂等，句柄清零由调用方负责。
    /// </summary>
    public static void Release(IntPtr job)
    {
        if (job == IntPtr.Zero) return;
        try { CloseHandle(job); } catch { /* 忽略 */ }
    }

    /// <summary>
    /// 扫掉遗留的 ffmpeg（服务启动 / 会话收尾时调用）。
    ///
    /// 判定分两档，都不靠"进程名叫 ffmpeg"这种猜法：
    ///   1) 父进程 == 自己：这一轮泄漏的（管道重建时掉队的），直接收；
    ///   2) 父进程已经不存在（父 pid 不在存活表里）：上一轮服务重启后掉下来的真孤儿。
    ///      这一档额外要求"可执行文件路径 == 我们自己的 ffmpeg"，别人的 ffmpeg 一根手指都不碰。
    ///      （2026-12-12 现场：服务名下挂着 9 个 ffmpeg，服务重启后它们的父 pid 早已消失，
    ///       只按"父进程==自己"扫是扫不到的——这正是上一轮"重启也没清干净"的原因。）
    /// </summary>
    /// <param name="ffmpegPath">我们自己的 ffmpeg 路径：第二档要拿它做身份校验，null 则第二档不启用</param>
    /// <param name="keepPids">本轮仍在用的 ffmpeg pid（不收）</param>
    /// <param name="waitMs">每个进程等它退出的上限</param>
    public static int SweepOrphans(string? ffmpegPath = null, IReadOnlyCollection<int>? keepPids = null, int waitMs = 2500)
    {
        // 没显式给路径就按默认查找规则定位；第二档的"身份校验"必须有路径才开，宁可少清也不误伤

        int me = Environment.ProcessId;
        var parents = ParentMap();
        var live = new HashSet<uint>(parents.Keys);
        string? selfFfmpeg = null;
        if (!string.IsNullOrWhiteSpace(ffmpegPath))
        {
            try { selfFfmpeg = Path.GetFullPath(ffmpegPath); } catch { selfFfmpeg = null; }
        }

        int killed = 0;
        var details = new List<string>();

        foreach (var proc in Process.GetProcessesByName("ffmpeg"))
        {
            try
            {
                int pid = proc.Id;
                if (keepPids != null && keepPids.Contains(pid)) continue;

                uint parent = parents.TryGetValue((uint)pid, out uint p) ? p : 0;
                bool childOfMine = parent == (uint)me;

                // 第二档：父进程已消失 → 真孤儿；再用 exe 路径确认"这是我们的 ffmpeg"
                if (!childOfMine)
                {
                    if (parent != 0 && live.Contains(parent)) continue;   // 别人名下的活进程，不碰
                    if (selfFfmpeg == null) continue;
                    string? exePath = null;
                    try { exePath = proc.MainModule?.FileName; } catch { exePath = null; }
                    if (exePath == null) continue;
                    try
                    {
                        if (!string.Equals(Path.GetFullPath(exePath), selfFfmpeg, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    catch
                    {
                        continue;
                    }

                    details.Add($"pid={pid} 父进程 {parent} 已消失（孤儿）");
                }

                proc.Kill(entireProcessTree: true);
                if (!proc.WaitForExit(waitMs))
                {
                    details.Add($"pid={pid} 未在 {waitMs}ms 内退出");
                    continue;
                }

                killed++;
                if (childOfMine) details.Add($"pid={pid}");
            }
            catch (Exception ex)
            {
                details.Add($"pid={proc.Id} 清理失败：{ex.Message}");
            }
            finally
            {
                proc.Dispose();
            }
        }

        if (killed > 0) Log.Ok($"孤儿清理：回收 {killed} 个遗留 ffmpeg（{string.Join(", ", details)}）");
        else if (details.Count > 0) Log.Warn($"孤儿清理：{string.Join(", ", details)}");

        return killed;
    }

    private static Dictionary<uint, uint> ParentMap()
    {
        var map = new Dictionary<uint, uint>(512);
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero) return map;

        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry)) return map;
            do
            {
                map[entry.th32ProcessID] = entry.th32ParentProcessID;
            }
            while (Process32NextW(snap, ref entry));
        }
        catch
        {
            // 忽略：拿不到父表就按"父 pid 不匹配"处理，只扫 process 名前缀
        }
        finally
        {
            CloseHandle(snap);
        }

        return map;
    }
}

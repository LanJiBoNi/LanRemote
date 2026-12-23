using System.Diagnostics;
using System.IO;
using System.Text;
using LanRemote.Shared;

namespace LanRemote.Agent.Diag;

/// <summary>
/// 受控诊断靶子启动器：只在被控端接收目录里启动固定名的 RawInputTarget.exe（输入判层用）。
///
/// 安全边界（地基冻结，不得放宽）：
///   · 文件名固定 <see cref="TargetFileName"/>，消息里不带文件名/路径；
///   · 完整路径必须位于接收目录内（前缀校验，拒绝穿越）；
///   · 参数仅 <see cref="SecondsArg"/>，不接受自由命令行拼接；
///   · 进程级单例：同时只跑一个靶子；会话收尾由 <see cref="StopIfRunning"/> 强制清理。
///
/// 输出（stdout/stderr）重定向到接收目录 <see cref="LogFileName"/>，每次覆盖写；
/// 靶子的三档判定结论在输出尾部，控制端经既有 FileXfer 下载该日志判层。
/// </summary>
public static class DiagnosticLauncher
{
    /// <summary>白名单固定可执行文件名。</summary>
    public const string TargetFileName = "RawInputTarget.exe";

    /// <summary>靶子输出日志（覆盖写）。</summary>
    public const string LogFileName = "RawInputTarget-run.log";

    public const int DefaultSeconds = 20;
    public const int MinSeconds = 5;
    public const int MaxSeconds = 60;

    private const string SecondsArg = "--seconds";

    private static readonly object Gate = new();
    private static int _running;
    private static Process? _process;
    private static StreamWriter? _writer;

    /// <summary>秒数钳制：0/负数 → 默认 20；越界落到 [5,60]。</summary>
    public static int ClampSeconds(int seconds)
    {
        if (seconds <= 0) return DefaultSeconds;
        return Math.Clamp(seconds, MinSeconds, MaxSeconds);
    }

    /// <summary>构造白名单命令行参数（仅采样秒数一项）。</summary>
    public static string BuildArguments(int seconds) => $"{SecondsArg} {ClampSeconds(seconds)}";

    /// <summary>纯字符串前缀校验：<paramref name="full"/> 必须位于 <paramref name="root"/> 目录内。</summary>
    public static bool IsInsideRoot(string root, string full)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(full)) return false;
        var rootFull = Path.GetFullPath(root);
        var fullFull = Path.GetFullPath(full);
        if (!fullFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) return false;
        if (fullFull.Length == rootFull.Length) return true;
        char sep = fullFull[rootFull.Length];
        return sep == Path.DirectorySeparatorChar || sep == Path.AltDirectorySeparatorChar;
    }

    /// <summary>
    /// 解析并校验靶子完整路径。返回 (fullPath, reason)；失败时 reason 非空、fullPath 为 null。
    /// </summary>
    public static (string? FullPath, string? Reason) ResolveTarget(string receiveDir)
    {
        if (string.IsNullOrWhiteSpace(receiveDir))
            return (null, "接收目录未配置");

        string root = Path.GetFullPath(receiveDir);
        string full = Path.GetFullPath(Path.Combine(root, TargetFileName));

        if (!IsInsideRoot(root, full))
            return (null, $"靶子路径越出接收目录：{full}");

        if (!File.Exists(full))
            return (null, $"接收目录未找到 {TargetFileName}，请先经文件通道上传");

        return (full, null);
    }

    /// <summary>
    /// 启动诊断靶子。返回 (Ok, Detail)；不阻塞调用线程等待靶子退出。
    /// </summary>
    public static (bool Ok, string Detail) TryStart(string receiveDir, int seconds)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return (false, "诊断靶子已在运行");

        string? reason = null;
        try
        {
            var (full, resolveReason) = ResolveTarget(receiveDir);
            reason = resolveReason;
            if (full == null)
            {
                Cleanup();
                return (false, reason!);
            }

            int clamped = ClampSeconds(seconds);
            string logPath = Path.Combine(Path.GetFullPath(receiveDir), LogFileName);

            var psi = new ProcessStartInfo
            {
                FileName = full,
                Arguments = BuildArguments(clamped),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                WorkingDirectory = Path.GetFullPath(receiveDir),
            };

            var writer = new StreamWriter(logPath, false, new UTF8Encoding(true)) { AutoFlush = true };
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

            process.OutputDataReceived += (_, e) => WriteLine(writer, e.Data);
            process.ErrorDataReceived += (_, e) => WriteLine(writer, e.Data);
            process.Exited += (_, _) => Cleanup();

            lock (Gate)
            {
                _process = process;
                _writer = writer;
            }

            if (!process.Start())
            {
                Cleanup();
                return (false, "靶子进程启动失败");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            Log.Info($"[诊断靶子] 已启动 {TargetFileName}（采样 {clamped} 秒），日志 {logPath}");
            return (true, $"诊断靶子已启动，采样 {clamped} 秒；日志 {LogFileName}");
        }
        catch (Exception ex)
        {
            Cleanup();
            reason = $"靶子启动异常：{ex.Message}";
            Log.Warn($"[诊断靶子] 启动失败：{ex.Message}");
            return (false, reason);
        }
    }

    /// <summary>会话收尾/断开时强制结束遗留靶子：Kill + 释放句柄 + 守卫复位。</summary>
    public static void StopIfRunning()
    {
        lock (Gate)
        {
            if (_process == null) return;
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(2000);
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[诊断靶子] 强制结束失败：{ex.Message}");
            }
            finally
            {
                try { _writer?.Dispose(); } catch { /* 忽略 */ }
                try { _process.Dispose(); } catch { /* 忽略 */ }
                _writer = null;
                _process = null;
                Interlocked.Exchange(ref _running, 0);
            }
        }
    }

    private static void WriteLine(StreamWriter writer, string? line)
    {
        if (line == null) return;
        lock (Gate)
        {
            try { writer.WriteLine(line); } catch { /* 忽略 */ }
        }
    }

    private static void Cleanup()
    {
        lock (Gate)
        {
            try { _writer?.Dispose(); } catch { /* 忽略 */ }
            try { _process?.Dispose(); } catch { /* 忽略 */ }
            _writer = null;
            _process = null;
            Interlocked.Exchange(ref _running, 0);
        }
    }
}

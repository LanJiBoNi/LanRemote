using System.Text;

namespace LanRemote.Shared.Diag;

/// <summary>
/// 会话排障日志（用户点名要的那份"可读日志"）。
///
/// 和主日志 Log.Info 的分工：
///   Log*   是"持续追加、按天/按大小滚动"的运行日志，用来事后 grep 单条事实；
///   SessionDiag 是"一次会话一份"的排障档案，把切档全过程、每 200ms 的采样、失败档位、
///   最后的会话结论按时间顺序编排在同一个文件里，用户直接打开就能从头读到尾。
///
/// 约束（现场要求逐条对上）：
///   1. 文件名带时间戳：&lt;yyyyMMdd-HHmmss&gt;-session.log；
///   2. 自动滚动，目录里只保留最近 10 份（删最旧，绝不删正在写的那份）；
///   3. 每条写入立刻 Flush —— 被控端可能被强杀（QuitSelf / 提权脚本），缓冲丢一行就少一条证据；
///   4. 全程不加锁竞争：一个进程只有一个会话在写，内部只用一个 lock 保护写入；
///   5. 任何异常都吞掉：排障日志绝不能反过来把远控搞崩。
/// </summary>
public sealed class SessionDiag : IDisposable
{
    /// <summary>目录里保留的会话文件数上限。</summary>
    public const int KeepFiles = 10;

    private readonly object _gate = new();
    private readonly List<string> _failTiers = new();
    private StreamWriter? _writer;
    private bool _disposed;

    private static readonly object StaticGate = new();
    private static SessionDiag? _current;

    /// <summary>
    /// 当前会话的诊断档案（会话建立时赋值、会话结束置 null）。
    /// 编码器、切档、统计线程都要往同一份文件里写，所以需要这个进程级的"当前会话"。
    /// </summary>
    public static SessionDiag? Current
    {
        get { lock (StaticGate) return _current; }
        set
        {
            lock (StaticGate)
            {
                if (ReferenceEquals(_current, value)) return;
                var old = _current;
                _current = value;
                if (old != null && !ReferenceEquals(old, value)) old.Dispose();
            }
        }
    }

    private SessionDiag(string path) => Path = path;

    /// <summary>会话日志的绝对路径（打不开时为 null，功能照常）。</summary>
    public string? Path { get; private set; }

    /// <summary>出现过撕裂/重建的次数（会话结论里要用）。</summary>
    public int TearRebuilds { get; private set; }

    /// <summary>
    /// 打开一份会话日志。root 为空时用 &lt;exe 目录&gt;\diag；被控端显式传 E:\Agent\diag。
    /// 失败一律返回 null（不允许因为写不了日志而影响远控本身）。
    /// </summary>
    public static SessionDiag? Open(string role, string? root = null)
    {
        try
        {
            string dir = string.IsNullOrWhiteSpace(root)
                ? System.IO.Path.Combine(AppContext.BaseDirectory, "diag")
                : root!;
            Directory.CreateDirectory(dir);
            Rotate(dir);

            string name = $"{DateTime.Now:yyyyMMdd-HHmmss}-session.log";
            string full = System.IO.Path.Combine(dir, name);
            var sw = new StreamWriter(new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                new UTF8Encoding(false)) { AutoFlush = true };

            var diag = new SessionDiag(full);
            diag._writer = sw;
            diag.Cut($"会话诊断开始：role={role} pid={Environment.ProcessId} 起始={DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} "
                     + $"机器={Environment.MachineName} 系统={Environment.OSVersion}");
            return diag;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 关键事件（切档、重建、失败、会话结束）：带"●"前缀，肉眼扫一遍就能看到骨架。
    /// </summary>
    public void Cut(string text) => Write("●", text);

    /// <summary>次要事件（回执、argv、模式表）：带"·"。</summary>
    public void Note(string text) => Write("·", text);

    /// <summary>200ms 采样行：带"  "缩进，密集但一眼能看出趋势。</summary>
    public void Sample(string text) => Write("  ", text);

    /// <summary>记一笔失败档位（会话结论要列清单）。</summary>
    public void FailTier(string what)
    {
        lock (_gate) { if (!_failTiers.Contains(what)) _failTiers.Add(what); }
        Write("✗", what);
    }

    /// <summary>记一次撕裂/黑帧重建。</summary>
    public void Tear(string why)
    {
        lock (_gate) { TearRebuilds++; }
        Write("!", $"撕裂/重建：{why}");
    }

    /// <summary>
    /// 会话结论：自动把"是否出现过撕裂重建、失败档位清单、平均有效 fps"三件事写进文件尾。
    /// 会话结束、断链、切档失败回滚三处都要调一次（重复调用只会多一条结论，不会覆盖）。
    /// </summary>
    public void Summarize(double avgFps, string extra = "")
    {
        var fails = "无";
        lock (_gate) { if (_failTiers.Count > 0) fails = string.Join(" / ", _failTiers); }

        Cut($"本次会话结论：撕裂/重建={TearRebuilds} 次；失败档位={fails}；平均有效 fps={avgFps:F1}"
            + (string.IsNullOrWhiteSpace(extra) ? string.Empty : $"；{extra}"));
    }

    /// <summary>
    /// 导出诊断包用：把正在写的会话日志（本进程持有写入句柄）读出来。
    /// 注意不能直接用 File.ReadAllText / File.Copy —— 它们以 FileShare.Read 打开，
    /// 会和这里的 FileShare.ReadWrite 写入句柄冲突（现场点"导出诊断包"直接 IOException）。
    /// 所以统一用同一个共享方式打开再拷：任何异常返回 null/空，导出流程照常继续。
    /// </summary>
    public static string? CopyFileShared(string src, string dest)
    {
        try
        {
            using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                input.CopyTo(output);
            return dest;
        }
        catch (Exception ex)
        {
            LogDiag($"[诊断] 拷贝 {System.IO.Path.GetFileName(src)} 失败：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>同上，直接读成文本（单测与 summary 生成用）。</summary>
    public static string? ReadTextShared(string src)
    {
        try
        {
            using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(input, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            LogDiag($"[诊断] 读取 {System.IO.Path.GetFileName(src)} 失败：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    private static void LogDiag(string text)
    {
        try { Console.WriteLine(text); } catch { /* 忽略 */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _writer?.Flush(); _writer?.Dispose(); } catch { /* 忽略 */ }
            _writer = null;
        }
    }

    private void Write(string mark, string text)
    {
        lock (_gate)
        {
            if (_disposed || _writer == null) return;
            try
            {
                // AutoFlush 已在构造里打开：被控端被强杀时最后一行也不会丢。
                _writer.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {mark} {text}");
            }
            catch
            {
                // 写不进去就安静放弃，绝不让排障日志拖垮远控
            }
        }
    }

    /// <summary>只保留最近 KeepFiles 份；正在写的这一份由调用顺序保证不会被删（先删旧的再建新文件）。</summary>
    private static void Rotate(string dir)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("*-session.log");
            if (files.Length < KeepFiles) return;

            Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            int remove = files.Length - KeepFiles + 1;   // 还要给本次新建的那份腾一个位置
            for (int i = 0; i < remove && i < files.Length; i++)
            {
                try { files[i].Delete(); } catch { /* 正在被别的进程占用就跳过 */ }
            }
        }
        catch
        {
            // 滚动失败不影响写日志
        }
    }
}

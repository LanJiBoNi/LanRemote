using System.Collections.Concurrent;
using System.Text;

namespace LanRemote.Shared;

/// <summary>轻量日志：控制台 + 可选文件，线程安全。</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _file;
    private static string _prefix = "LanRemote";

    // 文件写入走独立线程 + 有界队列：
    // 以前是「拿到 Gate 锁同步写盘」，磁盘/杀软一卡（E 盘被火绒扫描、U 盘、盘掉线），
    // 写日志的线程就卡在锁里，所有要打日志的线程全部排队，整个进程"活着但一动不动"——
    // 2026-12-11 01:06 那种日志停写 + 抓屏停 + 连控制消息都不响，就是这个形状。
    // 现在任何线程打日志都只是入队，永远不会卡在 I/O 上；队列满就丢日志，绝不阻塞业务。
    private static readonly BlockingCollection<string> Queue = new(new ConcurrentQueue<string>(), 20000);
    private static Thread? _writer;
    private static long _dropped;

    public static bool Verbose { get; set; }

    public static void Init(string? filePath, string prefix)
    {
        _prefix = prefix ?? "LanRemote";
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _file = new StreamWriter(new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8)
            {
                AutoFlush = true,
            };
        }
        catch
        {
            _file = null;
        }

        if (_file != null && _writer == null)
        {
            _writer = new Thread(WriterLoop)
            {
                IsBackground = true,
                Name = "log-writer",
            };
            _writer.Start();
        }
    }

    private static void WriterLoop()
    {
        foreach (string line in Queue.GetConsumingEnumerable())
        {
            try
            {
                _file?.WriteLine(line);

                long dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped > 0 && _file != null)
                {
                    _file.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [WRN] 日志队列曾满，丢弃 {dropped} 行");
                }
            }
            catch
            {
                // 写日志失败不能影响主流程
            }
        }
    }

    public static void Debug(string message)
    {
        if (Verbose) Write("DBG", message, ConsoleColor.DarkGray);
    }

    public static void Info(string message) => Write("INF", message, ConsoleColor.Gray);

    public static void Ok(string message) => Write("OK ", message, ConsoleColor.Green);

    public static void Warn(string message) => Write("WRN", message, ConsoleColor.Yellow);

    public static void Error(string message) => Write("ERR", message, ConsoleColor.Red);

    private static void Write(string level, string message, ConsoleColor color)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}";

        // 控制台写可能被慢终端拖住，拿不到锁就直接跳过，绝不等
        if (Monitor.TryEnter(Gate, 500))
        {
            try
            {
                var previous = Console.ForegroundColor;
                Console.ForegroundColor = color;
                Console.WriteLine(line);
                Console.ForegroundColor = previous;
            }
            catch
            {
                // 无控制台（WinExe）时忽略
            }
            finally
            {
                Monitor.Exit(Gate);
            }
        }

        try
        {
            string stamp = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
            if (!Queue.TryAdd(stamp)) Interlocked.Increment(ref _dropped);
        }
        catch
        {
            // 队列已关闭（进程退出中）
        }
    }
}
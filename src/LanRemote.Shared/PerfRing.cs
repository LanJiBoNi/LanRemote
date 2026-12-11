using System.Diagnostics;

namespace LanRemote.Shared;

/// <summary>
/// 定长环形缓冲 + 1s 窗口聚合（P50/P95/P99/Max/样本数）。
///
/// 设计约束（见 docs/perf/分段延迟埋点方案-20261212.md §4.1–4.3）：
/// · 每帧只做一次数组下标写，零托管分配；
/// · 排序/分位数只在窗口快照时发生，<b>禁止在收包线程、UI 渲染线程调用 Snapshot</b>；
/// · 样本为 0 时一律输出 N/A，绝不写 0 冒充实测值。
/// </summary>
public sealed class PerfRing
{
    private readonly long[] _buf;
    private readonly object _lock = new();
    private int _count;
    private int _next;
    private long _max;

    public PerfRing(int capacity = 256) => _buf = new long[Math.Max(2, capacity)];

    /// <summary>当前窗口里的有效样本数（只读，不重置）。</summary>
    public int Count
    {
        get { lock (_lock) return _count; }
    }

    /// <summary>写一个样本（µs）。热路径只走这里，开销是一次加锁 + 一次下标写。</summary>
    public void Add(long value)
    {
        lock (_lock)
        {
            _buf[_next] = value;
            _next = (_next + 1) % _buf.Length;
            if (_count < _buf.Length) _count++;
            if (value > _max) _max = value;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _count = 0;
            _next = 0;
            _max = 0;
        }
    }

    /// <summary>
    /// 取走本窗口样本并清空。只在统计线程上调用：内部会排序，不能进热路径。
    /// 环满时按 FIFO 覆盖最旧，所以这里取的是"最近 capacity 个"。
    /// </summary>
    public Stat TakeWindow()
    {
        long[] copy;
        int n;
        long max;

        lock (_lock)
        {
            n = _count;
            max = _max;
            if (n == 0)
            {
                copy = Array.Empty<long>();
            }
            else
            {
                copy = new long[n];
                // _next 是下一个写入位，最旧的一条在 (_next - n) 处
                for (int i = 0; i < n; i++)
                {
                    int idx = (_next - n + i) % _buf.Length;
                    if (idx < 0) idx += _buf.Length;
                    copy[i] = _buf[idx];
                }
            }
            _count = 0;
            _next = 0;
            _max = 0;
        }

        if (n == 0) return new Stat(0, 0, 0, 0, 0);

        Array.Sort(copy);
        return new Stat(n, Percentile(copy, 50), Percentile(copy, 95), Percentile(copy, 99), max);
    }

    private static long Percentile(long[] sorted, int percent)
    {
        if (sorted.Length == 0) return 0;
        int idx = (int)Math.Ceiling(sorted.Length * (percent / 100.0)) - 1;
        if (idx < 0) idx = 0;
        if (idx >= sorted.Length) idx = sorted.Length - 1;
        return sorted[idx];
    }

    /// <summary>一个窗口的聚合结果，单位由调用方决定（本方案统一用 µs）。</summary>
    public readonly record struct Stat(int Count, long P50, long P95, long P99, long Max)
    {
        /// <summary>日志用：P50/P95/P99/Max，µs。无样本输出 N/A。</summary>
        public string Text => Count == 0 ? "N/A" : $"{P50}/{P95}/{P99}/{Max}";

        /// <summary>日志用：同上但按 ms 保留 1 位小数（客户端段用）。</summary>
        public string TextMs => Count == 0
            ? "N/A"
            : $"{P50 / 1000.0:F1}/{P95 / 1000.0:F1}/{P99 / 1000.0:F1}/{Max / 1000.0:F1}";
    }
}

/// <summary>
/// 分段埋点总开关：环境变量 <c>LR_PERF_TRACE=1</c> 打开，进程启动读一次，解析失败按"关"。
/// 关闭时埋点分支整段跳过——不取时间戳、不写环形缓冲，行为与未埋点版本一致。
/// </summary>
public static class PerfTrace
{
    private static readonly bool EnabledOnce =
        string.Equals(Environment.GetEnvironmentVariable("LR_PERF_TRACE"), "1", StringComparison.Ordinal);

    public static bool Enabled => EnabledOnce;

    /// <summary>QPC tick 差 → µs。只用于差值，不要拿绝对 tick 直接换。</summary>
    public static long Us(long tickDelta) =>
        (long)(tickDelta * 1_000_000.0 / Stopwatch.Frequency);
}

namespace LanRemote.Shared.Audio;

/// <summary>一个统计窗口的电平结果，百分比口径（相对 32768）。</summary>
public readonly record struct PcmLevel(int PeakPct, int DcPct, int RmsPct);

/// <summary>
/// 16bit 交织 PCM 的窗口电平统计：峰值 / 直流 / 有效值。
///
/// 被控端（采集侧）与控制端（播放侧）必须用同一套口径，否则日志对不上，
/// 排查时会出现"两边都说自己在动、但峰值/有效值互相矛盾"的假象。
/// 之前这段代码在两个项目里各写了一份，还各自改过，所以集中到这里。
///
/// 线程模型：Add* 与 TakeWindow 都用 Interlocked，允许采集/播放线程写、统计线程读。
/// </summary>
public sealed class PcmLevelMeter
{
    private long _peak;
    private long _dcSum;
    private long _sqSum;
    private long _count;

    /// <summary>统计一段已解码的 short 采样（交织，左右混在一个序列里，与重采样前的口径一致）。</summary>
    public void Add(ReadOnlySpan<short> samples)
    {
        if (samples.Length == 0) return;

        int peak = 0;
        long sum = 0;
        long sq = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            int v = samples[i];
            long abs = v == short.MinValue ? short.MaxValue : Math.Abs((long)v);
            if (abs > peak) peak = (int)abs;
            sum += v;
            sq += (long)v * v;
        }

        Merge(peak, sum, sq, samples.Length);
    }

    /// <summary>统计一段 16bit 小端交织 PCM 字节（播放侧通常在这一步之后取电平）。</summary>
    public void Add(ReadOnlySpan<byte> pcm)
    {
        int peak = 0;
        long sum = 0;
        long sq = 0;
        int count = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            int v = s;
            long abs = v == short.MinValue ? short.MaxValue : Math.Abs((long)v);
            if (abs > peak) peak = (int)abs;
            sum += v;
            sq += (long)v * v;
            count++;
        }

        if (count == 0) return;
        Merge(peak, sum, sq, count);
    }

    /// <summary>取走当前窗口并清零。窗口内没有采样时返回全 0（不是上一次的值）。</summary>
    public PcmLevel TakeWindow()
    {
        long peak = Interlocked.Exchange(ref _peak, 0);
        long dcSum = Interlocked.Exchange(ref _dcSum, 0);
        long sqSum = Interlocked.Exchange(ref _sqSum, 0);
        long count = Interlocked.Exchange(ref _count, 0);

        if (count == 0) return new PcmLevel(0, 0, 0);

        int dcPct = (int)(Math.Abs(dcSum / (double)count) * 100 / 32768);
        int rmsPct = (int)(Math.Sqrt(sqSum / (double)count) * 100 / 32768);
        int peakPct = (int)(peak * 100 / 32768);
        return new PcmLevel(peakPct, dcPct, rmsPct);
    }

    private void Merge(int peak, long sum, long sq, int count)
    {
        if (peak > Interlocked.Read(ref _peak)) Interlocked.Exchange(ref _peak, peak);
        Interlocked.Add(ref _dcSum, sum);
        Interlocked.Add(ref _sqSum, sq);
        Interlocked.Add(ref _count, count);
    }
}
namespace LanRemote.Shared.Audio;

/// <summary>
/// 16bit 小端交织 PCM 的最小操作集。
///
/// 只为消除重复：控制端的虚拟音量、欠载补音的衰减、以及各处逐采样读写曾经各写一份，
/// 削波边界（-32768 取绝对值会溢出）也被写错过。统一放在这里，改一次全生效。
/// </summary>
public static class PcmOps
{
    /// <summary>读一个 16bit 小端采样。越界返回 0。</summary>
    public static short Read16(ReadOnlySpan<byte> pcm, int offset)
        => offset >= 0 && offset + 1 < pcm.Length ? (short)(pcm[offset] | (pcm[offset + 1] << 8)) : (short)0;

    /// <summary>写一个采样，自动削波到 16bit 范围。</summary>
    public static void Write16(Span<byte> pcm, int offset, int value)
    {
        if (offset < 0 || offset + 1 >= pcm.Length) return;
        if (value > short.MaxValue) value = short.MaxValue;
        else if (value < short.MinValue) value = short.MinValue;
        pcm[offset] = (byte)(value & 0xFF);
        pcm[offset + 1] = (byte)((value >> 8) & 0xFF);
    }

    /// <summary>
    /// 就地乘增益并削波。gain = 1.0 直接返回（避免无意义的全量遍历）。
    /// 用于虚拟音量（0–200%）与欠载补音的衰减填充。
    /// </summary>
    public static void ApplyGain(Span<byte> pcm, double gain)
    {
        if (Math.Abs(gain - 1.0) < 0.001) return;

        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            int s = (short)(pcm[i] | (pcm[i + 1] << 8));
            int v = (int)Math.Round(s * gain);
            Write16(pcm, i, v);
        }
    }

    /// <summary>取一个采样的绝对值（short.MinValue 不溢出，按 32767 计）。</summary>
    public static int AbsSafe(short value)
        => value == short.MinValue ? short.MaxValue : Math.Abs((int)value);
}
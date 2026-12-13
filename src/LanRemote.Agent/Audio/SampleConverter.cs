namespace LanRemote.Agent.Audio;

/// <summary>把设备混合格式的原始字节转成 16-bit 交错 PCM（声道布局保持设备原样，上/下混由重采样器做）。</summary>
internal static class SampleConverter
{
    /// <summary>
    /// 返回写出的 short 数。dst 装不下时按容量截断。
    /// 支持 16-bit PCM、32-bit IEEE float、32-bit int PCM；其余位深按 0 处理。
    /// </summary>
    public static int To16Bit(ReadOnlySpan<byte> raw, int channels, int bitsPerSample, bool isFloat, Span<short> dst)
    {
        if (channels <= 0) channels = 1;
        int bytesPerSample = bitsPerSample / 8;
        if (bytesPerSample is not (2 or 4)) return 0;

        int frames = raw.Length / (channels * bytesPerSample);
        int o = 0;

        for (int f = 0; f < frames && o + channels <= dst.Length; f++)
        {
            for (int c = 0; c < channels; c++)
            {
                int off = (f * channels + c) * bytesPerSample;
                dst[o++] = bytesPerSample switch
                {
                    2 => BitConverter.ToInt16(raw.Slice(off, 2)),
                    4 when isFloat => FloatToShort(BitConverter.ToSingle(raw.Slice(off, 4))),
                    4 => (short)(BitConverter.ToInt32(raw.Slice(off, 4)) >> 16),
                    _ => (short)0,
                };
            }
        }

        return o;
    }

    private static short FloatToShort(float f)
    {
        if (f > 1f) f = 1f;
        if (f < -1f) f = -1f;
        return (short)Math.Round(f * short.MaxValue);
    }
}

namespace LanRemote.Shared.Audio;

/// <summary>
/// 状态保持的线性重采样器：输入任意采样率 / 1 或 2 声道的 16-bit PCM，
/// 输出固定 48kHz / 双声道 16-bit 交错 PCM。不引任何第三方包，线性插值 + 块间保持连续性。
/// 单声道上混成立体声（左右同值），多于两声道时取前两路。
/// </summary>
public sealed class PcmResampler
{
    private readonly int _inRate;
    private readonly int _inChannels;
    private readonly int _outRate;
    private readonly double _ratio;

    /// <summary>输入时间轴上的相位（以输入帧为单位），跨块保留，避免块接缝处爆音。</summary>
    private double _pos;

    public PcmResampler(int inRate, int inChannels, int outRate = AudioFormat.SampleRate)
    {
        _inRate = Math.Max(1, inRate);
        _inChannels = inChannels < 1 ? 1 : inChannels;
        _outRate = Math.Max(1, outRate);
        _ratio = (double)_inRate / _outRate;
    }

    public int InRate => _inRate;
    public int OutRate => _outRate;

    /// <summary>
    /// 喂入一块输入 PCM，往输出缓冲写交错立体声 short。返回写出的 short 数（必为偶数）。
    /// 输出缓冲装不下时多余样本留在状态里，下一块继续。
    /// </summary>
    public int Process(ReadOnlySpan<short> input, Span<short> output)
    {
        int inFrames = input.Length / _inChannels;
        int o = 0;

        while (o + 1 < output.Length)
        {
            int i0 = (int)Math.Floor(_pos);
            if (i0 >= inFrames) break;

            double frac = _pos - i0;
            GetFrame(input, i0, out float l0, out float r0);
            float l1, r1;
            if (i0 + 1 < inFrames)
            {
                GetFrame(input, i0 + 1, out l1, out r1);
            }
            else
            {
                // 块尾没有下一帧：保持当前值，下一块续上，不插零。
                l1 = l0;
                r1 = r0;
            }

            float l = (float)(l0 + frac * (l1 - l0));
            float r = (float)(r0 + frac * (r1 - r0));

            output[o++] = ClampShort(l);
            output[o++] = ClampShort(r);
            _pos += _ratio;
        }

        if (inFrames > 0)
        {
            _pos -= inFrames;
            if (_pos < 0) _pos = 0;
        }

        return o;
    }

    private void GetFrame(ReadOnlySpan<short> input, int index, out float l, out float r)
    {
        if (_inChannels == 1)
        {
            short v = input[index];
            l = v;
            r = v;
        }
        else
        {
            l = input[index * 2];
            r = _inChannels == 2 ? input[index * 2 + 1] : input[index * 2];
        }
    }

    private static short ClampShort(float v)
    {
        if (v > short.MaxValue) return short.MaxValue;
        if (v < short.MinValue) return short.MinValue;
        return (short)Math.Round(v);
    }
}

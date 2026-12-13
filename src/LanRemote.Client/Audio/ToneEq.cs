namespace LanRemote.Client.Audio;

/// <summary>
/// 被控端端点音效造成的频响倾斜补偿（三段 biquad，左右声道各一套状态）。
///
/// 背景：被控端（Senary Audio 声卡）的端点音效链会把中频压掉约 8dB、把 250Hz 和 8kHz 抬起来，
/// 用平坦六音实测（源文件每频段 0.11）得到：250Hz=0.25、500Hz=0.20、880Hz=0.06、
/// 2kHz=0.08、4kHz=0.12、8kHz=0.28。听感就是"闷、空、低频糊、高频刺"。
/// loopback 采集到的是处理后的信号，所以只能在控制端反向补偿；不能改被控端注册表（非管理员）。
///
/// 补偿曲线（目标是把上面那组值拉回 0.11）：
///   低架 600Hz  -6dB   ← 压 250/500Hz 的抬升
///   峰值 1400Hz +6dB Q=0.7 ← 抬回 880Hz~2kHz 的凹陷
///   高架 6500Hz -7dB   ← 压 8kHz 的过冲
///
/// 设环境变量 LANREMOTE_NO_TONEEQ=1 可整体关闭（怀疑补偿过头时用）。
/// </summary>
public sealed class ToneEq
{
    // 注意：这几个字段不能是 readonly。Biquad 是可变 struct，readonly 字段上调方法会拿到副本，
    // 状态不保留，滤波器退化成"每个采样只乘 b0"——听起来就是整体变小、频响一点没变。
    private Biquad _low, _mid, _high;   // 左声道
    private Biquad _lowR, _midR, _highR; // 右声道

    /// <summary>是否启用补偿。默认开；LANREMOTE_NO_TONEEQ=1 关闭。</summary>
    public static bool Enabled { get; set; } =
        Environment.GetEnvironmentVariable("LANREMOTE_NO_TONEEQ") != "1";

    /// <summary>
    /// 被控端声明音频源干净时置 true（走虚拟音频设备、不过系统音效链）。
    /// 此时补偿必须关掉：本来平坦的信号再压低频、抬中频，就是"越修越闷"。
    /// 每场会话由 AudioCtl 的 FlagCleanSource 刷新。
    /// </summary>
    public static bool SourceIsClean { get; set; }

    public ToneEq(int sampleRate)
    {
        // RBJ cookbook 系数。sampleRate 是设备混合格式的采样率（通常 48k）。
        _low = Biquad.LowShelf(sampleRate, 800f, -8f, 1f);
        _mid = Biquad.Peaking(sampleRate, 1100f, 7f, 0.6f);
        _high = Biquad.HighShelf(sampleRate, 6000f, -9.5f, 1f);

        _lowR = _low;
        _midR = _mid;
        _highR = _high;
    }

    /// <summary>处理一对采样（左右）。返回补偿后的采样，已限幅到 int16 范围。</summary>
    public void Process(ref short left, ref short right)
    {
        float l = _high.Process(_mid.Process(_low.Process(left)));
        float r = _highR.Process(_midR.Process(_lowR.Process(right)));
        left = Clamp(l);
        right = Clamp(r);
    }

    private static short Clamp(float v)
    {
        if (v > short.MaxValue) return short.MaxValue;
        if (v < short.MinValue) return short.MinValue;
        return (short)Math.Round(v);
    }

    /// <summary>单个二阶节（Direct Form I），状态在实例里，跨帧连续。</summary>
    private struct Biquad
    {
        private float _b0, _b1, _b2, _a1, _a2;
        private float _x1, _x2, _y1, _y2;

        public float Process(float x)
        {
            float y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1;
            _x1 = x;
            _y2 = _y1;
            _y1 = y;
            return y;
        }

        public static Biquad LowShelf(int fs, float f0, float gainDb, float slope)
        {
            var (a, cos, alpha) = Precompute(fs, f0, gainDb, slope);
            float twoSqrtAAlpha = 2 * MathF.Sqrt(a) * alpha;
            float b0 = a * ((a + 1) - (a - 1) * cos + twoSqrtAAlpha);
            float b1 = 2 * a * ((a - 1) - (a + 1) * cos);
            float b2 = a * ((a + 1) - (a - 1) * cos - twoSqrtAAlpha);
            float a0 = (a + 1) + (a - 1) * cos + twoSqrtAAlpha;
            float a1 = -2 * ((a - 1) + (a + 1) * cos);
            float a2c = (a + 1) + (a - 1) * cos - twoSqrtAAlpha;
            return Normalize(b0, b1, b2, a0, a1, a2c);
        }

        public static Biquad HighShelf(int fs, float f0, float gainDb, float slope)
        {
            var (a, cos, alpha) = Precompute(fs, f0, gainDb, slope);
            float twoSqrtAAlpha = 2 * MathF.Sqrt(a) * alpha;
            float b0 = a * ((a + 1) + (a - 1) * cos + twoSqrtAAlpha);
            float b1 = -2 * a * ((a - 1) + (a + 1) * cos);
            float b2 = a * ((a + 1) + (a - 1) * cos - twoSqrtAAlpha);
            float a0 = (a + 1) - (a - 1) * cos + twoSqrtAAlpha;
            float a1 = 2 * ((a - 1) - (a + 1) * cos);
            float a2c = (a + 1) - (a - 1) * cos - twoSqrtAAlpha;
            return Normalize(b0, b1, b2, a0, a1, a2c);
        }

        public static Biquad Peaking(int fs, float f0, float gainDb, float q)
        {
            float A = MathF.Pow(10f, gainDb / 40f);
            float w0 = 2 * MathF.PI * f0 / fs;
            float alpha = MathF.Sin(w0) / (2 * q);
            float cos = MathF.Cos(w0);
            float b0 = 1 + alpha * A;
            float b1 = -2 * cos;
            float b2 = 1 - alpha * A;
            float a0 = 1 + alpha / A;
            float a1 = -2 * cos;
            float a2 = 1 - alpha / A;
            return Normalize(b0, b1, b2, a0, a1, a2);
        }

        private static (float A, float Cos, float Alpha) Precompute(int fs, float f0, float gainDb, float slope)
        {
            // 架式滤波器：A = 10^(dB/40)，alpha = sin(w0)/2 * sqrt((A + 1/A)(1/S - 1) + 2)
            float a = MathF.Pow(10f, gainDb / 40f);
            float w0 = 2 * MathF.PI * f0 / fs;
            float cos = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / 2f * MathF.Sqrt((a + 1f / a) * (1f / slope - 1f) + 2f);
            return (a, cos, alpha);
        }

        private static Biquad Normalize(float b0, float b1, float b2, float a0, float a1, float a2)
        {
            return new Biquad
            {
                _b0 = b0 / a0,
                _b1 = b1 / a0,
                _b2 = b2 / a0,
                _a1 = a1 / a0,
                _a2 = a2 / a0,
            };
        }
    }
}
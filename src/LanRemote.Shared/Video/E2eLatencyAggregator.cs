namespace LanRemote.Shared.Video;

/// <summary>
/// e2e 分段延迟聚合：采集→出帧 / 出帧→收到 / 收到→上屏 / 真 e2e。
///
/// 设计约束（见 C-timestamp-e2e §4.4/§4.6/§4.7）：
/// · 分位复用 <see cref="PerfRing"/>（256 环，<c>ceil(n·p/100)-1</c>）；排序/取窗口只在统计线程
///   调 <c>TakeWindow</c>，收包线程、渲染线程只做槽位 <c>Add/Clear</c>；
/// · <see cref="VideoPacketHeader.CaptureMs"/>==0（未对齐/不可测）时 e2e 整段 N/A，
///   绝不给 0 冒充实测读数；
/// · <see cref="VideoPacketHeader.FrameSeq"/> 不连续时清环，断裂样本不混进分位。
/// </summary>
public sealed class E2eLatencyAggregator
{
    private readonly PerfRing _capToEncode = new();
    private readonly PerfRing _encodeToArrive = new();
    private readonly PerfRing _arriveToPaint = new();
    private readonly PerfRing _e2e = new();

    private uint _lastSeq;
    private long _seqBreaks;

    /// <summary>能力位协商通过才启用；未协商时不写新字段、不读新字段，聚合整段 N/A。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>序号断裂（清环）累计次数。</summary>
    public long SeqBreaks => Interlocked.Read(ref _seqBreaks);

    /// <summary>收包线程：喂入一帧的序号与对齐轴时刻；序号断裂时清环并计数。</summary>
    public void OnArrival(uint seq, uint captureMs, uint encodeOutMs, long arriveTicks)
    {
        if (!Enabled) return;
        if (seq != 0)
        {
            if (_lastSeq != 0 && seq != unchecked(_lastSeq + 1))
            {
                // 断裂：四段子环一起清掉，旧基线作废，由这帧重新立序。
                Clear();
                Interlocked.Increment(ref _seqBreaks);
            }
            _lastSeq = seq;
        }

        // 采集→出帧（对齐轴 ms，被控端同机段）：采集不可测（CaptureMs=0）时整段 N/A。
        if (captureMs != 0)
        {
            long capToEncode = unchecked((long)encodeOutMs - (long)captureMs);
            if (capToEncode >= 0 && capToEncode < 10_000)
                _capToEncode.Add(capToEncode * 1000L);
        }

        // 出帧→收到（对齐轴 ms，含被控端待发队列 + 网络 + 时钟对齐误差）。
        if (encodeOutMs != 0)
        {
            long encodeToArrive = arriveTicks - (long)encodeOutMs;
            if (encodeToArrive >= 0 && encodeToArrive < 10_000)
                _encodeToArrive.Add(encodeToArrive * 1000L);
        }
    }

    /// <summary>渲染线程：上屏时刻；收到→上屏与 e2e 在这一帧上闭合。</summary>
    public void OnPaint(uint captureMs, long arriveTicks, long paintTicks)
    {
        if (!Enabled) return;
        long arriveToPaint = paintTicks - arriveTicks;
        if (arriveToPaint >= 0 && arriveToPaint < 10_000)
            _arriveToPaint.Add(arriveToPaint * 1000L);

        // 采集不可测（CaptureMs=0）：真 e2e 整段 N/A，禁止写 0。
        if (captureMs == 0) return;

        long e2e = paintTicks - (long)captureMs;
        if (e2e >= 0 && e2e < 10_000)
            _e2e.Add(e2e * 1000L);
    }

    /// <summary>清空四段样本（序号断裂 / 重同步时调用）。</summary>
    public void Clear()
    {
        _capToEncode.Clear();
        _encodeToArrive.Clear();
        _arriveToPaint.Clear();
        _e2e.Clear();
    }

    public PerfRing.Stat TakeCapToEncode() => _capToEncode.TakeWindow();
    public PerfRing.Stat TakeEncodeToArrive() => _encodeToArrive.TakeWindow();
    public PerfRing.Stat TakeArriveToPaint() => _arriveToPaint.TakeWindow();
    public PerfRing.Stat TakeE2e() => _e2e.TakeWindow();
}

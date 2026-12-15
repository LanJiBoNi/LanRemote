using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.UnitTests;

/// <summary>
/// 端到端延迟可测（阶段 0 e2e 埋点）的契约单测。
///
/// 守的是真机实测过的兼容坑：
/// <list type="bullet">
///   <item>新头 4 个尾部字段写出再解析必须一致；旧端短包解析不抛、新字段取 0/unknown。</item>
///   <item>能力位只占 bit14/bit15，不重排、不影响 bit0–13 语义。</item>
///   <item><c>CaptureMs==0</c>（未对齐/不可测）时 e2e 整段 N/A，绝不拿 0 冒充实测均值/分位。</item>
///   <item><c>FrameSeq</c> 不连续时清环，断裂样本不混进分位。</item>
/// </list>
/// </summary>
public static class E2eLatencyTests
{
    public static int Run()
    {
        int failed = 0;

        void Check(string name, bool ok, string? detail = null)
        {
            if (ok)
            {
                Console.WriteLine($"  PASS  {name}");
                return;
            }

            failed++;
            Console.WriteLine($"  FAIL  {name}{(detail == null ? "" : $"  → {detail}")}");
        }

        Console.WriteLine();
        Console.WriteLine("=== e2e 帧戳（帧头 / 兼容 / 能力位 / 聚合） ===");

        // ── 契约 1：新头完整包往返（H264） ─────────────────────────
        var h264 = new byte[VideoPayload.H264HeaderSize];
        VideoPayload.WriteH264Header(h264, keyframe: true, ptsMs: 1023,
            frameSeq: 7, captureMs: 1000, encodeOutMs: 1023, captureToEncodeUs: 320);
        var h = VideoPacketHeader.Parse(h264);
        Check("H264 完整包：关键帧标志回读一致", h.Keyframe);
        Check("H264 完整包：PtsMs 回读一致", h.PtsMs == 1023, $"实际 {h.PtsMs}");
        Check("H264 完整包：FrameSeq 回读一致", h.FrameSeq == 7, $"实际 {h.FrameSeq}");
        Check("H264 完整包：CaptureMs 回读一致", h.CaptureMs == 1000, $"实际 {h.CaptureMs}");
        Check("H264 完整包：EncodeOutMs 回读一致", h.EncodeOutMs == 1023, $"实际 {h.EncodeOutMs}");
        Check("H264 完整包：CaptureToEncodeUs 回读一致", h.CaptureToEncodeUs == 320, $"实际 {h.CaptureToEncodeUs}");
        Check("H264 完整包：AU 数据起点偏移不变", h.DataOffset == 6, $"实际 {h.DataOffset}");

        // ── 契约 2：新头完整包往返（RawBgra） ──────────────────────
        var raw = new byte[VideoPayload.RawHeaderSize];
        VideoPayload.WriteRawHeader(raw, keyframe: false, ptsMs: 200,
            x: 10, y: 20, w: 300, h: 180,
            frameSeq: 9, captureMs: 190, encodeOutMs: 200, captureToEncodeUs: 411);
        var rh = VideoPacketHeader.Parse(raw);
        Check("RawBgra 完整包：坐标回读一致", rh.X == 10 && rh.Y == 20 && rh.Width == 300 && rh.Height == 180,
            $"实际 {rh.X},{rh.Y},{rh.Width},{rh.Height}");
        Check("RawBgra 完整包：FrameSeq 回读一致", rh.FrameSeq == 9, $"实际 {rh.FrameSeq}");
        Check("RawBgra 完整包：CaptureMs 回读一致", rh.CaptureMs == 190, $"实际 {rh.CaptureMs}");
        Check("RawBgra 完整包：EncodeOutMs 回读一致", rh.EncodeOutMs == 200, $"实际 {rh.EncodeOutMs}");
        Check("RawBgra 完整包：CaptureToEncodeUs 回读一致", rh.CaptureToEncodeUs == 411, $"实际 {rh.CaptureToEncodeUs}");
        Check("RawBgra 完整包：AU 数据起点偏移不变", rh.DataOffset == 14, $"实际 {rh.DataOffset}");

        // ── 契约 3：旧端短包（只有 codec+flags+pts）解析不抛、新字段为 0 ──
        // 手工拼 6 字节旧头：codec=H264, flags=0, pts=555（LE）。
        var shortPkt = new byte[] { 1, 0, 0x2B, 0x02, 0x00, 0x00 };
        VideoPacketHeader sh;
        try
        {
            sh = VideoPacketHeader.Parse(shortPkt);
            Check("旧端短包：解析不抛异常", true);
        }
        catch (Exception ex)
        {
            Check("旧端短包：解析不抛异常", false, ex.Message);
            return failed;
        }
        Check("旧端短包：PtsMs 正常回读", sh.PtsMs == 555, $"实际 {sh.PtsMs}");
        Check("旧端短包：FrameSeq 缺省 0/unknown", sh.FrameSeq == 0, $"实际 {sh.FrameSeq}");
        Check("旧端短包：CaptureMs 缺省 0/unknown", sh.CaptureMs == 0, $"实际 {sh.CaptureMs}");
        Check("旧端短包：EncodeOutMs 缺省 0/unknown", sh.EncodeOutMs == 0, $"实际 {sh.EncodeOutMs}");
        Check("旧端短包：CaptureToEncodeUs 缺省 0/unknown", sh.CaptureToEncodeUs == 0, $"实际 {sh.CaptureToEncodeUs}");

        // ── 契约 4：能力位 bit14/15 协商判定，不影响 bit0–13 语义 ──
        Check("能力位：E2eFrameSeq 占 bit14", AgentCapabilities.E2eFrameSeq == (AgentCapabilities)(1u << 14),
            $"实际 0x{(ushort)AgentCapabilities.E2eFrameSeq:X4}");
        Check("能力位：E2eFrameStamp 占 bit15", AgentCapabilities.E2eFrameStamp == (AgentCapabilities)(1u << 15),
            $"实际 0x{(ushort)AgentCapabilities.E2eFrameStamp:X4}");

        var caps = AgentCapabilities.FileTransfer | AgentCapabilities.Audio
                   | AgentCapabilities.E2eFrameSeq | AgentCapabilities.E2eFrameStamp;
        Check("能力位：bit14 协商判定为支持", (caps & AgentCapabilities.E2eFrameSeq) != 0);
        Check("能力位：bit15 协商判定为支持", (caps & AgentCapabilities.E2eFrameStamp) != 0);
        Check("能力位：低 14 位原有语义保留", (caps & AgentCapabilities.FileTransfer) != 0 && (caps & AgentCapabilities.Audio) != 0);
        Check("能力位：bit14/15 掩码与低 14 位不串位",
            ((ushort)caps & 0xC000) == 0xC000 && ((ushort)caps & 0x3FFF) != 0);

        // ── 契约 5：CaptureMs==0 时聚合不给 e2e 样本（N/A 而不是 0） ──
        var agg = new E2eLatencyAggregator();
        agg.OnArrival(seq: 1, captureMs: 0, encodeOutMs: 0, arriveTicks: 1000);
        agg.OnPaint(captureMs: 0, arriveTicks: 1000, paintTicks: 1010);
        Check("不可测帧：真 e2e 不出样本", agg.TakeE2e().Count == 0);
        Check("不可测帧：采集→出帧不出样本", agg.TakeCapToEncode().Count == 0);
        Check("不可测帧：出帧→收到不出样本", agg.TakeEncodeToArrive().Count == 0);

        // 可测帧才落槽位：e2e = paint − CaptureMs = 1515 − 1000 = 515ms。
        agg.OnArrival(seq: 2, captureMs: 1000, encodeOutMs: 1020, arriveTicks: 1500);
        agg.OnPaint(captureMs: 1000, arriveTicks: 1500, paintTicks: 1515);
        var e2e = agg.TakeE2e();
        Check("可测帧：真 e2e 出 1 个样本", e2e.Count == 1, $"实际 {e2e.Count}");
        Check("可测帧：e2e 分位值 ≈ 515ms", e2e.P50 / 1000.0 is >= 514.0 and <= 516.0,
            $"实际 {e2e.P50}µs");

        // 未协商（Enabled=false）：不读新字段、不落槽位。
        var aggOff = new E2eLatencyAggregator { Enabled = false };
        aggOff.OnArrival(seq: 1, captureMs: 1000, encodeOutMs: 1001, arriveTicks: 2000);
        aggOff.OnPaint(captureMs: 1000, arriveTicks: 2000, paintTicks: 2005);
        Check("未协商：真 e2e 不出样本", aggOff.TakeE2e().Count == 0);

        // ── 契约 6：FrameSeq 断裂触发清环并计数 ─────────────────────
        var agg2 = new E2eLatencyAggregator();
        for (uint i = 1; i <= 3; i++)
        {
            agg2.OnArrival(i, 1000, 1000 + i, 2000 + i);
            agg2.OnPaint(1000, 2000 + i, 2005 + i);
        }
        var before = agg2.TakeE2e();
        Check("断裂前：环内有 3 个样本", before.Count == 3, $"实际 {before.Count}");

        // 序号从 3 跳到 5（缺 4）= 断裂。
        agg2.OnArrival(seq: 5, captureMs: 1000, encodeOutMs: 1005, arriveTicks: 2100);
        Check("断裂：清环计数 +1", agg2.SeqBreaks == 1, $"实际 {agg2.SeqBreaks}");
        var after = agg2.TakeE2e();
        Check("断裂：旧样本已清环，不混进分位", after.Count == 0, $"实际 {after.Count}");

        return failed;
    }
}

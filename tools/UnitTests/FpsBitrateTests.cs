using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.UnitTests;

/// <summary>
/// 2026-12-18 现场三条口径的契约单测：
///   ① 码率不再随 fps 线性翻倍（120fps 只加 15%）；
///   ② DisplayMode 尾部追加 ForceVirtual/Fps 后，旧 5 字节载荷仍能解析；
///   ③ 帧率驱动的虚拟屏请求能把这两个字段原样带到被控端。
/// </summary>
internal static class FpsBitrateTests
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

        // ── ① 码率：60fps 基准不变，120fps 只多 15% ──
        int br2560 = BitratePlan.Compute(2560, 1600, 60);
        Check("2560×1600@60 ≈ 19660kbps（0.08bpp 基准不变）", Math.Abs(br2560 - 19660) <= 2, $"实际 {br2560}");

        int br60 = BitratePlan.Compute(3440, 1440, 60);
        int br120 = BitratePlan.Compute(3440, 1440, 120);
        Check("3440×1440@60 ≈ 23777kbps", Math.Abs(br60 - 23777) <= 2, $"实际 {br60}");
        Check("3440×1440@120 只比 @60 高 15%（旧公式是 200%）",
            Math.Abs((double)br120 / br60 - 1.15) < 0.005, $"实际 {br120} / {br60} = {(double)br120 / br60:F3}");
        Check("3440×1440@120 不再是 47.5Mbps 那一档", br120 < 30000, $"实际 {br120}");

        int br144 = BitratePlan.Compute(3440, 1440, 144);
        Check("144fps 折算仍高于 120fps（帧率越高码率仍递增，只是不成正比）", br144 > br120, $"{br144} vs {br120}");
        Check("等效帧率：60 以内原样", Math.Abs(BitratePlan.EffectiveFps(30) - 30) < 0.001);
        Check("等效帧率：120 → 69", Math.Abs(BitratePlan.EffectiveFps(120) - 69) < 0.001,
            $"实际 {BitratePlan.EffectiveFps(120):F2}");
        Check("极小屏也夹到 6000 下限", BitratePlan.Compute(640, 480, 30) == BitratePlan.MinKbps);
        Check("8K@240 夹到 60000 上限", BitratePlan.Compute(7680, 4320, 240) == BitratePlan.MaxKbps);

        // ── ② DisplayMode 尾字段：旧载荷（5 字节）必须还能解析 ──
        var legacy = new byte[] { 0x48, 0x0D, 0x00, 0x06, 0x01 };   // 3400×1536 跟随当前显示屏
        var oldParsed = DisplayModeMessage.Parse(legacy);
        Check("旧 5 字节载荷：宽高正确", oldParsed.Width == 3400 && oldParsed.Height == 1536,
            $"实际 {oldParsed.Width}×{oldParsed.Height}");
        Check("旧 5 字节载荷：Follow 保留", oldParsed.Follow == 1, $"实际 {oldParsed.Follow}");
        Check("旧 5 字节载荷：ForceVirtual 缺省 0", oldParsed.ForceVirtual == 0, $"实际 {oldParsed.ForceVirtual}");
        Check("旧 5 字节载荷：Fps 缺省 0", oldParsed.Fps == 0, $"实际 {oldParsed.Fps}");

        var only4 = DisplayModeMessage.Parse(new byte[] { 0x48, 0x0D, 0x00, 0x06 });
        Check("更旧的 4 字节载荷也不抛", only4.Width == 3400 && only4.Height == 1536 && only4.Follow == 0);

        // ── ③ 新字段往返：帧率驱动虚拟屏必须原样到达被控端 ──
        var message = new DisplayModeMessage
        {
            Width = 2560,
            Height = 1600,
            Follow = 0,
            ForceVirtual = 1,
            Fps = 120,
        };
        var round = DisplayModeMessage.Parse(message.Serialize());
        Check("往返：宽高", round.Width == 2560 && round.Height == 1600, $"{round.Width}×{round.Height}");
        Check("往返：ForceVirtual=1", round.ForceVirtual == 1, $"实际 {round.ForceVirtual}");
        Check("往返：Fps=120", round.Fps == 120, $"实际 {round.Fps}");
        Check("序列化后长度 7 字节（尾字段只追加）", message.Serialize().Length == 7,
            $"实际 {message.Serialize().Length}");

        // 帧率驱动虚拟屏：宽高等于物理原生也必须走虚拟屏（否则面板 60Hz 永远出不了 120fps）。
        var sameAsNative = new DisplayModeMessage { Width = 2560, Height = 1600, ForceVirtual = 1, Fps = 120 };
        Check("同原生尺寸 + ForceVirtual 仍能表达『走虚拟屏』", sameAsNative.ForceVirtual == 1 && sameAsNative.Fps == 120);

        // ── ④ B1 修复：建屏后可达帧率 = Min(会话请求, 屏刷新)，请求值不被低刷新屏污染 ──
        // 物理屏 60 起流封顶后，建到 120Hz 虚拟屏：可达帧率抬回 120（核心回归用例）。
        Check("请求120 + 屏刷新120 → 可达120（虚拟屏抬回）",
            FpsPlan.AttainableAfterScreen(120, 120) == 120, $"实际 {FpsPlan.AttainableAfterScreen(120, 120)}");
        Check("请求120 + 屏刷新60 → 可达60（物理屏封顶）",
            FpsPlan.AttainableAfterScreen(120, 60) == 60, $"实际 {FpsPlan.AttainableAfterScreen(120, 60)}");
        Check("请求120 + 屏刷新未知(0) → 不压请求值120",
            FpsPlan.AttainableAfterScreen(120, 0) == 120, $"实际 {FpsPlan.AttainableAfterScreen(120, 0)}");
        Check("请求60 + 屏刷新120 → 可达60（请求值更低，不被屏刷新抬高）",
            FpsPlan.AttainableAfterScreen(60, 120) == 60, $"实际 {FpsPlan.AttainableAfterScreen(60, 120)}");
        Check("请求0 + 屏刷新60 → 兜底60",
            FpsPlan.AttainableAfterScreen(0, 60) == 60, $"实际 {FpsPlan.AttainableAfterScreen(0, 60)}");
        Check("请求300 + 屏刷新240 → 钳到240上限",
            FpsPlan.AttainableAfterScreen(300, 240) == 240, $"实际 {FpsPlan.AttainableAfterScreen(300, 240)}");
        Check("请求1 + 屏刷新60 → 钳到5下限",
            FpsPlan.AttainableAfterScreen(1, 60) == 5, $"实际 {FpsPlan.AttainableAfterScreen(1, 60)}");

        return failed;
    }
}

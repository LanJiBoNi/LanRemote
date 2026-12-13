using LanRemote.Agent.Capture;
using LanRemote.Shared;
using LanRemote.Shared.Video;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 只读的"分辨率链路体检"：不切模式、不改配置、不监听端口、不当被控端，
/// 只把分辨率链路要用的三份事实读出来并按生产日志格式打印，方便用户在被控机上
/// 直接 <c>LanRemote.Agent.exe --probe-display</c> 出可 grep 的一条链日志：
///
///   [模式表]  /  [切档] 模式存在=是|否  /  [编码尺寸] 屏=W×H → 编码=W×H  /  [帧率]
///
/// 为什么要这个：改分辨率真机验证必须发生在被控机上（MENGYAN），而现场又不允许
/// 自动部署；这个自检让"模式表到底有没有那一档、编码尺寸到底取了多少"在真机上可自证。
/// </summary>
public static class DisplayProbe
{
    private static readonly (int W, int H)[] Tiers =
    {
        (3440, 1440),
        (3840, 1600),
        (5120, 2880),
        (7680, 4320),
    };

    public static int Run(string[] args)
    {
        string? outFile = ValueOf(args, "--probe-out");

        var lines = new List<string>();
        void Emit(string s)
        {
            lines.Add(s);
            Console.WriteLine(s);
        }

        Emit("=== LanRemote 分辨率链路体检（只读：不切模式、不改配置、不监听端口）===");
        Emit($"机器：{Environment.MachineName}  时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        // ① 本机显示输出（含实际刷新率，与客户端界面"屏刷新 Hz"同源）
        var monitors = Monitors.Enumerate();
        foreach (var m in monitors)
        {
            Emit($"[显示] {m.Name} {m.Width}×{m.Height}@{m.Hz}Hz 主屏={m.Primary}");
        }

        var active = monitors.FirstOrDefault(m => m.Primary) ?? monitors.FirstOrDefault();

        // ② 虚拟屏模式表（MTT VDD 的 vdd_settings.xml）
        string vddConfig = Env("LR_VDD_CONFIG", VddModeSource.DefaultConfigPath);
        var modes = VddModeSource.Parse(vddConfig, out string parseDetail);
        Emit($"[模式表] {parseDetail}");
        if (modes.Count > 0)
        {
            Emit($"[模式表] 明细：" + string.Join(", ", modes.Select(m => $"{m.W}×{m.H}@{m.Hz}")));
        }

        foreach (var (w, h) in Tiers)
        {
            bool present = modes.Any(m => m.W == w && m.H == h);
            Emit($"[切档] 体检 请求 {w}×{h} → 模式存在={(present ? "是" : "否")}"
                 + (present ? " → 可直接切（真机切档时会打 rc/读回/编码三行）"
                           : " → 切档时会先 [补档]（改 vdd_settings.xml + 重启驱动实例），补档后仍没有就如实 FAIL"));
        }

        // ③ 编码尺寸：唯一事实源=这块屏实际像素（这里演示的正是 StartPipeline 的取值规则）
        if (active != null)
        {
            int encW = active.Width;
            int encH = active.Height;
            Emit($"[编码尺寸] 屏={active.Width}×{active.Height} → 编码={encW}×{encH}"
                 + $"（锁定=False，锁定档=0×0，请求=0×0，屏刷新={active.Hz}Hz）");
            Emit($"[渲染面] 编码 {encW}×{encH} → 渲染 {encW}×{encH}（1:1 不缩放）");

            // ④ 帧率：目标不许超过屏实际刷新率
            int target = 120;
            int fps = active.Hz > 0 ? Math.Min(target, active.Hz) : target;
            if (active.Hz > 0 && target > active.Hz)
            {
                Emit($"[帧率] FAIL：请求 {target}fps 高于屏幕实际刷新率 {active.Hz}Hz → 按 {fps}fps 起流");
            }
            else
            {
                Emit($"[帧率] 请求 {target}fps ≤ 屏刷新 {(active.Hz > 0 ? active.Hz.ToString() : "未知")}Hz → 按 {fps}fps 起流");
            }
        }
        else
        {
            Emit("[显示] FAIL：一块屏都没枚举到");
        }

        // ⑤ 虚拟屏设备是否在位（只读枚举，不激活）
        Emit($"[输出] 虚拟屏在位={VirtualScreen.Active} 已确认={VirtualScreen.Confirmed} "
             + $"设备={(VirtualScreen.VirtualDeviceName ?? "未识别")}");

        Emit("=== 体检结束（真机切档请在被控端选一档分辨率，然后 grep [切档]/[编码尺寸]/[补档]/[降级]）===");

        if (!string.IsNullOrWhiteSpace(outFile))
        {
            try
            {
                File.WriteAllLines(outFile!, lines);
                Console.WriteLine($"已写入 {outFile}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"写 {outFile} 失败：{ex.Message}");
            }
        }

        return 0;
    }

    private static string Env(string name, string fallback)
    {
        string? v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? fallback : v!;
    }

    private static string? ValueOf(string[] args, string flag)
    {
        int i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}

using System.Diagnostics;
using System.Text.RegularExpressions;
using LanRemote.Shared;

namespace LanRemote.Agent.Capture;

/// <summary>
/// 把显示器映射到 DXGI 输出序号（ffmpeg ddagrab 的 output_idx）。
/// ffmpeg 没有暴露枚举接口，这里用「逐个试探 + 解析分辨率」建映射表，结果按进程缓存。
/// 分辨率有歧义（两块屏同分辨率）时不猜，直接返回 -1 让上层回退 GDI。
/// </summary>
public static class DxgiOutputs
{
    private const int MaxProbe = 4;

    private static readonly object Gate = new();
    private static readonly Dictionary<(int W, int H), List<int>> BySize = new();
    private static bool _probed;
    private static string? _probedFor;

    /// <summary>清空进程级缓存：桌面切换（尤其是安全桌面）后探测结果会过期。</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            _probed = false;
            _probedFor = null;
            BySize.Clear();
        }
    }

    /// <summary>返回该显示器对应的 DXGI 输出序号，无法确定时返回 -1。</summary>
    public static int Resolve(string ffmpegPath, MonitorInfo monitor)
    {
        if (string.IsNullOrEmpty(ffmpegPath) || monitor == null) return -1;

        lock (Gate)
        {
            if (!_probed || !string.Equals(_probedFor, ffmpegPath, StringComparison.OrdinalIgnoreCase))
            {
                Probe(ffmpegPath);
                _probed = true;
                _probedFor = ffmpegPath;
            }

            var key = (monitor.Width & ~1, monitor.Height & ~1);
            if (BySize.TryGetValue(key, out var list) && list.Count == 1)
            {
                return list[0];
            }

            // 分辨率对不上时，主屏通常就是输出 0，作为兜底猜测
            if (monitor.Primary && BySize.Count > 0)
            {
                return 0;
            }

            return -1;
        }
    }

    private static void Probe(string ffmpegPath)
    {
        BySize.Clear();
        for (int i = 0; i < MaxProbe; i++)
        {
            var (w, h) = ProbeOne(ffmpegPath, i);
            if (w <= 0 || h <= 0) continue;

            var key = (w & ~1, h & ~1);
            if (!BySize.TryGetValue(key, out var list))
            {
                list = new List<int>();
                BySize[key] = list;
            }
            list.Add(i);
        }

        foreach (var pair in BySize)
        {
            Log.Info($"DXGI 输出探测：{pair.Key.W}x{pair.Key.H} → 序号 {string.Join(",", pair.Value)}");
        }
    }

    private static (int W, int H) ProbeOne(string ffmpegPath, int index)
    {
        try
        {
            var psi = new ProcessStartInfo(
                ffmpegPath,
                $"-hide_banner -loglevel info -f lavfi -i ddagrab=output_idx={index} -frames:v 1 -f null -")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi);
            if (proc == null) return (0, 0);

            string error = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(4000))
            {
                try { proc.Kill(true); } catch { /* 探测失败不影响主流程 */ }
            }

            var match = Regex.Match(error, @"ddagrab.*?(\d{3,5})x(\d{3,5})");
            if (!match.Success)
            {
                match = Regex.Match(error, @"Video:.*?(\d{3,5})x(\d{3,5})");
            }
            if (!match.Success) return (0, 0);

            return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
        }
        catch
        {
            return (0, 0);
        }
    }
}
using System.Diagnostics;
using System.Text;
using LanRemote.Shared;

namespace LanRemote.Agent.Encoding;

/// <summary>ffmpeg 可执行文件的定位与能力探测。</summary>
public static class Ffmpeg
{
    private static HashSet<string>? _cachedEncoders;

    /// <summary>按优先级查找 ffmpeg。</summary>
    public static string? Locate(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return FfmpegLocator.Locate(explicitPath);
        }

        return FfmpegLocator.Locate(null);
    }

    /// <summary>读取 ffmpeg 支持的编码器名称集合（结果缓存）。</summary>
    public static HashSet<string> GetEncoders(string ffmpegPath)
    {
        if (_cachedEncoders != null) return _cachedEncoders;

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var psi = new ProcessStartInfo(ffmpegPath, "-hide_banner -encoders")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi);
            if (proc != null)
            {
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(5000);

                foreach (var line in output.Split('\n'))
                {
                    // 形如： " V....D h264_nvenc           NVIDIA NVENC H.264 encoder"
                    var trimmed = line.Trim();
                    int space = trimmed.IndexOf(' ');
                    if (space <= 0 || space + 1 >= trimmed.Length) continue;

                    var rest = trimmed[(space + 1)..].TrimStart();
                    int nameEnd = rest.IndexOf(' ');
                    var name = nameEnd > 0 ? rest[..nameEnd] : rest;
                    if (name.Length > 1 && name.All(c => char.IsLetterOrDigit(c) || c == '_'))
                    {
                        set.Add(name);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"探测 ffmpeg 编码器失败：{ex.Message}");
        }

        _cachedEncoders = set;
        return set;
    }

    private static bool? _cudaDerive;
    private static string _cudaDerivePath = string.Empty;
    private static readonly object CudaGate = new();

    /// <summary>
    /// 这台机器的 ffmpeg 能不能把 ddagrab 的 d3d11 帧派生成 CUDA 帧（GPU 内缩放的前提）。
    ///
    /// 实测（2026-12-13，随包的 ffmpeg 124MB）：`hwmap=derive_device=cuda` 直接返回
    /// error -40「Function not implemented」——scale_cuda 滤镜本身存在，但 D3D11→CUDA 派生
    /// 没实现，所以纯 GPU 4:4:4 缩放这条路在当前二进制上根本走不通。
    /// 这里做一次性探测（~300ms，进程内缓存），探测不通过就不再白起一条失败的 ffmpeg，
    /// 而是明确走 CPU 回读 + 实测吞吐封顶，并在日志/诊断里写清原因。
    /// </summary>
    public static bool CanDeriveCudaFromD3d11()
    {
        lock (CudaGate)
        {
            if (_cudaDerive.HasValue) return _cudaDerive.Value;
        }

        string? path = FfmpegLocator.Locate(null);
        if (string.IsNullOrWhiteSpace(path))
        {
            lock (CudaGate) { _cudaDerive = false; _cudaDerivePath = "无 ffmpeg"; }
            return false;
        }

        bool ok = false;
        string why = string.Empty;
        try
        {
            var psi = new ProcessStartInfo(path,
                "-hide_banner -loglevel error -f lavfi -i ddagrab=framerate=1:output_idx=0:draw_mouse=0 "
                + "-vf hwmap=derive_device=cuda -frames:v 1 -f null -")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi);
            if (proc != null)
            {
                var err = proc.StandardError.ReadToEnd();
                proc.WaitForExit(4000);
                ok = proc.HasExited && proc.ExitCode == 0;
                if (!ok) why = err.Split('\n').FirstOrDefault(l => l.Contains("hwmap") || l.Contains("cuda")) ?? err.Trim();
            }
        }
        catch (Exception ex)
        {
            why = ex.Message;
        }

        lock (CudaGate)
        {
            _cudaDerive = ok;
            _cudaDerivePath = ok ? path : $"不可用（{why}）";
        }

        Log.Info(ok
            ? "[缩放] 探测：d3d11→cuda 派生可用，GPU 内缩放（scale_cuda）这条路会优先尝试"
            : $"[缩放] 探测：d3d11→cuda 派生不可用 → GPU 内缩放不可用，改走 CPU 回读并封顶帧率。原因：{why}");
        return ok;
    }
}
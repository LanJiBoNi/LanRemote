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
}
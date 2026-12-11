namespace LanRemote.Shared;

/// <summary>client / agent 共用的 ffmpeg 定位逻辑。</summary>
public static class FfmpegLocator
{
    private static string? _cached;

    public static string? Locate(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath) ? explicitPath : null;
        }

        if (_cached != null && File.Exists(_cached)) return _cached;

        var env = Environment.GetEnvironmentVariable("LANREMOTE_FFMPEG");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            _cached = env;
            return env;
        }

        foreach (var dir in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "ffmpeg") })
        {
            try
            {
                var candidate = Path.Combine(dir, "ffmpeg.exe");
                if (File.Exists(candidate))
                {
                    _cached = candidate;
                    return candidate;
                }
            }
            catch
            {
                // 忽略非法路径
            }
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), "ffmpeg.exe");
                if (File.Exists(candidate))
                {
                    _cached = candidate;
                    return candidate;
                }
            }
            catch
            {
                // 忽略非法路径
            }
        }

        return null;
    }
}
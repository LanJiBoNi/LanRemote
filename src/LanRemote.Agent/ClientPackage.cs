namespace LanRemote.Agent;

/// <summary>
/// 被控端手边那份"控制端包"。两端其实是同一个可执行文件，只是启动时按角色装配，
/// 所以被控端完全可以把手里这份程序借给版本更旧的控制端，让它自己换上来。
///
/// 找包顺序（先近后远，都是"绝对路径"，因为控制端要靠这个路径来拉）：
///   1. 被控端目录里的 LanRemote.Client.exe（发布包里就摆在旁边）；
///   2. 被控端目录里的 LanRemote.exe（合并版 exe）；
///   3. 接收目录里最新的 LanRemote.Client*.exe（手动传上来的）；
///   4. 自己就是那个合并版/控制端 exe 时，就用自己。
/// 没有就返回 null，握手时对应字段留空，控制端也就不会走"更新自己"这条路。
/// </summary>
public static class ClientPackage
{
    private const long MinSize = 1_000_000;   // 太小的必是传坏了，别让控制端拿它去覆盖自己

    private static readonly object Gate = new();
    private static string? _cached;
    private static long _cachedAt;

    public static string? Find(AgentOptions options)
    {
        lock (Gate)
        {
            long now = Environment.TickCount64;
            if (_cached != null && now - _cachedAt < 30_000) return _cached;
            _cachedAt = now;
            _cached = Scan(options);
            return _cached;
        }
    }

    /// <summary>包里带的大小，找不到就是 0。</summary>
    public static long SizeOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string? Scan(AgentOptions options)
    {
        string self = Path.GetFullPath(Environment.ProcessPath ?? string.Empty);

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "LanRemote.Client.exe"),
            Path.Combine(AppContext.BaseDirectory, "LanRemote.exe"),
        };

        try
        {
            string dir = Path.GetFullPath(options.ResolveReceiveDir());
            if (Directory.Exists(dir))
            {
                candidates.AddRange(Directory
                    .EnumerateFiles(dir, "LanRemote.Client*.exe")
                    .OrderByDescending(File.GetLastWriteTimeUtc));
            }
        }
        catch
        {
            // 接收目录读不到不影响主流程，继续看目录里那份
        }

        // 自己就是合并版/控制端 exe：同一个文件既能当控制端也能当被控端，直接拿自己当包
        string selfName = Path.GetFileName(self);
        if (selfName.Equals("LanRemote.exe", StringComparison.OrdinalIgnoreCase) ||
            selfName.Equals("LanRemote.Client.exe", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Insert(0, self);
        }

        foreach (string candidate in candidates)
        {
            if (!LooksUsable(candidate)) continue;
            return Path.GetFullPath(candidate);
        }

        return null;
    }

    private static bool LooksUsable(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length >= MinSize;
        }
        catch
        {
            return false;
        }
    }
}
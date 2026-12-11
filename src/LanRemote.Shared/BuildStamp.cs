namespace LanRemote.Shared;

/// <summary>
/// 程序生成时间戳。"哪份更新包更新"靠时间比，不靠人工维护版本号——
/// 发布一次时间就变了，被控端一看手上的包比自己在跑的还新，就能自己动手更新。
/// </summary>
public static class BuildStamp
{
    /// <summary>当前进程这个 exe 的生成时间（UTC ticks）；取不到就是 0。</summary>
    public static long TicksUtc { get; } = TicksOf(Environment.ProcessPath);

    /// <summary>某个文件的生成时间（UTC ticks）；文件不存在或读不到就是 0。</summary>
    public static long TicksOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;

        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;
        }
        catch
        {
            return 0;
        }
    }
}
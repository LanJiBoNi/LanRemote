namespace LanRemote.Shared.Net;

/// <summary>
/// 断链自动重连的退避策略（1s/2s/4s/8s，最多 8 次）。
///
/// 为什么抽成纯函数：现场要求"出问题要尝试重连"，而重连这块最容易出的错不是连不上，
/// 而是"退避时间算错 / 无限重试把用户困在重连里 / 恢复后不重建管线"。
/// 把时间表做成可单测的常量，两端（控制端会话、将来可能的被控端回连）共用一份。
/// </summary>
public static class ReconnectPolicy
{
    /// <summary>最多尝试次数（第 8 次失败才放弃并提示用户）。</summary>
    public const int MaxAttempts = 8;

    /// <summary>第 attempt 次（从 1 开始）重试前等待的毫秒：1s / 2s / 4s / 8s / 8s …（封顶 8s）。</summary>
    public static int DelayMs(int attempt)
    {
        if (attempt <= 1) return 1000;
        int ms = 1000 << Math.Min(attempt - 1, 3);   // 1s,2s,4s,8s 之后固定 8s
        return Math.Min(ms, 8000);
    }

    /// <summary>给界面用的一句话：重连中 3/8。</summary>
    public static string ProgressText(int attempt, int max = MaxAttempts) =>
        $"重连中 {Math.Clamp(attempt, 1, max)}/{max}";

    /// <summary>还允许再试吗（attempt 是已经失败过的次数）。</summary>
    public static bool ShouldRetry(int failedAttempts) => failedAttempts < MaxAttempts;
}

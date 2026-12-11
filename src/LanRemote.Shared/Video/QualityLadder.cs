namespace LanRemote.Shared.Video;

/// <summary>
/// 帧率档位与升降档规则（纯策略，无 UI/进程依赖，必须可单测）。
///
/// 为什么要有它：档位此前散落在客户端界面的一个私有数组里，自适应降档从 60 直接跳到 30，
/// 用户感受是"设了 60 却只有 30"。改成连续档位后，压力大的时候只损失一档（10~15 fps），
/// 不会再出现整档腰斩。
/// </summary>
public static class QualityLadder
{
    /// <summary>由低到高排列的档位。界面下拉与自适应都用这一份，别再各写一份。</summary>
    public static readonly int[] Fps = { 30, 40, 45, 50, 60, 90, 120, 144, 165, 240 };

    /// <summary>默认目标帧率（界面默认选中项）。</summary>
    public const int DefaultFps = 60;

    /// <summary>比 current 低一档；已经是最低档时返回 current。</summary>
    public static int NextLower(int current)
    {
        for (int i = Fps.Length - 1; i >= 0; i--)
        {
            if (Fps[i] < current) return Fps[i];
        }

        return current;
    }

    /// <summary>比 current 高一档；已经是最高档时返回 current。</summary>
    public static int NextHigher(int current)
    {
        foreach (int fps in Fps)
        {
            if (fps > current) return fps;
        }

        return current;
    }

    /// <summary>把任意帧率夹到最近的合法档位（不在表里就取不超过它的最大档）。</summary>
    public static int Clamp(int fps)
    {
        if (fps >= Fps[^1]) return Fps[^1];

        int result = Fps[0];
        foreach (int candidate in Fps)
        {
            if (candidate <= fps) result = candidate;
            else break;
        }

        return result;
    }

    /// <summary>档位是否合法（用于参数校验）。</summary>
    public static bool IsValid(int fps) => Array.IndexOf(Fps, fps) >= 0;
}
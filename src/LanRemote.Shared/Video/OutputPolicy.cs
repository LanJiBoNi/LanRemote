namespace LanRemote.Shared.Video;

/// <summary>
/// 输出档位 → 是否需要超级屏（虚拟显示器）的纯判定。
///
/// 抽成纯函数的原因：选了非原生档就要先把"关闭屏幕"（走超级屏）自动打开，
/// 切回跟随被控端/原生再自动收回。这条判定以前散在下拉回调和回执回滚里，
/// 尺寸一变就对不上，所以把"请求尺寸是否等于物理原生"这个唯一判据做成可单测的静态函数。
/// </summary>
public static class OutputPolicy
{
    /// <summary>档位编号（与客户端 OutputMode 声明顺序一致）。</summary>
    public const int ModeClientScreen = 0;
    public const int ModeNative = 1;
    public const int ModeCustom = 2;

    /// <summary>
    /// 所选档需要建超级屏时返回 true：非跟随被控端档，且请求尺寸与物理原生不一致。
    /// 任一尺寸非法时按"不需要"处理，避免在信息不全时误关物理屏。
    /// </summary>
    public static bool NeedsSuperScreen(int mode, int reqW, int reqH, int nativeW, int nativeH)
    {
        if (mode == ModeNative) return false;
        if (reqW <= 0 || reqH <= 0 || nativeW <= 0 || nativeH <= 0) return false;
        return reqW != nativeW || reqH != nativeH;
    }

    /// <summary>切回跟随被控端（原生）档时，应收回"关闭屏幕"开关、还原物理屏。</summary>
    public static bool RestorePhysical(int mode) => mode == ModeNative;
}

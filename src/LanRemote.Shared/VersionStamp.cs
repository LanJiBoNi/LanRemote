namespace LanRemote.Shared;

/// <summary>
/// 两端版本标识。发布一次就改一次：握手时两端版本必须相等，否则由控制端发起强制更新。
///
/// 为什么不再只靠"exe 文件时间"：单文件自解压、跨机复制、浏览器/网盘下载都会改写 mtime，
/// 同一次发布的两端 mtime 又天生差几秒，"比时间"在任何跨机器场景下都不准。
/// 版本号是写死在程序里的字符串，谁是什么版本由它自己说了算。
/// </summary>
public static class VersionStamp
{
    /// <summary>
    /// 当前版本。**动了协议、界面行为或者要两端一起换的时候，一定要改这里**，
    /// 两端重新发布后才会重新对齐。
    /// </summary>
    public const string Version = "1.1.14";

    /// <summary>给人看的版本串：v1.1.0。</summary>
    public static string Display => "v" + Version;

    /// <summary>把对端报上来的版本串整理成可比较的样子；空串表示"对方是没版本号的老版本"。</summary>
    public static string Normalize(string? text)
    {
        string value = (text ?? string.Empty).Trim();
        return value.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? value[1..].Trim() : value;
    }

    public static string DisplayOf(string? text)
    {
        string value = Normalize(text);
        return value.Length == 0 ? "未知版本" : "v" + value;
    }

    /// <summary>
    /// 版本比较：大于是"对方更新"，小于是"对方更旧"，0 是相同。
    /// 任一侧不是 x.y.z 这种形状就退化成字符串比较，绝不抛异常——
    /// 握手路径上抛异常等于直接连不上。
    /// </summary>
    public static int Compare(string? left, string? right)
    {
        string a = Normalize(left);
        string b = Normalize(right);
        if (a.Length == 0 || b.Length == 0) return string.CompareOrdinal(a, b);

        if (System.Version.TryParse(a, out var va) && System.Version.TryParse(b, out var vb))
        {
            return va.CompareTo(vb);
        }

        return string.CompareOrdinal(a, b);
    }

    /// <summary>两端是不是同一个版本。空版本（老程序）一律不算相同，交给调用方决定要不要管。</summary>
    public static bool Same(string? left, string? right)
    {
        string a = Normalize(left);
        string b = Normalize(right);
        if (a.Length == 0 || b.Length == 0) return false;
        return a == b || Compare(a, b) == 0;
    }
}

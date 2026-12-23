namespace LanRemote.Shared.Video;

/// <summary>
/// 显示提交代理的结果协议：<c>OK|明细</c> / <c>NG|明细</c>。
///
/// 为什么单独放一层：明细里本来就带 '|'（比如"flags 0x8084 → rc=87"），
/// 所以只能按第一个 '|' 切；这套切法在 SYSTEM 侧和代理进程侧必须完全一致，
/// 否则会出现"代理报成功、主进程读成失败"这种最难查的假象。纯函数，单测直接钉住。
/// </summary>
public static class CcdProxyResponse
{
    public const string OkTag = "OK";
    public const string FailTag = "NG";

    public static string Format(bool ok, string detail)
        => (ok ? OkTag : FailTag) + "|" + (detail ?? string.Empty);

    /// <summary>解析一帧结果，返回明细；<paramref name="ok"/> 表示代理是否报成功。</summary>
    public static string Parse(string? text, out bool ok)
    {
        ok = false;
        if (string.IsNullOrEmpty(text)) return "代理返回空结果";

        int bar = text.IndexOf('|');
        string head = (bar < 0 ? text : text[..bar]).Trim();
        string body = bar < 0 ? string.Empty : text[(bar + 1)..];
        ok = string.Equals(head, OkTag, StringComparison.OrdinalIgnoreCase);
        return body;
    }
}

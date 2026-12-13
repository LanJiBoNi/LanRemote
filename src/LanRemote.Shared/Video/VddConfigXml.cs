using System.Xml.Linq;

namespace LanRemote.Shared.Video;

/// <summary>
/// 虚拟屏（MTT VDD）模式表 XML 的纯逻辑：解析 + 缺档时追加一档。
///
/// 抽到 Shared 是为了能被单测直接打——这段是整套分辨率链路里最容易"静默失败"的一环：
/// 结构认错就会变成"改了文件但驱动读不出来"，然后现场表现又是"选了没真变"。
/// 现场 XML 形如：
/// <code>
/// &lt;settings&gt;
///   &lt;monitors&gt;
///     &lt;monitor&gt;
///       &lt;resolutions&gt;
///         &lt;resolution width="1920" height="1080" refresh_rate="60" /&gt;
///       &lt;/resolutions&gt;
///     &lt;/monitor&gt;
///   &lt;/monitors&gt;
/// &lt;/settings&gt;
/// </code>
/// 但不同发行版也可能把宽高写成子元素，所以这里两路都认（属性优先，子元素兜底）。
/// </summary>
public static class VddConfigXml
{
    /// <summary>解析出模式清单（宽高必须都 > 0 才算一条；刷新率缺失记 0，由驱动兜）。</summary>
    public static List<(int W, int H, int Hz)> Parse(string xml, out string detail)
    {
        var list = new List<(int, int, int)>();
        detail = string.Empty;
        if (string.IsNullOrWhiteSpace(xml))
        {
            detail = "配置为空";
            return list;
        }

        try
        {
            XDocument doc = XDocument.Parse(xml);
            foreach (var el in doc.Descendants())
            {
                int w = IntOf(el, "width");
                int h = IntOf(el, "height");
                if (w <= 0 || h <= 0) continue;

                int hz = IntOf(el, "refresh_rate");
                if (hz <= 0) hz = IntOf(el, "refresh");
                if (hz <= 0) hz = IntOf(el, "frequency");
                list.Add((w, h, hz));
            }

            detail = $"共 {list.Count} 条模式";
            return list;
        }
        catch (Exception ex)
        {
            detail = $"解析失败：{ex.Message}";
            return list;
        }
    }

    /// <summary>模式表里是否已有这一档（只看宽高，刷新率由驱动自己枚举）。</summary>
    public static bool Contains(string xml, int width, int height)
    {
        var modes = Parse(xml, out _);
        foreach (var m in modes)
        {
            if (m.W == width && m.H == height) return true;
        }

        return false;
    }

    /// <summary>
    /// 确保模式表里有 width×height：已有 → added=false、xml 原样返回；
    /// 没有 → 克隆一条同结构节点（改宽高/刷新率）追加到同一 <c>&lt;resolutions&gt;</c> 父节点下，
    /// 返回新 xml 文本且 added=true。找不到可克隆节点时返回 null 并给出原因（绝不自作聪明改结构）。
    /// </summary>
    public static string? EnsureMode(string xml, int width, int height, int hz, out bool added, out string detail)
    {
        added = false;
        width &= ~1;
        height &= ~1;
        if (width <= 0 || height <= 0 || string.IsNullOrWhiteSpace(xml))
        {
            detail = "非法尺寸或配置为空";
            return null;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (Exception ex)
        {
            detail = $"解析失败：{ex.Message}";
            return null;
        }

        if (Contains(xml, width, height))
        {
            detail = $"模式已存在：{width}×{height}";
            return xml;
        }

        XElement? template = null;
        foreach (var el in doc.Descendants())
        {
            if (IntOf(el, "width") > 0 && IntOf(el, "height") > 0) { template = el; break; }
        }

        if (template == null || template.Parent == null)
        {
            detail = $"没找到可克隆的 <resolution> 节点，无法自动加 {width}×{height}（需在配置里手工加一档）";
            return null;
        }

        var clone = new XElement(template);
        SetAttr(clone, "width", width.ToString());
        SetAttr(clone, "height", height.ToString());
        int useHz = hz <= 0 ? 60 : hz;
        if (AttrName(clone, "refresh_rate") != null || AttrName(clone, "refresh") != null)
        {
            SetAttr(clone, "refresh_rate", useHz.ToString());
        }
        else
        {
            clone.SetAttributeValue("refresh_rate", useHz.ToString());
        }

        template.Parent.Add(clone);
        added = true;
        detail = $"已追加模式 {width}×{height}@{useHz}（父节点 <{template.Parent.Name.LocalName}>）";
        return doc.Declaration == null
            ? doc.ToString()
            : doc.Declaration + Environment.NewLine + doc.Root;
    }

    /// <summary>某档在不在（属性或子元素任一命中）。</summary>
    private static int IntOf(XElement el, string name)
    {
        var attrName = AttrName(el, name);
        if (attrName != null)
        {
            if (int.TryParse(attrName.Value.Trim(), out int v)) return v;
        }

        // 子元素形态：<width>1920</width>
        foreach (var child in el.Elements())
        {
            if (!string.Equals(child.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (int.TryParse(child.Value.Trim(), out int v2)) return v2;
        }

        return 0;
    }

    private static XAttribute? AttrName(XElement el, string name)
    {
        foreach (var attr in el.Attributes())
        {
            if (string.Equals(attr.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)) return attr;
        }

        return null;
    }

    private static void SetAttr(XElement el, string name, string value)
    {
        var attr = AttrName(el, name);
        if (attr != null)
        {
            attr.Value = value;
            return;
        }

        el.SetAttributeValue(name, value);
    }
}

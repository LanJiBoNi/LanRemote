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
    /// 确保模式表里有 width×height@hz（<b>刷新率也算判据</b>）。
    /// 2026-12-16 现场教训：老逻辑只看宽高——只要宽高在，就把"没有 120Hz"判成"已存在"，
    /// 于是 120 永远补不进去；而配置里每条 &lt;resolution&gt; 又硬写 refresh_rate=60，
    /// 把 &lt;global&gt; 的六档高刷整个覆盖掉，驱动对外只报 60Hz。
    /// 现在的口径：目标 (宽,高,刷新率) 三元组不在表里，就再追加一条同宽高的 &lt;resolution&gt;，
    /// 只改这条的 refresh_rate，不动别的节点、不动 &lt;global&gt;。
    /// </summary>
    public static string? EnsureModeHz(string xml, int width, int height, int hz, out bool added, out string detail)
    {
        added = false;
        width &= ~1;
        height &= ~1;
        if (width <= 0 || height <= 0 || hz <= 0 || string.IsNullOrWhiteSpace(xml))
        {
            detail = "非法尺寸/刷新率或配置为空";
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

        var modes = Parse(xml, out _);
        bool exact = modes.Any(m => m.W == width && m.H == height && m.Hz == hz);
        if (exact)
        {
            detail = $"已存在 {width}×{height}@{hz}";
            return xml;
        }

        // 克隆优先级：同宽高档（保留其它属性）> 任意一档（改宽高刷新率）
        XElement? template = null;
        foreach (var el in doc.Descendants())
        {
            if (IntOf(el, "width") == width && IntOf(el, "height") == height) { template = el; break; }
        }

        if (template == null)
        {
            foreach (var el in doc.Descendants())
            {
                if (IntOf(el, "width") > 0 && IntOf(el, "height") > 0) { template = el; break; }
            }
        }

        if (template == null || template.Parent == null)
        {
            detail = $"没有可克隆的 <resolution> 节点，无法自动补 {width}×{height}@{hz}";
            return null;
        }

        // 写法必须跟模板一致：MTT VDD 的原生 schema 是元素式
        //   <resolution><width>2560</width><height>1600</height><refresh_rate>120</refresh_rate></resolution>
        // 属性式（refresh_rate="120"）驱动不认、还可能整条被跳过，绝不混写。
        bool elementStyle = template.Elements().Any(e => string.Equals(e.Name.LocalName, "width", StringComparison.OrdinalIgnoreCase));

        var clone = new XElement(template);
        SetField(clone, "width", width.ToString(), elementStyle);
        SetField(clone, "height", height.ToString(), elementStyle);
        string hzField = AttrName(clone, "refresh") != null ? "refresh" : "refresh_rate";
        SetField(clone, hzField, hz.ToString(), elementStyle);

        template.Parent.Add(clone);
        added = true;
        detail = $"已追加 {width}×{height}@{hz}（父节点 <{template.Parent.Name.LocalName}>）";
        return doc.Declaration == null
            ? doc.ToString()
            : doc.Declaration + Environment.NewLine + doc.Root;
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
        bool elementStyle = template.Elements().Any(e => string.Equals(e.Name.LocalName, "width", StringComparison.OrdinalIgnoreCase));
        SetField(clone, "width", width.ToString(), elementStyle);
        SetField(clone, "height", height.ToString(), elementStyle);
        int useHz = hz <= 0 ? 60 : hz;
        SetField(clone, "refresh_rate", useHz.ToString(), elementStyle);

        template.Parent.Add(clone);
        added = true;
        detail = $"已追加模式 {width}×{height}@{useHz}（父节点 <{template.Parent.Name.LocalName}>）";
        return doc.Declaration == null
            ? doc.ToString()
            : doc.Declaration + Environment.NewLine + doc.Root;
    }

    /// <summary>按模板写法写一个字段：元素式就改/建同名子元素（并清掉同名属性），属性式就改属性（并清掉同名子元素）。</summary>
    private static void SetField(XElement el, string name, string value, bool elementStyle)
    {
        if (elementStyle)
        {
            var attr = AttrName(el, name);
            if (attr != null) attr.Remove();
            XElement? child = null;
            foreach (var c in el.Elements())
            {
                if (string.Equals(c.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)) { child = c; break; }
            }

            if (child != null) child.Value = value;
            else el.Add(new XElement(name, value));
            return;
        }

        foreach (var c in el.Elements().ToList())
        {
            if (string.Equals(c.Name.LocalName, name, StringComparison.OrdinalIgnoreCase)) c.Remove();
        }

        SetAttr(el, name, value);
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

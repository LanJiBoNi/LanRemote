using System;
using System.Collections.Generic;
using System.Xml.Linq;

namespace LanRemote.Shared.Video;

public static class VddConfigXml
{
	public static List<(int W, int H, int Hz)> Parse(string xml, out string detail)
	{
		List<(int, int, int)> list = new List<(int, int, int)>();
		detail = string.Empty;
		if (string.IsNullOrWhiteSpace(xml))
		{
			detail = "配置为空";
			return list;
		}
		try
		{
			foreach (XElement item in XDocument.Parse(xml).Descendants())
			{
				int num = IntOf(item, "width");
				int num2 = IntOf(item, "height");
				if (num > 0 && num2 > 0)
				{
					int num3 = IntOf(item, "refresh_rate");
					if (num3 <= 0)
					{
						num3 = IntOf(item, "refresh");
					}
					if (num3 <= 0)
					{
						num3 = IntOf(item, "frequency");
					}
					list.Add((num, num2, num3));
				}
			}
			detail = $"共 {list.Count} 条模式";
			return list;
		}
		catch (Exception ex)
		{
			detail = "解析失败：" + ex.Message;
			return list;
		}
	}

	public static bool Contains(string xml, int width, int height)
	{
		string detail;
		foreach (var item in Parse(xml, out detail))
		{
			if (item.W == width && item.H == height)
			{
				return true;
			}
		}
		return false;
	}

	public static string? EnsureMode(string xml, int width, int height, int hz, out bool added, out string detail)
	{
		added = false;
		width &= -2;
		height &= -2;
		if (width <= 0 || height <= 0 || string.IsNullOrWhiteSpace(xml))
		{
			detail = "非法尺寸或配置为空";
			return null;
		}
		XDocument xDocument;
		try
		{
			xDocument = XDocument.Parse(xml);
		}
		catch (Exception ex)
		{
			detail = "解析失败：" + ex.Message;
			return null;
		}
		if (Contains(xml, width, height))
		{
			detail = $"模式已存在：{width}×{height}";
			return xml;
		}
		XElement xElement = null;
		foreach (XElement item in xDocument.Descendants())
		{
			if (IntOf(item, "width") > 0 && IntOf(item, "height") > 0)
			{
				xElement = item;
				break;
			}
		}
		if (xElement == null || xElement.Parent == null)
		{
			detail = $"没找到可克隆的 <resolution> 节点，无法自动加 {width}×{height}（需在配置里手工加一档）";
			return null;
		}
		XElement xElement2 = new XElement(xElement);
		SetAttr(xElement2, "width", width.ToString());
		SetAttr(xElement2, "height", height.ToString());
		int value = ((hz <= 0) ? 60 : hz);
		if (AttrName(xElement2, "refresh_rate") != null || AttrName(xElement2, "refresh") != null)
		{
			SetAttr(xElement2, "refresh_rate", value.ToString());
		}
		else
		{
			xElement2.SetAttributeValue("refresh_rate", value.ToString());
		}
		xElement.Parent.Add(xElement2);
		added = true;
		detail = $"已追加模式 {width}×{height}@{value}（父节点 <{xElement.Parent.Name.LocalName}>）";
		if (xDocument.Declaration != null)
		{
			return xDocument.Declaration?.ToString() + Environment.NewLine + xDocument.Root;
		}
		return xDocument.ToString();
	}

	private static int IntOf(XElement el, string name)
	{
		XAttribute xAttribute = AttrName(el, name);
		if (xAttribute != null && int.TryParse(xAttribute.Value.Trim(), out var result))
		{
			return result;
		}
		foreach (XElement item in el.Elements())
		{
			if (string.Equals(item.Name.LocalName, name, StringComparison.OrdinalIgnoreCase) && int.TryParse(item.Value.Trim(), out var result2))
			{
				return result2;
			}
		}
		return 0;
	}

	private static XAttribute? AttrName(XElement el, string name)
	{
		foreach (XAttribute item in el.Attributes())
		{
			if (string.Equals(item.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
			{
				return item;
			}
		}
		return null;
	}

	private static void SetAttr(XElement el, string name, string value)
	{
		XAttribute xAttribute = AttrName(el, name);
		if (xAttribute != null)
		{
			xAttribute.Value = value;
		}
		else
		{
			el.SetAttributeValue(name, value);
		}
	}
}

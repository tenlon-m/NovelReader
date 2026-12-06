using System.Net;
using System.Text;

namespace NovelReader.Services.Html;

public class HtmlNode
{
    public string Name { get; set; } = "";            // 小写标签名；文本节点为 "#text"
    public Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<HtmlNode> Children { get; } = new();
    public HtmlNode? Parent { get; set; }
    public string Text { get; set; } = "";            // 文本节点内容

    public bool IsText => Name == "#text";

    public string GetAttr(string name)
        => Attributes.TryGetValue(name, out var v) ? v : "";

    public string Id => GetAttr("id");
    public IReadOnlyList<string> Classes =>
        GetAttr("class").Split(new[] { ' ', '\t', '\n' }, StringSplitOptions.RemoveEmptyEntries);

    public bool HasClass(string cls)
        => Classes.Any(c => string.Equals(c, cls, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<HtmlNode> Descendants()
    {
        foreach (var child in Children)
        {
            yield return child;
            if (child.IsText) continue;
            foreach (var d in child.Descendants()) yield return d;
        }
    }

    public IEnumerable<HtmlNode> Elements() => Children.Where(c => !c.IsText);

    public HtmlNode? FirstElement(string name)
        => Children.FirstOrDefault(c => !c.IsText && c.Name == name);

    public IEnumerable<HtmlNode> FindAll(string name)
        => Descendants().Where(n => !n.IsText && n.Name == name);

    /// <summary>元素内纯文本（块级元素换行）</summary>
    public string InnerText
    {
        get
        {
            var sb = new StringBuilder();
            BuildText(this, sb);
            var text = TextUtil.CleanChapterText(sb.ToString());
            return text;
        }
    }

    public string OwnText
    {
        get
        {
            var sb = new StringBuilder();
            foreach (var c in Children)
                if (c.IsText) sb.Append(c.Text);
            return TextUtil.CleanChapterText(sb.ToString());
        }
    }

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "address","article","aside","blockquote","div","dl","dd","dt","fieldset","figcaption","figure",
        "footer","form","h1","h2","h3","h4","h5","h6","header","hr","li","main","nav","ol","p","pre",
        "section","table","tr","td","th","ul","tbody","thead","tfoot","center","br"
    };

    private static void BuildText(HtmlNode node, StringBuilder sb)
    {
        if (node.IsText) { sb.Append(node.Text); return; }
        if (node.Name is "script" or "style" or "noscript") return;

        bool block = BlockTags.Contains(node.Name);
        if (block && sb.Length > 0) sb.Append('\n');
        foreach (var c in node.Children) BuildText(c, sb);
        if (block) sb.Append('\n');
    }

    public string InnerHtml
    {
        get
        {
            var sb = new StringBuilder();
            foreach (var c in Children) Serialize(c, sb);
            return sb.ToString();
        }
    }

    public string OuterHtml
    {
        get
        {
            var sb = new StringBuilder();
            Serialize(this, sb);
            return sb.ToString();
        }
    }

    private static void Serialize(HtmlNode node, StringBuilder sb)
    {
        if (node.IsText) { sb.Append(node.Text); return; }
        sb.Append('<').Append(node.Name);
        foreach (var (k, v) in node.Attributes)
            sb.Append(' ').Append(k).Append("=\"").Append(v.Replace("\"", "&quot;")).Append('"');
        if (HtmlParser.VoidTags.Contains(node.Name))
        {
            sb.Append(" />");
            return;
        }
        sb.Append('>');
        foreach (var c in node.Children) Serialize(c, sb);
        sb.Append("</").Append(node.Name).Append('>');
    }

    public override string ToString() => IsText ? Text : $"<{Name}>";
}

public static class HtmlParser
{
    public static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area","base","br","col","embed","hr","img","input","link","meta","param","source","track","wbr","!doctype"
    };

    private static readonly Dictionary<string, HashSet<string>> AutoClose = new(StringComparer.OrdinalIgnoreCase)
    {
        // <p> 只关闭前一个 <p>。旧实现把 div/table 等也放进这里，开头的第一个 <p>
        // 会把正文容器 div 一起弹掉，导致正文只剩标题/提示，表现为“正文为空”。
        ["p"] = new(StringComparer.OrdinalIgnoreCase) { "p" },
        ["li"] = new(StringComparer.OrdinalIgnoreCase) { "li" },
        ["dt"] = new(StringComparer.OrdinalIgnoreCase) { "dt", "dd" },
        ["dd"] = new(StringComparer.OrdinalIgnoreCase) { "dt", "dd" },
        ["tr"] = new(StringComparer.OrdinalIgnoreCase) { "tr", "tbody", "thead", "tfoot" },
        // td 只能关闭前一个 td/th，不能把父级 tr 弹掉；旧实现会把整张表格的行清空。
        ["td"] = new(StringComparer.OrdinalIgnoreCase) { "td", "th" },
        ["th"] = new(StringComparer.OrdinalIgnoreCase) { "td", "th" },
        ["option"] = new(StringComparer.OrdinalIgnoreCase) { "option" },
        ["thead"] = new(StringComparer.OrdinalIgnoreCase) { "tbody", "tfoot" },
        ["tbody"] = new(StringComparer.OrdinalIgnoreCase) { "tbody", "tfoot" }
    };

    public static HtmlNode Parse(string html)
    {
        var doc = new HtmlNode { Name = "#document" };
        if (string.IsNullOrEmpty(html)) return doc;

        var stack = new Stack<HtmlNode>();
        stack.Push(doc);
        int i = 0, len = html.Length;
        var text = new StringBuilder();

        void FlushText()
        {
            if (text.Length == 0) return;
            var t = WebUtility.HtmlDecode(text.ToString());
            if (t.Length > 0)
            {
                var node = new HtmlNode { Name = "#text", Text = t, Parent = stack.Peek() };
                stack.Peek().Children.Add(node);
            }
            text.Clear();
        }

        while (i < len)
        {
            char ch = html[i];
            if (ch != '<')
            {
                text.Append(ch);
                i++;
                continue;
            }

            // 注释 / doctype / CDATA / 处理指令
            if (i + 3 < len && html.AsSpan(i, 4).SequenceEqual("<!--"))
            {
                FlushText();
                int end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? len : end + 3;
                continue;
            }
            if (i + 1 < len && (html[i + 1] == '!' || html[i + 1] == '?'))
            {
                FlushText();
                int end = html.IndexOf('>', i);
                i = end < 0 ? len : end + 1;
                continue;
            }
            if (i + 1 < len && html[i + 1] == '/')
            {
                FlushText();
                int end = html.IndexOf('>', i);
                if (end < 0) break;
                var name = html.Substring(i + 2, end - i - 2).Trim().ToLowerInvariant();
                int sp = name.IndexOfAny(new[] { ' ', '\t', '\n', '\r' });
                if (sp > 0) name = name[..sp];
                // 向上找到匹配的标签
                if (stack.Any(n => n.Name == name))
                {
                    while (stack.Count > 1)
                    {
                        var top = stack.Pop();
                        if (top.Name == name) break;
                    }
                }
                i = end + 1;
                continue;
            }

            // 开始标签
            int tagEnd = FindTagEnd(html, i + 1);
            if (tagEnd < 0) { text.Append(ch); i++; continue; }
            FlushText();

            var raw = html.Substring(i + 1, tagEnd - i - 1);
            i = tagEnd + 1;

            bool selfClose = raw.EndsWith("/");
            if (selfClose) raw = raw[..^1];

            int nameEnd = 0;
            while (nameEnd < raw.Length && !char.IsWhiteSpace(raw[nameEnd]) && raw[nameEnd] != '/' ) nameEnd++;
            var tagName = raw[..nameEnd].Trim().ToLowerInvariant();
            if (tagName.Length == 0) continue;

            // 自动闭合
            if (AutoClose.TryGetValue(tagName, out var closes))
            {
                while (stack.Count > 1 && closes.Contains(stack.Peek().Name)) stack.Pop();
                // 表格里 td/th 常省略结束标签；遇到新的 tr/tbody 要先退出单元格。
                if (tagName is "tr" or "tbody" or "thead" or "tfoot")
                {
                    while (stack.Count > 1 && stack.Peek().Name is "td" or "th") stack.Pop();
                    while (stack.Count > 1 && closes.Contains(stack.Peek().Name)) stack.Pop();
                }
            }
            else if (stack.Count > 1 && stack.Peek().Name == "p" && tagName is "div" or "p")
            {
                stack.Pop();
            }

            var node = new HtmlNode { Name = tagName, Parent = stack.Peek() };
            ParseAttributes(raw[nameEnd..], node.Attributes);
            stack.Peek().Children.Add(node);

            if (VoidTags.Contains(tagName) || selfClose) continue;

            if (tagName is "script" or "style" or "noscript")
            {
                // 跳过原始文本
                var closeTag = "</" + tagName;
                int close = html.IndexOf(closeTag, i, StringComparison.OrdinalIgnoreCase);
                if (close < 0) { i = len; }
                else
                {
                    var inner = html.Substring(i, close - i);
                    if (inner.Length > 0)
                        node.Children.Add(new HtmlNode { Name = "#text", Text = inner, Parent = node });
                    int gt = html.IndexOf('>', close);
                    i = gt < 0 ? len : gt + 1;
                }
                continue;
            }

            if (tagName is "textarea" or "title")
            {
                var closeTag = "</" + tagName + ">";
                int close = html.IndexOf(closeTag, i, StringComparison.OrdinalIgnoreCase);
                if (close >= 0)
                {
                    var inner = WebUtility.HtmlDecode(html.Substring(i, close - i));
                    node.Children.Add(new HtmlNode { Name = "#text", Text = inner, Parent = node });
                    i = close + closeTag.Length;
                }
                continue;
            }

            stack.Push(node);
        }

        FlushText();
        return doc;
    }

    private static int FindTagEnd(string html, int start)
    {
        char quote = '\0';
        for (int i = start; i < html.Length; i++)
        {
            char c = html[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c == '"' || c == '\'') { quote = c; continue; }
            if (c == '>') return i;
            if (c == '<') return -1; // 非法嵌套，按文本处理
        }
        return -1;
    }

    private static void ParseAttributes(string s, Dictionary<string, string> attrs)
    {
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;

            int start = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '=' && s[i] != '/') i++;
            var name = s[start..i].Trim().ToLowerInvariant();
            if (name.Length == 0) { i++; continue; }

            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i < s.Length && s[i] == '=')
            {
                i++;
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                string value;
                if (i < s.Length && (s[i] == '"' || s[i] == '\''))
                {
                    char q = s[i++];
                    int vs = i;
                    while (i < s.Length && s[i] != q) i++;
                    value = s[vs..Math.Min(i, s.Length)];
                    if (i < s.Length) i++;
                }
                else
                {
                    int vs = i;
                    while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
                    value = s[vs..i];
                }
                attrs[name] = WebUtility.HtmlDecode(value);
            }
            else
            {
                attrs[name] = "";
            }
        }
    }
}

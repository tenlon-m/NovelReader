using System.Text;
using System.Text.RegularExpressions;
using NovelReader.Services.Html;

namespace NovelReader.Services.Source;

/// <summary>Legado（阅读）书源规则解析引擎：class./id./tag./text. 链式规则、索引、正则清洗、&&、||。</summary>
public static class SelectorEngine
{
    private static readonly HashSet<string> OutputKeywords = new(StringComparer.OrdinalIgnoreCase)
    { "text", "textNodes", "ownText", "html", "all", "outerHtml" };

    private static readonly HashSet<string> AttrKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "href", "src", "title", "value", "alt", "content", "poster", "data-src", "data-original",
        "data-url", "onclick", "style", "id", "class", "name", "datetime"
    };

    // ================= 对外接口 =================

    public static string Extract(HtmlNode context, string? rule, JsContext? js = null)
    {
        if (string.IsNullOrWhiteSpace(rule)) return "";
        rule = rule.Trim();

        foreach (var alt in SplitTop(rule, "||"))
        {
            var pieces = SplitTop(alt, "&&");
            var values = new List<string>();
            foreach (var piece in pieces)
            {
                var v = ExtractOne(context, piece.Trim(), js);
                if (!string.IsNullOrWhiteSpace(v)) values.Add(v.Trim());
            }
            var result = string.Join("\n", values);
            if (!string.IsNullOrWhiteSpace(result)) return result;
        }
        return "";
    }

    public static List<HtmlNode> SelectNodes(HtmlNode context, string? rule)
    {
        if (string.IsNullOrWhiteSpace(rule)) return new List<HtmlNode>();
        rule = rule.Trim();

        // Legado 的 | 是“取第一个有结果的规则”，& 是“合并多个规则的结果”。
        // 旧实现只取第一个 | 分支，导致大量带后备规则的书源整批失效。
        foreach (var alt in SplitTop(rule, "||"))
        {
            var parts = SplitTop(alt, "&&");
            var merged = new List<HtmlNode>();
            var seen = new HashSet<HtmlNode>();
            foreach (var part in parts)
            {
                foreach (var node in SelectNodesSingle(context, part.Trim()))
                    if (seen.Add(node)) merged.Add(node);
            }
            if (merged.Count > 0) return merged;
        }
        return new List<HtmlNode>();
    }

    private static List<HtmlNode> SelectNodesSingle(HtmlNode context, string rule)
    {
        if (string.IsNullOrWhiteSpace(rule)) return new List<HtmlNode>();
        rule = rule.Trim();

        // 列表规则里也可能出现 @js: 或 <js>；先取它前面的选择器。
        var (head, _) = JsRule.Split(rule);
        if (head.Length > 0) rule = head.Trim();
        rule = StripRegex(rule);

        if (rule.StartsWith("@XPath:", StringComparison.OrdinalIgnoreCase))
            return XPathLite.Select(context, SplitAttr(rule[7..]).Path);
        if (rule.StartsWith("//", StringComparison.Ordinal))
            return XPathLite.Select(context, SplitAttr(rule).Path);
        if (rule.StartsWith("@css:", StringComparison.OrdinalIgnoreCase))
            rule = rule[5..];

        var parts = SplitAt(rule, '@');
        var nodes = new List<HtmlNode> { context };
        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part)) continue;
            if (OutputKeywords.Contains(part) || AttrKeywords.Contains(part)) break;
            nodes = ApplyStep(nodes, part.Trim());
            if (nodes.Count == 0) break;
        }
        return nodes;
    }

    /// <summary>将 HTML 片段转为纯文本（保留段落）</summary>
    public static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var doc = HtmlParser.Parse(html);
        return TextUtil.NormalizeParagraphs(doc.InnerText);
    }

    // ================= 内部实现 =================

    private static string ExtractOne(HtmlNode context, string rule, JsContext? js)
    {
        rule = rule.Trim();
        if (rule.Length == 0) return "";

        // Legado 的 JS 规则：selector@js:code 或 selector<js>code</js>。
        var (head, code) = JsRule.Split(rule);
        if (code != null)
        {
            var input = head.Length > 0 ? ExtractOne(context, head, js) : context.InnerText;
            return JsRule.Eval(code, input, js).Trim();
        }

        rule = StripRegex(rule, out var regexOps);

        string value;
        if (rule.StartsWith("@XPath:", StringComparison.OrdinalIgnoreCase))
            value = EvalXPath(context, rule[7..]);
        else if (rule.StartsWith("//", StringComparison.Ordinal) || rule.StartsWith("/html", StringComparison.OrdinalIgnoreCase))
            value = EvalXPath(context, rule);
        else if (rule.StartsWith("@json:", StringComparison.OrdinalIgnoreCase) || rule.StartsWith("$", StringComparison.Ordinal))
            value = "";
        else
        {
            if (rule.StartsWith("@css:", StringComparison.OrdinalIgnoreCase)) rule = rule[5..];
            value = EvalChain(context, rule);
        }

        foreach (var (pattern, replacement) in regexOps)
        {
            try { value = Regex.Replace(value, pattern, replacement); }
            catch { }
        }
        return value.Trim();
    }

    private static string EvalXPath(HtmlNode context, string rule)
    {
        var (path, attr) = SplitAttr(rule);
        var nodes = XPathLite.Select(context, path);
        if (nodes.Count == 0) return "";
        return ExtractOutput(nodes, attr);
    }

    private static string EvalChain(HtmlNode context, string rule)
    {
        var parts = SplitAt(rule, '@');
        var nodes = new List<HtmlNode> { context };

        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i].Trim();
            if (part.Length == 0) continue;
            bool isLast = i == parts.Count - 1;

            if (isLast && OutputKeywords.Contains(part))
                return ExtractOutput(nodes, part);

            if (isLast && AttrKeywords.Contains(part))
                return ExtractOutput(nodes, part);

            nodes = ApplyStep(nodes, part);
            if (nodes.Count == 0) return "";
        }

        // 未指定输出方式：取第一个节点文本
        return nodes.Count > 0 ? nodes[0].InnerText : "";
    }

    private static string ExtractOutput(List<HtmlNode> nodes, string mode)
    {
        if (nodes.Count == 0) return "";
        mode = mode.Trim();
        var list = nodes;

        static string JoinText(IEnumerable<string> values)
            => string.Join("\n", values.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

        if (mode.Equals("text", StringComparison.OrdinalIgnoreCase))
            return JoinText(list.Select(n => n.InnerText));
        if (mode.Equals("textNodes", StringComparison.OrdinalIgnoreCase))
            return JoinText(list.Select(n => n.InnerText));
        if (mode.Equals("ownText", StringComparison.OrdinalIgnoreCase))
            return JoinText(list.Select(n => n.OwnText));
        if (mode.Equals("html", StringComparison.OrdinalIgnoreCase))
            return JoinText(list.Select(n => n.InnerHtml));
        if (mode.Equals("all", StringComparison.OrdinalIgnoreCase) || mode.Equals("outerHtml", StringComparison.OrdinalIgnoreCase))
            return JoinText(list.Select(n => n.OuterHtml));

        // 属性
        foreach (var n in list)
        {
            var v = n.GetAttr(mode);
            if (!string.IsNullOrWhiteSpace(v)) return v;
        }
        return "";
    }

    private static List<HtmlNode> ApplyStep(List<HtmlNode> nodes, string rawPart)
    {
        var part = rawPart.Trim();
        if (part.Length == 0) return nodes;

        bool reverse = false;
        if (part.Length > 1 && part[0] == '-')
        {
            reverse = true;
            part = part[1..].Trim();
        }

        // 提取索引片段
        string? indexSpec = null;
        var rangeMatch = Regex.Match(part, @"(\[!?-?\d*(?::!?-?\d*){0,2}\])\s*$");
        if (rangeMatch.Success && rangeMatch.Groups[1].Value.Length > 2)
        {
            indexSpec = rangeMatch.Groups[1].Value;
            part = part[..rangeMatch.Index].Trim();
        }

        string? bangSpec = null;
        int bang = part.IndexOf('!');
        if (bang > 0)
        {
            bangSpec = part[(bang + 1)..];
            part = part[..bang].Trim();
        }

        // class.x.0 / tag.x.0 / id.x.0 形式的末尾序号（支持 1:2:4 这种多位置写法）
        int? tailIndex = null;
        var m = Regex.Match(part, @"^(class|id|tag|children)\.(.+?)\.([\d%:\-]+)$");
        if (m.Success)
        {
            indexSpec = m.Groups[3].Value;
            part = $"{m.Groups[1].Value}.{m.Groups[2].Value}";
        }
        else
        {
            // Legado 简写：td.0、a.1、span.1:2:4、div.-1。
            // 这类规则在书源里非常常见；旧实现会把它当 CSS 类名 "0" 查，整批搜索无结果。
            var bare = Regex.Match(part, @"^([A-Za-z][\w-]*)\.([\d%:\-]+)$");
            if (bare.Success)
            {
                indexSpec = bare.Groups[2].Value;
                part = bare.Groups[1].Value;
            }
        }

        List<HtmlNode> result;

        if (part.Length == 0)
        {
            result = new List<HtmlNode>(nodes);
        }
        else if (part.Equals("children", StringComparison.OrdinalIgnoreCase))
        {
            result = nodes.SelectMany(n => n.Elements()).ToList();
        }
        else if (part.StartsWith("class.", StringComparison.OrdinalIgnoreCase))
        {
            result = SelectBy(nodes, "." + part[6..]);
        }
        else if (part.StartsWith("id.", StringComparison.OrdinalIgnoreCase))
        {
            result = SelectBy(nodes, "#" + part[3..]);
        }
        else if (part.StartsWith("tag.", StringComparison.OrdinalIgnoreCase))
        {
            result = SelectBy(nodes, part[4..]);
        }
        else if (part.StartsWith("text.", StringComparison.OrdinalIgnoreCase))
        {
            var keyword = part[5..];
            result = new List<HtmlNode>();
            foreach (var node in nodes)
            {
                foreach (var d in node.Descendants())
                {
                    if (!d.IsText && d.InnerText.Equals(keyword, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(d);
                    }
                }
                if (result.Count == 0)
                {
                    foreach (var d in node.Descendants())
                        if (!d.IsText && d.InnerText.Contains(keyword, StringComparison.OrdinalIgnoreCase)) result.Add(d);
                }
            }
        }
        else if (Regex.IsMatch(part, @"^-?\d+$"))
        {
            var idx = int.Parse(part);
            result = new List<HtmlNode>(nodes);
            tailIndex = idx;
        }
        else
        {
            result = SelectBy(nodes, part);
        }

        if (tailIndex.HasValue)
            result = TakeIndex(result, tailIndex.Value);

        if (!string.IsNullOrEmpty(bangSpec))
        {
            foreach (var token in bangSpec.Split(':', StringSplitOptions.RemoveEmptyEntries))
            {
                if (TryParseIndexToken(token, out var b))
                    result = TakeIndex(result, b, exclude: true);
            }
        }

        if (!string.IsNullOrEmpty(indexSpec))
            result = ApplyIndexSpec(result, indexSpec);

        if (reverse) result.Reverse();
        return result;
    }

    private static List<HtmlNode> SelectBy(List<HtmlNode> nodes, string css)
    {
        var result = new List<HtmlNode>();
        var seen = new HashSet<HtmlNode>();
        foreach (var node in nodes)
        {
            foreach (var found in CssSelector.Select(node, css))
            {
                if (seen.Add(found)) result.Add(found);
            }
        }
        return result;
    }

    private static List<HtmlNode> TakeIndex(List<HtmlNode> nodes, int index, bool exclude = false)
    {
        int real = index < 0 ? nodes.Count + index : index;
        if (real < 0 || real >= nodes.Count) return nodes;
        if (exclude)
        {
            var copy = new List<HtmlNode>(nodes);
            copy.RemoveAt(real);
            return copy;
        }
        return new List<HtmlNode> { nodes[real] };
    }

    private static List<HtmlNode> ApplyIndexSpec(List<HtmlNode> nodes, string spec)
    {
        spec = spec.Trim().Trim('[', ']');
        if (spec.Length == 0 || nodes.Count == 0) return nodes;

        if (spec == "%") return new List<HtmlNode> { nodes[^1] };

        var segments = spec.Split(':');
        if (segments.Length == 1)
        {
            return TryParseIndexToken(segments[0], out var idx) ? TakeIndex(nodes, idx) : nodes;
        }

        // 两段：0:5 表示 0..5（包含端点）；三段：1:2:4 在书源里用于“取第 1、2、4 个”，
        // 按并集处理，宁可多取由正则清洗，也不要少取导致字段为空。
        if (segments.Length == 2)
        {
            int start = TryParseIndexToken(segments[0], out var a) ? NormIndex(a, nodes.Count) : 0;
            int end = TryParseIndexToken(segments[1], out var b) ? NormIndex(b, nodes.Count) : nodes.Count - 1;
            if (start > end) (start, end) = (end, start);
            var range = new List<HtmlNode>();
            for (int i = Math.Max(0, start); i <= Math.Min(nodes.Count - 1, end); i++) range.Add(nodes[i]);
            return range.Count > 0 ? range : nodes;
        }

        var picked = new List<HtmlNode>();
        var seen = new HashSet<HtmlNode>();
        foreach (var seg in segments)
        {
            if (!TryParseIndexToken(seg, out var n)) continue;
            var real = NormIndex(n, nodes.Count);
            if (real >= 0 && real < nodes.Count && seen.Add(nodes[real])) picked.Add(nodes[real]);
        }
        return picked.Count > 0 ? picked : nodes;
    }

    private static bool TryParseIndexToken(string token, out int index)
    {
        token = token.Trim();
        if (token == "%") { index = -1; return true; }
        return int.TryParse(token, out index);
    }

    private static int NormIndex(int i, int count) => i < 0 ? count + i : i;

    // ================= 字符串工具 =================

    private static string StripRegex(string rule) => StripRegex(rule, out _);

    private static string StripRegex(string rule, out List<(string, string)> ops)
    {
        ops = new List<(string, string)>();
        int idx = rule.IndexOf("##", StringComparison.Ordinal);
        if (idx < 0) return rule;

        var head = rule[..idx];
        var rest = rule[(idx + 2)..];
        while (rest.Length > 0)
        {
            int next = rest.IndexOf("##", StringComparison.Ordinal);
            string pattern, replacement;
            if (next < 0)
            {
                pattern = rest;
                replacement = "";
                rest = "";
            }
            else
            {
                pattern = rest[..next];
                var after = rest[(next + 2)..];
                int next2 = after.IndexOf("##", StringComparison.Ordinal);
                if (next2 < 0)
                {
                    replacement = after;
                    rest = "";
                }
                else
                {
                    replacement = after[..next2];
                    rest = after[(next2 + 2)..];
                }
            }
            if (pattern.Length > 0) ops.Add((pattern, replacement));
            if (rest.Length == 0) break;
        }
        return head;
    }

    private static List<string> SplitTop(string s, string sep)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0') { sb.Append(c); if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; sb.Append(c); continue; }
            if (c is '[' or '(') depth++;
            else if (c is ']' or ')') depth--;

            if (depth <= 0 && i + sep.Length <= s.Length && string.CompareOrdinal(s, i, sep, 0, sep.Length) == 0)
            {
                list.Add(sb.ToString());
                sb.Clear();
                i += sep.Length - 1;
                continue;
            }
            sb.Append(c);
        }
        list.Add(sb.ToString());
        return list;
    }

    private static List<string> SplitAt(string s, char sep)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        int depth = 0;
        char quote = '\0';
        foreach (var c in s)
        {
            if (quote != '\0') { sb.Append(c); if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; sb.Append(c); continue; }
            if (c is '[' or '(') depth++;
            else if (c is ']' or ')') depth--;
            if (c == sep && depth <= 0) { list.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        list.Add(sb.ToString());
        return list;
    }

    private static (string Path, string Attr) SplitAttr(string rule)
    {
        var parts = SplitAt(rule, '@');
        if (parts.Count == 1) return (rule, "text");
        // 最后一个 @ 之后若不是 XPath 谓词，则为属性
        var last = parts[^1].Trim();
        if (last.Length > 0 && !last.Contains('[') && !last.Contains('=') && !last.Contains('/'))
            return (string.Join("@", parts.Take(parts.Count - 1)), last);
        return (rule, "text");
    }
}

using System.Text.RegularExpressions;

namespace NovelReader.Services.Html;

/// <summary>精简 XPath 引擎，覆盖书源常用的 //tag、/tag、[@attr='v']、[n]、text() 等语法。</summary>
public static class XPathLite
{
    private record struct Predicate(string Raw, bool IsPosition, int Position);

    public static List<HtmlNode> Select(HtmlNode context, string xpath)
    {
        var current = new List<HtmlNode> { context };
        if (string.IsNullOrWhiteSpace(xpath)) return current;

        var segments = SplitPath(xpath.Trim());
        bool descendant = false;

        foreach (var rawSeg in segments)
        {
            var seg = rawSeg.Trim();
            if (seg.Length == 0) { descendant = true; continue; }
            if (seg == ".") continue;
            if (seg == "..")
            {
                current = current.Select(n => n.Parent).Where(n => n != null).Cast<HtmlNode>().Distinct().ToList();
                descendant = false;
                continue;
            }

            var (name, preds) = ParseSegment(seg);
            var next = new List<HtmlNode>();

            foreach (var node in current)
            {
                if (name == "text()")
                {
                    var texts = (descendant ? node.Descendants() : node.Children).Where(c => c.IsText).ToList();
                    next.AddRange(texts);
                    continue;
                }

                var list = (descendant ? node.Descendants() : node.Children)
                    .Where(c => !c.IsText && (name == "*" || name.Length == 0 ||
                                              string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                foreach (var pred in preds)
                {
                    if (pred.IsPosition)
                    {
                        list = pred.Position > 0
                            ? list.Skip(pred.Position - 1).Take(1).ToList()
                            : list.Skip(Math.Max(0, list.Count + pred.Position)).Take(1).ToList();
                    }
                    else
                    {
                        list = list.Where(n => PassPredicate(n, pred.Raw)).ToList();
                    }
                }
                next.AddRange(list);
            }

            current = next.Distinct().ToList();
            descendant = false;
            if (current.Count == 0) break;
        }

        return current;
    }

    private static List<string> SplitPath(string xpath)
    {
        var list = new List<string>();
        var sb = new System.Text.StringBuilder();
        int depth = 0;
        char quote = '\0';
        foreach (var c in xpath)
        {
            if (quote != '\0') { sb.Append(c); if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; sb.Append(c); continue; }
            if (c == '[') depth++;
            else if (c == ']') depth--;
            if (c == '/' && depth == 0) { list.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        list.Add(sb.ToString());
        return list;
    }

    private static (string Name, List<Predicate> Preds) ParseSegment(string seg)
    {
        var preds = new List<Predicate>();
        int nameEnd = seg.IndexOf('[');
        string name = (nameEnd < 0 ? seg : seg[..nameEnd]).Trim();

        int i = nameEnd;
        while (i >= 0 && i < seg.Length)
        {
            while (i < seg.Length && seg[i] != '[') i++;
            if (i >= seg.Length) break;
            int depth = 0, start = i;
            char quote = '\0';
            for (; i < seg.Length; i++)
            {
                char c = seg[i];
                if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                if (c is '"' or '\'') { quote = c; continue; }
                if (c == '[') depth++;
                else if (c == ']') { depth--; if (depth == 0) { i++; break; } }
            }
            var body = seg[(start + 1)..Math.Min(i - 1, seg.Length)].Trim();
            if (int.TryParse(body, out var pos))
                preds.Add(new Predicate(body, true, pos));
            else if (body.StartsWith("last()", StringComparison.OrdinalIgnoreCase))
                preds.Add(new Predicate(body, true, -1));
            else
                preds.Add(new Predicate(body, false, 0));
        }
        return (name, preds);
    }

    private static bool PassPredicate(HtmlNode node, string raw)
    {
        raw = raw.Trim();
        if (raw.StartsWith("not(", StringComparison.OrdinalIgnoreCase))
        {
            var inner = raw[4..].TrimEnd(')');
            return !PassPredicate(node, inner);
        }
        if (raw.StartsWith("contains(", StringComparison.OrdinalIgnoreCase))
        {
            var inner = raw[9..].TrimEnd(')');
            var comma = inner.LastIndexOf(',');
            if (comma < 0) return false;
            var target = inner[..comma].Trim();
            var val = inner[(comma + 1)..].Trim().Trim('"', '\'');
            if (target.StartsWith("@", StringComparison.Ordinal))
                return node.GetAttr(target[1..]).Contains(val, StringComparison.OrdinalIgnoreCase);
            return node.InnerText.Contains(val, StringComparison.OrdinalIgnoreCase);
        }
        if (raw.StartsWith("@", StringComparison.Ordinal))
        {
            var m = Regex.Match(raw, @"^@([\w\-:]+)\s*(?:=\s*['""]?(.*?)['""]?)?$");
            if (!m.Success) return false;
            var attr = m.Groups[1].Value;
            if (!node.Attributes.TryGetValue(attr, out var v)) return false;
            if (!m.Groups[2].Success) return true;
            return string.Equals(v, m.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
        }
        if (raw.StartsWith("text()", StringComparison.OrdinalIgnoreCase))
        {
            var eq = raw.IndexOf('=');
            if (eq < 0) return node.InnerText.Length > 0;
            var val = raw[(eq + 1)..].Trim().Trim('"', '\'');
            return node.InnerText.Contains(val, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }
}

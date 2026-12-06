using System.Text;
using System.Text.RegularExpressions;

namespace NovelReader.Services.Html;

public static class CssSelector
{
    private record struct Step(char Comb, string Simple);

    public static List<HtmlNode> Select(HtmlNode root, string selector)
    {
        var results = new List<HtmlNode>();
        if (string.IsNullOrWhiteSpace(selector)) return results;
        selector = selector.Trim();

        foreach (var group in SplitTopLevel(selector, ','))
        {
            if (string.IsNullOrWhiteSpace(group)) continue;
            var steps = ParseSteps(group);
            if (steps.Count == 0) continue;

            var setPseudo = ExtractSetPseudo(steps);
            var candidates = root.Descendants().Where(n => !n.IsText);
            var matched = candidates.Where(n => MatchChain(n, steps, steps.Count - 1)).ToList();
            matched = ApplySetPseudo(matched, setPseudo);
            results.AddRange(matched);
        }

        var seen = new HashSet<HtmlNode>();
        return results.Where(n => seen.Add(n)).ToList();
    }

    public static bool Matches(HtmlNode node, string simple)
    {
        var steps = ParseSteps(simple);
        return steps.Count > 0 && MatchSimple(node, steps[^1].Simple);
    }

    // ---------------- 解析 ----------------

    private static List<string> SplitTopLevel(string s, char sep)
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
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    private static List<Step> ParseSteps(string group)
    {
        var steps = new List<Step>();
        var sb = new StringBuilder();
        int depth = 0;
        char quote = '\0';
        char comb = ' ';
        bool any = false;

        foreach (var c in group)
        {
            if (quote != '\0') { sb.Append(c); if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; sb.Append(c); continue; }
            if (c is '[' or '(') depth++;
            if (c is ']' or ')') depth--;

            if (depth == 0 && (c is ' ' or '\t' or '\n' or '\r' or '>' or '+' or '~'))
            {
                if (sb.Length > 0)
                {
                    steps.Add(new Step(comb, sb.ToString().Trim()));
                    sb.Clear();
                    comb = ' ';
                    any = true;
                }
                if (c is '>' or '+' or '~') comb = c;
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0) steps.Add(new Step(any ? comb : ' ', sb.ToString().Trim()));
        return steps.Where(s => s.Simple.Length > 0).ToList();
    }

    private static string ExtractSetPseudo(List<Step> steps)
    {
        if (steps.Count == 0) return "";
        var last = steps[^1];
        var m = Regex.Match(last.Simple, @":(eq|first|last|gt|lt)\s*(?:\((-?\d+)\))?\s*$");
        if (!m.Success) return "";
        steps[^1] = last with { Simple = last.Simple[..m.Index] };
        return m.Groups[1].Value + "|" + (m.Groups[2].Success ? m.Groups[2].Value : "");
    }

    private static List<HtmlNode> ApplySetPseudo(List<HtmlNode> nodes, string pseudo)
    {
        if (string.IsNullOrEmpty(pseudo)) return nodes;
        var parts = pseudo.Split('|');
        var kind = parts[0];
        int n = parts.Length > 1 && int.TryParse(parts[1], out var v) ? v : 0;
        return kind switch
        {
            "eq" => nodes.Skip(Math.Max(0, n < 0 ? nodes.Count + n : n)).Take(1).ToList(),
            "first" => nodes.Take(1).ToList(),
            "last" => nodes.Skip(Math.Max(0, nodes.Count - 1)).ToList(),
            "gt" => nodes.Skip(n + 1).ToList(),
            "lt" => nodes.Take(Math.Max(0, n)).ToList(),
            _ => nodes
        };
    }

    // ---------------- 匹配 ----------------

    private static bool MatchChain(HtmlNode node, List<Step> steps, int idx)
    {
        if (!MatchSimple(node, steps[idx].Simple)) return false;
        if (idx == 0) return true;

        switch (steps[idx].Comb)
        {
            case '>':
                return node.Parent != null && !node.Parent.IsText && MatchChain(node.Parent, steps, idx - 1);
            case '+':
                var prev = PrevElement(node);
                return prev != null && MatchChain(prev, steps, idx - 1);
            case '~':
                for (var p = PrevElement(node); p != null; p = PrevElement(p))
                    if (MatchChain(p, steps, idx - 1)) return true;
                return false;
            default:
                for (var p = node.Parent; p != null; p = p.Parent)
                    if (MatchChain(p, steps, idx - 1)) return true;
                return false;
        }
    }

    private static HtmlNode? PrevElement(HtmlNode node)
    {
        if (node.Parent == null) return null;
        HtmlNode? prev = null;
        foreach (var c in node.Parent.Children)
        {
            if (ReferenceEquals(c, node)) return prev;
            if (!c.IsText) prev = c;
        }
        return null;
    }

    private static bool MatchSimple(HtmlNode node, string simple)
    {
        int i = 0;
        int len = simple.Length;

        // 标签名
        if (i < len && (char.IsLetterOrDigit(simple[i]) || simple[i] == '*' || simple[i] == '-' || simple[i] == '_'))
        {
            int start = i;
            while (i < len && (char.IsLetterOrDigit(simple[i]) || simple[i] is '-' or '_' or '*')) i++;
            var name = simple[start..i];
            if (name != "*" && !string.Equals(node.Name, name, StringComparison.OrdinalIgnoreCase)) return false;
        }

        while (i < len)
        {
            char c = simple[i];
            if (c is '.')
            {
                i++;
                int start = i;
                while (i < len && (char.IsLetterOrDigit(simple[i]) || simple[i] is '-' or '_' or '\\')) i++;
                var cls = simple[start..i].Replace("\\", "");
                if (cls.Length > 0 && !node.HasClass(cls)) return false;
            }
            else if (c is '#')
            {
                i++;
                int start = i;
                while (i < len && (char.IsLetterOrDigit(simple[i]) || simple[i] is '-' or '_')) i++;
                if (!string.Equals(node.Id, simple[start..i], StringComparison.OrdinalIgnoreCase)) return false;
            }
            else if (c is '[')
            {
                int end = FindClose(simple, i, '[', ']');
                if (end < 0) return false;
                var expr = simple[(i + 1)..end];
                if (!MatchAttr(node, expr)) return false;
                i = end + 1;
            }
            else if (c is ':')
            {
                i++;
                int start = i;
                while (i < len && (char.IsLetterOrDigit(simple[i]) || simple[i] is '-' or '_')) i++;
                var pseudo = simple[start..i];
                string arg = "";
                if (i < len && simple[i] == '(')
                {
                    int end = FindClose(simple, i, '(', ')');
                    if (end < 0) return false;
                    arg = simple[(i + 1)..end].Trim().Trim('"', '\'');
                    i = end + 1;
                }
                switch (pseudo.ToLowerInvariant())
                {
                    case "first-child":
                        if (ElementSiblings(node).FirstOrDefault() != node) return false;
                        break;
                    case "last-child":
                        if (ElementSiblings(node).LastOrDefault() != node) return false;
                        break;
                    case "nth-child":
                        if (!MatchNth(node, arg)) return false;
                        break;
                    case "not":
                        if (CssSelector.Matches(node, arg)) return false;
                        break;
                    case "contains":
                        if (!node.InnerText.Contains(arg, StringComparison.OrdinalIgnoreCase)) return false;
                        break;
                    case "empty":
                        if (node.Children.Any(x => !x.IsText || x.Text.Trim().Length > 0)) return false;
                        break;
                    case "first":
                    case "last":
                    case "eq":
                    case "gt":
                    case "lt":
                        break; // 结果集伪类，在上层处理
                    default:
                        break;
                }
            }
            else i++;
        }
        return true;
    }

    private static IEnumerable<HtmlNode> ElementSiblings(HtmlNode node)
        => node.Parent?.Children.Where(c => !c.IsText) ?? Enumerable.Empty<HtmlNode>();

    private static bool MatchNth(HtmlNode node, string arg)
    {
        var siblings = ElementSiblings(node).ToList();
        int pos = siblings.IndexOf(node) + 1;
        if (pos <= 0) return false;
        arg = arg.Replace(" ", "").ToLowerInvariant();
        if (arg == "odd") return pos % 2 == 1;
        if (arg == "even") return pos % 2 == 0;
        if (int.TryParse(arg, out var n)) return pos == n;

        var m = Regex.Match(arg, @"^(-?\d*)n([+-]\d+)?$");
        if (!m.Success) return false;
        int a = m.Groups[1].Value switch { "" or "+" => 1, "-" => -1, var s => int.Parse(s) };
        int b = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
        if (a == 0) return pos == b;
        var k = (pos - b) / (double)a;
        return k >= 0 && Math.Abs(k - Math.Round(k)) < 0.0001;
    }

    private static bool MatchAttr(HtmlNode node, string expr)
    {
        expr = expr.Trim();
        var m = Regex.Match(expr, @"^([\w\-:]+)\s*(\*=|[\^$~|!]?=)?\s*(.*)$");
        if (!m.Success) return false;
        var name = m.Groups[1].Value;
        if (!node.Attributes.TryGetValue(name, out var val)) return false;
        if (!m.Groups[2].Success) return true;

        var op = m.Groups[2].Value;
        var expected = m.Groups[3].Value.Trim().Trim('"', '\'');
        return op switch
        {
            "=" => string.Equals(val, expected, StringComparison.OrdinalIgnoreCase),
            "*=" => val.Contains(expected, StringComparison.OrdinalIgnoreCase),
            "^=" => val.StartsWith(expected, StringComparison.OrdinalIgnoreCase),
            "$=" => val.EndsWith(expected, StringComparison.OrdinalIgnoreCase),
            "~=" => val.Split(' ', '\t').Contains(expected, StringComparer.OrdinalIgnoreCase),
            "|=" => val.StartsWith(expected + "-", StringComparison.OrdinalIgnoreCase) || string.Equals(val, expected, StringComparison.OrdinalIgnoreCase),
            "!=" => !string.Equals(val, expected, StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    private static int FindClose(string s, int start, char open, char close)
    {
        int depth = 0;
        char quote = '\0';
        for (int i = start; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c == open) depth++;
            else if (c == close) { depth--; if (depth == 0) return i; }
        }
        return -1;
    }
}

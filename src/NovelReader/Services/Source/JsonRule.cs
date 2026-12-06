using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NovelReader.Services.Source;

/// <summary>精简 JSONPath：支持 $.a.b、$.a[*].b、$..name、[0]、['key'] 及 {{$.x}} 模板。</summary>
public static class JsonRule
{
    public static bool IsJson(string? rule)
    {
        if (string.IsNullOrWhiteSpace(rule)) return false;
        var r = rule.Trim();
        return r.StartsWith("$", StringComparison.Ordinal) ||
               r.StartsWith("@json:", StringComparison.OrdinalIgnoreCase);
    }

    public static string Clean(string rule)
    {
        rule = rule.Trim();
        if (rule.StartsWith("@json:", StringComparison.OrdinalIgnoreCase)) rule = rule[6..].Trim();
        return rule;
    }

    public static List<JsonElement> Select(JsonElement root, string rule)
    {
        var result = new List<JsonElement>();
        var tokens = Tokenize(Clean(rule));
        var current = new List<JsonElement> { root };

        foreach (var token in tokens)
        {
            var next = new List<JsonElement>();
            foreach (var el in current)
            {
                switch (token.Kind)
                {
                    case TokenKind.Property:
                        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(token.Text, out var p))
                            next.Add(p);
                        break;
                    case TokenKind.Index:
                        if (el.ValueKind == JsonValueKind.Array)
                        {
                            int idx = token.Index < 0 ? el.GetArrayLength() + token.Index : token.Index;
                            if (idx >= 0 && idx < el.GetArrayLength()) next.Add(el[idx]);
                        }
                        break;
                    case TokenKind.Wildcard:
                        if (el.ValueKind == JsonValueKind.Array)
                            next.AddRange(el.EnumerateArray());
                        else if (el.ValueKind == JsonValueKind.Object)
                            next.AddRange(el.EnumerateObject().Select(x => x.Value));
                        break;
                    case TokenKind.Recursive:
                        CollectRecursive(el, token.Text, next);
                        break;
                }
            }
            current = next;
            if (current.Count == 0) break;
        }
        return current;
    }

    public static List<JsonElement> SelectArray(JsonElement root, string rule)
    {
        var list = Select(root, rule);
        if (list.Count == 1 && list[0].ValueKind == JsonValueKind.Array)
            return list[0].EnumerateArray().ToList();
        return list;
    }

    public static string ExtractString(JsonElement el, string rule, JsContext? js = null)
    {
        if (string.IsNullOrWhiteSpace(rule)) return "";
        var raw = rule.Trim();

        // JSONPath 后再接 JS，例如 $.id@js:"https://..."+result
        var (head, code) = JsRule.Split(raw);
        if (code != null)
        {
            head = Regex.Replace(head, @"@(?:text|textNodes|ownText|html|all|outerHtml)\s*$", "",
                RegexOptions.IgnoreCase).Trim();
            string input;
            if (head.Length == 0)
                input = ScalarOrJoin(el);
            else if (IsJson(head))
                input = Join(Select(el, head));
            else if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(head, out var direct))
                input = ScalarOrJoin(direct);
            else
                input = head;
            return JsRule.Eval(code, input, js);
        }

        if (IsJson(raw))
        {
            var values = Select(el, raw);
            return Join(values);
        }

        // 字段模板："正文：{{$.name}}"
        if (raw.Contains("{{") || raw.Contains("{$"))
            return ApplyTemplate(el, raw);

        // 普通相对字段名
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(raw, out var direct2))
            return ScalarOrJoin(direct2);

        return raw;
    }

    /// <summary>把 {{$.id}} / {$.id} 替换为 JSON 值；整条规则是路径时直接取值。</summary>
    public static string ApplyTemplate(JsonElement el, string raw)
    {
        raw = Regex.Replace(raw, @"\{\{\s*(\$[^{}]*?)\s*\}\}", m => TemplateValue(el, m.Groups[1].Value));
        raw = Regex.Replace(raw, @"\{\s*(\$[^{}]*?)\s*\}", m => TemplateValue(el, m.Groups[1].Value));
        return raw;
    }

    private static string TemplateValue(JsonElement el, string path)
    {
        var v = Select(el, path);
        return v.Count > 0 ? ScalarOrJoin(v[0]) : "";
    }

    public static string Join(List<JsonElement> values)
    {
        if (values.Count == 0) return "";
        if (values.Count == 1) return ScalarOrJoin(values[0]);
        return string.Join("\n", values.Select(ScalarOrJoin).Where(s => s.Length > 0));
    }

    private static string ScalarOrJoin(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String: return el.GetString() ?? "";
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False: return el.ToString();
            case JsonValueKind.Array: return string.Join("\n", el.EnumerateArray().Select(ScalarOrJoin));
            case JsonValueKind.Object: return el.GetRawText();
            default: return "";
        }
    }

    // ---------------- 路径解析 ----------------

    private enum TokenKind { Property, Index, Wildcard, Recursive }
    private record struct Token(TokenKind Kind, string Text, int Index);

    private static List<Token> Tokenize(string path)
    {
        var tokens = new List<Token>();
        int i = 0;
        if (path.StartsWith("$")) i = 1;
        while (i < path.Length)
        {
            char c = path[i];
            if (c == '.')
            {
                bool recursive = i + 1 < path.Length && path[i + 1] == '.';
                i += recursive ? 2 : 1;
                var name = ReadName(path, ref i);
                if (name.Length == 0) continue;
                tokens.Add(recursive
                    ? new Token(TokenKind.Recursive, name, 0)
                    : name == "*" ? new Token(TokenKind.Wildcard, "", 0) : new Token(TokenKind.Property, name, 0));
            }
            else if (c == '[')
            {
                int end = path.IndexOf(']', i);
                if (end < 0) break;
                var body = path[(i + 1)..end].Trim();
                i = end + 1;
                if (body == "*") tokens.Add(new Token(TokenKind.Wildcard, "", 0));
                else if (int.TryParse(body, out var idx)) tokens.Add(new Token(TokenKind.Index, "", idx));
                else tokens.Add(new Token(TokenKind.Property, body.Trim('\'', '"'), 0));
            }
            else
            {
                var name = ReadName(path, ref i);
                if (name.Length == 0) { i++; continue; }
                tokens.Add(new Token(TokenKind.Property, name, 0));
            }
        }
        return tokens;
    }

    private static string ReadName(string path, ref int i)
    {
        var sb = new StringBuilder();
        while (i < path.Length && path[i] != '.' && path[i] != '[' && path[i] != ']')
        {
            sb.Append(path[i]);
            i++;
        }
        return sb.ToString().Trim();
    }

    private static void CollectRecursive(JsonElement el, string name, List<JsonElement> output)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (name == "*")
            {
                foreach (var p in el.EnumerateObject())
                {
                    output.Add(p.Value);
                    CollectRecursive(p.Value, name, output);
                }
            }
            else if (el.TryGetProperty(name, out var found))
            {
                output.Add(found);
            }
            foreach (var p in el.EnumerateObject())
            {
                if (name != "*") CollectRecursive(p.Value, name, output);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in el.EnumerateArray()) CollectRecursive(child, name, output);
        }
    }
}

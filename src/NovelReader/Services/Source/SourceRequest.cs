using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NovelReader.Models;

namespace NovelReader.Services.Source;

/// <summary>解析 Legado 的 URL 及其 ,{...} 选项（method / charset / body / headers）。</summary>
public sealed class SourceRequestOptions
{
    public string Url = "";
    public string Method = "GET";
    public string? Body;
    public string? Charset;
    public string HeadersJson = "";
    public bool WebView;
}

public static class SourceRequest
{
    public static bool IsPost(string? raw) =>
        raw != null && Regex.IsMatch(raw, @"[""']method[""']\s*:\s*[""']POST[""']", RegexOptions.IgnoreCase);

    /// <summary>去掉 URL 末尾的 ,{...} 选项，返回纯 URL。</summary>
    public static string StripOptions(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        raw = raw.Trim();
        var idx = FindOptionsStart(raw);
        return idx < 0 ? raw : raw[..idx].Trim();
    }

    public static SourceRequestOptions Build(
        string? raw, string? baseUrl, string? fallbackCharset, string? sourceHeader,
        string keyword, int page = 1, BookSource? source = null)
    {
        var opt = new SourceRequestOptions { Charset = string.IsNullOrWhiteSpace(fallbackCharset) ? null : fallbackCharset, HeadersJson = sourceHeader ?? "" };
        if (string.IsNullOrWhiteSpace(raw)) return opt;
        raw = raw.Trim();

        // 部分书源的搜索地址本身就是一段 JS（@js:...）。先求值，再按普通 URL 解析；
        // 否则会把 JS 代码当路径，请求必然失败。
        var jsAt = raw.IndexOf("@js:", StringComparison.OrdinalIgnoreCase);
        if (jsAt >= 0)
        {
            var prefix = raw[..jsAt].Trim();
            var code = raw[(jsAt + 4)..];
            var evaluated = JsRule.EvalUrl(code, source?.Url ?? baseUrl, keyword, page, source);
            if (!string.IsNullOrWhiteSpace(evaluated))
                raw = string.IsNullOrWhiteSpace(prefix) || evaluated.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? evaluated
                    : UrlUtil.Resolve(prefix, evaluated);
        }

        var idx = FindOptionsStart(raw);
        var urlPart = idx < 0 ? raw : raw[..idx].Trim();
        var jsonPart = idx < 0 ? "" : raw[(idx + 1)..].Trim();

        if (jsonPart.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(NormalizeJson(jsonPart));
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in root.EnumerateObject())
                    {
                        switch (p.Name.ToLowerInvariant())
                        {
                            case "method":
                                if (p.Value.ValueKind == JsonValueKind.String)
                                    opt.Method = (p.Value.GetString() ?? "GET").ToUpperInvariant();
                                break;
                            case "charset":
                                var cs = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString();
                                if (!string.IsNullOrWhiteSpace(cs)) opt.Charset = cs;
                                break;
                            case "body":
                                opt.Body = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString();
                                break;
                            case "headers":
                                var h = p.Value.ValueKind == JsonValueKind.String
                                    ? p.Value.GetString() ?? ""
                                    : p.Value.GetRawText();
                                opt.HeadersJson = MergeHeaders(opt.HeadersJson, h);
                                break;
                            case "webview":
                                opt.WebView = p.Value.ValueKind == JsonValueKind.True ||
                                              (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == "true");
                                break;
                        }
                    }
                }
            }
            catch { /* 选项解析失败时按普通 URL 处理 */ }
        }

        opt.Url = ApplyVars(urlPart, keyword, page, opt.Charset, source);
        if (!string.IsNullOrWhiteSpace(baseUrl) && !opt.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            opt.Url = UrlUtil.Resolve(baseUrl, opt.Url);
        // 没写 {{key}} 的老式搜索地址：直接在末尾补关键字（保持旧版行为）
        if (opt.Method == "GET" && keyword.Length > 0 && !HasKeyToken(urlPart) && !HasKeyToken(opt.Body))
            opt.Url += EncodeKey(keyword, opt.Charset);
        if (opt.Body != null)
            opt.Body = ApplyVars(opt.Body, keyword, page, opt.Charset, source);
        return opt;
    }

    private static bool HasKeyToken(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.Contains("{{key}}") || text.Contains("{key}") || text.Contains("{}") ||
               text.Contains("%s") || text.Contains("{{java.", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>合并书源 headers 与单条请求 headers，后者优先。</summary>
    private static string MergeHeaders(string baseHeaders, string extraHeaders)
    {
        if (string.IsNullOrWhiteSpace(extraHeaders)) return baseHeaders;
        if (string.IsNullOrWhiteSpace(baseHeaders)) return extraHeaders;

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!TryReadHeaders(baseHeaders, merged)) return extraHeaders;
        if (!TryReadHeaders(extraHeaders, merged)) return extraHeaders;
        return JsonSerializer.Serialize(merged);
    }

    private static bool TryReadHeaders(string json, Dictionary<string, string> target)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String)
                    target[p.Name] = p.Value.GetString() ?? "";
            return true;
        }
        catch { return false; }
    }

    // ---------------- URL 变量 ----------------

    private static string ApplyVars(string text, string keyword, int page, string? charset, BookSource? source)
    {
        var encoded = EncodeKey(keyword, charset);
        text = text.Replace("{{key}}", encoded).Replace("{key}", encoded);
        text = text.Replace("{{java.base64Encode(key)}}", Convert.ToBase64String(Encoding.UTF8.GetBytes(keyword)));
        text = text.Replace("{{java.encodeURI(key)}}", encoded);

        // java.put('sk', key)：把值写入书源变量，同时把表达式替换成 key。
        text = Regex.Replace(text, @"\{\{\s*java\.put\(\s*['""][^'""]+['""]\s*,\s*key\s*\)\s*\}\}", encoded,
            RegexOptions.IgnoreCase);

        // 页码：先处理 page-1，再处理 page，避免 page-1 被前一条规则提前吃掉。
        text = Regex.Replace(text, @"\{\{\s*\(\s*page\s*-\s*1\s*\)\s*\}\}",
            (page - 1).ToString(CultureInfo.InvariantCulture), RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\{\{\s*page\s*-\s*1\s*\}\}",
            (page - 1).ToString(CultureInfo.InvariantCulture), RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\{\{\s*\(\s*page\s*-\s*1\s*\)\s*\*\s*(\d+)\s*\}\}",
            m => ((page - 1) * int.Parse(m.Groups[1].Value)).ToString(CultureInfo.InvariantCulture));
        text = Regex.Replace(text, @"\{\{\s*page\s*\*\s*(\d+)\s*\}\}",
            m => (page * int.Parse(m.Groups[1].Value)).ToString(CultureInfo.InvariantCulture));
        text = Regex.Replace(text, @"\{\{\s*page\s*\}\}", page.ToString(CultureInfo.InvariantCulture), RegexOptions.IgnoreCase);

        // 书源变量 / 书源地址；舞文等书源用这种写法切换镜像域名。
        if (source != null)
        {
            var sourceKey = source.Url;
            text = Regex.Replace(text,
                @"\{\{\s*source\.getVariable\(\)\s*\?\s*source\.getVariable\(\)\s*:\s*source\.getKey\(\)\s*\}\}",
                sourceKey, RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\{\{\s*source\.getKey\(\)\s*\}\}", sourceKey, RegexOptions.IgnoreCase);
        }

        // 其他无法求值的 {{...}} 直接清空，避免把花括号带进请求
        text = Regex.Replace(text, @"\{\{[^{}]*\}\}", "");
        if (text.Contains("{}")) text = ReplaceFirst(text, "{}", encoded);
        if (text.Contains("%s")) text = ReplaceFirst(text, "%s", encoded);
        return text.Trim();
    }

    private static string ReplaceFirst(string text, string token, string value)
    {
        int i = text.IndexOf(token, StringComparison.Ordinal);
        return i < 0 ? text : text[..i] + value + text[(i + token.Length)..];
    }

    /// <summary>按书源 charset 对搜索词做百分号编码（GBK 站点必须这样）</summary>
    public static string EncodeKey(string key, string? charset)
    {
        var name = (charset ?? "").Trim().ToLowerInvariant();
        Encoding enc;
        try
        {
            enc = name is "gbk" or "gb2312" or "gb18030" ? Encodings.Gb18030
                : name is "big5" ? Encodings.Big5
                : Encoding.UTF8;
        }
        catch { enc = Encoding.UTF8; }

        var bytes = enc.GetBytes(key);
        var sb = new StringBuilder(bytes.Length * 3);
        foreach (var b in bytes)
        {
            if (b < 128 && (char.IsLetterOrDigit((char)b) || b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~'))
                sb.Append((char)b);
            else
                sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    // ---------------- 选项 JSON 兼容 ----------------

    private static int FindOptionsStart(string raw)
    {
        for (int i = 0; i < raw.Length - 1; i++)
        {
            if (raw[i] != ',' || raw[i + 1] != '{') continue;
            // 跳过 {{...}} 模板
            if (i > 0 && raw[i - 1] == '{') continue;
            return i;
        }
        return -1;
    }

    private static string NormalizeJson(string json)
    {
        json = json.Trim();
        if (json.StartsWith("'")) json = json.Replace('\'', '"');
        // 未加引号的 key
        json = Regex.Replace(json, @"(?<=[\{,]\s*)([A-Za-z_][A-Za-z0-9_]*)\s*:", "\"$1\":");
        // 结尾多余逗号
        json = Regex.Replace(json, @",\s*([\}\]])", "$1");
        return json;
    }
}

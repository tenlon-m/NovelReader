using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Jint;
using Jint.Native;
using NovelReader.Models;

namespace NovelReader.Services.Source;

/// <summary>一次规则求值需要的上下文。只放书源规则常用的字段，避免把 UI 对象带进 JS。</summary>
public sealed class JsContext
{
    public string BaseUrl { get; set; } = "";
    public string Key { get; set; } = "";
    public string Html { get; set; } = "";
    public int Page { get; set; } = 1;
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string Intro { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public BookSource? Source { get; set; }
    public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Legado 书源里的轻量 JS 规则。完整 Legado 运行时还包含 jsoup、网络请求和 UI 对象，
/// 这里实现最常用的字符串/正则/JSON/编码能力；无法执行的规则回退到选择器提取结果，
/// 不会因为一条 JS 让整本书或整个书源直接失效。
/// </summary>
public static class JsRule
{
    private static readonly Regex JsBlock = new(@"<js>([\s\S]*?)</js>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TrailingOutput = new(@"@(?:text|textNodes|ownText|html|all|outerHtml)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>拆分 selector 与 JS。返回的 code 为 null 表示不是 JS 规则。</summary>
    public static (string Head, string? Code) Split(string rule)
    {
        if (string.IsNullOrEmpty(rule)) return ("", null);

        var block = JsBlock.Match(rule);
        if (block.Success)
        {
            var head = (rule[..block.Index] + rule[(block.Index + block.Length)..]).Trim();
            return (head, block.Groups[1].Value);
        }

        var idx = rule.IndexOf("@js:", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var head = rule[..idx].Trim();
            var code = rule[(idx + 4)..].Trim();
            code = TrailingOutput.Replace(code, "").Trim();
            return (head, code);
        }

        return (rule.Trim(), null);
    }

    public static string Eval(string code, string input, JsContext? context)
    {
        if (string.IsNullOrWhiteSpace(code)) return input;
        context ??= new JsContext();

        try
        {
            var engine = new Engine(options => options
                .TimeoutInterval(TimeSpan.FromSeconds(2))
                .MaxStatements(30_000)
                .LimitRecursion(64));

            engine.SetValue("result", input ?? "");
            engine.SetValue("baseUrl", context.BaseUrl ?? "");
            engine.SetValue("key", context.Key ?? "");
            engine.SetValue("page", context.Page);
            engine.SetValue("html", context.Html ?? "");
            engine.SetValue("title", context.Title ?? "");
            engine.SetValue("author", context.Author ?? "");
            engine.SetValue("intro", context.Intro ?? "");
            engine.SetValue("java", new JavaApi(context));
            engine.SetValue("source", new SourceApi(context));
            engine.SetValue("book", new BookApi(context));
            engine.SetValue("cookie", new CookieApi());

            var value = engine.Evaluate(code);
            if (value.IsUndefined() || value.IsNull()) return input;

            var obj = value.ToObject();
            if (obj == null) return input;
            if (obj is string s) return s;
            if (obj is IEnumerable enumerable && obj is not IDictionary)
            {
                var parts = new List<string>();
                foreach (var item in enumerable) parts.Add(item?.ToString() ?? "");
                return string.Join("\n", parts);
            }
            return obj.ToString() ?? input;
        }
        catch
        {
            // JS 失败时保留选择器结果，后续正文兜底还能工作。
            return input;
        }
    }

    /// <summary>搜索地址本身是 JS 的情况，例如 http://site/@js:... 或纯 @js:...</summary>
    public static string EvalUrl(string code, string? baseUrl, string keyword, int page, BookSource? source)
    {
        var ctx = new JsContext
        {
            BaseUrl = baseUrl ?? "",
            Key = keyword,
            Page = page,
            Source = source
        };
        var value = Eval(code, "", ctx).Trim();
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return value;
        return UrlUtil.Resolve(baseUrl ?? "", value);
    }

    // ---------------- 供 JS 调用的兼容对象 ----------------

    public sealed class JavaApi
    {
        private readonly JsContext _ctx;
        public JavaApi(JsContext ctx) => _ctx = ctx;

        public string md5Encode(string? value) => Md5(value ?? "");
        public string base64Encode(string? value) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? ""));
        public string base64Decode(string? value)
        {
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(value ?? "")); }
            catch { return ""; }
        }
        public string encodeURI(string? value) => Uri.EscapeDataString(value ?? "");
        public string urlEncode(string? value) => Uri.EscapeDataString(value ?? "");
        public string urlDecode(string? value)
        {
            try { return Uri.UnescapeDataString(value ?? ""); }
            catch { return value ?? ""; }
        }
        public string get(string? key) =>
            key != null && _ctx.Variables.TryGetValue(key, out var v) ? v : "";
        public string put(string? key, string? value)
        {
            if (key != null) _ctx.Variables[key] = value ?? "";
            return value ?? "";
        }
        public string getString(object? value) => value?.ToString() ?? "";
        public string timeFormat(long value)
        {
            try { return DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime().ToString("yyyy-MM-dd HH:mm"); }
            catch { return ""; }
        }
        public string ajax(string? url) => "";
        public void log(string? message) => App.Log("JS: " + message);
        public void toast(string? message) => App.Log("JS toast: " + message);
        public object getElements(string? selector) => Array.Empty<object>();
    }

    public sealed class SourceApi
    {
        private readonly JsContext _ctx;
        public SourceApi(JsContext ctx) => _ctx = ctx;

        public string getKey() => _ctx.Source?.Url ?? _ctx.BaseUrl;
        public string getVariable() => _ctx.Variables.TryGetValue("source", out var v) ? v : "";
        public void setVariable(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) _ctx.Variables["source"] = value!;
        }
        public string bookSourceUrl => _ctx.Source?.Url ?? "";
        public string bookSourceName => _ctx.Source?.DisplayName ?? "";
    }

    public sealed class BookApi
    {
        private readonly JsContext _ctx;
        public BookApi(JsContext ctx) => _ctx = ctx;
        public string name => _ctx.Title;
        public string author => _ctx.Author;
        public string intro => _ctx.Intro;
        public string coverUrl => _ctx.CoverUrl;
        public string bookUrl => _ctx.BaseUrl;
    }

    public sealed class CookieApi
    {
        public string getKey(string? key) => "";
        public void setKey(string? key, string? value) { }
    }

    private static string Md5(string value)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(value));
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}

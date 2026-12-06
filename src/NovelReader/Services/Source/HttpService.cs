using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace NovelReader.Services.Source;

public class HttpResult
{
    public string Text { get; set; } = "";
    public string FinalUrl { get; set; } = "";
    public string EncodingName { get; set; } = "";
    public byte[] Bytes { get; set; } = Array.Empty<byte>();
}

public static class HttpService
{
    // 同一个进程共享 CookieContainer；站点验证/登录后的 cookie 会自然带到后续章节请求。
    private static readonly CookieContainer Cookies = new();
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            CookieContainer = Cookies,
            UseCookies = true
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept",
            "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.6");
        return client;
    }

    public static async Task<HttpResult> GetAsync(string url, string? charset, string? headerJson, CancellationToken ct,
        string? referer = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(App.Settings.TimeoutSeconds, 5, 120)));

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", App.Settings.UserAgent);
        if (!string.IsNullOrWhiteSpace(referer)) req.Headers.Referrer = SafeUri(referer!);
        ApplyHeaders(req, headerJson);

        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
        resp.EnsureSuccessStatusCode();
        var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
        var headerCharset = resp.Content.Headers.ContentType?.CharSet;

        var (enc, name) = Encodings.DetectHtml(bytes, charset ?? headerCharset);
        var text = enc.GetString(bytes).TrimStart('\uFEFF');

        return new HttpResult
        {
            Text = text,
            FinalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url,
            EncodingName = name,
            Bytes = bytes
        };
    }

    public static async Task<HttpResult> PostAsync(string url, string form, string? charset, string? headerJson,
        CancellationToken ct, string? referer = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(App.Settings.TimeoutSeconds, 5, 120)));

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("User-Agent", App.Settings.UserAgent);
        if (!string.IsNullOrWhiteSpace(referer)) req.Headers.Referrer = SafeUri(referer!);
        ApplyHeaders(req, headerJson);

        var mediaType = ContentTypeOf(headerJson, form);
        var contentEncoding = Encodings.Get(string.IsNullOrWhiteSpace(charset) ? "utf-8" : charset!);
        req.Content = new StringContent(form, contentEncoding, mediaType);

        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
        resp.EnsureSuccessStatusCode();
        var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
        var headerCharset = resp.Content.Headers.ContentType?.CharSet;
        var (enc, name) = Encodings.DetectHtml(bytes, charset ?? headerCharset);
        return new HttpResult
        {
            Text = enc.GetString(bytes).TrimStart('\uFEFF'),
            FinalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url,
            EncodingName = name,
            Bytes = bytes
        };
    }

    public static async Task<byte[]> GetBytesAsync(string url, CancellationToken ct, string? referer = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", App.Settings.UserAgent);
        if (!string.IsNullOrWhiteSpace(referer)) req.Headers.Referrer = SafeUri(referer!);
        using var resp = await Client.SendAsync(req, cts.Token);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(cts.Token);
    }

    private static Uri? SafeUri(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null;

    private static string ContentTypeOf(string? headerJson, string body)
    {
        if (!string.IsNullOrWhiteSpace(headerJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(headerJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in doc.RootElement.EnumerateObject())
                        if (p.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
                            p.Value.ValueKind == JsonValueKind.String)
                            return p.Value.GetString() ?? "";
                }
            }
            catch { }
        }

        var trim = body.TrimStart();
        return trim.StartsWith("{") || trim.StartsWith("[")
            ? "application/json"
            : "application/x-www-form-urlencoded";
    }

    private static void ApplyHeaders(HttpRequestMessage req, string? headerJson)
    {
        if (string.IsNullOrWhiteSpace(headerJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(headerJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) continue;
                var v = p.Value.GetString() ?? "";
                if (p.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                if (p.Name.Equals("Referer", StringComparison.OrdinalIgnoreCase))
                    req.Headers.Referrer = SafeUri(v);
                else
                    req.Headers.TryAddWithoutValidation(p.Name, v);
            }
        }
        catch { }
    }
}

public static class UrlUtil
{
    public static string Resolve(string baseUrl, string href)
    {
        // 空链接必须保持为空。旧实现返回 baseUrl，会把“没有取到书籍链接”的搜索项
        // 误当成书籍详情页，最终表现为识别不到书、目录为空。
        if (string.IsNullOrWhiteSpace(href)) return "";
        href = href.Trim();
        if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return href;
        if (href.StartsWith("//")) return (baseUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase) ? "https:" : "http:") + href;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var b)) return href;
        if (Uri.TryCreate(b, href, out var combined)) return combined.ToString();
        return href;
    }

    public static string EncodeKey(string key) => Uri.EscapeDataString(key);
}

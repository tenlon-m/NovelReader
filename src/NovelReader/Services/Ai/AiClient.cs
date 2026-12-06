using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using NovelReader.Models;

namespace NovelReader.Services.Ai;

public record AiMessage(string Role, string Content)
{
    public static AiMessage System(string s) => new("system", s);
    public static AiMessage User(string s) => new("user", s);
    public static AiMessage Assistant(string s) => new("assistant", s);
}

public class AiClient
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async IAsyncEnumerable<string> ChatStreamAsync(AiProfile profile, IReadOnlyList<AiMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (profile.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
        {
            await foreach (var token in OllamaStreamAsync(profile, messages, ct)) yield return token;
        }
        else
        {
            await foreach (var token in OpenAiStreamAsync(profile, messages, ct)) yield return token;
        }
    }

    // ---------------- OpenAI 兼容 ----------------
    private static async IAsyncEnumerable<string> OpenAiStreamAsync(AiProfile p, IReadOnlyList<AiMessage> messages,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var url = Combine(p.BaseUrl, "/chat/completions");
        var body = new
        {
            model = p.Model,
            messages = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
            stream = true,
            temperature = p.Temperature,
            max_tokens = p.MaxTokens
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(p.TimeoutSeconds, 30, 900)));

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (!string.IsNullOrWhiteSpace(p.ApiKey))
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + p.ApiKey.Trim());
        req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(cts.Token);
            throw new InvalidOperationException($"AI 接口返回 {(int)resp.StatusCode}：{Trim(err, 300)}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!reader.EndOfStream)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var payload = line[5..].Trim();
            if (payload == "[DONE]") break;
            string? token = null;
            try
            {
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
                {
                    var delta = choices[0].GetProperty("delta");
                    if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                        token = c.GetString();
                }
            }
            catch { }
            if (!string.IsNullOrEmpty(token)) yield return token;
        }
    }

    // ---------------- Ollama ----------------
    private static async IAsyncEnumerable<string> OllamaStreamAsync(AiProfile p, IReadOnlyList<AiMessage> messages,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var url = Combine(p.BaseUrl.Replace("/v1", ""), "/api/chat");
        var body = new Dictionary<string, object>
        {
            ["model"] = p.Model,
            ["messages"] = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
            ["stream"] = true,
            ["options"] = new { temperature = p.Temperature, num_predict = p.MaxTokens }
        };
        // qwen3 等thinking模型默认会先输出大段思考，CPU 上极慢；阅读场景直接关闭思考
        if (p.Model.Contains("qwen3", StringComparison.OrdinalIgnoreCase) ||
            p.Model.Contains("thinking", StringComparison.OrdinalIgnoreCase))
            body["think"] = false;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(p.TimeoutSeconds, 30, 1800)));

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(cts.Token);
            throw new InvalidOperationException($"Ollama 返回 {(int)resp.StatusCode}：{Trim(err, 300)}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!reader.EndOfStream)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(line)) continue;
            string? token = null;
            bool done = false;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                    token = c.GetString();
                if (doc.RootElement.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True)
                    done = true;
                if (doc.RootElement.TryGetProperty("error", out var e))
                    throw new InvalidOperationException("Ollama：" + e.GetString());
            }
            catch (JsonException) { }
            if (!string.IsNullOrEmpty(token)) yield return token;
            if (done) break;
        }
    }

    // ---------------- 非流式 ----------------
    public async Task<string> CompleteAsync(AiProfile p, IReadOnlyList<AiMessage> messages, CancellationToken ct)
    {
        var sb = new StringBuilder();
        await foreach (var t in ChatStreamAsync(p, messages, ct)) sb.Append(t);
        return sb.ToString().Trim();
    }

    public async Task<List<string>> GetModelsAsync(AiProfile p, CancellationToken ct)
    {
        var models = new List<string>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            if (p.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
            {
                var url = Combine(p.BaseUrl.Replace("/v1", ""), "/api/tags");
                var json = await Http.GetStringAsync(url, cts.Token);
                using var doc = JsonDocument.Parse(json);
                foreach (var m in doc.RootElement.GetProperty("models").EnumerateArray())
                    models.Add(m.GetProperty("name").GetString() ?? "");
            }
            else
            {
                var url = Combine(p.BaseUrl, "/models");
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(p.ApiKey))
                    req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + p.ApiKey.Trim());
                var resp = await Http.SendAsync(req, cts.Token);
                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(Trim(json, 200));
                using var doc = JsonDocument.Parse(json);
                foreach (var m in doc.RootElement.GetProperty("data").EnumerateArray())
                    models.Add(m.GetProperty("id").GetString() ?? "");
            }
        }
        catch { }
        return models.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct().ToList();
    }

    public async Task<(bool Ok, string Message)> TestAsync(AiProfile p, CancellationToken ct)
    {
        try
        {
            var reply = await CompleteAsync(p, new[]
            {
                AiMessage.User("请只回复两个字：正常")
            }, ct);
            return (!string.IsNullOrWhiteSpace(reply), string.IsNullOrWhiteSpace(reply) ? "无响应" : "连接成功：" + Trim(reply, 40));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string Combine(string baseUrl, string path)
    {
        baseUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.EndsWith("/v1") && path.StartsWith("/v1")) path = path[3..];
        return baseUrl + path;
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}

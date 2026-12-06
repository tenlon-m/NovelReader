using System.Text;
using NovelReader.Models;

namespace NovelReader.Services;

public class SearchHit
{
    public int ChapterIndex { get; set; }
    public string ChapterTitle { get; set; } = "";
    public string Snippet { get; set; } = "";
    public int Offset { get; set; }
    public int MatchLength { get; set; }
    public string Query { get; set; } = "";
    public string Location => $"第 {ChapterIndex + 1} 章 · {ChapterTitle}";
}

public static class BookSearchService
{
    public static List<SearchHit> Search(Book book, BookData data, string query, int maxHits = 120,
        CancellationToken ct = default)
    {
        var hits = new List<SearchHit>();
        if (string.IsNullOrWhiteSpace(query)) return hits;
        var comparison = StringComparison.OrdinalIgnoreCase;

        foreach (var chapter in data.Chapters)
        {
            ct.ThrowIfCancellationRequested();
            string text;
            try
            {
                var path = Path.Combine(AppPaths.ChaptersDir(book.Id), chapter.File);
                if (!File.Exists(path)) continue;
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            catch { continue; }

            int perChapter = 0;
            int pos = 0;
            while (perChapter < 5)
            {
                int idx = text.IndexOf(query, pos, comparison);
                if (idx < 0) break;
                hits.Add(new SearchHit
                {
                    ChapterIndex = chapter.Index,
                    ChapterTitle = chapter.Title,
                    Offset = idx,
                    MatchLength = query.Length,
                    Query = query,
                    Snippet = MakeSnippet(text, idx, query.Length)
                });
                perChapter++;
                pos = idx + Math.Max(1, query.Length);
                if (hits.Count >= maxHits) return hits;
            }
        }
        return hits;
    }

    public static string MakeSnippet(string text, int index, int length, int radius = 46)
    {
        int start = Math.Max(0, index - radius);
        int end = Math.Min(text.Length, index + length + radius);
        var snippet = text[start..end].Replace("\n", " ").Replace("\r", " ").Trim();
        return (start > 0 ? "…" : "") + snippet + (end < text.Length ? "…" : "");
    }

    /// <summary>为 AI 问答检索相关原文段落</summary>
    public static List<(Chapter Chapter, string Excerpt, int Score)> Retrieve(
        Book book, BookData data, string question, int maxPassages = 6, CancellationToken ct = default)
    {
        var tokens = Tokenize(question);
        var results = new List<(Chapter, string, int)>();
        if (tokens.Count == 0) return results;

        foreach (var chapter in data.Chapters)
        {
            ct.ThrowIfCancellationRequested();
            string text;
            try
            {
                var path = Path.Combine(AppPaths.ChaptersDir(book.Id), chapter.File);
                if (!File.Exists(path)) continue;
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            catch { continue; }

            int score = 0;
            int firstHit = -1;
            foreach (var token in tokens)
            {
                int idx = text.IndexOf(token, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;
                score += token.Length >= 4 ? 3 : 1;
                if (firstHit < 0 || idx < firstHit) firstHit = idx;
                int count = 0, p = idx;
                while (count < 6)
                {
                    int next = text.IndexOf(token, p + token.Length, StringComparison.OrdinalIgnoreCase);
                    if (next < 0) break;
                    score++;
                    p = next;
                    count++;
                }
            }
            if (score > 0 && firstHit >= 0)
            {
                int start = Math.Max(0, firstHit - 300);
                int len = Math.Min(900, text.Length - start);
                results.Add((chapter, text.Substring(start, len), score));
            }
        }

        return results.OrderByDescending(r => r.Item3).Take(maxPassages).ToList();
    }

    private static readonly HashSet<string> StopWords = new()
    {
        "什么", "怎么", "为什么", "如何", "哪个", "哪些", "多少", "是否", "有没有", "这个", "那个",
        "小说", "书中", "全书", "章节", "内容", "情节", "请", "帮我", "一下", "告诉", "我", "的", "了",
        "是", "在", "和", "与", "他", "她", "它", "们", "有", "吗", "呢", "啊", "里", "中", "对"
    };

    public static List<string> Tokenize(string question)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(question)) return tokens;

        var cleaned = question.Replace("，", " ").Replace("。", " ").Replace("？", " ")
            .Replace("！", " ").Replace("、", " ").Replace("“", " ").Replace("”", " ")
            .Replace("《", " ").Replace("》", " ").Replace("（", " ").Replace("）", " ");

        foreach (var word in cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Length >= 2 && word.Length <= 12 && !StopWords.Contains(word)) tokens.Add(word);
        }

        // 中文长句补充二元词，提升召回
        var chineseRuns = System.Text.RegularExpressions.Regex.Matches(question, @"[\u4e00-\u9fa5]{2,}");
        foreach (System.Text.RegularExpressions.Match m in chineseRuns)
        {
            var s = m.Value;
            if (s.Length <= 6 && !StopWords.Contains(s)) tokens.Add(s);
            for (int i = 0; i + 2 <= s.Length; i += 2)
            {
                var bigram = s.Substring(i, 2);
                if (!StopWords.Contains(bigram)) tokens.Add(bigram);
            }
        }

        return tokens.Distinct().Take(24).ToList();
    }
}

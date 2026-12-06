using System.Text.Json;
using System.Text.RegularExpressions;
using NovelReader.Models;
using NovelReader.Services.Html;

namespace NovelReader.Services.Source;

public class SourceClient
{
    public static SourceClient Shared { get; } = new();

    // ================= 搜索 =================
    public async Task<List<SourceBook>> SearchAsync(BookSource source, string keyword, CancellationToken ct)
    {
        var req = SourceRequest.Build(source.SearchUrl, source.Url, source.Charset, source.Header, keyword, 1, source);
        if (string.IsNullOrWhiteSpace(req.Url)) return new List<SourceBook>();

        var res = await Retry(() => req.Method == "POST"
            ? HttpService.PostAsync(req.Url, req.Body ?? "", req.Charset, req.HeadersJson, ct, source.Url)
            : HttpService.GetAsync(req.Url, req.Charset, req.HeadersJson, ct, source.Url), ct);

        var rule = source.RuleSearch;
        var result = new List<SourceBook>();
        if (string.IsNullOrWhiteSpace(rule.BookList)) return result;

        var js = new JsContext
        {
            BaseUrl = res.FinalUrl,
            Key = keyword,
            Html = res.Text,
            Page = 1,
            Source = source
        };

        if (JsonRule.IsJson(rule.BookList) && LooksLikeJson(res.Text))
        {
            using var json = JsonDocument.Parse(res.Text);
            foreach (var item in JsonRule.SelectArray(json.RootElement, rule.BookList).Take(80))
            {
                var title = JsonRule.ExtractString(item, rule.Name, js).Trim();
                if (string.IsNullOrWhiteSpace(title)) continue;
                var bookUrl = UrlUtil.Resolve(res.FinalUrl, JsonRule.ExtractString(item, rule.BookUrl, js).Trim());
                if (string.IsNullOrWhiteSpace(bookUrl)) continue;
                if (!IsUsableBookUrl(bookUrl, res.FinalUrl)) continue;
                result.Add(new SourceBook
                {
                    SourceId = source.Id,
                    SourceName = source.DisplayName,
                    Title = title,
                    Author = JsonRule.ExtractString(item, rule.Author, js).Trim(),
                    Intro = JsonRule.ExtractString(item, rule.Intro, js).Trim(),
                    CoverUrl = UrlUtil.Resolve(res.FinalUrl, JsonRule.ExtractString(item, rule.CoverUrl, js).Trim()),
                    BookUrl = bookUrl,
                    LastChapter = JsonRule.ExtractString(item, rule.LastChapter, js).Trim(),
                    WordCount = JsonRule.ExtractString(item, rule.WordCount, js).Trim(),
                    Kind = JsonRule.ExtractString(item, rule.Kind, js).Trim(),
                    MatchScore = Score(title, keyword)
                });
            }
            return result.GroupBy(b => b.BookUrl).Select(g => g.First()).ToList();
        }

        var doc = HtmlParser.Parse(res.Text);
        var nodes = SelectorEngine.SelectNodes(doc, rule.BookList);
        foreach (var node in nodes.Take(80))
        {
            var title = SelectorEngine.Extract(node, rule.Name, js).Trim();
            if (string.IsNullOrWhiteSpace(title)) continue;
            var bookUrl = UrlUtil.Resolve(res.FinalUrl, SelectorEngine.Extract(node, rule.BookUrl, js).Trim());
            if (string.IsNullOrWhiteSpace(bookUrl)) continue;
            if (!IsUsableBookUrl(bookUrl, res.FinalUrl)) continue;

            var book = new SourceBook
            {
                SourceId = source.Id,
                SourceName = source.DisplayName,
                Title = title,
                Author = SelectorEngine.Extract(node, rule.Author, js).Trim(),
                Intro = SelectorEngine.Extract(node, rule.Intro, js).Trim(),
                CoverUrl = UrlUtil.Resolve(res.FinalUrl, SelectorEngine.Extract(node, rule.CoverUrl, js)),
                BookUrl = bookUrl,
                LastChapter = SelectorEngine.Extract(node, rule.LastChapter, js).Trim(),
                WordCount = SelectorEngine.Extract(node, rule.WordCount, js).Trim(),
                Kind = SelectorEngine.Extract(node, rule.Kind, js).Trim()
            };
            book.MatchScore = Score(title, keyword);
            result.Add(book);
        }

        return result.GroupBy(b => b.BookUrl).Select(g => g.First()).ToList();
    }

    private static bool LooksLikeJson(string text)
    {
        var t = text.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        return t.StartsWith("{") || t.StartsWith("[");
    }

    private static bool IsUsableBookUrl(string bookUrl, string searchUrl)
    {
        if (!Uri.TryCreate(bookUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != "http" && uri.Scheme != "https") return false;
        // 搜索规则没取到 href 时，旧版 Resolve 会退回搜索页；这种条目点进去没有详情和目录。
        if (string.Equals(bookUrl.TrimEnd('/'), searchUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static double Score(string title, string keyword)
    {
        if (string.IsNullOrEmpty(title)) return 0;
        if (title == keyword) return 100;
        if (title.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return 90 - Math.Min(20, title.Length - keyword.Length);
        if (keyword.Contains(title, StringComparison.OrdinalIgnoreCase)) return 70;
        return 40;
    }

    // ================= 详情 =================
    public async Task<SourceBook> FillInfoAsync(BookSource source, SourceBook book, CancellationToken ct, bool throwOnError = false)
    {
        var rule = source.RuleBookInfo;
        if (string.IsNullOrWhiteSpace(book.BookUrl)) return book;
        try
        {
            var infoUrl = SourceRequest.Build(book.BookUrl, source.Url, source.Charset, source.Header, "", 1, source);
            var res = await Retry(() => infoUrl.Method == "POST"
                ? HttpService.PostAsync(infoUrl.Url, infoUrl.Body ?? "", infoUrl.Charset, infoUrl.HeadersJson, ct, source.Url)
                : HttpService.GetAsync(infoUrl.Url, infoUrl.Charset, infoUrl.HeadersJson, ct, source.Url), ct);

            var js = new JsContext
            {
                BaseUrl = res.FinalUrl,
                Html = res.Text,
                Source = source,
                Title = book.Title,
                Author = book.Author,
                Intro = book.Intro,
                CoverUrl = book.CoverUrl
            };

            // 只要任意一个详情字段是 JSON 规则，就按 JSON 解析；不能只看 Name/Author/Intro，
            // 否则只有 tocUrl 是 JSON 的书源会取不到目录地址。
            bool anyJson = JsonRule.IsJson(rule.Name) || JsonRule.IsJson(rule.Author) ||
                           JsonRule.IsJson(rule.Intro) || JsonRule.IsJson(rule.TocUrl) ||
                           JsonRule.IsJson(rule.CoverUrl) || JsonRule.IsJson(rule.Kind) ||
                           JsonRule.IsJson(rule.WordCount);
            if (anyJson && LooksLikeJson(res.Text))
            {
                using var json = JsonDocument.Parse(res.Text);
                var root = json.RootElement;
                var jn = JsonRule.ExtractString(root, rule.Name, js).Trim();
                if (!string.IsNullOrWhiteSpace(jn)) book.Title = jn;
                var ja = JsonRule.ExtractString(root, rule.Author, js).Trim();
                if (!string.IsNullOrWhiteSpace(ja)) book.Author = ja;
                var ji = JsonRule.ExtractString(root, rule.Intro, js).Trim();
                if (!string.IsNullOrWhiteSpace(ji)) book.Intro = ji;
                var jk = JsonRule.ExtractString(root, rule.Kind, js).Trim();
                if (!string.IsNullOrWhiteSpace(jk)) book.Kind = jk;
                var jw = JsonRule.ExtractString(root, rule.WordCount, js).Trim();
                if (!string.IsNullOrWhiteSpace(jw)) book.WordCount = jw;
                var jc = JsonRule.ExtractString(root, rule.CoverUrl, js).Trim();
                if (!string.IsNullOrWhiteSpace(jc)) book.CoverUrl = UrlUtil.Resolve(res.FinalUrl, jc);
                var jt = JsonRule.ExtractString(root, rule.TocUrl, js).Trim();
                book.TocUrl = string.IsNullOrWhiteSpace(jt) ? "" : UrlUtil.Resolve(res.FinalUrl, jt);
                return book;
            }

            var doc = HtmlParser.Parse(res.Text);

            var name = SelectorEngine.Extract(doc, rule.Name, js).Trim();
            if (!string.IsNullOrWhiteSpace(name)) book.Title = name;
            var author = SelectorEngine.Extract(doc, rule.Author, js).Trim();
            if (!string.IsNullOrWhiteSpace(author)) book.Author = author;
            var intro = SelectorEngine.Extract(doc, rule.Intro, js).Trim();
            if (!string.IsNullOrWhiteSpace(intro)) book.Intro = intro;
            var kind = SelectorEngine.Extract(doc, rule.Kind, js).Trim();
            if (!string.IsNullOrWhiteSpace(kind)) book.Kind = kind;
            var wc = SelectorEngine.Extract(doc, rule.WordCount, js).Trim();
            if (!string.IsNullOrWhiteSpace(wc)) book.WordCount = wc;
            var cover = SelectorEngine.Extract(doc, rule.CoverUrl, js).Trim();
            if (!string.IsNullOrWhiteSpace(cover)) book.CoverUrl = UrlUtil.Resolve(res.FinalUrl, cover);
            var toc = SelectorEngine.Extract(doc, rule.TocUrl, js).Trim();
            book.TocUrl = string.IsNullOrWhiteSpace(toc) ? "" : UrlUtil.Resolve(res.FinalUrl, toc);
        }
        catch
        {
            if (throwOnError) throw;
        }
        return book;
    }

    // ================= 目录 =================
    public async Task<List<Chapter>> GetChaptersAsync(BookSource source, string bookUrl, string? tocUrl, CancellationToken ct,
        int maxPages = 12)
    {
        var chapters = new List<Chapter>();
        var url = SourceRequest.StripOptions(string.IsNullOrWhiteSpace(tocUrl) ? bookUrl : tocUrl);
        var seenUrls = new HashSet<string>();
        var rule = source.RuleToc;

        for (int page = 0; page < Math.Clamp(maxPages, 1, 50) && !string.IsNullOrWhiteSpace(url); page++)
        {
            var req = SourceRequest.Build(url, source.Url, source.Charset, source.Header, "", 1, source);
            var res = await Retry(() => req.Method == "POST"
                ? HttpService.PostAsync(req.Url, req.Body ?? "", req.Charset, req.HeadersJson, ct, source.Url)
                : HttpService.GetAsync(req.Url, req.Charset, req.HeadersJson, ct, source.Url), ct);

            var js = new JsContext
            {
                BaseUrl = res.FinalUrl,
                Html = res.Text,
                Source = source
            };

            var listRule = (rule.ChapterList ?? "").Trim();
            if (JsonRule.IsJson(listRule) && LooksLikeJson(res.Text))
            {
                using var json = JsonDocument.Parse(res.Text);
                foreach (var item in JsonRule.SelectArray(json.RootElement, listRule))
                {
                    var title = JsonRule.ExtractString(item, rule.ChapterName, js).Trim();
                    var href = JsonRule.ExtractString(item, rule.ChapterUrl, js).Trim();
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(href)) continue;
                    href = SourceRequest.StripOptions(href);
                    var abs = UrlUtil.Resolve(res.FinalUrl, href);
                    if (string.IsNullOrWhiteSpace(abs) || !seenUrls.Add(abs)) continue;
                    if (title.Length > 60) title = title[..60];
                    chapters.Add(new Chapter { Title = title, Url = abs });
                }
            }
            else if (listRule.StartsWith(":") || listRule.StartsWith("-:"))
            {
                ParseAllInOneChapters(res.Text, listRule, rule.ChapterName, rule.ChapterUrl, res.FinalUrl, chapters, seenUrls);
            }
            else
            {
                var doc = HtmlParser.Parse(res.Text);
                var nodes = SelectorEngine.SelectNodes(doc, listRule);
                if (nodes.Count == 0 && listRule.Contains("tbody", StringComparison.OrdinalIgnoreCase))
                {
                    // 很多老站省略 <tbody>，但书源规则按标准表格写了 tbody。
                    var noTbody = Regex.Replace(listRule, @"(^|@)(tag\.)?tbody\.?", "$1", RegexOptions.IgnoreCase);
                    noTbody = noTbody.Replace("@@", "@").Trim('@');
                    if (noTbody.Length > 0) nodes = SelectorEngine.SelectNodes(doc, noTbody);
                }

                foreach (var node in nodes)
                {
                    var title = SelectorEngine.Extract(node, rule.ChapterName, js).Trim();
                    var href = SelectorEngine.Extract(node, rule.ChapterUrl, js).Trim();
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(href)) continue;
                    href = SourceRequest.StripOptions(href);
                    var abs = UrlUtil.Resolve(res.FinalUrl, href);
                    if (string.IsNullOrWhiteSpace(abs) || !seenUrls.Add(abs)) continue;
                    if (title.Length > 60) title = title[..60];
                    chapters.Add(new Chapter { Title = title, Url = abs });
                }
            }

            if (string.IsNullOrWhiteSpace(rule.NextTocUrl)) break;
            string next;
            if (JsonRule.IsJson(rule.NextTocUrl))
            {
                using var json2 = JsonDocument.Parse(res.Text);
                next = JsonRule.ExtractString(json2.RootElement, rule.NextTocUrl, js).Trim();
            }
            else
            {
                var doc2 = HtmlParser.Parse(res.Text);
                next = SelectorEngine.Extract(doc2, rule.NextTocUrl, js).Trim();
            }
            if (string.IsNullOrWhiteSpace(next)) break;
            var nextAbs = UrlUtil.Resolve(res.FinalUrl, SourceRequest.StripOptions(next));
            if (string.IsNullOrWhiteSpace(nextAbs) || nextAbs == url) break;
            url = nextAbs;
        }

        return NormalizeChapterOrder(chapters);
    }

    /// <summary>AllInOne 目录正则：以 : 开头，章节名/链接规则用 $1、$2 引用分组；前导 - 表示倒序。</summary>
    private static void ParseAllInOneChapters(string html, string rule, string nameRule, string urlRule,
        string baseUrl, List<Chapter> chapters, HashSet<string> seen)
    {
        bool reverse = rule.StartsWith("-:");
        var pattern = reverse ? rule[2..] : rule[1..];
        if (pattern.Length == 0) return;
        Regex regex;
        try { regex = new Regex(pattern, RegexOptions.Singleline); }
        catch { return; }

        var found = new List<Chapter>();
        foreach (Match m in regex.Matches(html))
        {
            if (m.Groups.Count < 2) continue;
            var title = ExpandGroups(string.IsNullOrWhiteSpace(nameRule) ? "$2" : nameRule, m);
            var href = ExpandGroups(string.IsNullOrWhiteSpace(urlRule) ? "$1" : urlRule, m);
            title = SelectorEngine.HtmlToText(title).Trim();
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(href)) continue;
            var abs = UrlUtil.Resolve(baseUrl, SourceRequest.StripOptions(href.Trim()));
            if (!seen.Add(abs)) continue;
            if (title.Length > 60) title = title[..60];
            found.Add(new Chapter { Title = title, Url = abs });
        }
        if (reverse) found.Reverse();
        chapters.AddRange(found);
    }

    private static string ExpandGroups(string template, Match m) =>
        Regex.Replace(template, @"\$(\d+)", g =>
        {
            var idx = int.Parse(g.Groups[1].Value);
            return idx < m.Groups.Count ? m.Groups[idx].Value : "";
        });

    /// <summary>去掉目录页顶部的“最新章节”重复块，并在整表倒序时翻转。</summary>
    internal static List<Chapter> NormalizeChapterOrder(List<Chapter> chapters)
    {
        if (chapters.Count < 3) return chapters;

        // 同名章节保留最后一次出现：顶部“最新章节”块通常与正文目录重复
        var lastIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < chapters.Count; i++)
            lastIndex[chapters[i].Title.Trim()] = i;
        if (lastIndex.Count < chapters.Count)
        {
            var kept = new List<Chapter>(lastIndex.Count);
            for (int i = 0; i < chapters.Count; i++)
                if (lastIndex[chapters[i].Title.Trim()] == i) kept.Add(chapters[i]);
            chapters = kept;
        }

        static bool IsFirst(string t) => t.StartsWith("第一章") || t.StartsWith("第1章") || t.StartsWith("第１章");
        static bool IsAnnouncement(string t)
        {
            var s = t.Trim();
            return !Regex.IsMatch(s, @"第\s*[0-9零〇一二三四五六七八九十百千万两]+\s*[章节回卷]") &&
                   (s.Contains("新书") || s.Contains("上架") || s.Contains("公告") ||
                    s.Contains("感言") || s.Contains("求票") || s.Contains("推荐") ||
                    s.Contains("最新") || s.Contains("必看"));
        }

        // 有些站把“新书/上架公告”放在目录最前面；把它移到末尾，避免首章抓到公告。
        var announcements = chapters.Where(c => IsAnnouncement(c.Title)).ToList();
        if (announcements.Count > 0 && announcements.Count < chapters.Count)
        {
            var ids = announcements.Select(a => a.Url).ToHashSet(StringComparer.Ordinal);
            chapters = chapters.Where(c => !ids.Contains(c.Url)).Concat(announcements).ToList();
        }

        // 若首章不是第 1 章、而末尾出现第 1 章，说明整表是倒序
        int firstIdx = chapters.FindIndex(c => IsFirst(c.Title));
        if (firstIdx > 0 && firstIdx <= 30 &&
            chapters.Take(firstIdx).All(c =>
            {
                var t = c.Title.TrimStart();
                return t.StartsWith("第") && t.Contains("章") && ChapterNumber(t) is > 1;
            }))
        {
            var head = chapters.Take(firstIdx).ToList();
            chapters = chapters.Skip(firstIdx).Concat(head).ToList();
        }

        // 章节号判序：很多站的目录是“最新章节在前”，且标题不一定是“第一章”。
        // 只要绝大多数章节都能解析出编号，直接按编号稳定排序，最可靠。
        var numbered = chapters.Select((c, i) => (Chapter: c, Index: i, Number: ChapterNumber(c.Title)))
            .Where(x => x.Number.HasValue).ToList();
        if (numbered.Count >= 5 && numbered.Count >= chapters.Count * 0.7)
        {
            var ordered = numbered.OrderBy(x => x.Number!.Value).ThenBy(x => x.Index)
                .Select(x => x.Chapter).ToList();
            var unnumbered = chapters.Where(c => !ChapterNumber(c.Title).HasValue).ToList();
            chapters = ordered.Concat(unnumbered).ToList();
            if (announcements.Count > 0)
            {
                var ids = announcements.Select(a => a.Url).ToHashSet(StringComparer.Ordinal);
                chapters = chapters.Where(c => !ids.Contains(c.Url)).Concat(announcements).ToList();
            }
            return chapters;
        }

        var nums = chapters.Take(20).Select(c => ChapterNumber(c.Title)).Where(n => n.HasValue).Select(n => n!.Value).ToList();
        var tailNums = chapters.Skip(Math.Max(0, chapters.Count - 20)).Select(c => ChapterNumber(c.Title))
            .Where(n => n.HasValue).Select(n => n!.Value).ToList();
        if (nums.Count >= 5 && tailNums.Count >= 5)
        {
            var headMedian = nums.OrderBy(n => n).ElementAt(nums.Count / 2);
            var tailMedian = tailNums.OrderBy(n => n).ElementAt(tailNums.Count / 2);
            if (headMedian > tailMedian + 10) chapters.Reverse();
        }
        else
        {
            int headCheck = Math.Min(5, chapters.Count);
            int tailStart = Math.Max(0, chapters.Count - 20);
            bool headHasFirst = chapters.Take(headCheck).Any(c => IsFirst(c.Title));
            bool tailHasFirst = chapters.Skip(tailStart).Any(c => IsFirst(c.Title));
            if (!headHasFirst && tailHasFirst) chapters.Reverse();
        }

        // 翻转后再把公告移到末尾，否则倒序站点的公告会被转到最前面。
        if (announcements.Count > 0)
        {
            var ids = announcements.Select(a => a.Url).ToHashSet(StringComparer.Ordinal);
            chapters = chapters.Where(c => !ids.Contains(c.Url)).Concat(announcements).ToList();
        }

        return chapters;
    }

    private static int? ChapterNumber(string title)
    {
        var m = Regex.Match(title, @"第\s*([0-9０-９零〇一二三四五六七八九十百千万两]+)\s*[章节回卷]");
        if (!m.Success) m = Regex.Match(title, @"^\s*([0-9０-９]+)\s*[\.、章节]");
        if (!m.Success) return null;
        return ParseNumber(m.Groups[1].Value);
    }

    private static int ParseNumber(string s)
    {
        s = s.Replace('０', '0').Replace('１', '1').Replace('２', '2').Replace('３', '3').Replace('４', '4')
             .Replace('５', '5').Replace('６', '6').Replace('７', '7').Replace('８', '8').Replace('９', '9');
        if (int.TryParse(s, out var simple)) return simple;

        var digits = new Dictionary<char, int>
        {
            ['零'] = 0, ['〇'] = 0, ['一'] = 1, ['二'] = 2, ['两'] = 2, ['三'] = 3, ['四'] = 4,
            ['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9
        };
        int total = 0, current = 0;
        foreach (var c in s)
        {
            if (digits.TryGetValue(c, out var d)) current = d;
            else if (c == '十') { total += (current == 0 ? 1 : current) * 10; current = 0; }
            else if (c == '百') { total += (current == 0 ? 1 : current) * 100; current = 0; }
            else if (c == '千') { total += (current == 0 ? 1 : current) * 1000; current = 0; }
            else if (c == '万') { total = (total + current) * 10000; current = 0; }
        }
        return total + current;
    }

    // ================= 正文 =================
    public async Task<string> GetChapterTextAsync(BookSource source, string chapterUrl, CancellationToken ct,
        int maxPages = 6)
    {
        var rule = source.RuleContent;
        var builder = new System.Text.StringBuilder();
        var url = SourceRequest.StripOptions(chapterUrl);

        for (int page = 0; page < Math.Clamp(maxPages, 1, 30) && !string.IsNullOrWhiteSpace(url); page++)
        {
            var req = SourceRequest.Build(url, source.Url, source.Charset, source.Header, "", 1, source);
            var res = await Retry(() => req.Method == "POST"
                ? HttpService.PostAsync(req.Url, req.Body ?? "", req.Charset, req.HeadersJson, ct, source.Url)
                : HttpService.GetAsync(req.Url, req.Charset, req.HeadersJson, ct, source.Url), ct);

            var js = new JsContext
            {
                BaseUrl = res.FinalUrl,
                Html = res.Text,
                Source = source
            };

            string content;
            if (JsonRule.IsJson(rule.Content) && LooksLikeJson(res.Text))
            {
                using var json = JsonDocument.Parse(res.Text);
                content = JsonRule.ExtractString(json.RootElement, rule.Content, js);
            }
            else
            {
                var doc = HtmlParser.Parse(res.Text);
                content = SelectorEngine.Extract(doc, rule.Content, js);

                if (string.IsNullOrWhiteSpace(content) || content.Length < 30)
                {
                    foreach (var fallback in new[]
                             {
                                 "#content", "#chaptercontent", "#chapterContent", ".chaptercontent",
                                 ".article-content", ".article-body", ".entry-content", ".novel-content",
                                 ".content", ".read-content", ".read_content", ".chapter-content",
                                 "#htmlContent", ".showtxt", "article", "#booktext",
                                 "#article", ".article", "#nr1", "#nr", "#TXT", ".txt", ".text",
                                 ".content_read", "#content_read", ".yd_text2", "#booktxt", ".txtnav",
                                 ".contentbox", "#bookcontent"
                             })
                    {
                        var node = CssSelector.Select(doc, fallback).FirstOrDefault();
                        if (node == null) continue;
                        var candidate = node.InnerHtml;
                        if (candidate.Length > content.Length) content = candidate;
                        if (content.Length >= 60) break;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(content))
            {
                var text = content.Contains('<') ? SelectorEngine.HtmlToText(content) : content;
                builder.AppendLine(text);
            }

            if (string.IsNullOrWhiteSpace(rule.NextContentUrl)) break;
            string next;
            if (JsonRule.IsJson(rule.NextContentUrl))
            {
                using var json2 = JsonDocument.Parse(res.Text);
                next = JsonRule.ExtractString(json2.RootElement, rule.NextContentUrl, js).Trim();
            }
            else
            {
                var doc2 = HtmlParser.Parse(res.Text);
                next = SelectorEngine.Extract(doc2, rule.NextContentUrl, js).Trim();
            }
            if (string.IsNullOrWhiteSpace(next)) break;
            var nextAbs = UrlUtil.Resolve(res.FinalUrl, SourceRequest.StripOptions(next));
            if (string.IsNullOrWhiteSpace(nextAbs) || nextAbs == url) break;
            url = nextAbs;
        }

        var result = builder.ToString();
        if (!string.IsNullOrWhiteSpace(rule.ReplaceRegex))
            result = ApplyReplaceRegex(result, rule.ReplaceRegex);

        return TextCleaner.Clean(result);
    }

    private static string ApplyReplaceRegex(string text, string rule)
    {
        // Legado 的 replaceRegex 既支持 pattern##replacement，也支持 ##pattern（只删除）。
        if (rule.StartsWith("##", StringComparison.Ordinal))
        {
            var pattern = rule[2..];
            if (pattern.Length > 0)
            {
                try { return Regex.Replace(text, pattern, ""); } catch { }
            }
            return text;
        }

        var parts = rule.Split("##");
        if (parts.Length >= 2 && parts[0].Length > 0)
        {
            try { return Regex.Replace(text, parts[0], parts[1]); } catch { }
        }
        return text;
    }

    // ================= 检测 =================
    /// <summary>
    /// 书源检测结果。检测必须按“搜索 → 详情 → 目录 → 正文”逐段执行，
    /// 不能只看搜索条数，否则会把“搜索能返回、下载却为空”的源误判为可用。
    /// </summary>
    public sealed class SourceCheckResult
    {
        public bool SearchOk { get; set; }
        public bool DetailOk { get; set; }
        public bool TocOk { get; set; }
        public bool ContentOk { get; set; }
        public bool TimedOut { get; set; }
        public int Count { get; set; }
        public int ChapterCount { get; set; }
        public int ContentLength { get; set; }
        public string Stage { get; set; } = "搜索";
        public string Message { get; set; } = "";

        public bool Ok => SearchOk && DetailOk && TocOk && ContentOk;

        /// <summary>列表里显示的短状态。除完整可用外，一律带“需人工”，不写“不可用”。</summary>
        public string ShortStatus => Ok
            ? $"下载可用({Count})"
            : TimedOut ? "超时(需人工)"
            : !SearchOk ? "搜索未通过(需人工)"
            : !DetailOk ? "详情未通过(需人工)"
            : !TocOk ? "目录未通过(需人工)"
            : "正文未通过(需人工)";
    }

    public async Task<SourceCheckResult> TestAsync(BookSource source, CancellationToken ct)
    {
        var result = new SourceCheckResult();
        if (string.IsNullOrWhiteSpace(source.SearchUrl))
        {
            result.Stage = "搜索";
            result.Message = "没有搜索地址";
            return result;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            // 1) 搜索：和实际搜索使用同一个接口，但检测允许用备用关键词排除“书名不收录”。
            var list = new List<SourceBook>();
            string? searchError = null;
            foreach (var keyword in new[] { "斗破苍穹", "小说", "剑来" })
            {
                if (cts.IsCancellationRequested) break;
                try
                {
                    list = await SearchAsync(source, keyword, cts.Token);
                    if (list.Count > 0) break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { searchError = ex.Message; }
            }

            result.Count = list.Count;
            result.SearchOk = list.Count > 0;
            if (!result.SearchOk)
            {
                result.Stage = "搜索";
                result.Message = searchError != null
                    ? "搜索请求失败：" + Trim(searchError)
                    : "搜索无结果（可能关键词、验证码、域名或接口变化）";
                return result;
            }

            var book = list.OrderByDescending(b => b.MatchScore).First();

            // 2) 详情：必须真的打开书籍页；不能拿搜索摘要直接当详情。
            try
            {
                book = await FillInfoAsync(source, book, cts.Token, throwOnError: true);
                result.DetailOk = true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result.Stage = "详情";
                result.Message = "详情请求失败：" + Trim(ex.Message);
                return result;
            }

            // 3) 目录：优先用详情解析出的 TocUrl；目录为空就是下载链路失败。
            List<Chapter> chapters;
            try
            {
                chapters = await GetChaptersAsync(source, book.BookUrl, book.TocUrl, cts.Token, maxPages: 3);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result.Stage = "目录";
                result.Message = "目录请求失败：" + Trim(ex.Message);
                return result;
            }

            result.ChapterCount = chapters.Count;
            result.TocOk = chapters.Count > 0;
            if (!result.TocOk)
            {
                result.Stage = "目录";
                result.Message = "目录为空（可能需要登录、目录规则不匹配或站点改版）";
                return result;
            }

            // 4) 正文：取前 2 章中第一段有效正文，避免首章恰好是公告/VIP 导致误判。
            result.Stage = "正文";
            string? contentError = null;
            foreach (var chapter in chapters.Take(2))
            {
                if (cts.IsCancellationRequested) break;
                try
                {
                    var text = await GetChapterTextAsync(source, chapter.Url, cts.Token, maxPages: 2);
                    var len = text.Trim().Length;
                    if (len > result.ContentLength) result.ContentLength = len;
                    if (len >= 100)
                    {
                        result.ContentOk = true;
                        break;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { contentError = ex.Message; }
            }

            if (!result.ContentOk)
            {
                result.Message = contentError != null
                    ? "正文请求失败：" + Trim(contentError)
                    : $"正文为空或过短（{result.ContentLength} 字）";
                return result;
            }

            result.Stage = "完成";
            result.Message = $"搜索 {result.Count} 本 / 目录 {result.ChapterCount} 章 / 首章正文 {result.ContentLength} 字";
            return result;
        }
        catch (OperationCanceledException)
        {
            result.TimedOut = true;
            result.Stage = result.Stage == "完成" ? "完成" : result.Stage;
            result.Message = "超时（30 秒内未完成当前检测阶段）";
            return result;
        }
        catch (Exception ex)
        {
            result.Message = "检测异常：" + Trim(ex.Message);
            return result;
        }
    }

    /// <summary>搜索链路上是否含 JS/变量（用于提示，不再直接判死）。</summary>
    public static bool SearchHasJs(BookSource source) => HasJsIn(
        source.SearchUrl, source.RuleSearch.BookList, source.RuleSearch.Name, source.RuleSearch.BookUrl,
        source.RuleSearch.Author, source.RuleSearch.CoverUrl);

    /// <summary>目录/正文链路上是否含 JS</summary>
    public static bool ContentHasJs(BookSource source) => HasJsIn(
        source.RuleToc.ChapterList, source.RuleToc.ChapterName, source.RuleToc.ChapterUrl,
        source.RuleContent.Content, source.RuleContent.NextContentUrl);

    public static bool HasJs(BookSource source) => SearchHasJs(source) || ContentHasJs(source);

    private static bool HasJsIn(params string?[] rules)
    {
        foreach (var rule in rules)
        {
            if (string.IsNullOrEmpty(rule)) continue;
            if (rule.Contains("@js:") || rule.Contains("<js", StringComparison.OrdinalIgnoreCase) ||
                rule.Contains("{{source.", StringComparison.OrdinalIgnoreCase) ||
                rule.Contains("{{cookie.", StringComparison.OrdinalIgnoreCase) ||
                rule.Contains("{{book.", StringComparison.OrdinalIgnoreCase) ||
                rule.Contains("{{chapter.", StringComparison.OrdinalIgnoreCase) ||
                rule.Contains("java.", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string Trim(string s) => s.Length > 40 ? s[..40] + "…" : s;

    private static async Task<T> Retry<T>(Func<Task<T>> action, CancellationToken ct)
    {
        int retries = Math.Clamp(App.Settings.Retries, 0, 5);
        Exception? last = null;
        for (int i = 0; i <= retries; i++)
        {
            try { return await action(); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                last = ex;
                if (i < retries) await Task.Delay(500 * (i + 1), ct);
            }
        }
        throw last ?? new Exception("请求失败");
    }
}

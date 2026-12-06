using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NovelReader.Models;
using NovelReader.Services.Html;
using NovelReader.Services.Source;

namespace NovelReader.Services;

public sealed class WebBookInfo
{
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string Intro { get; set; } = "";
    public string TocUrl { get; set; } = "";
    public List<Chapter> Chapters { get; set; } = new();
}

/// <summary>
/// 不依赖书源的通用网页小说解析：识别详情页、发现目录、按章提取正文。
/// 只处理服务端直出的 HTML；JS 渲染、登录、验证码站点仍会失败。
/// </summary>
public static class GenericWebReader
{
    private const int MaxTocPages = 15;
    private const int MaxContentPages = 4;

    private static readonly Regex ChapterTitleRegex = new(
        @"^\s*(?:第\s*[0-9０-９零〇一二三四五六七八九十百千万两]+\s*[章回节卷集篇]|楔子|序章|序言|引子|番外|尾声|后记|终章)",
        RegexOptions.Compiled);

    private static readonly Regex NumericChapterRegex = new(
        @"^\s*\d{1,4}\s*[、.．:：]\s*\S+",
        RegexOptions.Compiled);

    private static readonly Regex ContentHintRegex = new(
        @"(^|[-_ ])(content|chapter|read|article|text|book|novel|正文|阅读|内容)([-_ ]|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NoiseHintRegex = new(
        @"(^|[-_ ])(nav|menu|sidebar|footer|header|comment|recommend|related|breadcrumb|pagination|toolbar|copyright|advert|ads|banner|popup|modal|share|reward|vote)([-_ ]|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NavLineRegex = new(
        @"^(上一章|下一章|上一页|下一页|返回目录|目录|章节目录|加入书签|投推荐票|推荐本书|返回书页|手机阅读|最新章节|全文阅读|下载APP|请收藏本站|笔趣阁|字体大小|背景颜色|护眼模式)",
        RegexOptions.Compiled);

    private static readonly HashSet<string> NoiseTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "iframe", "form", "button", "input", "select", "textarea",
        "svg", "canvas", "nav", "header", "footer", "aside", "template"
    };

    public static async Task<WebBookInfo> ParseDetailAsync(string url, CancellationToken ct)
    {
        var first = await FetchAsync(url, null, ct);
        var doc = HtmlParser.Parse(first.Text);

        var metaTitle = MetaContent(doc, "og:novel:book_name", "book_name", "og:title");
        var h1Title = doc.FindAll("h1").Select(n => n.InnerText.Trim())
            .FirstOrDefault(t => t.Length is >= 2 and <= 60) ?? "";
        var titleTag = doc.FindAll("title").Select(n => n.InnerText.Trim()).FirstOrDefault() ?? "";
        var title = CleanBookTitle(FirstNonEmpty(metaTitle, h1Title, titleTag));

        var author = MetaContent(doc, "og:novel:author", "author");
        if (string.IsNullOrWhiteSpace(author))
        {
            var m = Regex.Match(first.Text, @"""authorName""\s*:\s*""([^""]{1,24})""");
            if (m.Success) author = m.Groups[1].Value;
        }
        if (string.IsNullOrWhiteSpace(author))
        {
            var bodyStart = doc.InnerText;
            if (bodyStart.Length > 12000) bodyStart = bodyStart[..12000];
            var m = Regex.Match(bodyStart, @"作\s*者\s*[：:]\s*([^\s\r\n|/<>]{1,24})");
            if (m.Success) author = m.Groups[1].Value;
        }
        author = CleanAuthor(author);

        var intro = MetaContent(doc, "og:description", "description");
        intro = TextCleaner.Clean(intro);
        if (intro.Length > 500) intro = intro[..500];

        var detailLinks = ExtractChapterLinks(doc, first.FinalUrl);
        var bestUrl = first.FinalUrl;
        var bestLinks = detailLinks;
        var bestDoc = doc;

        // 详情页常常只放“最新章节”，真正的目录在“查看全部章节/目录”后面。
        foreach (var candidate in FindTocCandidates(doc, first.FinalUrl).Take(3))
        {
            try
            {
                var res = await FetchAsync(candidate, first.FinalUrl, ct);
                var tocDoc = HtmlParser.Parse(res.Text);
                var links = ExtractChapterLinks(tocDoc, res.FinalUrl);
                if (links.Count > bestLinks.Count + 2)
                {
                    bestLinks = links;
                    bestUrl = res.FinalUrl;
                    bestDoc = tocDoc;
                }
            }
            catch
            {
                // 单个候选目录打不开就继续用详情页上的链接
            }
        }

        if (bestLinks.Count < 3)
        {
            if (ChapterTitleRegex.IsMatch(title) || Regex.IsMatch(title, @"第\s*\d+\s*章"))
                throw new InvalidOperationException("这个链接看起来是章节页，请粘贴书籍详情页或目录页链接。");
            throw new InvalidOperationException("没有在页面里找到章节链接。这个站点可能需要登录、验证码，或目录由 JS 动态加载。");
        }

        // 目录分页：只跟“下一页”，不跟“下一章”。
        var chapters = new List<Chapter>(bestLinks);
        var seen = new HashSet<string>(bestLinks.Select(c => c.Url), StringComparer.OrdinalIgnoreCase);
        var pageUrl = bestUrl;
        var pageDoc = bestDoc;
        for (int page = 0; page < MaxTocPages; page++)
        {
            var next = FindNextPageLink(pageDoc, pageUrl);
            if (string.IsNullOrWhiteSpace(next) || !seen.Add(next)) break;
            HttpResult res;
            try { res = await FetchAsync(next, pageUrl, ct); }
            catch { break; }

            var nextDoc = HtmlParser.Parse(res.Text);
            var links = ExtractChapterLinks(nextDoc, res.FinalUrl);
            if (links.Count == 0) break;
            foreach (var link in links)
                if (seen.Add(link.Url)) chapters.Add(link);

            pageUrl = res.FinalUrl;
            pageDoc = nextDoc;
        }

        chapters = SourceClient.NormalizeChapterOrder(chapters);
        chapters = NormalizeWebOrder(chapters);
        if (chapters.Count < 3)
            throw new InvalidOperationException("目录里的章节太少，无法作为一本书加入书架。");

        return new WebBookInfo
        {
            Title = string.IsNullOrWhiteSpace(title) ? FallbackTitle(url) : title,
            Author = author,
            Intro = intro,
            TocUrl = bestUrl,
            Chapters = chapters
        };
    }

    /// <summary>抓一章正文；referer 传书籍详情页，部分站点靠它放行。</summary>
    public static async Task<string> GetChapterTextAsync(string chapterUrl, string? referer, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var url = chapterUrl;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int page = 0; page < MaxContentPages; page++)
        {
            if (string.IsNullOrWhiteSpace(url) || !seen.Add(url)) break;
            var res = await FetchAsync(url, referer ?? chapterUrl, ct);
            var text = ExtractContent(res.Text);
            if (string.IsNullOrWhiteSpace(text) || text.Length < 10)
                throw new InvalidOperationException("没有提取到正文。可能是该页需要登录/JS，或正文容器不在常规位置。");

            if (sb.Length > 0) sb.Append('\n');
            sb.Append(text);

            // 章节内分页：只有出现“本章未完”才继续翻页，避免把下一章拼进来。
            if (!res.Text.Contains("本章未完") && !res.Text.Contains("本章尚未结束")) break;
            var doc = HtmlParser.Parse(res.Text);
            var next = FindNextPageLink(doc, res.FinalUrl);
            if (string.IsNullOrWhiteSpace(next) || next == url) break;
            url = next;
        }

        return TextCleaner.Clean(sb.ToString());
    }

    // ================= 页面抓取 =================

    private static async Task<HttpResult> FetchAsync(string url, string? referer, CancellationToken ct)
    {
        string? headers = null;
        if (!string.IsNullOrWhiteSpace(referer))
        {
            headers = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["Referer"] = referer
            });
        }
        return await HttpService.GetAsync(url, null, headers, ct);
    }

    // ================= 详情字段 =================

    private static string MetaContent(HtmlNode doc, params string[] names)
    {
        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        foreach (var meta in doc.FindAll("meta"))
        {
            var key = FirstNonEmpty(meta.GetAttr("property"), meta.GetAttr("name"), meta.GetAttr("itemprop")).Trim();
            if (key.Length == 0 || !wanted.Contains(key)) continue;
            var content = meta.GetAttr("content").Trim();
            if (content.Length > 0) return content;
        }
        return "";
    }

    private static string CleanBookTitle(string? raw)
    {
        var text = (raw ?? "").Replace("\u3000", " ").Trim();
        if (text.Length == 0) return "";
        text = Regex.Replace(text, @"\s*[_|｜]\s*.*$", "").Trim();
        text = Regex.Replace(text, @"\s+[-–—]\s+.*$", "").Trim();
        text = Regex.Replace(text, @"\s*[-–—]\s*[^-–—]{1,12}(网|阅读|小说|书城|中文网|文学)$", "").Trim();
        text = Regex.Replace(text, @"(最新章节列表|最新章节|全文阅读|无弹窗|免费阅读|txt下载|笔趣阁).*$", "",
            RegexOptions.IgnoreCase).Trim();
        return text.Length is >= 1 and <= 80 ? text : text[..Math.Min(80, text.Length)].Trim();
    }

    private static string CleanAuthor(string? author)
    {
        if (string.IsNullOrWhiteSpace(author)) return "";
        var a = author.Replace("作者：", "").Replace("作者:", "").Trim();
        a = Regex.Replace(a, @"\s*(状态|分类|类别|字数|更新)[：:].*$", "").Trim();
        int cut = a.IndexOfAny(new[] { ' ', '\t', '|', '/', '<', '>' });
        if (cut > 0) a = a[..cut];
        return a.Length > 24 ? a[..24] : a;
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";

    private static string FallbackTitle(string url)
    {
        try { return new Uri(url).Host; } catch { return "网页小说"; }
    }

    // ================= 目录发现 =================

    private static List<Chapter> ExtractChapterLinks(HtmlNode doc, string baseUrl)
    {
        var list = new List<Chapter>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var a in doc.FindAll("a"))
        {
            var href = a.GetAttr("href").Trim();
            if (href.Length == 0 || href.StartsWith("#") ||
                href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) continue;

            var title = CleanChapterTitle(a.InnerText);
            if (title.Length == 0 || title.Length > 60) continue;
            if (IsNavigationText(title)) continue;

            string abs;
            try { abs = UrlUtil.Resolve(baseUrl, href); }
            catch { continue; }
            if (!abs.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(abs.TrimEnd('/'), baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) continue;

            bool looksChapter = ChapterTitleRegex.IsMatch(title) ||
                                NumericChapterRegex.IsMatch(title) ||
                                (title.Length <= 45 && (title.Contains('章') || title.Contains('节')) &&
                                 !title.Contains("目录") && !title.Contains("列表") && !title.Contains("更新"));
            if (!looksChapter && !LooksLikeChapterUrl(abs)) continue;

            if (seen.Add(abs))
                list.Add(new Chapter { Title = title, Url = abs });
        }
        return list;
    }

    private static string CleanChapterTitle(string raw)
    {
        var t = (raw ?? "").Replace("\u3000", " ").Trim();
        t = Regex.Replace(t, @"^(?:最新章节|正文|章节)[：:\s]*", "");
        t = Regex.Replace(t, @"\s+", " ");
        return t.Trim();
    }

    private static bool IsNavigationText(string text)
    {
        var t = text.Replace(" ", "").Replace("»", "").Replace(">", "").Trim();
        return t is "目录" or "章节目录" or "章节列表" or "全部章节" or "查看目录" or "查看全部章节"
            or "更多章节" or "上一章" or "下一章" or "上一页" or "下一页" or "首页" or "书架"
            or "登录" or "注册" or "加入书签" or "投推荐票" or "返回书页" or "手机阅读";
    }

    private static bool LooksLikeChapterUrl(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath;
            return Regex.IsMatch(path, @"/(?:read|book|chapter|txt|xs|novel)/\d+/\d+\.html?$", RegexOptions.IgnoreCase)
                || Regex.IsMatch(path, @"_\d+\.html?$", RegexOptions.IgnoreCase)
                || Regex.IsMatch(path, @"/\d+_\d+\.html?$", RegexOptions.IgnoreCase)
                || Regex.IsMatch(path, @"/chapter[-_]?\d+", RegexOptions.IgnoreCase);
        }
        catch { return false; }
    }

    private static List<string> FindTocCandidates(HtmlNode doc, string baseUrl)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in doc.FindAll("a"))
        {
            var text = a.InnerText.Replace(" ", "").Replace("\u3000", "").Trim();
            if (text.Length == 0 || text.Length > 12) continue;
            bool hit = text is "目录" or "章节目录" or "章节列表" or "全部章节" or "查看目录"
                or "查看全部章节" or "更多章节" or "进入目录" or "小说目录" or "目录列表";
            if (!hit && !(text.Contains("目录") && text.Length <= 8)) continue;

            var href = a.GetAttr("href").Trim();
            if (href.Length == 0 || href.StartsWith("#") ||
                href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) continue;
            string abs;
            try { abs = UrlUtil.Resolve(baseUrl, href); }
            catch { continue; }
            if (!abs.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(abs.TrimEnd('/'), baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) continue;
            if (seen.Add(abs)) result.Add(abs);
        }
        return result;
    }

    private static string? FindNextPageLink(HtmlNode doc, string baseUrl)
    {        string? fallback = null;
        foreach (var a in doc.FindAll("a"))
        {
            var text = a.InnerText.Replace(" ", "").Replace("\u3000", "").Trim();
            if (text.Contains("下一章") || text.Contains("最新章节")) continue;
            bool isNext = text is "下一页" or "下页" or "下一頁" or "下一页»" or "下一页>"
                || a.GetAttr("rel").Equals("next", StringComparison.OrdinalIgnoreCase);
            if (!isNext) continue;

            var href = a.GetAttr("href").Trim();
            if (href.Length == 0 || href.StartsWith("#") ||
                href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) continue;
            string abs;
            try { abs = UrlUtil.Resolve(baseUrl, href); }
            catch { continue; }
            if (!abs.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(abs.TrimEnd('/'), baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) continue;

            var cls = (a.GetAttr("class") + " " + a.GetAttr("id")).ToLowerInvariant();
            if (cls.Contains("next")) return abs;
            fallback ??= abs;
        }
        return fallback;
    }

    /// <summary>
    /// 通用站点常见两种目录：顶部“最新章节”倒序块 + 正文目录正序；
    /// 或整表倒序。这里把“第一章”转到开头，最新章节块按序号补到末尾。
    /// </summary>
    private static List<Chapter> NormalizeWebOrder(List<Chapter> chapters)
    {
        if (chapters.Count < 3) return chapters;

        int first = chapters.FindIndex(IsFirstChapter);
        if (first < 0)
            return chapters;

        // 整表倒序但前面混了别的内容时，先翻转再找。
        if (first > chapters.Count / 2)
        {
            chapters.Reverse();
            first = chapters.FindIndex(IsFirstChapter);
            if (first < 0) return chapters;
        }

        if (first == 0) return chapters;

        var prequel = new List<Chapter>();
        var latest = new List<Chapter>();
        var junk = new List<Chapter>();
        foreach (var c in chapters.Take(first))
        {
            if (Regex.IsMatch(c.Title, @"^(序章|楔子|引子|序言|前言|番外)"))
                prequel.Add(c);
            else if (ExtractChapterNumber(c.Title) > 0 || ChapterTitleRegex.IsMatch(c.Title))
                latest.Add(c);
            else
                junk.Add(c);
        }

        // 顶部最新章节块通常从大到小，补到末尾前翻成正序。
        var nums = latest.Select(c => ExtractChapterNumber(c.Title)).Where(n => n > 0).ToList();
        if (nums.Count >= 2 && nums[0] > nums[^1])
            latest.Reverse();

        var rest = chapters.Skip(first).ToList();
        var existingUrls = new HashSet<string>(rest.Select(c => c.Url), StringComparer.OrdinalIgnoreCase);
        var existingTitles = new HashSet<string>(rest.Select(c => c.Title.Trim()), StringComparer.Ordinal);
        latest = latest.Where(c => !existingUrls.Contains(c.Url) && !existingTitles.Contains(c.Title.Trim())).ToList();

        return prequel.Concat(rest).Concat(latest).ToList();
    }

    private static bool IsFirstChapter(Chapter c)
        => Regex.IsMatch(c.Title.Trim(), @"^第\s*0*[1一]\s*[章回节]");

    private static int ExtractChapterNumber(string title)
    {
        var m = Regex.Match(title, @"第\s*([0-9０-９零〇一二三四五六七八九十百千万两]+)\s*[章回节卷集篇]");
        if (!m.Success) return 0;
        var s = m.Groups[1].Value;
        if (s.All(ch => char.IsDigit(ch) || ch is '０' or '１' or '２' or '３' or '４' or '５' or '６' or '７' or '８' or '９'))
        {
            var normalized = new string(s.Select(ch => ch is >= '０' and <= '９' ? (char)(ch - '０' + '0') : ch).ToArray());
            return int.TryParse(normalized, out var n) ? n : 0;
        }

        var digits = new Dictionary<char, int>
        {
            ['零'] = 0, ['〇'] = 0, ['一'] = 1, ['二'] = 2, ['两'] = 2, ['三'] = 3,
            ['四'] = 4, ['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9
        };
        int total = 0, section = 0, number = 0;
        foreach (var ch in s)
        {
            if (digits.TryGetValue(ch, out var d))
            {
                number = d;
                continue;
            }
            int unit = ch switch { '十' => 10, '百' => 100, '千' => 1000, '万' => 10000, _ => 0 };
            if (unit == 0) continue;
            if (unit == 10000)
            {
                section = (section + number) * 10000;
                total += section;
                section = 0;
                number = 0;
            }
            else
            {
                if (number == 0) number = 1;
                section += number * unit;
                number = 0;
            }
        }
        return total + section + number;
    }

    // ================= 正文提取 =================

    private static string ExtractContent(string html)
    {
        var doc = HtmlParser.Parse(html);
        RemoveNoise(doc);

        HtmlNode? best = null;
        double bestScore = 0;
        var candidates = new List<HtmlNode>();
        foreach (var tag in new[] { "article", "main", "div", "section", "td" })
            candidates.AddRange(doc.FindAll(tag));

        foreach (var node in candidates)
        {
            var raw = node.InnerText;
            if (raw.Length < 120) continue;
            // 整页包装层通常几十万字符，真正的正文容器不会这么大
            if (raw.Length > 80000) continue;

            int linkLength = 0;
            foreach (var a in node.FindAll("a"))
                linkLength += Math.Min(a.InnerText.Length, raw.Length);
            double density = linkLength / (double)raw.Length;
            if (density > 0.45) continue;

            int blocks = 0;
            foreach (var p in node.FindAll("p")) blocks++;
            foreach (var br in node.FindAll("br")) blocks++;

            var hint = (node.Id + " " + node.GetAttr("class")).ToLowerInvariant();
            double score = raw.Length + blocks * 90 - density * raw.Length * 2.5;
            if (ContentHintRegex.IsMatch(hint)) score += 900;
            if (NoiseHintRegex.IsMatch(hint)) score -= 2500;

            if (score > bestScore)
            {
                bestScore = score;
                best = node;
            }
        }

        string text;
        if (best != null)
        {
            // 正文容器里的“上一章/下一章”链接文字不要
            foreach (var a in best.FindAll("a").ToList())
            {
                a.Parent?.Children.Remove(a);
                a.Parent = null;
            }
            text = best.InnerText;
        }
        else
        {
            var body = doc.FindAll("body").FirstOrDefault() ?? doc;
            text = body.InnerText;
        }

        text = CleanContent(text);
        if (text.Length > 80000 ||
            text.Contains("正文加载中") || text.Contains("正在加载控件") ||
            text.Contains("登录账号即代表") || text.Contains("余额不足，请先充值"))
            throw new InvalidOperationException("这个站点的正文由 JS/登录控件动态加载，服务端 HTML 里没有可读正文。");

        return text;
    }

    private static void RemoveNoise(HtmlNode root)
    {
        var remove = new List<HtmlNode>();
        foreach (var node in root.Descendants())
        {
            if (node.IsText) continue;
            if (NoiseTags.Contains(node.Name))
            {
                remove.Add(node);
                continue;
            }
            var hint = (node.Id + " " + node.GetAttr("class")).ToLowerInvariant();
            if (hint.Length > 1 && NoiseHintRegex.IsMatch(hint))
                remove.Add(node);
        }

        foreach (var node in remove)
        {
            if (node.Parent == null) continue;
            node.Parent.Children.Remove(node);
            node.Parent = null;
        }
    }

    private static string CleanContent(string raw)
    {
        var text = TextCleaner.Clean(raw);
        if (text.Length == 0) return "";
        var lines = text.Split('\n');
        var kept = new List<string>(lines.Length);
        bool removedHeading = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                if (kept.Count > 0 && kept[^1].Length != 0) kept.Add("");
                continue;
            }

            if (!removedHeading && kept.Count < 2 &&
                (ChapterTitleRegex.IsMatch(line) || Regex.IsMatch(line, @"^第\s*\d+\s*章")))
            {
                removedHeading = true;
                continue;
            }

            if (line.Length <= 26 && NavLineRegex.IsMatch(line)) continue;
            if (line.Contains("本章未完") || line.Contains("请记住本站") ||
                line.Contains("最新网址") || line.Contains("手机阅读")) continue;
            if (Regex.IsMatch(line, @"^[\-—=*※\s]{3,}$")) continue;

            kept.Add(line);
        }

        var result = string.Join("\n", kept);
        result = Regex.Replace(result, @"\n{3,}", "\n\n");
        return result.Trim();
    }
}

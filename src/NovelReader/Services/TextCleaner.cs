using System.Text.RegularExpressions;

namespace NovelReader.Services;

public static class TextCleaner
{
    private static readonly Regex[] AdPatterns =
    {
        new(@"请记住(本书|本站|域名)[^\r\n]{0,50}", RegexOptions.Compiled),
        new(@"最新网址[：:][^\r\n]{0,60}", RegexOptions.Compiled),
        new(@"(本书|最新章节)[^\r\n]{0,10}(首发|地址|域名)[：:]?[^\r\n]{0,60}", RegexOptions.Compiled),
        new(@"手机(版)?阅读(网址|地址)?[：:][^\r\n]{0,60}", RegexOptions.Compiled),
        new(@"(天才|一秒)记住[^\r\n]{0,30}", RegexOptions.Compiled),
        new(@"一秒记住[^\r\n]{0,40}", RegexOptions.Compiled),
        new(@"（?本章未完[，,]?\s*请?(点击|翻)?下一页[^）\r\n]*）?", RegexOptions.Compiled),
        new(@"^[（(]?(求|投)?(推荐票|月票|收藏|订阅|打赏)[^）)\r\n]{0,20}[）)]?\s*$", RegexOptions.Compiled),
        new(@"^加入书签[^\r\n]{0,20}$", RegexOptions.Compiled),
        new(@"^百度搜索[^\r\n]{0,40}$", RegexOptions.Compiled),
        new(@"^www\.[\w\-\.]+\.(com|net|org|cc|info|la|tw|cn)[^\r\n]*$", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new(@"^(https?://|www\.)[^\s]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new(@"^\s*(https?://)?[\w\-]+\.(com|net|org|cc|info|la|tw|cn)/?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new(@"^[（(]?(未完待续|本章完)[)）]?[。！!]?$", RegexOptions.Compiled),
        new(@"^【?笔趣阁】?[^\r\n]{0,20}$", RegexOptions.Compiled),
        new(@"^\s*[※\*\-—_=]{3,}\s*$", RegexOptions.Compiled),
        new(@"^\s*(上一章|下一章|返回目录|章节目录)\s*(←|→|<<|>>)?\s*$", RegexOptions.Compiled)
    };

    public static string Clean(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = TextUtil.NormalizeNewlines(text)
            .Replace("\uFEFF", "")
            .Replace("\u200b", "")
            .Replace("\u00a0", " ");

        var lines = text.Split('\n');
        var kept = new List<string>(lines.Length);
        string? prev = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                if (kept.Count > 0 && kept[^1].Length != 0) kept.Add("");
                continue;
            }

            bool isAd = AdPatterns.Any(p => p.IsMatch(line));
            if (isAd) continue;

            // 站点在段尾附加的推广语
            line = Regex.Replace(line, @"[（(【\[]?(?:请记住|最新网址|手机阅读|一秒记住|天才一秒)[^）)】\]]*[）)】\]]?", "").Trim();
            if (line.Length == 0) continue;
            if (line == prev) continue;

            kept.Add(line);
            prev = line;
        }

        var result = string.Join("\n", kept);
        result = Regex.Replace(result, @"[ \t\u3000]{2,}", " ");
        result = Regex.Replace(result, @"\n{3,}", "\n\n");
        return result.Trim();
    }
}

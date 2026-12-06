using System.Text;
using System.Text.RegularExpressions;

namespace NovelReader.Services;

public static class Encodings
{
    static Encodings()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // 注意：必须在上面的注册之后初始化，否则 GB18030/Big5 会退化
        Gb18030 = Get("GB18030");
        Big5 = Get("Big5");
    }

    public static Encoding Utf8NoBom { get; } = new UTF8Encoding(false);
    public static Encoding Gb18030 { get; }
    public static Encoding Big5 { get; }

    public static Encoding Get(string name)
    {
        try
        {
            return name.Equals("UTF-8", StringComparison.OrdinalIgnoreCase) ? Utf8NoBom
                : Encoding.GetEncoding(name);
        }
        catch { return Utf8NoBom; }
    }

    public static Encoding? DetectByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim().ToLowerInvariant();
        return n switch
        {
            "utf8" or "utf-8" => Utf8NoBom,
            "gbk" or "gb2312" or "gb18030" or "gb-18030" => Gb18030,
            "big5" or "big-5" or "utf-16" or "unicode" => Get(n),
            _ => null
        };
    }

    /// <summary>检测文件编码：BOM → UTF-8 → GB18030 → Big5。</summary>
    public static (Encoding Encoding, string Name) Detect(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(true), "UTF-8 BOM");
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (Encoding.Unicode, "UTF-16LE");
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (Encoding.BigEndianUnicode, "UTF-16BE");
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0)
            return (Encoding.UTF32, "UTF-32");

        var sample = bytes.Length > 200_000 ? bytes.AsSpan(0, 200_000).ToArray() : bytes;

        if (LooksLikeUtf16(sample)) return (Encoding.Unicode, "UTF-16LE(无BOM)");

        if (IsValidUtf8(sample)) return (Utf8NoBom, "UTF-8");

        if (IsValidWith(sample, Gb18030, out var gbRatio) && gbRatio > 0.5) return (Gb18030, "GB18030/GBK");
        if (IsValidWith(sample, Big5, out var b5Ratio) && b5Ratio > 0.35) return (Big5, "Big5");

        return (Gb18030, "GB18030(兜底)");
    }

    private static bool LooksLikeUtf16(byte[] b)
    {
        int zeros = 0, n = Math.Min(b.Length, 4000);
        for (int i = 1; i < n; i += 2) if (b[i] == 0) zeros++;
        return n > 100 && zeros > n / 2 * 0.6;
    }

    private static bool IsValidUtf8(byte[] bytes)
    {
        // 采样可能截断在多字节字符中间，最多回退 3 个字节再判断
        for (int cut = 0; cut < 3 && cut < bytes.Length; cut++)
        {
            try
            {
                new UTF8Encoding(false, true).GetString(bytes, 0, bytes.Length - cut);
                return true;
            }
            catch { }
        }
        return false;
    }

    private static bool IsValidWith(byte[] bytes, Encoding enc, out double cjkRatio)
    {
        cjkRatio = 0;
        try
        {
            var strict = Encoding.GetEncoding(enc.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            string s = "";
            for (int cut = 0; cut < 3 && cut < bytes.Length; cut++)
            {
                try
                {
                    s = strict.GetString(bytes, 0, bytes.Length - cut);
                    break;
                }
                catch { }
            }
            if (s.Length == 0) return false;
            int cjk = 0, letters = 0;
            foreach (var c in s)
            {
                if (c >= 0x4E00 && c <= 0x9FFF) cjk++;
                else if (char.IsLetterOrDigit(c)) letters++;
            }
            cjkRatio = (double)cjk / Math.Max(1, cjk + letters);
            return true;
        }
        catch { return false; }
    }

    /// <summary>检测网页编码：优先响应头/HTML meta，其次内容探测。</summary>
    public static (Encoding Encoding, string Name) DetectHtml(byte[] bytes, string? charsetHint = null)
    {
        var hinted = DetectByName(charsetHint);
        if (hinted != null) return (hinted, charsetHint!);

        var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        var m = Regex.Match(head, @"charset\s*=\s*[""']?([\w\-]+)", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            var e = DetectByName(m.Groups[1].Value);
            if (e != null) return (e, m.Groups[1].Value);
        }
        return Detect(bytes);
    }
}

public static class TextUtil
{
    private static readonly Regex ChapterTitleRegex = new(
        @"^(?:正文\s*)?(?:第\s*[0-9零一二三四五六七八九十百千万两〇]{1,10}\s*[章回节卷集部篇幕]|" +
        @"(?:序章|序言|楔子|引子|尾声|终章|大结局|结局|后记|番外|外传|前言|完本感言|作者的话)|" +
        @"(?:Chapter|CHAPTER|Part|PART)\s*\d+|" +
        @"卷\s*[0-9一二三四五六七八九十百]+)(?:[\s：:、.．\-—_（(].*)?$",
        RegexOptions.Compiled);

    private static readonly Regex VolumeOnlyRegex = new(@"^第?\s*[0-9一二三四五六七八九十百]+\s*卷(\s.*)?$", RegexOptions.Compiled);

    public static bool IsChapterTitle(string line)
    {
        var t = line.Trim();
        if (t.Length is 0 or > 42) return false;
        return ChapterTitleRegex.IsMatch(t) || VolumeOnlyRegex.IsMatch(t);
    }

    public static string NormalizeNewlines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>按章节标题切分全文，返回 (标题, 正文) 列表。</summary>
    public static List<(string Title, string Text)> SplitChapters(string raw)
    {
        raw = NormalizeNewlines(raw).Replace("\uFEFF", "");
        var lines = raw.Split('\n');
        var result = new List<(string, List<string>)>();
        List<string>? current = null;
        string? currentTitle = null;
        var preface = new List<string>();

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            var trimmed = line.Trim();
            if (trimmed.Length > 0 && IsChapterTitle(trimmed))
            {
                if (current != null)
                    result.Add((currentTitle!, current));
                else if (preface.Count > 0)
                {
                    var joined = string.Join("\n", preface).Trim();
                    if (joined.Length > 60) result.Add(("前言", new List<string>(preface)));
                }
                currentTitle = trimmed;
                current = new List<string>();
            }
            else
            {
                if (current == null) preface.Add(line);
                else current.Add(line);
            }
        }

        if (current != null) result.Add((currentTitle!, current));

        if (result.Count == 0)
            return new List<(string, string)> { ("全文", raw.Trim()) };

        if (result.Count == 1 && result[0].Item2.Count < 3)
            return new List<(string, string)> { ("全文", raw.Trim()) };

        return result.Select(x => (x.Item1, CleanChapterText(string.Join("\n", x.Item2)))).ToList();
    }

    public static string CleanChapterText(string text)
    {
        text = NormalizeNewlines(text);
        text = Regex.Replace(text, @"[\t\u00A0\u3000]+", " ");
        text = Regex.Replace(text, @" *\n *", "\n");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }

    /// <summary>把网页正文按段落整理</summary>
    public static string NormalizeParagraphs(string text)
    {
        text = NormalizeNewlines(text);
        var lines = text.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
        return string.Join("\n", lines);
    }
}

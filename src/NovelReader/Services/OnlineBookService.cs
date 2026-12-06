using NovelReader.Models;
using NovelReader.Services.Source;

namespace NovelReader.Services;

public record OnlineBookResult(Book Book, bool IsNew);

/// <summary>把一本在线书的详情页链接变成书架条目：抓详情、抓目录，正文按章懒加载。</summary>
public static class OnlineBookService
{
    public static async Task<OnlineBookResult> AddAsync(BookSource source, string url, CancellationToken ct)
    {
        url = Normalize(url);
        var existing = Library.Current.Books.FirstOrDefault(b =>
            (b.Format == "online" || b.Format == "web") && SameUrl(b.BookUrl, url));
        if (existing != null) return new OnlineBookResult(existing, false);

        var probe = new SourceBook { BookUrl = url, SourceId = source.Id, SourceName = source.DisplayName };
        var info = await SourceClient.Shared.FillInfoAsync(source, probe, ct);

        var tocUrl = string.IsNullOrWhiteSpace(info.TocUrl) ? url : info.TocUrl;
        var chapters = await SourceClient.Shared.GetChaptersAsync(source, url, tocUrl, ct);
        if (chapters.Count == 0)
            throw new InvalidOperationException("没有解析到目录。请确认链接是书籍详情页，且所选书源的目录规则可用。");

        var title = string.IsNullOrWhiteSpace(info.Title) ? FallbackTitle(url) : info.Title.Trim();
        var book = new Book
        {
            Title = title,
            Author = CleanAuthor(info.Author),
            Intro = info.Intro ?? "",
            Format = "online",
            SourceName = source.DisplayName,
            SourceId = source.Id,
            BookUrl = url,
            Status = "",
            CreatedAt = DateTime.Now,
            LastReadAt = DateTime.Now,
            ChapterCount = chapters.Count
        };

        Library.Current.Add(book);
        Library.Current.SaveChapters(book, chapters);
        return new OnlineBookResult(book, true);
    }

    /// <summary>不依赖书源：直接按网页结构识别书名、目录和正文。</summary>
    public static async Task<OnlineBookResult> AddGenericAsync(string url, CancellationToken ct)
    {
        url = Normalize(url);
        var existing = Library.Current.Books.FirstOrDefault(b =>
            (b.Format == "web" || b.Format == "online") && SameUrl(b.BookUrl, url));
        if (existing != null) return new OnlineBookResult(existing, false);

        var info = await GenericWebReader.ParseDetailAsync(url, ct);
        if (info.Chapters.Count == 0)
            throw new InvalidOperationException("没有识别到目录。请确认链接是书籍详情页，而不是搜索页或章节页。");

        var book = new Book
        {
            Title = string.IsNullOrWhiteSpace(info.Title) ? FallbackTitle(url) : info.Title.Trim(),
            Author = CleanAuthor(info.Author),
            Intro = info.Intro ?? "",
            Format = "web",
            SourceName = "网页解析",
            SourceId = "",
            BookUrl = url,
            Status = "",
            CreatedAt = DateTime.Now,
            LastReadAt = DateTime.Now,
            ChapterCount = info.Chapters.Count
        };

        Library.Current.Add(book);
        Library.Current.SaveChapters(book, info.Chapters);
        return new OnlineBookResult(book, true);
    }

    public static string Normalize(string url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0) throw new ArgumentException("请输入书籍链接");
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            throw new ArgumentException("链接格式不正确");
        return uri.ToString();
    }

    private static bool SameUrl(string a, string b) =>
        string.Equals((a ?? "").TrimEnd('/'), (b ?? "").TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static string CleanAuthor(string? author)
    {
        if (string.IsNullOrWhiteSpace(author)) return "";
        return author.Replace("作者：", "").Replace("作者:", "").Trim();
    }

    private static string FallbackTitle(string url)
    {
        try { return new Uri(url).Host; } catch { return "在线书籍"; }
    }
}

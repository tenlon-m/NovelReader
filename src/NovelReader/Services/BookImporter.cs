using System.Text;
using System.Text.RegularExpressions;
using NovelReader.Models;
using NovelReader.Services.Html;

namespace NovelReader.Services;

public class ImportProgress
{
    public string Message { get; set; } = "";
    public int Percent { get; set; }
}

public static class BookImporter
{
    public static readonly string[] SupportedExtensions = { ".txt", ".epub", ".html", ".htm", ".md", ".markdown" };

    public static async Task<Book> ImportAsync(string path, IProgress<ImportProgress>? progress = null, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        progress?.Report(new ImportProgress { Message = "正在读取 " + Path.GetFileName(path), Percent = 5 });

        var (title, author) = GuessTitleAuthor(path);
        var book = new Book
        {
            Title = title,
            Author = author,
            OriginPath = path,
            Format = ext.TrimStart('.'),
            SourceName = "本地导入",
            CreatedAt = DateTime.Now,
            LastReadAt = DateTime.Now
        };

        List<(string Title, string Text)> chapters;
        switch (ext)
        {
            case ".epub":
            {
                var epub = await Task.Run(() => EpubContent.Load(path), ct);
                if (!string.IsNullOrWhiteSpace(epub.Title)) book.Title = epub.Title;
                if (!string.IsNullOrWhiteSpace(epub.Author)) book.Author = epub.Author;
                book.Intro = epub.Intro;
                if (epub.Cover != null) Library.Current.SaveCover(book, epub.Cover);
                chapters = epub.Chapters;
                break;
            }
            case ".html":
            case ".htm":
            {
                var bytes = await File.ReadAllBytesAsync(path, ct);
                var (enc, _) = Encodings.Detect(bytes);
                var html = enc.GetString(bytes);
                var doc = HtmlParser.Parse(html);
                foreach (var bad in doc.Descendants().Where(n => n.Name is "script" or "style" or "head"))
                    bad.Children.Clear();
                var text = TextUtil.CleanChapterText(doc.InnerText);
                chapters = TextUtil.SplitChapters(text);
                break;
            }
            case ".md":
            case ".markdown":
            {
                var bytes = await File.ReadAllBytesAsync(path, ct);
                var (enc, _) = Encodings.Detect(bytes);
                var text = enc.GetString(bytes);
                chapters = SplitMarkdown(text);
                break;
            }
            default:
            {
                progress?.Report(new ImportProgress { Message = "正在识别文本编码…", Percent = 15 });
                var bytes = await File.ReadAllBytesAsync(path, ct);
                var (enc, encName) = Encodings.Detect(bytes);
                var raw = enc.GetString(bytes);
                progress?.Report(new ImportProgress { Message = $"编码 {encName}，正在分章…", Percent = 30 });
                chapters = TextUtil.SplitChapters(raw);
                break;
            }
        }

        if (chapters.Count == 0)
            throw new InvalidDataException("没有从文件中解析到内容");

        int index = 0;
        var data = new BookData();
        var dir = AppPaths.ChaptersDir(book.Id);
        Directory.CreateDirectory(dir);

        foreach (var (chapterTitle, text) in chapters)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text)) continue;

            var cleaned = TextCleaner.Clean(text);
            if (string.IsNullOrWhiteSpace(cleaned)) continue;

            var file = $"{index + 1:00000}.txt";
            await File.WriteAllTextAsync(Path.Combine(dir, file), cleaned, Encodings.Utf8NoBom, ct);
            data.Chapters.Add(new Chapter
            {
                Title = string.IsNullOrWhiteSpace(chapterTitle) ? $"第{index + 1}节" : chapterTitle.Trim(),
                File = file,
                Length = cleaned.Length
            });
            index++;

            if (index % 20 == 0)
                progress?.Report(new ImportProgress
                {
                    Message = $"正在整理章节 {index}/{chapters.Count}",
                    Percent = 30 + (int)(60.0 * index / Math.Max(1, chapters.Count))
                });
        }

        Json.Save(AppPaths.BookMetaFile(book.Id), data);
        book.ChapterCount = data.Chapters.Count;
        book.WordCount = data.Chapters.Sum(c => c.Length);
        book.LastChapterIndex = 0;
        progress?.Report(new ImportProgress { Message = "导入完成", Percent = 100 });
        return book;
    }

    private static List<(string, string)> SplitMarkdown(string text)
    {
        var result = new List<(string, string)>();
        var lines = TextUtil.NormalizeNewlines(text).Split('\n');
        string? title = null;
        var buffer = new StringBuilder();

        void Flush()
        {
            var body = buffer.ToString().Trim();
            if (body.Length > 0)
                result.Add((title ?? "正文", body));
            buffer.Clear();
        }

        foreach (var line in lines)
        {
            var m = Regex.Match(line, @"^(#{1,3})\s+(.+)$");
            if (m.Success)
            {
                Flush();
                title = m.Groups[2].Value.Trim();
                continue;
            }
            buffer.AppendLine(line);
        }
        Flush();
        return result.Count > 0 ? result : TextUtil.SplitChapters(text);
    }

    public static (string Title, string Author) GuessTitleAuthor(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).Trim();
        var author = "";

        var m = Regex.Match(name, @"《([^》]+)》\s*(?:作者[:：]?)?\s*(.+)");
        if (m.Success)
        {
            author = m.Groups[2].Value.Trim();
            name = m.Groups[1].Value.Trim();
        }
        else
        {
            m = Regex.Match(name, @"^(.+?)\s*[-—_]\s*(.+)$");
            if (m.Success && m.Groups[2].Value.Length <= 12)
            {
                name = m.Groups[1].Value.Trim();
                author = m.Groups[2].Value.Trim();
            }
            else
            {
                m = Regex.Match(name, @"^(.+?)\s*[（(]([^）)]{2,12})[）)]$");
                if (m.Success)
                {
                    name = m.Groups[1].Value.Trim();
                    author = m.Groups[2].Value.Trim();
                }
            }
        }

        name = name.Replace("完结", "").Replace("全本", "").Replace("txt", "", StringComparison.OrdinalIgnoreCase).Trim();
        return (string.IsNullOrWhiteSpace(name) ? "未命名书籍" : name, author);
    }
}

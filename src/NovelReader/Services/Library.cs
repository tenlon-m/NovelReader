using System.Collections.ObjectModel;
using System.Text;
using NovelReader.Models;

namespace NovelReader.Services;

public class BookData
{
    public List<Chapter> Chapters { get; set; } = new();
    public List<Bookmark> Bookmarks { get; set; } = new();
}

public class LibraryData
{
    public int Version { get; set; } = 1;
    public List<Book> Books { get; set; } = new();
}

public class Library
{
    public static Library Current { get; } = new();

    public ObservableCollection<Book> Books { get; } = new();
    private readonly object _saveLock = new();

    public void Load()
    {
        var data = Json.Load<LibraryData>(AppPaths.LibraryFile);
        Books.Clear();
        if (data?.Books != null)
        {
            foreach (var b in data.Books.OrderByDescending(x => x.LastReadAt))
            {
                var dataFile = AppPaths.BookMetaFile(b.Id);
                if (!File.Exists(dataFile) && b.Format is not "online" and not "web") continue;
                Books.Add(b);
            }
        }
    }

    public void Save()
    {
        lock (_saveLock)
        {
            try
            {
                Json.Save(AppPaths.LibraryFile, new LibraryData { Books = Books.ToList() });
            }
            catch { }
        }
    }

    public void Add(Book book)
    {
        var existing = Books.FirstOrDefault(b => b.Title == book.Title && b.Author == book.Author && Math.Abs(b.WordCount - book.WordCount) < 1000 && book.WordCount > 0);
        if (existing != null)
        {
            // 同书重复导入：保留已有记录，删除新文件
            AppPaths.DeleteBookFiles(book.Id);
            return;
        }
        Books.Insert(0, book);
        Save();
    }

    public void Remove(Book book)
    {
        Books.Remove(book);
        Save();
        AppPaths.DeleteBookFiles(book.Id);
        try { if (!string.IsNullOrEmpty(book.CoverFile) && File.Exists(book.CoverFile)) File.Delete(book.CoverFile); } catch { }
    }

    public BookData LoadBookData(Book book)
    {
        var data = Json.Load<BookData>(AppPaths.BookMetaFile(book.Id)) ?? new BookData();
        for (int i = 0; i < data.Chapters.Count; i++) data.Chapters[i].Index = i;
        return data;
    }

    public void SaveBookData(Book book, BookData data)
    {
        Json.Save(AppPaths.BookMetaFile(book.Id), data);
    }

    public void SaveChapters(Book book, List<Chapter> chapters)
    {
        var data = LoadBookData(book);
        data.Chapters = chapters;
        SaveBookData(book, data);
        book.ChapterCount = chapters.Count;
    }

    public string ChapterPath(Book book, Chapter chapter)
        => Path.Combine(AppPaths.ChaptersDir(book.Id), chapter.File);

    public string ReadChapterText(Book book, int index)
    {
        var data = LoadBookData(book);
        if (index < 0 || index >= data.Chapters.Count) return "";
        var chapter = data.Chapters[index];
        try
        {
            var path = ChapterPath(book, chapter);
            if (!File.Exists(path)) return "（本章内容缺失）";
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return "（读取失败：" + ex.Message + "）";
        }
    }

    public void WriteChapterText(Book book, int index, string title, string url, string text)
    {
        Directory.CreateDirectory(AppPaths.ChaptersDir(book.Id));
        var file = $"{index + 1:00000}.txt";
        var path = Path.Combine(AppPaths.ChaptersDir(book.Id), file);
        File.WriteAllText(path, text, Encodings.Utf8NoBom);
        var data = LoadBookData(book);
        while (data.Chapters.Count <= index)
            data.Chapters.Add(new Chapter { Title = "第" + (data.Chapters.Count + 1) + "章", File = $"{data.Chapters.Count + 1:00000}.txt" });
        var ch = data.Chapters[index];
        ch.Title = string.IsNullOrWhiteSpace(title) ? ch.Title : title;
        ch.Url = url;
        ch.File = file;
        ch.Length = text.Length;
        SaveBookData(book, data);
        book.ChapterCount = data.Chapters.Count;
    }

    public void UpdateProgress(Book book, int chapterIndex, double progress)
    {
        book.LastChapterIndex = Math.Max(0, chapterIndex);
        book.LastProgress = Math.Clamp(progress, 0, 1);
        book.LastReadAt = DateTime.Now;
        Save();
    }

    public void SaveCover(Book book, byte[] bytes, string ext = ".jpg")
    {
        try
        {
            Directory.CreateDirectory(AppPaths.CoversDir);
            var file = Path.Combine(AppPaths.CoversDir, book.Id + ext);
            File.WriteAllBytes(file, bytes);
            book.CoverFile = file;
            book.RefreshView();
        }
        catch { }
    }

    public IEnumerable<string> Groups =>
        new[] { "全部" }.Concat(Books.Select(b => string.IsNullOrWhiteSpace(b.Group) ? "未分组" : b.Group).Distinct().OrderBy(x => x));

    public int TotalChapters => Books.Sum(b => b.ChapterCount);

    public long TotalWords => Books.Sum(b => b.WordCount);
}

using System.Collections.Concurrent;
using System.Text;
using NovelReader.Models;
using NovelReader.Services.Source;

namespace NovelReader.Services;

public class DownloadProgress
{
    public int Total { get; set; }
    public int Done { get; set; }
    public int Failed { get; set; }
    public string Message { get; set; } = "";
    public string CurrentChapter { get; set; } = "";
}

public class ChapterDownloader
{
    public async Task RunAsync(Book book, BookSource source, List<Chapter> chapters,
        IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var dir = AppPaths.ChaptersDir(book.Id);
        Directory.CreateDirectory(dir);

        var data = new BookData();
        for (int i = 0; i < chapters.Count; i++)
        {
            data.Chapters.Add(new Chapter
            {
                Title = chapters[i].Title,
                Url = chapters[i].Url,
                File = $"{i + 1:00000}.txt"
            });
        }

        // 先写入目录，保证中途取消也能读到已下载章节
        Library.Current.SaveBookData(book, data);

        int done = 0, failed = 0;
        var errors = new ConcurrentBag<string>();
        var semaphore = new SemaphoreSlim(Math.Clamp(App.Settings.Concurrency, 1, 12));

        var tasks = Enumerable.Range(0, chapters.Count).Select(async i =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var chapter = data.Chapters[i];
                var path = Path.Combine(dir, chapter.File);
                if (File.Exists(path) && new FileInfo(path).Length > 200)
                {
                    Interlocked.Increment(ref done);
                    Report(progress, chapters.Count, done, failed, chapters[i].Title);
                    return;
                }

                var text = "";
                for (int attempt = 0; attempt < 2 && text.Length < 20; attempt++)
                {
                    text = await SourceClient.Shared.GetChapterTextAsync(source, chapter.Url, ct);
                    if (text.Length < 20) await Task.Delay(400, ct);
                }

                if (text.Length < 10)
                {
                    Interlocked.Increment(ref failed);
                    errors.Add(chapters[i].Title);
                }
                else
                {
                    await File.WriteAllTextAsync(path, text, Encodings.Utf8NoBom, ct);
                    chapter.Length = text.Length;
                    Interlocked.Increment(ref done);
                }
                Report(progress, chapters.Count, done, failed, chapters[i].Title);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                errors.Add(chapters[i].Title + ": " + ex.Message);
            }
            finally { semaphore.Release(); }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) { }

        Library.Current.SaveBookData(book, data);
        book.ChapterCount = data.Chapters.Count;

        if (errors.Count > 0)
        {
            try
            {
                File.AppendAllText(Path.Combine(AppPaths.LogsDir, "download.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm}] {book.Title} 失败 {errors.Count} 章：\r\n" +
                    string.Join("\r\n", errors.Take(50)) + "\r\n\r\n", Encoding.UTF8);
            }
            catch { }
        }

        progress?.Report(new DownloadProgress
        {
            Total = chapters.Count,
            Done = done,
            Failed = failed,
            Message = ct.IsCancellationRequested ? "已取消下载" : "下载完成",
            CurrentChapter = ""
        });
    }

    private static void Report(IProgress<DownloadProgress>? progress, int total, int done, int failed, string title)
    {
        progress?.Report(new DownloadProgress
        {
            Total = total,
            Done = done,
            Failed = failed,
            Message = $"已下载 {done}/{total}" + (failed > 0 ? $"（失败 {failed}）" : ""),
            CurrentChapter = title
        });
    }
}

using System.Collections.ObjectModel;
using System.Text.Json;
using NovelReader.Models;

namespace NovelReader.Services.Source;

public class BookSourceStore
{
    public static BookSourceStore Current { get; } = new();
    public ObservableCollection<BookSource> Sources { get; } = new();

    public void Load()
    {
        var file = Json.Load<BookSourceFile>(AppPaths.SourcesFile);
        Sources.Clear();
        if (file?.Sources != null)
            foreach (var s in file.Sources) Sources.Add(s);
    }

    public void Save()
    {
        try { Json.Save(AppPaths.SourcesFile, new BookSourceFile { Sources = Sources.ToList() }); }
        catch { }
    }

    private static string LastDeletedFile => Path.Combine(AppPaths.DataRoot, "sources-last-deleted.json");

    public bool HasLastDeleted => File.Exists(LastDeletedFile);

    /// <summary>批量清理前先写入可恢复备份，再从当前列表移除；不会永久丢失。</summary>
    public int RemoveWithBackup(IEnumerable<BookSource> items)
    {
        var remove = items
            .GroupBy(s => string.IsNullOrWhiteSpace(s.Url) ? s.Name : s.Url + "|" + s.Name)
            .Select(g => g.First())
            .Where(s => Sources.Contains(s))
            .ToList();
        if (remove.Count == 0) return 0;

        try
        {
            Json.Save(LastDeletedFile, new BookSourceFile
            {
                SavedAt = DateTime.Now,
                Sources = remove
            });
        }
        catch
        {
            // 备份失败时宁可不清空，避免不可恢复的误删。
            return 0;
        }

        foreach (var s in remove) Sources.Remove(s);
        Save();
        return remove.Count;
    }

    /// <summary>恢复上一次批量清理的书源；重复项跳过。</summary>
    public int RestoreLastDeleted()
    {
        var file = Json.Load<BookSourceFile>(LastDeletedFile);
        if (file?.Sources == null || file.Sources.Count == 0) return 0;

        int added = 0;
        foreach (var s in file.Sources)
        {
            var key = string.IsNullOrWhiteSpace(s.Url) ? s.Name : s.Url + "|" + s.Name;
            if (Sources.Any(x => (string.IsNullOrWhiteSpace(x.Url) ? x.Name : x.Url + "|" + x.Name) == key))
                continue;
            Sources.Add(s);
            added++;
        }
        if (added > 0) Save();
        return added;
    }

    public int ImportJson(string path)
    {
        var json = File.ReadAllText(path);
        var list = ParseJson(json);
        int added = 0;
        foreach (var s in list)
        {
            var key = string.IsNullOrWhiteSpace(s.Url) ? s.Name : s.Url + "|" + s.Name;
            if (Sources.Any(x => (string.IsNullOrWhiteSpace(x.Url) ? x.Name : x.Url + "|" + x.Name) == key)) continue;
            Sources.Add(s);
            added++;
        }
        if (added > 0) Save();
        return added;
    }

    public static List<BookSource> ParseJson(string json)
    {
        var result = new List<BookSource>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
                foreach (var el in root.EnumerateArray()) AddSource(el, result);
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("sources", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    foreach (var el in arr.EnumerateArray()) AddSource(el, result);
                else if (root.TryGetProperty("Sources", out var arr2) && arr2.ValueKind == JsonValueKind.Array)
                    foreach (var el in arr2.EnumerateArray()) AddSource(el, result);
                else AddSource(root, result);
            }
        }
        catch (Exception ex)
        {
            throw new InvalidDataException("书源文件格式错误：" + ex.Message);
        }
        return result;
    }

    private static void AddSource(JsonElement el, List<BookSource> list)
    {
        if (el.ValueKind != JsonValueKind.Object) return;
        var s = new BookSource
        {
            Id = Str(el, "id", "bookSourceId") ?? Guid.NewGuid().ToString("N")[..8],
            Name = Str(el, "name", "bookSourceName") ?? "",
            Url = Str(el, "url", "bookSourceUrl") ?? "",
            Group = Str(el, "group", "bookSourceGroup") ?? "未分组",
            Comment = Str(el, "comment", "bookSourceComment") ?? "",
            SearchUrl = Str(el, "searchUrl", "search_url") ?? "",
            Charset = Str(el, "charset", "bookSourceCharset") ?? "",
            Header = Str(el, "header") ?? "",
            LoginUrl = Str(el, "loginUrl", "login_url") ?? "",
            BookUrlPattern = Str(el, "bookUrlPattern", "book_url_pattern") ?? "",
            UserAgent = Str(el, "userAgent", "user_agent") ?? "",
            Cookie = Str(el, "cookie") ?? "",
            JsLib = Str(el, "jsLib", "js_lib") ?? "",
            ExploreUrl = Str(el, "exploreUrl", "explore_url") ?? ""
        };

        if (el.TryGetProperty("enabled", out var en) && en.ValueKind is JsonValueKind.True or JsonValueKind.False)
            s.Enabled = en.GetBoolean();
        if (el.TryGetProperty("enabledExplore", out var ee) && ee.ValueKind is JsonValueKind.True or JsonValueKind.False)
            s.EnabledExplore = ee.GetBoolean();
        if (el.TryGetProperty("bookSourceType", out var bt) && bt.ValueKind == JsonValueKind.Number)
            s.BookSourceType = bt.GetInt32();
        if (el.TryGetProperty("searchType", out var st) && st.ValueKind == JsonValueKind.Number)
            s.SearchType = st.GetInt32();
        if (el.TryGetProperty("weight", out var w) && w.ValueKind == JsonValueKind.Number)
            s.Weight = w.GetInt32();

        s.RuleSearch = ReadSearch(Obj(el, "ruleSearch", "rule_search"));
        s.RuleBookInfo = ReadBookInfo(Obj(el, "ruleBookInfo", "rule_book_info"));
        s.RuleToc = ReadToc(Obj(el, "ruleToc", "rule_toc"));
        s.RuleContent = ReadContent(Obj(el, "ruleContent", "rule_content"));

        if (string.IsNullOrWhiteSpace(s.Url) && string.IsNullOrWhiteSpace(s.SearchUrl)) return;
        if (string.IsNullOrWhiteSpace(s.Name)) s.Name = s.Url;
        list.Add(s);
    }

    private static JsonElement? Obj(JsonElement el, string a, string b)
    {
        if (el.TryGetProperty(a, out var v) && v.ValueKind == JsonValueKind.Object) return v;
        if (el.TryGetProperty(b, out var v2) && v2.ValueKind == JsonValueKind.Object) return v2;
        return null;
    }

    private static string? Str(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        }
        return null;
    }

    private static string Get(JsonElement? el, string name)
    {
        if (el == null) return "";
        if (el.Value.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
            if (v.ValueKind == JsonValueKind.Number) return v.ToString();
        }
        return "";
    }

    private static RuleSearch ReadSearch(JsonElement? e) => new()
    {
        BookList = Get(e, "bookList"),
        Name = Get(e, "name"),
        Author = Get(e, "author"),
        Intro = Get(e, "intro"),
        Kind = Get(e, "kind"),
        LastChapter = Get(e, "lastChapter"),
        UpdateTime = Get(e, "updateTime"),
        BookUrl = Get(e, "bookUrl"),
        CoverUrl = Get(e, "coverUrl"),
        WordCount = Get(e, "wordCount"),
        BookName = Get(e, "bookName")
    };

    private static RuleBookInfo ReadBookInfo(JsonElement? e) => new()
    {
        Init = Get(e, "init"),
        Name = Get(e, "name"),
        Author = Get(e, "author"),
        Intro = Get(e, "intro"),
        Kind = Get(e, "kind"),
        LastChapter = Get(e, "lastChapter"),
        UpdateTime = Get(e, "updateTime"),
        CoverUrl = Get(e, "coverUrl"),
        TocUrl = Get(e, "tocUrl"),
        WordCount = Get(e, "wordCount")
    };

    private static RuleToc ReadToc(JsonElement? e) => new()
    {
        ChapterList = Get(e, "chapterList"),
        ChapterName = Get(e, "chapterName"),
        ChapterUrl = Get(e, "chapterUrl"),
        FormatJs = Get(e, "formatJs"),
        IsVolume = Get(e, "isVolume"),
        IsVip = Get(e, "isVip"),
        UpdateTime = Get(e, "updateTime"),
        NextTocUrl = Get(e, "nextTocUrl")
    };

    private static RuleContent ReadContent(JsonElement? e) => new()
    {
        Content = Get(e, "content"),
        Title = Get(e, "title"),
        NextContentUrl = Get(e, "nextContentUrl"),
        WebJs = Get(e, "webJs"),
        SourceRegex = Get(e, "sourceRegex"),
        ReplaceRegex = Get(e, "replaceRegex"),
        ImageStyle = Get(e, "imageStyle")
    };
}

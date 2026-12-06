using System.Text.Json.Serialization;

namespace NovelReader.Models;

public class RuleSearch
{
    public string BookList { get; set; } = "";
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public string Intro { get; set; } = "";
    public string Kind { get; set; } = "";
    public string LastChapter { get; set; } = "";
    public string UpdateTime { get; set; } = "";
    public string BookUrl { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public string WordCount { get; set; } = "";
    public string BookName { get; set; } = "";
}

public class RuleBookInfo
{
    public string Init { get; set; } = "";
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public string Intro { get; set; } = "";
    public string Kind { get; set; } = "";
    public string LastChapter { get; set; } = "";
    public string UpdateTime { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public string TocUrl { get; set; } = "";
    public string WordCount { get; set; } = "";
}

public class RuleToc
{
    public string ChapterList { get; set; } = "";
    public string ChapterName { get; set; } = "";
    public string ChapterUrl { get; set; } = "";
    public string FormatJs { get; set; } = "";
    public string IsVolume { get; set; } = "";
    public string IsVip { get; set; } = "";
    public string UpdateTime { get; set; } = "";
    public string NextTocUrl { get; set; } = "";
}

public class RuleContent
{
    public string Content { get; set; } = "";
    public string Title { get; set; } = "";
    public string NextContentUrl { get; set; } = "";
    public string WebJs { get; set; } = "";
    public string SourceRegex { get; set; } = "";
    public string ReplaceRegex { get; set; } = "";
    public string ImageStyle { get; set; } = "";
}

public class BookSource
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Group { get; set; } = "未分组";
    public bool Enabled { get; set; } = true;
    public string SearchUrl { get; set; } = "";
    public int SearchType { get; set; }

    /// <summary>Legado bookSourceType：0 文本，1 音频，2 图片/漫画，3 视频。</summary>
    public int BookSourceType { get; set; }
    public string Charset { get; set; } = "";
    public string Header { get; set; } = "";
    public string Comment { get; set; } = "";
    public int Weight { get; set; }
    public string LoginUrl { get; set; } = "";
    public string BookUrlPattern { get; set; } = "";
    public string UserAgent { get; set; } = "";
    public string Cookie { get; set; } = "";
    public string JsLib { get; set; } = "";
    public string ExploreUrl { get; set; } = "";
    public bool EnabledExplore { get; set; }
    public DateTime? LastCheck { get; set; }
    public string LastCheckResult { get; set; } = "";

    public RuleSearch RuleSearch { get; set; } = new();
    public RuleBookInfo RuleBookInfo { get; set; } = new();
    public RuleToc RuleToc { get; set; } = new();
    public RuleContent RuleContent { get; set; } = new();

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? (Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host : Id)
        : Name;

    [JsonIgnore]
    public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host : Url;

    [JsonIgnore]
    public bool IsTextSource => BookSourceType == 0;

    [JsonIgnore]
    public string StatusText => !Enabled ? "已停用"
        : LastCheckResult is "不可用" or "检测失败" ? "旧检测(需重测)"
        : (string.IsNullOrEmpty(LastCheckResult) ? "未检测" : LastCheckResult);
}

public class BookSourceFile
{
    public int Version { get; set; } = 1;
    public DateTime SavedAt { get; set; } = DateTime.Now;
    public List<BookSource> Sources { get; set; } = new();
}

using System.Text.Json.Serialization;
using System.Windows.Media;

namespace NovelReader.Models;

public class Chapter
{
    public string Title { get; set; } = "";
    public string File { get; set; } = "";
    public string Url { get; set; } = "";
    public long Length { get; set; }

    [JsonIgnore]
    public int Index { get; set; }
}

public class Bookmark
{
    public int ChapterIndex { get; set; }
    public string ChapterTitle { get; set; } = "";
    public double Progress { get; set; }
    public string Excerpt { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public class Book : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string Intro { get; set; } = "";
    public string Group { get; set; } = "未分组";
    public string Format { get; set; } = "txt";           // txt / epub / html / online / web
    public string SourceName { get; set; } = "本地导入";
    public string SourceId { get; set; } = "";
    public string BookUrl { get; set; } = "";
    public string OriginPath { get; set; } = "";
    public string CoverFile { get; set; } = "";
    public string Status { get; set; } = "";
    public long WordCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime LastReadAt { get; set; } = DateTime.Now;
    public double LastProgress { get; set; }
    public bool IsFavorite { get; set; }
    public bool IsFinished { get; set; }

    private int _chapterCount;
    public int ChapterCount { get => _chapterCount; set { if (Set(ref _chapterCount, value)) { OnPropertyChanged(nameof(ProgressText)); OnPropertyChanged(nameof(Percent)); } } }

    private int _lastChapter;

    [JsonPropertyName("LastChapter")]
    public int LastChapterIndex { get => _lastChapter; set { if (Set(ref _lastChapter, value)) { OnPropertyChanged(nameof(ProgressText)); OnPropertyChanged(nameof(Percent)); } } }

    [JsonIgnore]
    public string ProgressText => ChapterCount == 0 ? "未开始" : $"{Math.Min(LastChapterIndex + 1, ChapterCount)}/{ChapterCount} 章";

    [JsonIgnore]
    public double Percent => ChapterCount <= 0 ? 0 : Math.Clamp((LastChapterIndex + 1.0) / ChapterCount * 100, 0, 100);

    [JsonIgnore]
    public string Initial => string.IsNullOrEmpty(Title) ? "书" : Title[..1];

    private ImageSource? _coverImage;
    [JsonIgnore]
    public ImageSource? CoverImage
    {
        get
        {
            if (_coverImage == null && !string.IsNullOrEmpty(CoverFile) && System.IO.File.Exists(CoverFile))
            {
                try
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 300;
                    bmp.UriSource = new Uri(CoverFile);
                    bmp.EndInit();
                    bmp.Freeze();
                    _coverImage = bmp;
                }
                catch { }
            }
            return _coverImage;
        }
    }

    [JsonIgnore]
    public Brush CoverBrush
    {
        get
        {
            var hash = Math.Abs((Title ?? "").GetHashCode());
            var colors = new[]
            {
                ("#5B7CFA", "#8AA0FF"), ("#8E6BF5", "#B79BFF"), ("#2BA88F", "#5FD3B8"),
                ("#E0793C", "#F3A96E"), ("#C4568E", "#E88CB6"), ("#3E7BB6", "#6FA8DC"),
                ("#7A8B3C", "#A8BC63"), ("#A65B4B", "#D08A7B")
            };
            var (a, b) = colors[hash % colors.Length];
            var brush = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString(a),
                (Color)ColorConverter.ConvertFromString(b), 45);
            brush.Freeze();
            return brush;
        }
    }

    public void RefreshView()
    {
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(CoverImage));
    }
}

public class SourceBook
{
    public string SourceId { get; set; } = "";
    public string SourceName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string Intro { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public string BookUrl { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string TocUrl { get; set; } = "";
    public string LastChapter { get; set; } = "";
    public string WordCount { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Status { get; set; } = "";
    public double MatchScore { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string SubText
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Author)) parts.Add(Author);
            if (!string.IsNullOrWhiteSpace(Kind)) parts.Add(Kind);
            if (!string.IsNullOrWhiteSpace(WordCount)) parts.Add(WordCount);
            if (!string.IsNullOrWhiteSpace(Status)) parts.Add(Status);
            return string.Join(" · ", parts);
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Key => SourceId + "|" + BookUrl;

    [System.Text.Json.Serialization.JsonIgnore]
    public string Initial => string.IsNullOrEmpty(Title) ? "书" : Title[..1];

    [System.Text.Json.Serialization.JsonIgnore]
    public Brush CoverBrush
    {
        get
        {
            var hash = Math.Abs((Title ?? "").GetHashCode());
            var colors = new[]
            {
                ("#5B7CFA", "#8AA0FF"), ("#8E6BF5", "#B79BFF"), ("#2BA88F", "#5FD3B8"),
                ("#E0793C", "#F3A96E"), ("#C4568E", "#E88CB6"), ("#3E7BB6", "#6FA8DC")
            };
            var (a, b) = colors[hash % colors.Length];
            var brush = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString(a),
                (Color)ColorConverter.ConvertFromString(b), 45);
            brush.Freeze();
            return brush;
        }
    }
}

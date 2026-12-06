using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NovelReader.Models;
using NovelReader.Services;
using NovelReader.Services.Source;

namespace NovelReader.Views;

public partial class DownloadWindow : Window
{
    public event Action<Book>? BookImported;

    private readonly SourceBook _sb;
    private readonly BookSource _source;
    private readonly ObservableCollection<ChapterPick> _picks = new();
    private List<Chapter> _chapters = new();
    private CancellationTokenSource? _cts;
    private bool _downloading;

    public DownloadWindow(SourceBook sb, BookSource source)
    {
        InitializeComponent();
        _sb = sb;
        _source = source;

        DataContext = sb;
        BookTitle.Text = sb.Title;
        CoverInitial.Text = sb.Initial;
        BookMeta.Text = string.IsNullOrWhiteSpace(sb.SubText)
            ? source.DisplayName
            : $"{sb.SubText} · {source.DisplayName}";

        ChapterList.ItemsSource = _picks;
        Loaded += async (_, _) => await LoadTocAsync();
    }

    private async Task LoadTocAsync()
    {
        try
        {
            TocSummary.Text = "正在识别书籍信息…";
            var info = await SourceClient.Shared.FillInfoAsync(_source, _sb, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(info.Title)) _sb.Title = info.Title;
            if (!string.IsNullOrWhiteSpace(info.Author)) _sb.Author = info.Author;
            if (!string.IsNullOrWhiteSpace(info.Intro)) _sb.Intro = info.Intro;
            _sb.TocUrl = info.TocUrl;
            BookTitle.Text = _sb.Title;
            BookMeta.Text = string.IsNullOrWhiteSpace(_sb.SubText)
                ? _source.DisplayName
                : $"{_sb.SubText} · {_source.DisplayName}";
            TocSummary.Text = "正在获取目录…";
            _chapters = await SourceClient.Shared.GetChaptersAsync(_source, _sb.BookUrl, _sb.TocUrl, CancellationToken.None);
        }
        catch (Exception ex)
        {
            TocSummary.Text = "目录获取失败：" + ex.Message;
            StatusText.Text = "可以关闭窗口后换一个书源重试";
            return;
        }

        if (_chapters.Count == 0)
        {
            TocSummary.Text = "没有解析到章节，可能该书源规则与站点不匹配";
            return;
        }

        _picks.Clear();
        for (int i = 0; i < _chapters.Count; i++)
        {
            _picks.Add(new ChapterPick
            {
                Index = i,
                Chapter = _chapters[i],
                Number = i + 1,
                IsSelected = true
            });
        }

        TocSummary.Text = $"共 {_chapters.Count} 章 · 已全选，可按需取消";
        StatusText.Text = $"已就绪，将下载 {_chapters.Count} 章";
        Progress.Maximum = _chapters.Count;
    }

    // ================= 选择 =================

    private void SetAll(bool value)
    {
        foreach (var p in _picks) p.IsSelected = value;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SetAll(true);

    private void SelectNone_Click(object sender, RoutedEventArgs e) => SetAll(false);

    private void First100_Click(object sender, RoutedEventArgs e)
    {
        for (int i = 0; i < _picks.Count; i++) _picks[i].IsSelected = i < 100;
    }

    private void Last100_Click(object sender, RoutedEventArgs e)
    {
        int start = Math.Max(0, _picks.Count - 100);
        for (int i = 0; i < _picks.Count; i++) _picks[i].IsSelected = i >= start;
    }

    private void SelectRange_Click(object sender, RoutedEventArgs e)
    {
        var text = RangeBox.Text.Trim();
        if (text.Length == 0) return;
        var wanted = new HashSet<int>();
        foreach (var part in text.Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var seg = part.Replace('－', '-').Replace('—', '-');
            var dash = seg.IndexOf('-');
            if (dash > 0 &&
                int.TryParse(seg[..dash], out var a) &&
                int.TryParse(seg[(dash + 1)..], out var b))
            {
                if (a > b) (a, b) = (b, a);
                for (int i = Math.Max(1, a); i <= Math.Min(b, _picks.Count); i++) wanted.Add(i);
            }
            else if (int.TryParse(seg, out var single) && single >= 1 && single <= _picks.Count)
            {
                wanted.Add(single);
            }
        }
        if (wanted.Count == 0) return;
        for (int i = 0; i < _picks.Count; i++) _picks[i].IsSelected = wanted.Contains(i + 1);
        StatusText.Text = $"已按范围选中 {wanted.Count} 章";
    }

    // ================= 下载 =================

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading)
        {
            _cts?.Cancel();
            StatusText.Text = "正在停止…已下载的章节会保留";
            return;
        }

        var selected = _chapters.Where((c, i) => i < _picks.Count && _picks[i].IsSelected).ToList();
        if (selected.Count == 0)
        {
            StatusText.Text = "请至少选择一章";
            return;
        }

        if (SourceClient.ContentHasJs(_source))
        {
            var answer = MessageBox.Show(this,
                "这个书源的目录或正文规则含 JavaScript，当前只兼容常用 JS 写法，下载仍可能得到空章节。\n仍要尝试吗？",
                "墨阅", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        var book = Library.Current.Books.FirstOrDefault(b =>
            b.SourceId == _source.Id &&
            (b.BookUrl == _sb.BookUrl || (b.Title == _sb.Title && b.Author == _sb.Author)));

        bool isNew = book == null;
        if (book == null)
        {
            book = new Book
            {
                Title = string.IsNullOrWhiteSpace(_sb.Title) ? "未命名" : _sb.Title,
                Author = _sb.Author,
                Intro = _sb.Intro,
                Format = "online",
                SourceName = _source.DisplayName,
                SourceId = _source.Id,
                BookUrl = _sb.BookUrl,
                Status = _sb.Status,
                CreatedAt = DateTime.Now,
                LastReadAt = DateTime.Now
            };
        }

        book.ChapterCount = selected.Count;
        if (isNew) Library.Current.Add(book);
        else Library.Current.Save();

        _downloading = true;
        StartButton.Content = "停止";
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        Progress.Maximum = selected.Count;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            if (!string.IsNullOrWhiteSpace(_sb.CoverUrl) && string.IsNullOrEmpty(book.CoverFile))
            {
                try
                {
                    var bytes = await HttpService.GetBytesAsync(UrlUtil.Resolve(_source.Url, _sb.CoverUrl), ct);
                    if (bytes.Length > 500) Library.Current.SaveCover(book, bytes);
                }
                catch { }
            }

            var progress = new Progress<DownloadProgress>(p =>
            {
                Progress.Value = p.Done + p.Failed;
                StatusText.Text = $"已下载 {p.Done}/{p.Total}（失败 {p.Failed}）  {p.CurrentChapter}";
            });

            var downloader = new ChapterDownloader();
            await downloader.RunAsync(book, _source, selected, progress, ct);

            Library.Current.Save();
            StatusText.Text = $"下载完成：{selected.Count} 章";
            BookImported?.Invoke(book);
            _downloading = false;
            Close();
        }
        catch (OperationCanceledException)
        {
            Library.Current.Save();
            StatusText.Text = "已停止，已下载的章节已保存";
            BookImported?.Invoke(book);
        }
        catch (Exception ex)
        {
            StatusText.Text = "下载失败：" + ex.Message;
            MessageBox.Show(this, "下载失败：" + ex.Message, "墨阅", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _downloading = false;
            StartButton.Content = "开始下载";
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    // ================= 窗口 =================

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading)
        {
            _cts?.Cancel();
            StatusText.Text = "正在停止…";
            return;
        }
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_downloading)
        {
            e.Cancel = true;
            _cts?.Cancel();
        }
        base.OnClosing(e);
    }
}

public class ChapterPick : ObservableObject
{
    public int Index { get; set; }
    public int Number { get; set; }
    public Chapter Chapter { get; set; } = new();

    private bool _selected;
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }

    public string Display => $"{Number}. {Chapter.Title}";
}

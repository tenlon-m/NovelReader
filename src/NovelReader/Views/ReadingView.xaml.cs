using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using NovelReader.Models;
using NovelReader.Services;
using NovelReader.Services.Source;
using NovelReader.Services.Tts;

namespace NovelReader.Views;

public partial class ReadingView : UserControl
{
    private sealed class TocItem
    {
        public int Index { get; init; }
        public int Number => Index + 1;
        public string Title { get; init; } = "";
    }

    private sealed class TtsRateOption
    {
        public string Display { get; init; } = "";
        public double Value { get; init; }
        public override string ToString() => Display;
    }

    public event Action? CloseRequested;
    public event Action? LibraryChanged;

    private Book? _book;
    private BookData _data = new();
    private int _index;
    private double _ratio;
    private ScrollViewer? _scroll;
    private readonly DispatcherTimer _saveTimer;
    private bool _loading;
    private bool _suppressToc;
    private bool _dirty;
    private bool _immersive;
    private string _query = "";

    private readonly TtsPlaybackController _tts = new();
    private readonly Dictionary<int, List<Run>> _ttsRuns = new();
    private List<TtsSegment> _ttsSegments = new();
    private TtsSegment? _ttsCurrent;
    private bool _ttsPendingStart;
    private bool _ttsAutoAdvance;
    private bool _ttsUpdatingUi;
    private bool _awaitingOnlineChapter;

    public ReadingView()
    {
        InitializeComponent();

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _saveTimer.Tick += (_, _) => SaveProgress();

        Loaded += (_, _) =>
        {
            HookScroll();
            InitFontBox();
            InitTtsControls();
            SyncSettingsControls();
            ApplyReadingTheme();
            AiChat.JumpRequested += (chapter, offset) =>
            {
                HidePanels();
                LoadChapter(chapter, 0, offset, _query);
            };
            AiChat.CloseRequested += HidePanels;
        };
        Unloaded += (_, _) => { _saveTimer.Stop(); SaveProgress(); _tts.Stop(); };

        _tts.SegmentStarted += OnTtsSegmentStarted;
        _tts.ChapterFinished += OnTtsChapterFinished;
        _tts.StateChanged += SyncTtsButtons;
        _tts.StatusChanged += message =>
        {
            if (TtsStatusText != null) TtsStatusText.Text = message;
        };

        DocView.PreviewMouseWheel += DocView_PreviewMouseWheel;
    }

    // ================= 打开 =================

    public void Open(Book book, int chapterIndex, bool openAi)
    {
        _book = book;
        _data = Library.Current.LoadBookData(book);
        if (_data.Chapters.Count == 0)
        {
            MessageBox.Show("这本书没有可读取的章节。", "墨阅", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (chapterIndex < 0 || chapterIndex >= _data.Chapters.Count) chapterIndex = 0;
        _ratio = Math.Clamp(book.LastProgress, 0, 1);

        _tts.Stop();
        _ttsPendingStart = false;
        _ttsCurrent = null;
        TtsBar.Visibility = Visibility.Collapsed;

        BuildToc();
        RefreshBookmarks();
        LoadChapter(chapterIndex, _ratio);
        UpdateProgressBar();
        SyncSettingsControls();
        ApplyReadingTheme();
        _saveTimer.Start();

        if (openAi) ShowAi();
        else
        {
            HideAi();
            // 在线书先亮出目录，选章即读
            if ((book.Format is "online" or "web") && TocPanel.Visibility != Visibility.Visible) ToggleToc();
        }

        Dispatcher.BeginInvoke(new Action(() => Focus()), DispatcherPriority.Input);
    }

    public void ApplySettings()
    {
        SyncSettingsControls();
        if (_book == null) return;
        LoadChapter(_index, _ratio);
    }

    // ================= 章节渲染 =================

    private void LoadChapter(int index, double progress, int jumpOffset = -1, string? highlight = null)
    {
        if (_book == null || _data.Chapters.Count == 0) return;
        index = Math.Clamp(index, 0, _data.Chapters.Count - 1);
        _index = index;
        _ratio = Math.Clamp(progress, 0, 1);

        if (!_ttsAutoAdvance) StopTts(false);

        var chapter = _data.Chapters[index];
        var text = Library.Current.ReadChapterText(_book, index);
        bool needOnline = (_book.Format is "online" or "web") &&
                          !string.IsNullOrWhiteSpace(chapter.Url) &&
                          (string.IsNullOrWhiteSpace(text) || text.Length < 10 ||
                           text.StartsWith("（本章内容缺失）") || text.StartsWith("（读取失败"));
        if (needOnline) text = "正在从网络加载本章…";

        BookTitleText.Text = _book.Title + (string.IsNullOrWhiteSpace(_book.Author) ? "" : " · " + _book.Author);
        ChapterTitleText.Text = chapter.Title;

        RenderChapterText(index, text, progress, jumpOffset, highlight);

        _suppressToc = true;
        TocList.SelectedIndex = index;
        _suppressToc = false;

        ChapterProgress.Value = _data.Chapters.Count <= 1 ? 0 : (double)_index / (_data.Chapters.Count - 1) * 100;
        UpdateStatus();
        AiChat.AttachChapter(_index);
        _dirty = true;

        if (needOnline)
            _ = FetchOnlineChapterAsync(_book, index, chapter, progress, jumpOffset, highlight);
    }

    private void RenderChapterText(int index, string text, double progress, int jumpOffset, string? highlight)
    {
        _awaitingOnlineChapter = text.StartsWith("正在从网络加载", StringComparison.Ordinal);
        _ttsSegments = TtsTextSegmenter.Segment(text, App.Settings.TtsMultiRole);
        _ttsRuns.Clear();
        _ttsCurrent = null;

        var doc = BuildDocument(_data.Chapters[index].Title, text, highlight, jumpOffset);
        _loading = true;
        DocView.Document = doc;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            HookScroll();
            if (jumpOffset >= 0)
                ScrollToOffset(text, jumpOffset);
            else
                ScrollToRatio(Math.Clamp(progress, 0, 1));
            _loading = false;

            if (_ttsPendingStart && _ttsSegments.Count > 0)
            {
                _ttsPendingStart = false;
                StartTtsFrom(0);
            }
        }), DispatcherPriority.Loaded);
    }

    /// <summary>在线书按章懒加载：抓正文 → 净化广告 → 写缓存 → 重新渲染。</summary>
    private async Task FetchOnlineChapterAsync(Book book, int index, Chapter chapter,
        double progress, int jumpOffset, string? highlight)
    {
        if (!ReferenceEquals(_book, book) || _index != index) return;

        var source = book.Format == "web"
            ? null
            : BookSourceStore.Current.Sources.FirstOrDefault(s => s.Id == book.SourceId);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            string text;
            if (source == null)
            {
                // 通用网页书，或原书源已删除：退回按网页结构直接抓正文。
                text = await GenericWebReader.GetChapterTextAsync(chapter.Url, book.BookUrl, cts.Token);
            }
            else
            {
                text = await SourceClient.Shared.GetChapterTextAsync(source, chapter.Url, cts.Token);
            }
            if (string.IsNullOrWhiteSpace(text) || text.Length < 10)
            {
                await Dispatcher.InvokeAsync(() => RenderOnlineError(index,
                    "正文为空。可能是该章需要登录/JS，或页面结构已变化。", progress));
                return;
            }

            Library.Current.WriteChapterText(book, index, chapter.Title, chapter.Url, text);
            await Dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(_book, book) && _index == index)
                    RenderChapterText(index, text, progress, jumpOffset, highlight);
            });
        }
        catch (OperationCanceledException)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(_book, book) && _index == index)
                    RenderOnlineError(index, "加载超时，请检查网络后重试。", progress);
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(_book, book) && _index == index)
                    RenderOnlineError(index, ex.Message, progress);
            });
        }
    }

    private void RenderOnlineError(int index, string message, double progress)
    {
        var text = "（本章加载失败：" + message + "）\n\n" + _data.Chapters[index].Url;
        RenderChapterText(index, text, progress, -1, null);
    }

    private FlowDocument BuildDocument(string title, string text, string? highlight, int focusOffset)
    {
        var fontSize = App.Settings.FontSize;
        var lineHeight = fontSize * App.Settings.LineHeight;
        var doc = new FlowDocument
        {
            FontFamily = new FontFamily(App.Settings.FontFamily),
            FontSize = fontSize,
            Foreground = new SolidColorBrush(ReadingTextColor),
            PagePadding = new Thickness(56, 34, 44, 90),
            TextAlignment = TextAlignment.Left
        };

        doc.Blocks.Add(new Paragraph(new Run(title))
        {
            FontSize = fontSize + 7,
            FontWeight = FontWeights.Bold,
            LineHeight = (fontSize + 7) * 1.5,
            Margin = new Thickness(0, 0, 0, 26),
            TextAlignment = TextAlignment.Left
        });

        int offset = 0;
        int lineStart = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd();
            var lineOffset = lineStart;
            lineStart += rawLine.Length + 1;

            var p = new Paragraph
            {
                LineHeight = lineHeight,
                Margin = new Thickness(0, 0, 0, App.Settings.ParagraphSpacing),
                TextIndent = App.Settings.Indent ? fontSize * 2 : 0
            };

            if (line.Trim().Length == 0)
            {
                p.Margin = new Thickness(0);
                p.LineHeight = fontSize * 0.6;
                p.FontSize = fontSize * 0.5;
            }
            else
            {
                AddRuns(p, line, highlight, lineOffset);
            }

            doc.Blocks.Add(p);
            offset += rawLine.Length + 1;
        }

        doc.Blocks.Add(new Paragraph(new Run("· 本章完 ·"))
        {
            Foreground = new SolidColorBrush(Color.FromArgb(140, ReadingTextColor.R, ReadingTextColor.G, ReadingTextColor.B)),
            FontSize = fontSize - 4,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 30, 0, 10)
        });

        return doc;
    }

    private void AddRuns(Paragraph p, string line, string? highlight, int lineOffset)
    {
        if (string.IsNullOrEmpty(line)) return;

        if (_ttsSegments.Count == 0)
        {
            AddTextRuns(p, line, highlight, null);
            return;
        }

        int pos = 0;
        while (pos < line.Length)
        {
            int global = lineOffset + pos;
            var seg = FindSegmentAt(global);
            int end = line.Length;
            if (seg != null)
                end = Math.Min(line.Length, seg.Start + seg.Length - lineOffset);
            if (end <= pos) end = pos + 1;

            AddTextRuns(p, line[pos..end], highlight, seg?.Index);
            pos = end;
        }
    }

    private TtsSegment? FindSegmentAt(int offset)
    {
        foreach (var seg in _ttsSegments)
        {
            if (offset >= seg.Start && offset < seg.Start + seg.Length) return seg;
        }
        return null;
    }

    private void AddTextRuns(Paragraph p, string text, string? highlight, int? segmentIndex)
    {
        if (string.IsNullOrEmpty(text)) return;

        if (string.IsNullOrEmpty(highlight))
        {
            AddRun(p, text, segmentIndex, false);
            return;
        }

        int pos = 0;
        while (true)
        {
            int idx = text.IndexOf(highlight, pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                AddRun(p, text[pos..], segmentIndex, false);
                break;
            }
            if (idx > pos) AddRun(p, text[pos..idx], segmentIndex, false);
            AddRun(p, text.Substring(idx, highlight.Length), segmentIndex, true);
            pos = idx + highlight.Length;
        }
    }

    private void AddRun(Paragraph p, string text, int? segmentIndex, bool searchHighlight)
    {
        if (text.Length == 0) return;
        var run = new Run(text);
        if (segmentIndex is int index)
        {
            run.Tag = index;
            if (!_ttsRuns.TryGetValue(index, out var list))
            {
                list = new List<Run>();
                _ttsRuns[index] = list;
            }
            list.Add(run);
        }
        if (searchHighlight)
        {
            run.Background = new SolidColorBrush(Color.FromArgb(90, 255, 196, 0));
            run.FontWeight = FontWeights.SemiBold;
        }
        p.Inlines.Add(run);
    }

    private void ScrollToRatio(double ratio)
    {
        if (_scroll == null) return;
        var target = Math.Clamp(ratio, 0, 1) * _scroll.ScrollableHeight;
        _scroll.ScrollToVerticalOffset(target);
    }

    private void ScrollToOffset(string text, int offset)
    {
        if (_scroll == null || offset <= 0) return;
        int line = 0;
        for (int i = 0; i < Math.Min(offset, text.Length); i++)
            if (text[i] == '\n') line++;

        var blocks = DocView.Document.Blocks.ToList();
        var targetIndex = Math.Min(line + 1, blocks.Count - 1);
        if (targetIndex >= 0 && blocks[targetIndex] is Block block)
        {
            try { block.BringIntoView(); } catch { }
            _scroll.ScrollToVerticalOffset(Math.Max(0, _scroll.VerticalOffset - 90));
        }
    }

    private void HookScroll()
    {
        if (_scroll != null) return;
        _scroll = FindScrollViewer(DocView);
        if (_scroll != null) _scroll.ScrollChanged += Scroll_Changed;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            var found = FindScrollViewer(child);
            if (found != null) return found;
        }
        return null;
    }

    private void Scroll_Changed(object sender, ScrollChangedEventArgs e)
    {
        if (_loading || _scroll == null) return;
        _ratio = _scroll.ScrollableHeight <= 0 ? 0 : _scroll.VerticalOffset / _scroll.ScrollableHeight;
        _dirty = true;
        var percent = (int)Math.Round(_ratio * 100);
        if (_book != null && _data.Chapters.Count > 0)
            StatusText.Text = $"第 {_index + 1} / {_data.Chapters.Count} 章 · 本章 {percent}% · 全书 {(_index + _ratio) / _data.Chapters.Count * 100:0}%";
    }

    private void UpdateStatus()
    {
        if (_book == null || _data.Chapters.Count == 0) return;
        StatusText.Text = $"第 {_index + 1} / {_data.Chapters.Count} 章";
    }

    private void UpdateProgressBar()
    {
        ChapterProgress.Value = _data.Chapters.Count <= 1 ? 0 : (double)_index / (_data.Chapters.Count - 1) * 100;
    }

    private void SaveProgress()
    {
        if (_book == null || !_dirty) return;
        _dirty = false;
        Library.Current.UpdateProgress(_book, _index, _ratio);
    }

    // ================= 导航 =================

    private void Close_Click(object sender, RoutedEventArgs e) => RequestClose();

    private void RequestClose()
    {
        SaveProgress();
        CloseRequested?.Invoke();
    }

    private void Prev_Click(object sender, RoutedEventArgs e) => PrevChapter();

    private void Next_Click(object sender, RoutedEventArgs e) => NextChapter();

    private void PrevChapter()
    {
        if (_book == null || _index <= 0) return;
        LoadChapter(_index - 1, 0);
        _scroll?.ScrollToTop();
    }

    private void NextChapter()
    {
        if (_book == null || _index >= _data.Chapters.Count - 1)
        {
            StatusText.Text = "已经是最后一章了";
            return;
        }
        LoadChapter(_index + 1, 0);
        _scroll?.ScrollToTop();
    }

    private void DocView_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!App.Settings.AutoNextChapter || _scroll == null || _loading) return;
        if (e.Delta < 0 && _scroll.ScrollableHeight > 0 &&
            _scroll.VerticalOffset >= _scroll.ScrollableHeight - 2 &&
            _index < _data.Chapters.Count - 1)
        {
            NextChapter();
            e.Handled = true;
        }
    }

    // ================= 目录 / 书签 =================

    private void BuildToc(string filter = "")
    {
        IEnumerable<TocItem> items = _data.Chapters.Select((c, i) => new TocItem { Index = i, Title = c.Title });
        if (!string.IsNullOrWhiteSpace(filter))
            items = items.Where(x => x.Title.Contains(filter, StringComparison.OrdinalIgnoreCase));
        TocList.ItemsSource = items.ToList();
        TocCountText.Text = $"{_data.Chapters.Count} 章";
    }

    private void TocSearch_Changed(object sender, TextChangedEventArgs e)
        => BuildToc(TocSearchBox.Text.Trim());

    private void TocTab_Checked(object sender, RoutedEventArgs e)
    {
        if (TocList == null) return;
        bool toc = TabToc.IsChecked == true;
        TocList.Visibility = toc ? Visibility.Visible : Visibility.Collapsed;
        BookmarkList.Visibility = toc ? Visibility.Collapsed : Visibility.Visible;
        TocSearchBox.Visibility = toc ? Visibility.Visible : Visibility.Collapsed;
        BookmarkHint.Visibility = !toc && _data.Bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!toc) RefreshBookmarks();
    }

    private void TocList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressToc || TocList.SelectedItem is not TocItem item) return;
        LoadChapter(item.Index, 0);
        _scroll?.ScrollToTop();
        HidePanels();
    }

    private void RefreshBookmarks()
    {
        BookmarkList.ItemsSource = null;
        BookmarkList.ItemsSource = _data.Bookmarks.OrderByDescending(b => b.CreatedAt).ToList();
        BookmarkHint.Visibility = TabBookmarks.IsChecked == true && _data.Bookmarks.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Bookmark_Click(object sender, RoutedEventArgs e)
    {
        if (_book == null) return;
        var chapter = _data.Chapters[_index];
        var text = Library.Current.ReadChapterText(_book, _index);
        int pos = (int)(_ratio * text.Length);
        var excerpt = BookSearchService.MakeSnippet(text, Math.Clamp(pos, 0, Math.Max(0, text.Length - 1)), 0, 40);

        _data.Bookmarks.Add(new Bookmark
        {
            ChapterIndex = _index,
            ChapterTitle = chapter.Title,
            Progress = _ratio,
            Excerpt = excerpt,
            CreatedAt = DateTime.Now
        });
        Library.Current.SaveBookData(_book, _data);
        RefreshBookmarks();
        StatusText.Text = "已添加书签";
        LibraryChanged?.Invoke();
    }

    private void BookmarkList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BookmarkList.SelectedItem is not Bookmark bm) return;
        HidePanels();
        LoadChapter(bm.ChapterIndex, bm.Progress);
    }

    private void DeleteBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (_book == null || sender is not FrameworkElement { Tag: Bookmark bm }) return;
        _data.Bookmarks.Remove(bm);
        Library.Current.SaveBookData(_book, _data);
        RefreshBookmarks();
        e.Handled = true;
    }

    private void Toc_Click(object sender, RoutedEventArgs e) => ToggleToc();
    private void TocClose_Click(object sender, RoutedEventArgs e) => HidePanels();

    private void ToggleToc()
    {
        if (TocPanel.Visibility == Visibility.Visible) { HidePanels(); return; }
        HidePanels();
        BuildToc(TocSearchBox.Text.Trim());
        TocPanel.Visibility = Visibility.Visible;
        Scrim.Visibility = Visibility.Visible;
        TocTransform.X = 0;
        TocTransform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(342, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        _suppressToc = true;
        TocList.SelectedIndex = _index;
        TocList.ScrollIntoView(TocList.SelectedItem);
        _suppressToc = false;
        TocSearchBox.Focus();
    }

    // ================= 搜索 =================

    private void Search_Click(object sender, RoutedEventArgs e) => ToggleSearch();

    private void ToggleSearch()
    {
        if (SearchPanel.Visibility == Visibility.Visible) { HidePanels(); return; }
        HidePanels();
        SearchPanel.Visibility = Visibility.Visible;
        Scrim.Visibility = Visibility.Visible;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = DoSearchAsync();
        if (e.Key == Key.Escape) HidePanels();
    }

    private async void DoSearch_Click(object sender, RoutedEventArgs e) => await DoSearchAsync();

    private async Task DoSearchAsync()
    {
        if (_book == null) return;
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return;

        SearchInfo.Text = "正在搜索全书…";
        SearchResults.ItemsSource = null;

        try
        {
            var book = _book;
            var data = _data;
            var hits = await Task.Run(() => BookSearchService.Search(book, data, q, 200));
            SearchResults.ItemsSource = hits;
            SearchInfo.Text = hits.Count == 0 ? "没有找到相关内容" :
                $"找到 {hits.Count} 处" + (hits.Count >= 200 ? "（显示前 200 处）" : "");
        }
        catch (Exception ex)
        {
            SearchInfo.Text = "搜索失败：" + ex.Message;
        }
    }

    private void SearchResults_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SearchResults.SelectedItem is not SearchHit hit) return;
        _query = hit.Query;
        HidePanels();
        LoadChapter(hit.ChapterIndex, 0, hit.Offset, hit.Query);
    }

    // ================= 设置 =================

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsPanel.Visibility == Visibility.Visible) { HidePanels(); return; }
        HidePanels();
        SyncSettingsControls();
        SettingsPanel.Visibility = Visibility.Visible;
        Scrim.Visibility = Visibility.Visible;
    }

    private void SyncSettingsControls()
    {
        if (FontSizeText == null) return;
        FontSizeText.Text = $"{App.Settings.FontSize:0}";
        LineHeightText.Text = $"{App.Settings.LineHeight:0.0}";
        PageWidthText.Text = $"{App.Settings.PageWidth:0}";
        IndentSwitch.IsChecked = App.Settings.Indent;
        AutoNextSwitch.IsChecked = App.Settings.AutoNextChapter;
        DocView.MaxWidth = App.Settings.PageWidth + 100;
        if (FontBox.SelectedItem == null || (string)FontBox.SelectedItem != App.Settings.FontFamily)
            FontBox.SelectedItem = App.Settings.FontFamily;
    }

    private void InitFontBox()
    {
        var fonts = new[] { "Microsoft YaHei UI", "宋体", "楷体", "仿宋", "等线", "微软雅黑" };
        FontBox.ItemsSource = fonts;
        FontBox.SelectedItem = fonts.Contains(App.Settings.FontFamily) ? App.Settings.FontFamily : fonts[0];
    }

    private void FontBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FontBox.SelectedItem is not string font) return;
        App.Settings.FontFamily = font;
        SaveSettingsAndRerender();
    }

    private void FontSmaller_Click(object sender, RoutedEventArgs e) { App.Settings.FontSize = Math.Max(12, App.Settings.FontSize - 1); SaveSettingsAndRerender(); }
    private void FontLarger_Click(object sender, RoutedEventArgs e) { App.Settings.FontSize = Math.Min(40, App.Settings.FontSize + 1); SaveSettingsAndRerender(); }
    private void LineHeightSmaller_Click(object sender, RoutedEventArgs e) { App.Settings.LineHeight = Math.Max(1.3, Math.Round(App.Settings.LineHeight - 0.1, 1)); SaveSettingsAndRerender(); }
    private void LineHeightLarger_Click(object sender, RoutedEventArgs e) { App.Settings.LineHeight = Math.Min(2.8, Math.Round(App.Settings.LineHeight + 0.1, 1)); SaveSettingsAndRerender(); }
    private void WidthNarrow_Click(object sender, RoutedEventArgs e) { App.Settings.PageWidth = Math.Max(520, App.Settings.PageWidth - 40); SaveSettingsAndRerender(); }
    private void WidthWide_Click(object sender, RoutedEventArgs e) { App.Settings.PageWidth = Math.Min(1040, App.Settings.PageWidth + 40); SaveSettingsAndRerender(); }

    private void IndentSwitch_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.Indent = IndentSwitch.IsChecked == true;
        SaveSettingsAndRerender();
    }

    private void AutoNextSwitch_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.AutoNextChapter = AutoNextSwitch.IsChecked == true;
        SettingsStore.Save(App.Settings);
    }

    private void ReadingTheme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string theme }) return;
        App.Settings.ReadingTheme = theme;
        SettingsStore.Save(App.Settings);
        ApplyReadingTheme();
        LoadChapter(_index, _ratio);
    }

    private void SaveSettingsAndRerender()
    {
        SettingsStore.Save(App.Settings);
        SyncSettingsControls();
        LoadChapter(_index, _ratio);
    }

    // ================= 朗读 =================

    private void InitTtsControls()
    {
        if (TtsVoiceBox == null || TtsVoiceBox.ItemsSource != null) return;

        TtsVoiceBox.ItemsSource = TtsVoiceCatalog.Options;
        TtsVoiceBox.DisplayMemberPath = "Display";
        TtsVoiceBox.SelectedValuePath = "Id";

        TtsRateBox.ItemsSource = new[]
        {
            new TtsRateOption { Display = "0.75×", Value = 0.75 },
            new TtsRateOption { Display = "1.0×", Value = 1.0 },
            new TtsRateOption { Display = "1.25×", Value = 1.25 },
            new TtsRateOption { Display = "1.5×", Value = 1.5 },
            new TtsRateOption { Display = "2.0×", Value = 2.0 }
        };
        TtsRateBox.DisplayMemberPath = "Display";

        SyncTtsControls();
    }

    private void SyncTtsControls()
    {
        if (TtsVoiceBox == null) return;
        _ttsUpdatingUi = true;
        try
        {
            var voice = TtsVoiceCatalog.Options.FirstOrDefault(v =>
                            string.Equals(v.Id, App.Settings.TtsVoice, StringComparison.OrdinalIgnoreCase))
                        ?? TtsVoiceCatalog.Options[0];
            if (!string.Equals(voice.Id, App.Settings.TtsVoice, StringComparison.Ordinal))
                App.Settings.TtsVoice = voice.Id;
            TtsVoiceBox.SelectedItem = voice;

            var rate = (TtsRateBox.ItemsSource as IEnumerable<TtsRateOption>)?
                .OrderBy(r => Math.Abs(r.Value - App.Settings.TtsRate)).FirstOrDefault();
            if (rate != null) TtsRateBox.SelectedItem = rate;

            TtsMultiSwitch.IsChecked = App.Settings.TtsMultiRole;
            TtsFollowSwitch.IsChecked = App.Settings.TtsFollow;
        }
        finally
        {
            _ttsUpdatingUi = false;
        }
    }

    private void TtsVoice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ttsUpdatingUi || TtsVoiceBox.SelectedItem is not TtsVoiceOption option) return;
        App.Settings.TtsVoice = option.Id;
        SettingsStore.Save(App.Settings);
        if (_tts.IsActive) StartTtsFrom(_tts.CurrentIndex);
    }

    private void TtsRate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ttsUpdatingUi || TtsRateBox.SelectedItem is not TtsRateOption option) return;
        App.Settings.TtsRate = option.Value;
        SettingsStore.Save(App.Settings);
    }

    private void TtsMulti_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.TtsMultiRole = TtsMultiSwitch.IsChecked == true;
        SettingsStore.Save(App.Settings);
        if (TtsStatusText != null)
            TtsStatusText.Text = "多人朗读将在下一章生效";
    }

    private void TtsFollow_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.TtsFollow = TtsFollowSwitch.IsChecked == true;
        SettingsStore.Save(App.Settings);
    }

    private void Tts_Click(object sender, RoutedEventArgs e) => ToggleTts();

    private void ToggleTts()
    {
        if (TtsBar.Visibility != Visibility.Visible)
        {
            TtsBar.Visibility = Visibility.Visible;
            SyncTtsControls();
            if (!_tts.IsActive) StartTtsFrom(_ttsCurrent?.Index ?? 0);
            return;
        }

        if (_tts.IsActive)
        {
            if (_tts.IsPaused) _tts.Resume();
            else _tts.Pause();
        }
        else
        {
            StartTtsFrom(_ttsCurrent?.Index ?? 0);
        }
    }

    private void TtsPlayPause_Click(object sender, RoutedEventArgs e) => ToggleTts();

    private void TtsStop_Click(object sender, RoutedEventArgs e) => StopTts(true);

    private void TtsPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_ttsSegments.Count == 0) return;
        if (_tts.IsActive) _tts.Skip(-1);
        else StartTtsFrom(Math.Max(0, (_ttsCurrent?.Index ?? 0) - 1));
    }

    private void TtsNext_Click(object sender, RoutedEventArgs e)
    {
        if (_ttsSegments.Count == 0) return;
        if (_tts.IsActive) _tts.Skip(1);
        else StartTtsFrom(Math.Min(_ttsSegments.Count - 1, (_ttsCurrent?.Index ?? -1) + 1));
    }

    private void TtsClose_Click(object sender, RoutedEventArgs e)
    {
        StopTts(false);
        TtsBar.Visibility = Visibility.Collapsed;
    }

    private void StartTtsFrom(int index)
    {
        if (_book == null) return;
        TtsBar.Visibility = Visibility.Visible;

        if (_ttsSegments.Count == 0)
        {
            if (_awaitingOnlineChapter)
            {
                _ttsPendingStart = true;
                TtsStatusText.Text = "等待本章加载完成…";
            }
            else
            {
                TtsStatusText.Text = "本章没有可朗读的正文";
            }
            return;
        }

        ClearRunBackgrounds();
        _query = "";
        _ttsCurrent = null;
        _tts.Play(_ttsSegments, Math.Clamp(index, 0, _ttsSegments.Count - 1),
            App.Settings.TtsVoice, App.Settings.TtsRate, App.Settings.TtsMultiRole);
        SyncTtsButtons();
    }

    private void StopTts(bool completed)
    {
        ClearTtsHighlight();
        _tts.Stop();
        _ttsPendingStart = false;
        _ttsCurrent = null;
        if (TtsStatusText != null)
            TtsStatusText.Text = completed ? "朗读已停止" : "";
    }

    private void OnTtsSegmentStarted(TtsSegment segment)
    {
        ClearTtsHighlight();
        _ttsCurrent = segment;
        if (!_ttsRuns.TryGetValue(segment.Index, out var runs) || runs.Count == 0) return;

        var brush = new SolidColorBrush(Color.FromArgb(92, 255, 196, 0));
        brush.Freeze();
        foreach (var run in runs) run.Background = brush;

        if (App.Settings.TtsFollow) ScrollToTtsRun(runs[0]);
    }

    private void ClearTtsHighlight()
    {
        if (DocView.Document == null)
        {
            _ttsCurrent = null;
            return;
        }
        foreach (var runs in _ttsRuns.Values)
        {
            foreach (var run in runs) run.Background = null;
        }
        _ttsCurrent = null;
    }

    private void ClearRunBackgrounds()
    {
        if (DocView.Document == null) return;
        foreach (var paragraph in DocView.Document.Blocks.OfType<Paragraph>())
        {
            foreach (var run in paragraph.Inlines.OfType<Run>())
                run.Background = null;
        }
    }

    private void ScrollToTtsRun(Run run)
    {
        try
        {
            run.BringIntoView();
            if (_scroll != null)
            {
                double target = _scroll.VerticalOffset - _scroll.ViewportHeight * 0.24;
                _scroll.ScrollToVerticalOffset(Math.Max(0, target));
            }
        }
        catch { }
    }

    private void SyncTtsButtons()
    {
        if (TtsPlayButton == null) return;
        TtsPlayButton.Content = _tts.IsPaused ? "\uE768" : _tts.IsPlaying ? "\uE769" : "\uE768";
        TtsPlayButton.ToolTip = _tts.IsPaused ? "继续朗读 (F8)" : _tts.IsPlaying ? "暂停朗读 (F8)" : "开始朗读 (F8)";
    }

    private void OnTtsChapterFinished()
    {
        if (!App.Settings.AutoNextChapter || _book == null || _index >= _data.Chapters.Count - 1)
        {
            StopTts(true);
            TtsStatusText.Text = "朗读完毕";
            return;
        }

        _ttsAutoAdvance = true;
        try
        {
            LoadChapter(_index + 1, 0);
        }
        finally
        {
            _ttsAutoAdvance = false;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_ttsSegments.Count > 0)
            {
                StartTtsFrom(0);
            }
            else if (_awaitingOnlineChapter)
            {
                _ttsPendingStart = true;
            }
        }), DispatcherPriority.Loaded);
    }

    // ================= 主题 =================

    private Color ReadingTextColor { get; set; } = Color.FromRgb(0x2B, 0x27, 0x23);

    private void ApplyReadingTheme()
    {
        (Color bg, Color fg) = App.Settings.ReadingTheme switch
        {
            "米黄" => (Color.FromRgb(0xF6, 0xEC, 0xD8), Color.FromRgb(0x3B, 0x32, 0x26)),
            "豆沙绿" => (Color.FromRgb(0xE4, 0xF0, 0xE3), Color.FromRgb(0x26, 0x38, 0x2A)),
            "夜间" => (Color.FromRgb(0x19, 0x1B, 0x20), Color.FromRgb(0xC8, 0xCC, 0xD6)),
            _ => (Color.FromRgb(0xFA, 0xF8, 0xF3), Color.FromRgb(0x2B, 0x27, 0x23))
        };
        ReadingTextColor = fg;
        ReadingArea.Background = new SolidColorBrush(bg);
        if (DocView.Document != null) DocView.Document.Foreground = new SolidColorBrush(fg);
    }

    // ================= 面板控制 =================

    private void Scrim_MouseDown(object sender, MouseButtonEventArgs e) => HidePanels();

    public void HidePanels()
    {
        Scrim.Visibility = Visibility.Collapsed;
        if (TocPanel.Visibility == Visibility.Visible)
        {
            var anim = new DoubleAnimation(0, 342, TimeSpan.FromMilliseconds(130));
            anim.Completed += (_, _) => TocPanel.Visibility = Visibility.Collapsed;
            TocTransform.BeginAnimation(TranslateTransform.XProperty, anim);
        }
        SearchPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Collapsed;
        if (AiPanel.Visibility == Visibility.Visible) HideAi();
    }

    private void Ai_Click(object sender, RoutedEventArgs e)
    {
        if (AiPanel.Visibility == Visibility.Visible) HideAi();
        else ShowAi();
    }

    public void ShowAi()
    {
        if (_book == null) return;
        HidePanels();
        AiChat.Attach(_book, _data, _index);
        AiPanel.Visibility = Visibility.Visible;
        AiPanel.Opacity = 0;
        AiPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        // 让正文让出右侧空间，避免被抽屉遮住
        ReadingArea.Margin = new Thickness(0, 0, 432, 0);
        AiChat.FocusInput();
    }

    public void HideAi()
    {
        AiPanel.Visibility = Visibility.Collapsed;
        ReadingArea.Margin = new Thickness(0);
    }

    private bool AnyPanelOpen =>
        TocPanel.Visibility == Visibility.Visible || SearchPanel.Visibility == Visibility.Visible ||
        SettingsPanel.Visibility == Visibility.Visible || AiPanel.Visibility == Visibility.Visible;

    // ================= 全屏与快捷键 =================

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleImmersive();

    private void ToggleImmersive()
    {
        _immersive = !_immersive;
        var win = Window.GetWindow(this);
        if (win == null) return;
        win.WindowState = _immersive ? WindowState.Maximized : WindowState.Normal;
        HeaderBorder.Visibility = _immersive ? Visibility.Collapsed : Visibility.Visible;
        StatusBorder.Visibility = _immersive ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox && e.Key is not Key.Escape)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                if (AnyPanelOpen) HidePanels();
                else if (_immersive) ToggleImmersive();
                else RequestClose();
                e.Handled = true;
                break;
            case Key.Left:
                PrevChapter();
                e.Handled = true;
                break;
            case Key.Right:
                NextChapter();
                e.Handled = true;
                break;
            case Key.Space:
                _scroll?.ScrollToVerticalOffset(_scroll.VerticalOffset + _scroll.ViewportHeight * 0.85);
                e.Handled = true;
                break;
            case Key.F11:
                ToggleImmersive();
                e.Handled = true;
                break;
            case Key.F when (Keyboard.Modifiers & ModifierKeys.Control) != 0:
                ToggleSearch();
                e.Handled = true;
                break;
            case Key.B when (Keyboard.Modifiers & ModifierKeys.Control) != 0:
                Bookmark_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.L when (Keyboard.Modifiers & ModifierKeys.Control) != 0:
                ToggleToc();
                e.Handled = true;
                break;
            case Key.T when (Keyboard.Modifiers & ModifierKeys.Control) != 0:
                ToggleTts();
                e.Handled = true;
                break;
            case Key.F8:
                ToggleTts();
                e.Handled = true;
                break;
            case Key.F9:
                StopTts(true);
                e.Handled = true;
                break;
        }
    }
}

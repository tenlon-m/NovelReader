using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NovelReader.Models;
using NovelReader.Services;
using NovelReader.Services.Source;

namespace NovelReader.Views;

public partial class SearchView : UserControl
{
    public event Action<Book>? BookImported;
    public event Action? SourcesRequested;

    private readonly ObservableCollection<SourceBook> _items = new();
    private CancellationTokenSource? _cts;
    private int _total;
    private int _done;
    private int _found;
    private int _failed;
    private int _empty;

    public SearchView()
    {
        InitializeComponent();
        ResultsList.ItemsSource = _items;
        Loaded += (_, _) => ReloadSources();
    }

    public void ReloadSources()
    {
        var all = BookSourceStore.Current.Sources;
        var usable = all.Count(s => s.Enabled && s.IsTextSource && !string.IsNullOrWhiteSpace(s.SearchUrl));
        SourceSummary.Text = all.Count == 0
            ? "还没有书源。导入一份书源 JSON 即可搜索全网。"
            : $"{usable} 个书源可用于搜索 · 共 {all.Count} 个";
        ImportSourceButton.Visibility = all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ManageSources_Click(object sender, RoutedEventArgs e) => SourcesRequested?.Invoke();

    private void Keyword_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Search_Click(sender, e);
    }

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        var keyword = KeywordBox.Text.Trim();
        if (keyword.Length == 0)
        {
            KeywordBox.Focus();
            return;
        }

        var sources = BookSourceStore.Current.Sources
            .Where(s => s.Enabled && s.IsTextSource && !string.IsNullOrWhiteSpace(s.SearchUrl))
            .ToList();
        if (sources.Count == 0)
        {
            StatusText.Text = "没有可用书源，请先导入并启用书源。";
            SourcesRequested?.Invoke();
            return;
        }

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _items.Clear();
        _total = sources.Count;
        _done = 0;
        _found = 0;
        _failed = 0;
        _empty = 0;
        EmptyPanel.Visibility = Visibility.Collapsed;
        SearchButton.IsEnabled = false;
        SearchProgress.Visibility = Visibility.Visible;
        SearchProgress.Maximum = _total;
        SearchProgress.Value = 0;
        UpdateStatus("正在搜索…");

        var sem = new SemaphoreSlim(6);
        var tasks = sources.Select(async source =>
        {
            await sem.WaitAsync(ct);
            try
            {
                using var sourceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sourceCts.CancelAfter(TimeSpan.FromSeconds(22));
                var list = await SourceClient.Shared.SearchAsync(source, keyword, sourceCts.Token);
                if (ct.IsCancellationRequested) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (list.Count == 0) Interlocked.Increment(ref _empty);
                    foreach (var item in list)
                    {
                        Interlocked.Increment(ref _found);
                        _items.Add(item);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                if (!ct.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _failed);
                    App.Log($"搜索 {source.DisplayName} 超时");
                }
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _failed);
                App.Log($"搜索 {source.DisplayName} 失败: {ex.Message}");
            }
            finally
            {
                sem.Release();
                if (!ct.IsCancellationRequested)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        _done++;
                        SearchProgress.Value = _done;
                        UpdateStatus($"已搜索 {_done}/{_total} 个书源 · 找到 {_found} 本" +
                                     (_failed > 0 ? $" · {_failed} 个请求失败" : ""));
                    });
                }
            }
        });

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) { }

        SearchButton.IsEnabled = true;
        SearchProgress.Visibility = Visibility.Collapsed;

        if (ct.IsCancellationRequested) return;

        UpdateStatus($"搜索完成：{_total} 个书源，找到 {_found} 本" +
                     (_failed > 0 ? $"，{_failed} 个请求失败" : "") +
                     (_empty > 0 ? $"，{_empty} 个源无结果" : ""));
        if (_items.Count == 0)
        {
            EmptyPanel.Visibility = Visibility.Visible;
            EmptyTitle.Text = "没有找到这本书";
            EmptyHint.Text = _failed > 0
                ? "部分书源请求失败或超时。可到「书源管理」逐个检测，保留可用源；也可以换关键词重试。"
                : "换个关键词，或在「书源管理」里补充可用书源";
        }
        else
        {
            var sorted = _items
                .OrderByDescending(b => b.Title.Equals(keyword, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(b => b.Title.Contains(keyword))
                .ThenByDescending(b => b.MatchScore)
                .GroupBy(b => $"{b.Title.Trim()}|{b.Author.Trim()}|{b.SourceName}")
                .Select(g => g.First())
                .ToList();
            ShowResults(sorted);
        }
    }

    public void ShowResults(IEnumerable<SourceBook> books)
    {
        _items.Clear();
        foreach (var b in books) _items.Add(b);

        EmptyPanel.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_items.Count == 0)
        {
            EmptyTitle.Text = "没有找到这本书";
            EmptyHint.Text = "换个关键词，或在「书源管理」里补充可用书源";
        }
    }

    private void UpdateStatus(string text) => StatusText.Text = text;

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SourceBook sb })
            OpenDownload(sb);
    }

    private void Results_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultsList.SelectedItem is SourceBook sb) OpenDownload(sb);
    }

    private void OpenDownload(SourceBook sb)
    {
        var source = BookSourceStore.Current.Sources.FirstOrDefault(s => s.Id == sb.SourceId);
        if (source == null)
        {
            MessageBox.Show(Window.GetWindow(this)!, "这本书对应的书源已被删除，请重新搜索。", "墨阅",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var win = new DownloadWindow(sb, source) { Owner = Window.GetWindow(this) };
        win.BookImported += book => BookImported?.Invoke(book);
        win.ShowDialog();
    }
}

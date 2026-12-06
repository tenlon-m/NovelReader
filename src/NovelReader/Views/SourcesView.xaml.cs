using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NovelReader.Models;
using NovelReader.Services;
using NovelReader.Services.Source;

namespace NovelReader.Views;

public partial class SourcesView : UserControl
{
    public event Action? SourcesChanged;

    private readonly BookSourceStore _store = BookSourceStore.Current;
    private bool _testing;

    public SourcesView()
    {
        InitializeComponent();
        SourceList.ItemsSource = _store.Sources;
        RefreshSummary();
    }

    private void RefreshSummary()
    {
        var total = _store.Sources.Count;
        var enabled = _store.Sources.Count(s => s.Enabled);
        SourceSummary.Text = total == 0
            ? "还没有书源。导入 JSON 后即可搜索、下载小说。"
            : $"{total} 个书源 · 已启用 {enabled} 个";
        EmptyPanel.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Source_EnabledChanged(object sender, RoutedEventArgs e)
    {
        _store.Save();
        RefreshSummary();
        SourcesChanged?.Invoke();
    }

    private void EnableAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var s in _store.Sources) s.Enabled = true;
        AfterBulkChange();
    }

    private void DisableAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var s in _store.Sources) s.Enabled = false;
        AfterBulkChange();
    }

    private void AfterBulkChange()
    {
        _store.Save();
        SourceList.Items.Refresh();
        RefreshSummary();
        SourcesChanged?.Invoke();
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择书源文件",
            Filter = "书源 JSON (*.json)|*.json|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var start = _store.Sources.Count;
            var count = _store.ImportJson(dlg.FileName);
            _store.Save();
            LimitEnabledIfHuge(start, count);
            SourceList.Items.Refresh();
            RefreshSummary();
            SourcesChanged?.Invoke();
            StatusText.Text = $"导入完成：新增 {count} 个书源";
            if (count == 0)
                MessageBox.Show(Window.GetWindow(this)!, "没有解析到新的书源。请确认是 Legado / 阅读 3.0 书源格式。",
                    "墨阅", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "导入失败：" + ex.Message;
            MessageBox.Show(Window.GetWindow(this)!, "导入失败：" + ex.Message, "墨阅",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportLegacy_Click(object sender, RoutedEventArgs e)
    {
        var candidates = new List<string>();

        // 1) 程序所在目录及逐级上级目录（把 booksources.json 放在 exe 旁边即可）
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            foreach (var name in new[] { "booksources.json", "书源527.json", "sources.json" })
                candidates.Add(Path.Combine(dir.FullName, name));
            dir = dir.Parent;
        }

        // 2) 旧版 xxydq（有就顺手导入，没有也不影响）
        candidates.Add(@"D:\MyApp\xxydq\booksources.json");
        candidates.Add(@"D:\MyApp\xxydq\downloads\书源527.json");
        candidates.Add(@"D:\MyApp\Novel_Reader\booksources.json");
        candidates.Add(@"D:\MyApp\Novel_Reader\书源527.json");

        // 3) 下载目录
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        candidates.Add(Path.Combine(downloads, "booksources.json"));
        candidates.Add(Path.Combine(downloads, "书源527.json"));

        var path = candidates.FirstOrDefault(File.Exists);
        if (path == null)
        {
            var result = MessageBox.Show(Window.GetWindow(this)!,
                "没有找到书源文件。\n\n可以：\n· 点「获取书源」到书院仓库下载 JSON；\n· 或把 booksources.json 放到程序同目录后再点一次；\n· 或手动点「导入书源」选择文件。\n\n现在打开书源下载页？",
                "墨阅", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (result == MessageBoxResult.Yes) OpenSourceRepo();
            return;
        }

        try
        {
            var start = _store.Sources.Count;
            var count = _store.ImportJson(path);
            _store.Save();
            LimitEnabledIfHuge(start, count);
            SourceList.Items.Refresh();
            RefreshSummary();
            SourcesChanged?.Invoke();
            StatusText.Text = count == 0
                ? $"没有新增书源（{path} 里的源已在列表中）"
                : $"已从 {path} 导入 {count} 个书源";
        }
        catch (Exception ex)
        {
            StatusText.Text = "导入失败：" + ex.Message;
            MessageBox.Show(Window.GetWindow(this)!, "导入失败：" + ex.Message, "墨阅",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void GetSources_Click(object sender, RoutedEventArgs e) => OpenSourceRepo();

    private static void OpenSourceRepo()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://www.yckceo.com/",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法打开浏览器：" + ex.Message, "墨阅", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>批量导入几百个源时，默认只启用前 30 个，避免一次搜索等十几分钟。</summary>
    private void LimitEnabledIfHuge(int startIndex, int added)
    {
        if (added < 80) return;
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            $"本次导入了 {added} 个书源。\n全部启用会让每次在线搜索等待很久（每个源最多 22 秒）。\n\n是否只启用前 30 个？其余可在列表里检测后手动启用。",
            "墨阅", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        int i = 0;
        for (int k = startIndex; k < _store.Sources.Count; k++, i++)
            _store.Sources[k].Enabled = i < 30;
        _store.Save();
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出书源",
            Filter = "书源 JSON (*.json)|*.json",
            FileName = "sources-export.json"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var file = new BookSourceFile { Sources = _store.Sources.ToList() };
            Json.Save(dlg.FileName, file);
            StatusText.Text = $"已导出 {file.Sources.Count} 个书源";
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.Message;
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BookSource source }) return;
        if (MessageBox.Show(Window.GetWindow(this)!, $"删除书源「{source.DisplayName}」？", "墨阅",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        _store.Sources.Remove(source);
        _store.Save();
        RefreshSummary();
        SourcesChanged?.Invoke();
    }

    private async void TestOne_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BookSource source } || _testing) return;

        _testing = true;
        StatusText.Text = $"正在检测「{source.DisplayName}」…";
        try
        {
            var result = await SourceClient.Shared.TestAsync(source, CancellationToken.None);
            source.LastCheck = DateTime.Now;
            source.LastCheckResult = result.ShortStatus;
            _store.Save();
            SourceList.Items.Refresh();
            StatusText.Text = $"「{source.DisplayName}」：{result.Message}";
        }
        catch (Exception ex)
        {
            source.LastCheck = DateTime.Now;
            source.LastCheckResult = "检测异常(需人工)";
            StatusText.Text = "检测失败：" + ex.Message;
            SourceList.Items.Refresh();
        }
        finally
        {
            _testing = false;
        }
    }

    private void Cleanup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SourceCleanupWindow(_store.Sources) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || dialog.Selected.Count == 0) return;

        var removed = _store.RemoveWithBackup(dialog.Selected);
        SourceList.Items.Refresh();
        RefreshSummary();
        SourcesChanged?.Invoke();
        StatusText.Text = removed > 0
            ? $"已清理 {removed} 个书源（已备份，可恢复）"
            : "清理未执行：备份写入失败，书源未改动";
    }

    private void RestoreLastDeleted_Click(object sender, RoutedEventArgs e)
    {
        if (!_store.HasLastDeleted)
        {
            StatusText.Text = "没有可恢复的上次清理记录";
            return;
        }

        var answer = MessageBox.Show(Window.GetWindow(this)!,
            "恢复上一次批量清理的书源？重复的书源会自动跳过。",
            "墨阅 · 恢复书源", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var added = _store.RestoreLastDeleted();
        SourceList.Items.Refresh();
        RefreshSummary();
        SourcesChanged?.Invoke();
        StatusText.Text = added > 0 ? $"已恢复 {added} 个书源" : "上次清理的书源已存在，无需恢复";
    }

    private async void Test_Click(object sender, RoutedEventArgs e)    {
        if (_testing) return;

        var targets = _store.Sources.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.SearchUrl)).ToList();
        if (targets.Count == 0)
        {
            StatusText.Text = "没有可检测的书源";
            return;
        }

        _testing = true;
        TestButton.IsEnabled = false;
        TestProgress.Visibility = Visibility.Visible;
        TestProgress.Maximum = targets.Count;
        TestProgress.Value = 0;
        int done = 0, okCount = 0, manualCount = 0;

        var sem = new SemaphoreSlim(4);
        var tasks = targets.Select(async source =>
        {
            await sem.WaitAsync();
            try
            {
                var result = await SourceClient.Shared.TestAsync(source, CancellationToken.None);
                source.LastCheck = DateTime.Now;
                source.LastCheckResult = result.ShortStatus;
                if (result.Ok) Interlocked.Increment(ref okCount);
                else Interlocked.Increment(ref manualCount);
                if (!result.Ok) App.Log($"书源需人工确认 {source.DisplayName}: {result.Stage} / {result.Message}");
            }
            catch { }
            finally
            {
                sem.Release();
                var finished = Interlocked.Increment(ref done);
                await Dispatcher.InvokeAsync(() =>
                {
                    TestProgress.Value = finished;
                    StatusText.Text = $"正在检测 {finished}/{targets.Count} · 完整可用 {okCount} · 需人工 {manualCount}";
                });
            }
        });

        await Task.WhenAll(tasks);

        _store.Save();
        SourceList.Items.Refresh();
        TestProgress.Visibility = Visibility.Collapsed;
        TestButton.IsEnabled = true;
        _testing = false;
        StatusText.Text = $"检测完成：{targets.Count} 个书源，完整可用 {okCount} 个，需人工确认 {manualCount} 个（不会自动删除）";
    }
}

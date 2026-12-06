using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NovelReader.Models;
using NovelReader.Services;
using NovelReader.Services.Source;

namespace NovelReader.Views;

public partial class BookshelfView : UserControl
{
    public event Action<Book, int, bool>? OpenBookRequested;
    public event Action? SearchRequested;

    private string _group = "全部";
    private string _query = "";
    private bool _ready;

    public BookshelfView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_ready) return;
            _ready = true;
            SortBox.SelectedIndex = Math.Clamp(App.Settings.LibrarySort, 0, 2);
            Refresh();
        };
    }

    public void Refresh()
    {
        BuildChips();
        ApplyFilter();
    }

    private void BuildChips()
    {
        ChipsPanel.Children.Clear();
        var groups = new List<string> { "全部" };
        groups.AddRange(Library.Current.Books
            .Select(b => string.IsNullOrWhiteSpace(b.Group) ? "未分组" : b.Group)
            .Distinct().OrderBy(x => x));

        if (!groups.Contains(_group)) _group = "全部";

        foreach (var g in groups)
        {
            var chip = new RadioButton
            {
                Content = g,
                Style = (Style)FindResource("Chip"),
                GroupName = "ShelfGroup",
                IsChecked = g == _group
            };
            chip.Checked += (_, _) =>
            {
                _group = g;
                ApplyFilter();
            };
            ChipsPanel.Children.Add(chip);
        }
    }

    private void ApplyFilter()
    {
        IEnumerable<Book> books = Library.Current.Books;

        if (_group != "全部")
            books = books.Where(b => (string.IsNullOrWhiteSpace(b.Group) ? "未分组" : b.Group) == _group);

        if (!string.IsNullOrWhiteSpace(_query))
            books = books.Where(b =>
                (b.Title ?? "").Contains(_query, StringComparison.OrdinalIgnoreCase) ||
                (b.Author ?? "").Contains(_query, StringComparison.OrdinalIgnoreCase));

        books = App.Settings.LibrarySort switch
        {
            1 => books.OrderByDescending(b => b.CreatedAt),
            2 => books.OrderBy(b => b.Title, StringComparer.CurrentCulture),
            _ => books.OrderByDescending(b => b.LastReadAt)
        };

        var list = books.ToList();
        BooksList.ItemsSource = list;

        var all = Library.Current.Books.Count;
        EmptyPanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BooksList.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        if (all == 0)
        {
            EmptyTitle.Text = "书架还空着";
            EmptyHint.Text = "导入本地小说，或去在线书城找几本书吧";
        }
        else
        {
            EmptyTitle.Text = "没有找到匹配的书";
            EmptyHint.Text = "换个关键词，或切换分组看看";
        }

        var last = Library.Current.Books.OrderByDescending(b => b.LastReadAt).FirstOrDefault();
        SubText.Text = all == 0
            ? "支持 TXT / EPUB / HTML / Markdown，自动识别 GBK、UTF-8 等编码"
            : $"共 {all} 本 · {Library.Current.TotalChapters} 章 · {Library.Current.TotalWords / 10000.0:0.#} 万字" +
              (last != null && last.LastReadAt > DateTime.MinValue ? $" · 最近在读《{last.Title}》" : "");
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        _query = SearchBox.Text.Trim();
        ApplyFilter();
    }

    private void Sort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        App.Settings.LibrarySort = Math.Max(0, SortBox.SelectedIndex);
        SettingsStore.Save(App.Settings);
        ApplyFilter();
    }

    private void Import_Click(object sender, RoutedEventArgs e) => MainWindow.Instance?.ImportBooksInteractive();

    private void AddUrl_Click(object sender, RoutedEventArgs e)
    {
        if (Library.Current.Books.Count == 0 && BookSourceStore.Current.Sources.Count == 0)
        {
            MessageBox.Show("还没有书源。请先到「书源管理」导入书源，再添加在线书链接。",
                "墨阅", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new AddOnlineWindow { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || dlg.AddedBook == null) return;

        Refresh();
        OpenBookRequested?.Invoke(dlg.AddedBook, 0, false);
    }

    private void SearchOnline_Click(object sender, RoutedEventArgs e) => SearchRequested?.Invoke();

    private void Book_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1) return;
        if (sender is FrameworkElement { Tag: Book book })
            OpenBookRequested?.Invoke(book, book.LastChapterIndex, false);
    }

    private void MenuRead_Click(object sender, RoutedEventArgs e)
        => WithBook(sender, b => OpenBookRequested?.Invoke(b, b.LastChapterIndex, false));

    private void MenuReadFromStart_Click(object sender, RoutedEventArgs e)
        => WithBook(sender, b => OpenBookRequested?.Invoke(b, 0, false));

    private void MenuAi_Click(object sender, RoutedEventArgs e)
        => WithBook(sender, b => OpenBookRequested?.Invoke(b, b.LastChapterIndex, true));

    private void MenuOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        WithBook(sender, b =>
        {
            try
            {
                var dir = !string.IsNullOrEmpty(b.OriginPath) && File.Exists(b.OriginPath)
                    ? Path.GetDirectoryName(b.OriginPath)
                    : AppPaths.BookDir(b.Id);
                if (!string.IsNullOrEmpty(dir)) System.Diagnostics.Process.Start("explorer.exe", dir);
            }
            catch { }
        });
    }

    private void MenuRemove_Click(object sender, RoutedEventArgs e)
    {
        WithBook(sender, b =>
        {
            var result = MessageBox.Show(Window.GetWindow(this)!,
                $"确定要从书架移除《{b.Title}》吗？\n\n本地缓存的章节文件也会被删除（原始文件不受影响）。",
                "移除书籍", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (result != MessageBoxResult.OK) return;
            Library.Current.Remove(b);
            Refresh();
            MainWindow.Instance?.UpdateStats();
        });
    }

    private static void WithBook(object sender, Action<Book> action)
    {
        if (sender is FrameworkElement { DataContext: Book book }) action(book);
    }

    // ---------------- 导入 ----------------

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var paths = (string[])e.Data.GetData(DataFormats.FileDrop);
        ImportFiles(paths);
    }

    public async void ImportFiles(string[] paths)
    {
        var files = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
                files.AddRange(Directory.EnumerateFiles(p)
                    .Where(f => BookImporter.SupportedExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())));
            else if (File.Exists(p)) files.Add(p);
        }

        if (files.Count == 0)
        {
            MessageBox.Show(Window.GetWindow(this)!, "没有找到可导入的文件。\n支持：" + string.Join("、", BookImporter.SupportedExtensions),
                "导入", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ShowBusy(true, "正在导入", $"准备导入 {files.Count} 个文件…");
        int ok = 0, fail = 0;
        var errors = new List<string>();

        var progress = new Progress<ImportProgress>(p =>
        {
            BusyText.Text = p.Message;
            if (p.Percent is > 0 and < 100)
            {
                BusyBar.IsIndeterminate = false;
                BusyBar.Value = p.Percent;
            }
        });

        foreach (var file in files)
        {
            try
            {
                var book = await Task.Run(() => BookImporter.ImportAsync(file, progress));
                Library.Current.Add(book);
                ok++;
            }
            catch (Exception ex)
            {
                fail++;
                errors.Add(Path.GetFileName(file) + "：" + ex.Message);
            }
        }

        ShowBusy(false);
        Refresh();
        MainWindow.Instance?.UpdateStats();

        if (fail > 0)
        {
            MessageBox.Show(Window.GetWindow(this)!,
                $"成功导入 {ok} 本，失败 {fail} 本。\n\n" + string.Join("\n", errors.Take(8)),
                "导入结果", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowBusy(bool show, string title = "", string text = "")
    {
        BusyPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        BusyTitle.Text = title;
        BusyText.Text = text;
        BusyBar.IsIndeterminate = true;
        BusyBar.Value = 0;
    }
}

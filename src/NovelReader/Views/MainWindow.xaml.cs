using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using NovelReader.Models;
using NovelReader.Services;

namespace NovelReader.Views;

public partial class MainWindow : Window
{
    public static MainWindow? Instance { get; private set; }

    private BookshelfView? _shelf;
    private SearchView? _search;
    private SourcesView? _sources;
    private SettingsView? _settings;

    public MainWindow()
    {
        Instance = this;
        InitializeComponent();

        Library.Current.Load();

        Width = Math.Max(MinWidth, App.Settings.WindowWidth);
        Height = Math.Max(MinHeight, App.Settings.WindowHeight);
        if (App.Settings.WindowMaximized) WindowState = WindowState.Maximized;

        StateChanged += (_, _) => UpdateMaxGlyph();
        Closing += (_, _) =>
        {
            if (WindowState == WindowState.Normal)
            {
                App.Settings.WindowWidth = Width;
                App.Settings.WindowHeight = Height;
                App.Settings.WindowMaximized = false;
            }
            else App.Settings.WindowMaximized = true;
            SettingsStore.Save(App.Settings);
            Library.Current.Save();
        };

        Reader.CloseRequested += CloseReader;
        Reader.LibraryChanged += () => { _shelf?.Refresh(); UpdateStats(); };

        Navigate("shelf");
        UpdateThemeGlyph();
        UpdateStats();
        SourceInitialized += (_, _) => ApplyWindowChrome();
    }

    // ---------------- 窗口外观 ----------------
    private void ApplyWindowChrome()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int value = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref value, sizeof(int));
            int dark = App.Settings.Theme == "Dark" ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        }
        catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        try { DragMove(); } catch { }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void UpdateMaxGlyph()
        => MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        ThemeManager.Toggle();
        UpdateThemeGlyph();
        ApplyWindowChrome();
        Reader.ApplySettings();
        _settings?.ReloadFromSettings();
    }

    private void UpdateThemeGlyph()
        => ThemeButton.Content = App.Settings.Theme == "Dark" ? "\uE706" : "\uE708";

    private void OpenDataDir_Click(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start("explorer.exe", AppPaths.DataRoot); } catch { }
    }

    // ---------------- 导航 ----------------
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender == NavShelf) Navigate("shelf");
        else if (sender == NavSearch) Navigate("search");
        else if (sender == NavSources) Navigate("sources");
        else if (sender == NavSettings) Navigate("settings");
    }

    public void Navigate(string key)
    {
        switch (key)
        {
            case "shelf":
                _shelf ??= CreateShelf();
                MainHost.Content = _shelf;
                _shelf.Refresh();
                NavShelf.IsChecked = true;
                break;
            case "search":
                _search ??= CreateSearch();
                MainHost.Content = _search;
                NavSearch.IsChecked = true;
                break;
            case "sources":
                _sources ??= CreateSources();
                MainHost.Content = _sources;
                NavSources.IsChecked = true;
                break;
            case "settings":
                _settings ??= CreateSettings();
                MainHost.Content = _settings;
                NavSettings.IsChecked = true;
                break;
        }
        UpdateStats();
    }

    private BookshelfView CreateShelf()
    {
        var v = new BookshelfView();
        v.OpenBookRequested += (book, chapter, ai) => OpenBook(book, chapter, ai);
        v.SearchRequested += () => Navigate("search");
        return v;
    }

    private SearchView CreateSearch()
    {
        var v = new SearchView();
        v.BookImported += book =>
        {
            _shelf?.Refresh();
            UpdateStats();
            Navigate("shelf");
            OpenBook(book, 0, false);
        };
        v.SourcesRequested += () => Navigate("sources");
        return v;
    }

    private SourcesView CreateSources()
    {
        var v = new SourcesView();
        v.SourcesChanged += () => { _search?.ReloadSources(); UpdateStats(); };
        return v;
    }

    private SettingsView CreateSettings()
    {
        var v = new SettingsView();
        v.SettingsChanged += () => { Reader.ApplySettings(); UpdateThemeGlyph(); ApplyWindowChrome(); };
        return v;
    }

    public void UpdateStats()
    {
        if (StatsText == null) return;
        var lib = Library.Current;
        var words = lib.TotalWords / 10000.0;
        StatsText.Text = $"{lib.Books.Count} 本藏书 · {lib.TotalChapters} 章\n{words:0.#} 万字 · {SourceStoreCount()} 个书源\n数据保存在本地";
    }

    private static int SourceStoreCount() => Services.Source.BookSourceStore.Current.Sources.Count(s => s.Enabled);

    // ---------------- 阅读 ----------------
    public void OpenBook(Book book, int chapterIndex = -1, bool openAi = false)
    {
        try
        {
            Reader.Open(book, chapterIndex >= 0 ? chapterIndex : book.LastChapterIndex, openAi);
            ReaderLayer.Visibility = Visibility.Visible;
            var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130));
            ReaderLayer.BeginAnimation(OpacityProperty, anim);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "打开书籍失败：" + ex.Message, "墨阅", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CloseReader()
    {
        var anim = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(110));
        anim.Completed += (_, _) => ReaderLayer.Visibility = Visibility.Collapsed;
        ReaderLayer.BeginAnimation(OpacityProperty, anim);
        _shelf?.Refresh();
        UpdateStats();
    }

    // ---------------- 导入 ----------------
    public void OpenLocalFile(string path)
    {
        _shelf ??= CreateShelf();
        _shelf.ImportFiles(new[] { path });
    }

    public void ImportBooksInteractive()
    {
        var dlg = new OpenFileDialog
        {
            Title = "导入小说",
            Filter = "小说文件|*.txt;*.epub;*.html;*.htm;*.md|所有文件|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true)
        {
            _shelf ??= CreateShelf();
            _shelf.ImportFiles(dlg.FileNames);
        }
    }
}

using System.Windows;
using System.Windows.Input;
using NovelReader.Models;
using NovelReader.Services;
using NovelReader.Services.Source;

namespace NovelReader.Views;

public partial class AddOnlineWindow : Window
{
    private readonly List<BookSource> _sources;
    private bool _busy;

    public Book? AddedBook { get; private set; }

    public AddOnlineWindow()
    {
        InitializeComponent();
        _sources = BookSourceStore.Current.Sources
            .Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Url))
            .OrderBy(s => s.DisplayName)
            .ToList();
        SourceBox.ItemsSource = _sources;
        if (_sources.Count > 0) SourceBox.SelectedIndex = 0;
        else
        {
            StatusText.Text = "没有启用的书源，也可以直接用通用网页解析添加。";
        }
        GenericSwitch.IsChecked = true;
        ApplyGenericMode();
        Loaded += (_, _) => UrlBox.Focus();
    }

    private void GenericSwitch_Changed(object sender, RoutedEventArgs e) => ApplyGenericMode();

    private void ApplyGenericMode()
    {
        if (SourceBox == null || SourceHint == null) return;
        bool generic = GenericSwitch.IsChecked == true;
        SourceBox.IsEnabled = !generic;
        if (generic)
        {
            SourceHint.Text = _sources.Count == 0
                ? "未启用书源，使用通用网页解析"
                : "通用解析：自动识别书名、目录和正文";
        }
        else
        {
            SourceHint.Text = "选择要使用的书源";
        }
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UrlBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (GenericSwitch.IsChecked == true)
        {
            SourceHint.Text = _sources.Count == 0
                ? "未启用书源，使用通用网页解析"
                : "通用解析：自动识别书名、目录和正文";
            return;
        }
        if (_sources.Count == 0)
        {
            SourceHint.Text = "没有启用书源，请勾选通用网页解析";
            return;
        }
        var text = UrlBox.Text.Trim();
        if (!Uri.TryCreate(text.StartsWith("http") ? text : "https://" + text, UriKind.Absolute, out var uri))
            return;
        var host = uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
        var match = _sources.FirstOrDefault(s =>
            Uri.TryCreate(s.Url, UriKind.Absolute, out var su) &&
            su.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase) == host);
        if (match != null && !ReferenceEquals(SourceBox.SelectedItem, match))
            SourceBox.SelectedItem = match;
        SourceHint.Text = match == null ? "没有匹配到同域名书源，可手动选择" : "已按域名匹配书源";
    }

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        bool generic = GenericSwitch.IsChecked == true;
        BookSource? source = null;
        if (!generic)
        {
            source = SourceBox.SelectedItem as BookSource;
            if (source == null)
            {
                StatusText.Text = "请选择书源，或勾选「通用网页解析」。";
                return;
            }
        }

        _busy = true;
        AddButton.IsEnabled = false;
        StatusText.Text = generic ? "正在识别网页结构、抓取目录…" : "正在读取详情与目录…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = generic
                ? await OnlineBookService.AddGenericAsync(UrlBox.Text, cts.Token)
                : await OnlineBookService.AddAsync(source!, UrlBox.Text, cts.Token);
            AddedBook = result.Book;
            if (!result.IsNew)
                StatusText.Text = "这本书已在书架，直接打开。";
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "解析超时。请检查网络，或换一个链接/书源再试。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "添加失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
            AddButton.IsEnabled = true;
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using NovelReader.Models;

namespace NovelReader.Views;

public partial class SourceCleanupWindow : Window
{
    private sealed class Category
    {
        public required string Name { get; init; }
        public required List<BookSource> Items { get; init; }
        public required CheckBox Box { get; init; }
    }

    private readonly List<Category> _categories = new();
    private bool _updatingSelectAll;

    public List<BookSource> Selected { get; } = new();

    public SourceCleanupWindow(IEnumerable<BookSource> sources)
    {
        InitializeComponent();
        BuildCategories(sources);

        // 只默认勾选最可能是失效源的两类；“需人工/未检测”让用户自己决定。
        var defaults = new HashSet<string>(StringComparer.Ordinal) { "搜索未通过", "检测异常" };
        foreach (var c in _categories)
            c.Box.IsChecked = defaults.Contains(c.Name);

        RefreshSelectAllState();
    }

    private void BuildCategories(IEnumerable<BookSource> sources)
    {
        var groups = sources
            .Select(s => (Source: s, Key: CategoryOf(s)))
            .Where(x => x.Key != null)
            .GroupBy(x => x.Key!)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Source).ToList());

        foreach (var name in new[]
                 {
                     "搜索未通过", "详情未通过", "目录未通过", "正文未通过",
                     "超时", "检测异常", "未检测/旧检测"
                 })
        {
            if (!groups.TryGetValue(name, out var items) || items.Count == 0) continue;

            var box = new CheckBox
            {
                Content = $"{name}（{items.Count} 个）",
                FontSize = 13,
                Margin = new Thickness(2, 5, 2, 5)
            };
            box.Checked += (_, _) => RefreshSelectAllState();
            box.Unchecked += (_, _) => RefreshSelectAllState();
            CategoryPanel.Children.Add(box);
            _categories.Add(new Category { Name = name, Items = items, Box = box });
        }

        if (_categories.Count == 0)
        {
            CategoryPanel.Children.Add(new TextBlock
            {
                Text = "没有可清理的“未通过/需人工”书源。",
                FontSize = 13,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(2, 8, 2, 8)
            });
        }
    }

    private static string? CategoryOf(BookSource source)
    {
        var status = (source.LastCheckResult ?? "").Trim();
        if (status.StartsWith("搜索未通过", StringComparison.Ordinal)) return "搜索未通过";
        if (status.StartsWith("详情未通过", StringComparison.Ordinal)) return "详情未通过";
        if (status.StartsWith("目录未通过", StringComparison.Ordinal)) return "目录未通过";
        if (status.StartsWith("正文未通过", StringComparison.Ordinal)) return "正文未通过";
        if (status.StartsWith("超时", StringComparison.Ordinal)) return "超时";
        if (status.StartsWith("检测异常", StringComparison.Ordinal)) return "检测异常";
        if (status.Length == 0 || status is "不可用" or "检测失败" or "旧检测(需重测)" or "未检测")
            return "未检测/旧检测";
        return null;
    }

    private void SelectAll_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingSelectAll) return;

        bool check = SelectAllBox.IsChecked == true;
        if (SelectAllBox.IsChecked == null) return;
        _updatingSelectAll = true;
        foreach (var c in _categories) c.Box.IsChecked = check;
        _updatingSelectAll = false;
        RefreshSelectAllState();
    }

    private void RefreshSelectAllState()
    {
        if (_categories.Count == 0) return;

        _updatingSelectAll = true;
        bool all = _categories.All(c => c.Box.IsChecked == true);
        bool none = _categories.All(c => c.Box.IsChecked != true);
        SelectAllBox.IsChecked = all ? true : none ? false : null;
        _updatingSelectAll = false;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        Selected.Clear();
        foreach (var c in _categories.Where(c => c.Box.IsChecked == true))
            Selected.AddRange(c.Items);

        Selected.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCulture));
        if (Selected.Count == 0)
        {
            MessageBox.Show(this, "请至少勾选一个类别。", "墨阅", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DialogResult = true;
    }
}

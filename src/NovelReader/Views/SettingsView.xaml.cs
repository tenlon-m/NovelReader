using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using NovelReader.Models;
using NovelReader.Services;
using NovelReader.Services.Ai;

namespace NovelReader.Views;

public partial class SettingsView : UserControl
{
    public event Action? SettingsChanged;

    private static readonly AiClient Ai = new();
    private bool _loading;
    private AiProfile? _currentProfile;

    public SettingsView()
    {
        InitializeComponent();
        Loaded += (_, _) => ReloadFromSettings();
    }

    public void ReloadFromSettings()
    {
        _loading = true;
        var s = App.Settings;

        ThemeBox.SelectedIndex = s.Theme == "Dark" ? 1 : 0;
        PaperBox.SelectedIndex = s.ReadingTheme switch
        {
            "米黄" => 1,
            "豆沙绿" => 2,
            "夜间" => 3,
            _ => 0
        };

        FontBox.Text = s.FontFamily;
        FontSizeSlider.Value = Math.Clamp(s.FontSize, 13, 34);
        LineHeightSlider.Value = Math.Clamp(s.LineHeight, 1.3, 2.6);
        PageWidthSlider.Value = Math.Clamp(s.PageWidth, 560, 1020);
        IndentBox.IsChecked = s.Indent;
        AutoNextBox.IsChecked = s.AutoNextChapter;

        TimeoutBox.Text = s.TimeoutSeconds.ToString();
        RetriesBox.Text = s.Retries.ToString();
        ConcurrencyBox.Text = s.Concurrency.ToString();

        RebindProfiles();
        UpdateValueTexts();

        DataPathText.Text = "数据目录：" + AppPaths.DataRoot;
        DataStatsText.Text = $"书架 {Library.Current.Books.Count} 本 · {Library.Current.TotalChapters} 章 · 约 {Library.Current.TotalWords / 10000.0:F1} 万字";

        _loading = false;
    }

    private void RebindProfiles()
    {
        var s = App.Settings;
        ProfileBox.ItemsSource = null;
        ProfileBox.ItemsSource = s.AiProfiles;
        var active = s.AiProfiles.FirstOrDefault(p => p.Name == s.ActiveAi) ?? s.AiProfiles.FirstOrDefault();
        ProfileBox.SelectedItem = active;
        LoadProfile(active);
    }

    private void LoadProfile(AiProfile? p)
    {
        if (p == null) return;
        _currentProfile = p;
        AiNameBox.Text = p.Name;
        ProviderBox.SelectedIndex = p.Provider == "openai" ? 1 : 0;
        BaseUrlBox.Text = p.BaseUrl;
        ApiKeyBox.Password = p.ApiKey;
        ModelBox.Text = p.Model;
        TemperatureSlider.Value = Math.Clamp(p.Temperature, 0, 1.5);
        MaxTokensBox.Text = p.MaxTokens.ToString();
        ContextCharsBox.Text = p.ContextChars.ToString();
        TemperatureText.Text = p.Temperature.ToString("0.0");
        AiStatusText.Text = "";
    }

    private void CommitProfile()
    {
        if (_currentProfile == null) return;
        var p = _currentProfile;
        var name = AiNameBox.Text.Trim();
        if (name.Length > 0) p.Name = name;
        p.Provider = ProviderBox.SelectedIndex == 1 ? "openai" : "ollama";
        p.BaseUrl = BaseUrlBox.Text.Trim();
        p.ApiKey = ApiKeyBox.Password;
        p.Model = ModelBox.Text.Trim();
        p.Temperature = Math.Round(TemperatureSlider.Value, 2);
        p.MaxTokens = ParseInt(MaxTokensBox.Text, p.MaxTokens, 64, 64000);
        p.ContextChars = ParseInt(ContextCharsBox.Text, p.ContextChars, 1000, 200000);
    }

    private AiProfile BuildTempProfile()
    {
        var p = (_currentProfile?.Clone()) ?? new AiProfile();
        p.Name = AiNameBox.Text.Trim().Length > 0 ? AiNameBox.Text.Trim() : p.Name;
        p.Provider = ProviderBox.SelectedIndex == 1 ? "openai" : "ollama";
        p.BaseUrl = BaseUrlBox.Text.Trim();
        p.ApiKey = ApiKeyBox.Password;
        p.Model = ModelBox.Text.Trim();
        p.Temperature = Math.Round(TemperatureSlider.Value, 2);
        p.MaxTokens = ParseInt(MaxTokensBox.Text, p.MaxTokens, 64, 64000);
        p.ContextChars = ParseInt(ContextCharsBox.Text, p.ContextChars, 1000, 200000);
        return p;
    }

    private static int ParseInt(string text, int fallback, int min, int max)
        => int.TryParse(text.Trim(), out var v) ? Math.Clamp(v, min, max) : fallback;

    // ================= 外观 =================

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var theme = ThemeBox.SelectedIndex == 1 ? "Dark" : "Light";
        if (App.Settings.Theme == theme) return;
        App.Settings.Theme = theme;
        ThemeManager.Apply(theme);
        SettingsStore.Save(App.Settings);
        SettingsChanged?.Invoke();
    }

    private void FontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (FontSizeText != null) FontSizeText.Text = $"{e.NewValue:0} px";
    }

    private void LineHeightSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LineHeightText != null) LineHeightText.Text = $"{e.NewValue:0.00} 倍";
    }

    private void PageWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PageWidthText != null) PageWidthText.Text = $"{e.NewValue:0} px";
    }

    private void TemperatureSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TemperatureText != null) TemperatureText.Text = e.NewValue.ToString("0.0");
    }

    private void UpdateValueTexts()
    {
        FontSizeText.Text = $"{FontSizeSlider.Value:0} px";
        LineHeightText.Text = $"{LineHeightSlider.Value:0.00} 倍";
        PageWidthText.Text = $"{PageWidthSlider.Value:0} px";
        TemperatureText.Text = TemperatureSlider.Value.ToString("0.0");
    }

    // ================= 保存 =================

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        CommitProfile();

        var s = App.Settings;
        s.Theme = ThemeBox.SelectedIndex == 1 ? "Dark" : "Light";
        s.ReadingTheme = PaperBox.SelectedIndex switch
        {
            1 => "米黄",
            2 => "豆沙绿",
            3 => "夜间",
            _ => "纸白"
        };
        s.FontFamily = string.IsNullOrWhiteSpace(FontBox.Text) ? "Microsoft YaHei UI" : FontBox.Text.Trim();
        s.FontSize = Math.Round(FontSizeSlider.Value);
        s.LineHeight = Math.Round(LineHeightSlider.Value, 2);
        s.PageWidth = Math.Round(PageWidthSlider.Value);
        s.Indent = IndentBox.IsChecked == true;
        s.AutoNextChapter = AutoNextBox.IsChecked == true;

        s.TimeoutSeconds = ParseInt(TimeoutBox.Text, s.TimeoutSeconds, 5, 180);
        s.Retries = ParseInt(RetriesBox.Text, s.Retries, 0, 10);
        s.Concurrency = ParseInt(ConcurrencyBox.Text, s.Concurrency, 1, 16);

        if (_currentProfile != null) s.ActiveAi = _currentProfile.Name;

        ThemeManager.Apply(s.Theme);
        SettingsStore.Save(s);
        SettingsChanged?.Invoke();
        SaveHint.Text = "已保存 " + DateTime.Now.ToString("HH:mm:ss");
    }

    // ================= AI 配置 =================

    private void ProfileBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ReferenceEquals(ProfileBox.SelectedItem, _currentProfile)) return;
        CommitProfile();
        LoadProfile(ProfileBox.SelectedItem as AiProfile);
    }

    private void ApplyProfile_Click(object sender, RoutedEventArgs e)
    {
        CommitProfile();
        if (_currentProfile != null)
        {
            App.Settings.ActiveAi = _currentProfile.Name;
            ProfileBox.Items.Refresh();
        }
        SettingsStore.Save(App.Settings);
        SettingsChanged?.Invoke();
        AiStatusText.Text = "已应用，阅读页将使用该模型";
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        CommitProfile();
        var s = App.Settings;
        var profile = new AiProfile
        {
            Name = "新配置 " + (s.AiProfiles.Count + 1),
            Provider = "ollama",
            BaseUrl = "http://127.0.0.1:11434",
            Model = "qwen3:4b"
        };
        s.AiProfiles.Add(profile);
        RebindProfiles();
        ProfileBox.SelectedItem = profile;
        AiStatusText.Text = "已新增配置，填写后点「应用此配置」";
    }

    private void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProfile == null) return;
        var s = App.Settings;
        if (s.AiProfiles.Count <= 1)
        {
            AiStatusText.Text = "至少保留一个模型配置";
            return;
        }
        if (MessageBox.Show(Window.GetWindow(this)!, $"删除配置「{_currentProfile.Name}」？", "墨阅",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        s.AiProfiles.Remove(_currentProfile);
        _currentProfile = null;
        if (!s.AiProfiles.Any(p => p.Name == s.ActiveAi)) s.ActiveAi = s.AiProfiles[0].Name;
        RebindProfiles();
        SettingsStore.Save(s);
        SettingsChanged?.Invoke();
    }

    private void ResetProfiles_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this)!, "恢复为内置的默认模型配置？当前自定义配置会被覆盖。", "墨阅",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        App.Settings.AiProfiles = AppSettings.DefaultProfiles();
        App.Settings.ActiveAi = App.Settings.AiProfiles[0].Name;
        _currentProfile = null;
        RebindProfiles();
        SettingsStore.Save(App.Settings);
        SettingsChanged?.Invoke();
        AiStatusText.Text = "已恢复默认配置";
    }

    private async void FetchModels_Click(object sender, RoutedEventArgs e)
    {
        var temp = BuildTempProfile();
        AiStatusText.Text = "正在获取模型列表…";
        try
        {
            var models = await Ai.GetModelsAsync(temp, CancellationToken.None);
            ModelBox.ItemsSource = models;
            AiStatusText.Text = models.Count == 0 ? "没有取到模型，请检查服务地址" : $"取到 {models.Count} 个模型";
        }
        catch (Exception ex)
        {
            AiStatusText.Text = "获取失败：" + ex.Message;
        }
    }

    private async void TestAi_Click(object sender, RoutedEventArgs e)
    {
        var temp = BuildTempProfile();
        AiStatusText.Text = "正在测试…";
        try
        {
            var (ok, message) = await Ai.TestAsync(temp, CancellationToken.None);
            AiStatusText.Text = (ok ? "连接正常：" : "连接失败：") + message;
        }
        catch (Exception ex)
        {
            AiStatusText.Text = "连接失败：" + ex.Message;
        }
    }

    // ================= 数据 =================

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = AppPaths.DataRoot, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this)!, ex.Message, "墨阅");
        }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        var file = Path.Combine(AppPaths.LogsDir, "error.log");
        if (!File.Exists(file))
        {
            MessageBox.Show(Window.GetWindow(this)!, "还没有错误日志。", "墨阅");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = file, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this)!, ex.Message, "墨阅");
        }
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.SearchHistory.Clear();
        SettingsStore.Save(App.Settings);
        SaveHint.Text = "搜索历史已清空";
    }
}

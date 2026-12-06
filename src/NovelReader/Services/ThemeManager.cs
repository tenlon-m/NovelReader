using System.Windows;
using NovelReader.Services.Tts;

namespace NovelReader.Services;

public static class ThemeManager
{
    public static bool IsDark => App.Settings.Theme == "Dark";

    public static void Apply(string theme)
    {
        var app = Application.Current;
        if (app == null) return;
        var dicts = app.Resources.MergedDictionaries;
        var newDict = new ResourceDictionary
        {
            Source = new Uri(theme == "Dark" ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative)
        };
        // 主题字典始终位于最后（Controls 在前）
        if (dicts.Count > 1) dicts[dicts.Count - 1] = newDict;
        else dicts.Add(newDict);
    }

    public static void Toggle()
    {
        App.Settings.Theme = IsDark ? "Light" : "Dark";
        Apply(App.Settings.Theme);
        SettingsStore.Save(App.Settings);
    }
}

public static class SettingsStore
{
    public static Models.AppSettings Load()
    {
        var s = Json.Load<Models.AppSettings>(AppPaths.SettingsFile) ?? new Models.AppSettings();
        if (s.AiProfiles == null || s.AiProfiles.Count == 0)
            s.AiProfiles = Models.AppSettings.DefaultProfiles();
        if (string.IsNullOrEmpty(s.ActiveAi) || s.AiProfiles.All(p => p.Name != s.ActiveAi))
            s.ActiveAi = s.AiProfiles[0].Name;
        if (s.FontSize < 10 || s.FontSize > 48) s.FontSize = 18;
        if (s.Concurrency < 1 || s.Concurrency > 16) s.Concurrency = 4;
        if (string.IsNullOrWhiteSpace(s.TtsVoice)) s.TtsVoice = TtsVoiceCatalog.DefaultNarrator;
        if (s.TtsVoice.StartsWith("SAPI:", StringComparison.OrdinalIgnoreCase))
            s.TtsVoice = "sapi:" + s.TtsVoice[5..];
        if (!TtsVoiceCatalog.Options.Any(v => string.Equals(v.Id, s.TtsVoice, StringComparison.OrdinalIgnoreCase)))
            s.TtsVoice = TtsVoiceCatalog.DefaultNarrator;
        if (s.TtsRate < 0.5 || s.TtsRate > 3.0) s.TtsRate = 1.0;
        return s;
    }

    public static void Save(Models.AppSettings settings)
    {
        try { Json.Save(AppPaths.SettingsFile, settings); } catch { }
    }
}

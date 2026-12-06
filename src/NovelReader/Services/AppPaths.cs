using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NovelReader.Services;

public static class AppPaths
{
    public static string DataRoot { get; }
    public static string BooksDir => Path.Combine(DataRoot, "books");
    public static string CoversDir => Path.Combine(DataRoot, "covers");
    public static string CacheDir => Path.Combine(DataRoot, "cache");
    public static string LogsDir => Path.Combine(DataRoot, "logs");
    public static string LibraryFile => Path.Combine(DataRoot, "library.json");
    public static string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public static string SourcesFile => Path.Combine(DataRoot, "sources.json");

    static AppPaths()
    {
        var exeDir = AppContext.BaseDirectory;
        var portable = Path.Combine(exeDir, "Data");
        DataRoot = CanWrite(portable) || CanWrite(exeDir) ? portable
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NovelReader");
    }

    private static bool CanWrite(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write_test");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    public static void EnsureCreated()
    {
        foreach (var dir in new[] { DataRoot, BooksDir, CoversDir, CacheDir, LogsDir })
        {
            try { Directory.CreateDirectory(dir); } catch { }
        }
    }

    public static string BookDir(string id) => Path.Combine(BooksDir, id);
    public static string ChaptersDir(string id) => Path.Combine(BooksDir, id, "chapters");
    public static string BookMetaFile(string id) => Path.Combine(BooksDir, id, "meta.json");
    public static string BookAiDir(string id) => Path.Combine(BooksDir, id, "ai");

    public static void DeleteBookFiles(string id)
    {
        try
        {
            var dir = BookDir(id);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch { }
    }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static T? Load<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path, Encoding.UTF8);
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<T>(json, Options);
        }
        catch { return null; }
    }

    public static void Save<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options), new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}

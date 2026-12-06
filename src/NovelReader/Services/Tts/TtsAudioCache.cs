using System.Security.Cryptography;

namespace NovelReader.Services.Tts;

/// <summary>TTS 音频缓存：按文本 + 音色 + 语速哈希，独立于程序体积。</summary>
public static class TtsAudioCache
{
    public static string Root => Path.Combine(AppPaths.CacheDir, "tts");

    public static string GetPath(string key, string extension)
    {
        Directory.CreateDirectory(Root);
        return Path.Combine(Root, key + extension);
    }

    public static string Hash(params string[] parts)
    {
        string raw = string.Join("\u001f", parts);
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes)[..32].ToLowerInvariant();
    }

    /// <summary>超过 500MB 时按最后访问时间清理旧缓存。</summary>
    public static void Cleanup(long maxBytes = 500L * 1024 * 1024)
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            var files = new DirectoryInfo(Root).GetFiles("*.*")
                .OrderByDescending(f => f.LastAccessTimeUtc)
                .ToList();
            long total = files.Sum(f => f.Length);
            foreach (var file in files)
            {
                if (total <= maxBytes) break;
                total -= file.Length;
                try { file.Delete(); } catch { }
            }
        }
        catch { }
    }
}

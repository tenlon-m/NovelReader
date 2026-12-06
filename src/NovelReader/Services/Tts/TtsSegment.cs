namespace NovelReader.Services.Tts;

/// <summary>一句话的朗读单元，Start/Length 对应章节正文中的原始位置。</summary>
public sealed class TtsSegment
{
    public int Index { get; init; }
    public int Start { get; init; }
    public int Length { get; init; }
    public string Text { get; init; } = "";
    public int Role { get; init; }
    public string Speaker { get; init; } = "";
    public bool IsDialogue { get; init; }

    public string DisplayRole => Role switch
    {
        0 => "旁白",
        1 => string.IsNullOrWhiteSpace(Speaker) ? "角色一" : Speaker,
        2 => string.IsNullOrWhiteSpace(Speaker) ? "角色二" : Speaker,
        3 => string.IsNullOrWhiteSpace(Speaker) ? "角色三" : Speaker,
        _ => string.IsNullOrWhiteSpace(Speaker) ? "角色四" : Speaker
    };
}

public sealed record TtsVoiceOption(string Display, string Id, bool Offline)
{
    public override string ToString() => Display;
}

public static class TtsVoiceCatalog
{
    public const string DefaultNarrator = "zh-CN-YunjianNeural";

    public static IReadOnlyList<TtsVoiceOption> Options { get; } = new List<TtsVoiceOption>
    {
        new("云健 · 男声（推荐旁白）", "zh-CN-YunjianNeural", false),
        new("晓晓 · 女声", "zh-CN-XiaoxiaoNeural", false),
        new("晓伊 · 女声", "zh-CN-XiaoyiNeural", false),
        new("云希 · 男声", "zh-CN-YunxiNeural", false),
        new("云扬 · 男声", "zh-CN-YunyangNeural", false),
        new("云夏 · 少年", "zh-CN-YunxiaNeural", false),
        new("离线 · 慧慧（女）", "sapi:Microsoft Huihui", true),
        new("离线 · 瑶瑶（女）", "sapi:Microsoft Yaoyao", true),
        new("离线 · 康康（男）", "sapi:Microsoft Kangkang", true)
    };

    private static readonly string[] DialogueVoices =
    {
        "zh-CN-XiaoxiaoNeural", "zh-CN-XiaoyiNeural",
        "zh-CN-YunxiNeural", "zh-CN-YunyangNeural", "zh-CN-YunxiaNeural"
    };

    public static string GetEdgeVoice(string narrator, int role)
    {
        if (narrator.StartsWith("sapi:", StringComparison.OrdinalIgnoreCase))
            narrator = DefaultNarrator;
        if (role <= 0) return narrator;

        var candidates = DialogueVoices.Where(v => !string.Equals(v, narrator, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length == 0) return narrator;
        return candidates[(role - 1) % candidates.Length];
    }

    public static string ResolveSapiVoice(string narrator, int role)
    {
        if (narrator.StartsWith("sapi:", StringComparison.OrdinalIgnoreCase))
        {
            string exact = narrator[5..];
            if (role <= 0) return exact;
        }

        string preferred = role switch
        {
            1 => "Yaoyao",
            2 => "Kangkang",
            3 => "Huihui",
            _ => "Yaoyao"
        };
        string[] fallbacks = { preferred, "Huihui", "Yaoyao", "Kangkang" };
        var installed = SapiTts.GetInstalledVoiceNames();
        foreach (var name in fallbacks)
        {
            var hit = installed.FirstOrDefault(v => v.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }
        return installed.FirstOrDefault() ?? "";
    }
}

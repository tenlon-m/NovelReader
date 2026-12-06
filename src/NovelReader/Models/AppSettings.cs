namespace NovelReader.Models;

public class AiProfile
{
    public string Name { get; set; } = "本地 Ollama";
    public string Provider { get; set; } = "ollama";     // openai / ollama
    public string BaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "qwen3:4b";
    public double Temperature { get; set; } = 0.6;
    public int MaxTokens { get; set; } = 1500;
    public int ContextChars { get; set; } = 12000;
    public int TimeoutSeconds { get; set; } = 180;

    public AiProfile Clone() => (AiProfile)MemberwiseClone();

    public string Display => $"{Name} · {Model}";
}

public class AppSettings
{
    // 外观
    public string Theme { get; set; } = "Light";
    public int LibrarySort { get; set; }          // 0 最近阅读 1 导入时间 2 书名
    public double WindowWidth { get; set; } = 1320;
    public double WindowHeight { get; set; } = 860;
    public bool WindowMaximized { get; set; }

    // 阅读
    public string FontFamily { get; set; } = "Microsoft YaHei UI";
    public double FontSize { get; set; } = 18;
    public double LineHeight { get; set; } = 1.9;
    public double ParagraphSpacing { get; set; } = 14;
    public double PageWidth { get; set; } = 760;
    public bool Indent { get; set; } = true;
    public string ReadingTheme { get; set; } = "纸白";
    public bool AutoNextChapter { get; set; } = true;

    // 朗读
    public string TtsVoice { get; set; } = "zh-CN-YunjianNeural";
    public double TtsRate { get; set; } = 1.0;
    public bool TtsMultiRole { get; set; } = true;
    public bool TtsFollow { get; set; } = true;

    // 网络
    public int TimeoutSeconds { get; set; } = 20;
    public int Retries { get; set; } = 2;
    public int Concurrency { get; set; } = 4;
    public string UserAgent { get; set; } =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

    // AI
    public List<AiProfile> AiProfiles { get; set; } = DefaultProfiles();
    public string ActiveAi { get; set; } = "本地 Ollama";
    public bool AiSendChapterAuto { get; set; } = true;

    // 状态
    public string LastBookId { get; set; } = "";
    public List<string> SearchHistory { get; set; } = new();

    public AiProfile GetActiveAi()
    {
        var p = AiProfiles.FirstOrDefault(x => x.Name == ActiveAi) ?? AiProfiles.FirstOrDefault();
        if (p == null)
        {
            p = DefaultProfiles()[0];
            AiProfiles.Add(p);
        }
        return p;
    }

    public static List<AiProfile> DefaultProfiles() => new()
    {
        new AiProfile { Name = "本地 Ollama", Provider = "ollama", BaseUrl = "http://127.0.0.1:11434", Model = "llama3.2:3b" },
        new AiProfile { Name = "本地 llama.cpp", Provider = "openai", BaseUrl = "http://127.0.0.1:8080/v1", Model = "local-model" },
        new AiProfile { Name = "DeepSeek", Provider = "openai", BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-chat" },
        new AiProfile { Name = "OpenAI", Provider = "openai", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o-mini" },
        new AiProfile { Name = "通义千问", Provider = "openai", BaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1", Model = "qwen-plus" }
    };
}

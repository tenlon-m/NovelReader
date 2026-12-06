using System.Runtime.CompilerServices;
using System.Text;
using NovelReader.Models;

namespace NovelReader.Services.Ai;

public static class BookAi
{
    public const string SystemPrompt =
        "你是一名专业的中文小说阅读助手，擅长精准概括情节、梳理人物关系、分析伏笔与主题。" +
        "回答使用简体中文，条理清晰，只依据提供的原文或摘要作答，不编造：" +
        "如果信息不足，请直接说明。引用原文时用【第N章 章节名】标注出处。" +
        "直接给出结论和正文，不要输出思考过程、复述任务或自我说明。";

    private static readonly AiClient Client = new();

    public static string ReadChapter(Book book, Chapter chapter, int maxChars = int.MaxValue)
    {
        try
        {
            var path = Path.Combine(AppPaths.ChaptersDir(book.Id), chapter.File);
            if (!File.Exists(path)) return "";
            var text = File.ReadAllText(path, Encoding.UTF8);
            return text.Length <= maxChars ? text : text[..maxChars];
        }
        catch { return ""; }
    }

    // ---------------- 章节解读 ----------------
    public static List<AiMessage> ChapterMessages(Book book, BookData data, int index, string task, int maxChars = 14000)
    {
        if (index < 0 || index >= data.Chapters.Count) index = 0;
        var chapter = data.Chapters[index];
        var text = ReadChapter(book, chapter, maxChars);

        var prompt = new StringBuilder();
        prompt.AppendLine($"书籍：《{book.Title}》{(string.IsNullOrWhiteSpace(book.Author) ? "" : " 作者：" + book.Author)}");
        prompt.AppendLine($"当前为第 {index + 1} 章（共 {data.Chapters.Count} 章）：{chapter.Title}");
        prompt.AppendLine();
        prompt.AppendLine("【章节原文】");
        prompt.AppendLine(text);
        prompt.AppendLine();
        prompt.AppendLine("【任务】" + task);

        return new List<AiMessage> { AiMessage.System(SystemPrompt), AiMessage.User(prompt.ToString()) };
    }

    // ---------------- 选中文字解读 ----------------
    public static List<AiMessage> SelectionMessages(Book book, string selected, string task)
    {
        var prompt = $"书籍：《{book.Title}》\n\n【选中的原文】\n{selected}\n\n【任务】{task}";
        return new List<AiMessage> { AiMessage.System(SystemPrompt), AiMessage.User(prompt) };
    }

    // ---------------- 对话问答（检索增强） ----------------
    public static List<AiMessage> AskMessages(Book book, BookData data, string question,
        IReadOnlyList<AiMessage> history, int contextChars)
    {
        var messages = new List<AiMessage> { AiMessage.System(SystemPrompt) };

        // 最近对话
        foreach (var m in history.TakeLast(6)) messages.Add(m);

        var passages = BookSearchService.Retrieve(book, data, question, 6);
        var sb = new StringBuilder();
        sb.AppendLine($"书籍：《{book.Title}》{(string.IsNullOrWhiteSpace(book.Author) ? "" : " 作者：" + book.Author)}，共 {data.Chapters.Count} 章。");

        if (!string.IsNullOrWhiteSpace(book.Intro))
            sb.AppendLine("书籍简介：" + Trim(book.Intro, 300));

        // 目录结构（帮助模型理解位置）
        if (data.Chapters.Count > 0)
        {
            var toc = string.Join(" | ", data.Chapters.Take(40).Select((c, i) => $"{i + 1}.{c.Title}"));
            if (data.Chapters.Count > 40)
                toc += " | … | " + string.Join(" | ", data.Chapters.Skip(Math.Max(0, data.Chapters.Count - 10))
                    .Select((c, i) => $"{data.Chapters.Count - 10 + i + 1}.{c.Title}"));
            sb.AppendLine("目录节选：" + Trim(toc, 1200));
        }

        if (passages.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("【检索到的相关原文】");
            int budget = Math.Max(2000, contextChars - sb.Length);
            foreach (var (chapter, excerpt, _) in passages)
            {
                if (budget <= 0) break;
                var block = $"\n（第 {chapter.Index + 1} 章 {chapter.Title}）\n{excerpt}\n";
                if (block.Length > budget) block = block[..budget];
                sb.Append(block);
                budget -= block.Length;
            }
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("【提示】未在原文中检索到与问题直接相关的段落，请基于目录与简介谨慎回答，并说明可能缺少依据。");
        }

        sb.AppendLine();
        sb.AppendLine("【用户问题】" + question);
        sb.AppendLine();
        sb.AppendLine("请依据以上原文回答；如引用原文，请标注【第N章 章节名】。答案要具体，不要泛泛而谈。");
        messages.Add(AiMessage.User(sb.ToString()));
        return messages;
    }

    // ---------------- 全书归纳（抽样 + 分段归纳 + 汇总） ----------------
    public static string? LoadCachedSummary(Book book)
    {
        try
        {
            var path = Path.Combine(AppPaths.BookAiDir(book.Id), "book-summary.md");
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
        }
        catch { return null; }
    }

    public static async IAsyncEnumerable<string> SummarizeBookAsync(Book book, BookData data, int sampleCount,
        IProgress<string>? progress, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var profile = App.Settings.GetActiveAi();
        var cacheDir = AppPaths.BookAiDir(book.Id);
        Directory.CreateDirectory(cacheDir);

        var indices = PickEvenly(data.Chapters.Count, Math.Clamp(sampleCount, 4, 60));
        var groups = indices.Chunk(4).Select(g => g.ToArray()).ToList();
        var summaries = new List<(int First, string Text)>();

        progress?.Report($"已抽取 {indices.Count} 个章节，分 {groups.Count} 段归纳…");

        for (int gi = 0; gi < groups.Count; gi++)
        {
            ct.ThrowIfCancellationRequested();
            var group = groups[gi];
            var cacheFile = Path.Combine(cacheDir, $"seg_{group[0]}_{group[^1]}_{data.Chapters.Count}.md");
            if (File.Exists(cacheFile))
            {
                summaries.Add((group[0], File.ReadAllText(cacheFile, Encoding.UTF8)));
                progress?.Report($"第 {gi + 1}/{groups.Count} 段（缓存）");
                continue;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"以下为《{book.Title}》中的部分章节原文（抽样）：");
            foreach (var idx in group)
            {
                var ch = data.Chapters[idx];
                var text = ReadChapter(book, ch, 2200);
                sb.AppendLine($"\n=== 第 {idx + 1} 章 {ch.Title} ===\n{text}");
            }
            sb.AppendLine();
            sb.AppendLine("请概括这些章节发生的主要事件、出场人物及其关系、关键线索或伏笔，200-350 字，按章节顺序叙述。");

            progress?.Report($"正在归纳第 {gi + 1}/{groups.Count} 段…");
            string summary;
            try
            {
                summary = await Client.CompleteAsync(profile,
                    new[] { AiMessage.System(SystemPrompt), AiMessage.User(sb.ToString()) }, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                summary = $"（本段归纳失败：{ex.Message}）";
            }

            if (!string.IsNullOrWhiteSpace(summary))
            {
                try { File.WriteAllText(cacheFile, summary, Encodings.Utf8NoBom); } catch { }
                summaries.Add((group[0], summary));
            }
        }

        var merged = new StringBuilder();
        foreach (var (first, text) in summaries.OrderBy(s => s.First))
        {
            merged.AppendLine($"— 第 {first + 1} 章起 —");
            merged.AppendLine(text);
            merged.AppendLine();
        }

        var finalPrompt = new StringBuilder();
        finalPrompt.AppendLine($"书籍：《{book.Title}》 作者：{book.Author}，共 {data.Chapters.Count} 章。");
        if (!string.IsNullOrWhiteSpace(book.Intro)) finalPrompt.AppendLine("简介：" + Trim(book.Intro, 500));
        finalPrompt.AppendLine();
        finalPrompt.AppendLine("【分段归纳（按章节顺序，未覆盖全部章节）】");
        finalPrompt.AppendLine(Trim(merged.ToString(), Math.Max(4000, profile.ContextChars)));
        finalPrompt.AppendLine();
        finalPrompt.AppendLine("请输出全书概览，使用小标题：");
        finalPrompt.AppendLine("1. 一句话介绍");
        finalPrompt.AppendLine("2. 主线剧情（分阶段）");
        finalPrompt.AppendLine("3. 主要人物与关系");
        finalPrompt.AppendLine("4. 世界观 / 设定 / 看点");
        finalPrompt.AppendLine("5. 风格与阅读建议（不剧透结局）");
        finalPrompt.AppendLine("说明这是基于抽样章节的归纳。600-1000 字。");

        progress?.Report("正在生成全书概览…");
        var result = new StringBuilder();
        await foreach (var token in Client.ChatStreamAsync(profile, new[]
        {
            AiMessage.System(SystemPrompt),
            AiMessage.User(finalPrompt.ToString())
        }, ct))
        {
            result.Append(token);
            yield return token;
        }

        try
        {
            File.WriteAllText(Path.Combine(cacheDir, "book-summary.md"), result.ToString(), Encodings.Utf8NoBom);
        }
        catch { }
        progress?.Report("全书概览完成");
    }

    private static List<int> PickEvenly(int total, int count)
    {
        if (total <= 0) return new List<int>();
        if (count >= total) return Enumerable.Range(0, total).ToList();
        var list = new List<int>();
        for (int i = 0; i < count; i++)
            list.Add((int)Math.Round(i * (total - 1.0) / Math.Max(1, count - 1)));
        return list.Distinct().ToList();
    }

    private static string Trim(string s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "\n…（已截断）";

    public static async Task<(bool Ok, string Message)> TestAsync(CancellationToken ct)
    {
        var profile = App.Settings.GetActiveAi();
        return await Client.TestAsync(profile, ct);
    }

    public static Task<List<string>> GetModelsAsync(CancellationToken ct)
    {
        var profile = App.Settings.GetActiveAi();
        return Client.GetModelsAsync(profile, ct);
    }
}

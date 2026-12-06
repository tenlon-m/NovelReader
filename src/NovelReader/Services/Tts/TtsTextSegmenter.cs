using System.Text.RegularExpressions;

namespace NovelReader.Services.Tts;

/// <summary>
/// 把章节正文切成适合朗读的句子，并尽量识别旁白、对话和说话人。
/// 只在本地做规则判断，不调用 AI，保证打开即用。
/// </summary>
public static class TtsTextSegmenter
{
    private static readonly Regex SpeakerRegex = new(
        @"(?<name>[\u4e00-\u9fa5]{2,4})(?=(?:[^“”「」『』]{0,10})?(?:说道|说|道|问道|问|喊道|喊|叫道|叫|答道|答|笑道|笑|低声道|低声|轻声道|轻声|冷冷道|冷冷|怒道|怒|叹道|叹|喃喃|嘀咕))",
        RegexOptions.Compiled);

    private static readonly HashSet<string> BadNames = new(StringComparer.Ordinal)
    {
        "他们", "我们", "你们", "众人", "有人", "大家", "自己", "心中", "心里",
        "声音", "一个", "两个", "这时", "此时", "然后", "只见", "不是", "没有"
    };

    private static readonly char[] Terminators = { '。', '！', '？', '!', '?', '；', ';', '…' };
    private static readonly char[] ClosingMarks = { '”', '’', '」', '』', '）', '】', '"', '\'' };
    private static readonly char[] QuoteMarks = { '“', '”', '「', '」', '『', '』', '"', '\'' };

    public static List<TtsSegment> Segment(string text, bool multiRole)
    {
        var result = new List<TtsSegment>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var speakerRoles = new Dictionary<string, int>(StringComparer.Ordinal);
        int unnamedDialogue = 0;
        int lineStart = 0;
        string lastSpeaker = "";

        foreach (var rawLine in text.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            int currentLineStart = lineStart;
            lineStart += rawLine.Length + 1;

            if (string.IsNullOrWhiteSpace(line)) continue;
            string trimmedLine = line.Trim();
            if (trimmedLine.StartsWith("（本章", StringComparison.Ordinal) ||
                trimmedLine.StartsWith("· 本章完", StringComparison.Ordinal) ||
                trimmedLine.StartsWith("正在从网络加载", StringComparison.Ordinal))
                continue;

            foreach (var (sentenceStart, sentenceLength) in SplitLine(line))
            {
                string raw = line.Substring(sentenceStart, sentenceLength);
                string trimmed = raw.Trim();
                if (trimmed.Length == 0) continue;

                bool dialogue = IsDialogue(trimmed);
                string speaker = dialogue ? ExtractSpeaker(trimmed) : "";
                if (dialogue && speaker.Length == 0)
                {
                    // 连续对话没有“某某说”时，沿用上一句说话人；没有则轮换音色。
                    speaker = lastSpeaker;
                }
                if (speaker.Length > 0) lastSpeaker = speaker;

                int role = 0;
                if (multiRole)
                {
                    if (dialogue)
                    {
                        if (speaker.Length > 0)
                        {
                            if (!speakerRoles.TryGetValue(speaker, out role))
                            {
                                role = 1 + speakerRoles.Count % 4;
                                speakerRoles[speaker] = role;
                            }
                        }
                        else
                        {
                            role = 1 + unnamedDialogue++ % 4;
                        }
                    }
                }

                string speech = CleanForSpeech(trimmed, dialogue);
                if (speech.Length == 0) continue;

                int leading = raw.Length - raw.TrimStart().Length;
                result.Add(new TtsSegment
                {
                    Index = result.Count,
                    Start = currentLineStart + sentenceStart + leading,
                    Length = trimmed.Length,
                    Text = speech,
                    Role = role,
                    Speaker = speaker,
                    IsDialogue = dialogue
                });
            }
        }

        return result;
    }

    private static IEnumerable<(int Start, int Length)> SplitLine(string line)
    {
        var pieces = new List<(int Start, int Length)>();
        int start = 0;
        int i = 0;
        while (i < line.Length)
        {
            if (Array.IndexOf(Terminators, line[i]) < 0)
            {
                i++;
                continue;
            }

            int end = i + 1;
            while (end < line.Length && (Array.IndexOf(Terminators, line[end]) >= 0 ||
                                         Array.IndexOf(ClosingMarks, line[end]) >= 0))
                end++;

            AddPiece(pieces, start, end - start, line);
            start = end;
            i = end;
        }

        if (start < line.Length) AddPiece(pieces, start, line.Length - start, line);
        return pieces;
    }

    private static void AddPiece(List<(int Start, int Length)> pieces, int start, int length, string line)
    {
        if (length <= 0) return;
        if (length <= 180)
        {
            pieces.Add((start, length));
            return;
        }

        // 超长句在逗号处再切，避免单次合成过长。
        int chunkStart = start;
        int lastComma = -1;
        for (int i = start; i < start + length; i++)
        {
            if (line[i] is '，' or ',' or '、' or '：' or ':') lastComma = i;
            if (i - chunkStart >= 120 && lastComma > chunkStart)
            {
                pieces.Add((chunkStart, lastComma - chunkStart + 1));
                chunkStart = lastComma + 1;
                lastComma = -1;
            }
        }
        if (chunkStart < start + length)
            pieces.Add((chunkStart, start + length - chunkStart));
    }

    private static bool IsDialogue(string text)
    {
        string t = text.TrimStart();
        if (t.Length == 0) return false;
        if (Array.IndexOf(QuoteMarks, t[0]) >= 0) return true;
        return t.Contains('“') || t.Contains('「') || t.Contains('『');
    }

    private static string ExtractSpeaker(string text)
    {
        foreach (Match match in SpeakerRegex.Matches(text))
        {
            string name = match.Groups["name"].Value;
            if (!BadNames.Contains(name)) return name;
        }
        return "";
    }

    private static string CleanForSpeech(string text, bool dialogue)
    {
        string result = text.Trim();

        // 对话句优先只取引号内的内容，避免把“某某说”读进角色音色。
        if (dialogue)
        {
            int firstClose = result.IndexOfAny(new[] { '”', '」', '』' });
            if (firstClose >= 0) result = result[..firstClose];

            var m = Regex.Match(result,
                @"^[\u4e00-\u9fa5]{2,4}(?:说道|说|道|问道|问|喊道|喊|叫道|叫|答道|答|笑道|笑|低声道|低声|轻声道|轻声|冷冷道|冷冷|怒道|怒|叹道|叹)[：:，,]?\s*");
            if (m.Success) result = result[m.Length..];
        }

        result = result.Trim(QuoteMarks).Trim();
        result = result.Replace("……", "，").Replace("——", "，");
        return result;
    }
}

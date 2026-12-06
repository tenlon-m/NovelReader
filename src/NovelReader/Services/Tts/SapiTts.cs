using System.Speech.Synthesis;

namespace NovelReader.Services.Tts;

/// <summary>Windows 自带 SAPI 离线语音。无需联网，作为在线朗读的兜底。</summary>
public static class SapiTts
{
    private static readonly Lazy<string[]> VoiceNames = new(LoadVoiceNames, true);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static IReadOnlyList<string> GetInstalledVoiceNames() => VoiceNames.Value;

    private static string[] LoadVoiceNames()
    {
        try
        {
            using var synth = new SpeechSynthesizer();
            return synth.GetInstalledVoices()
                .Where(v => v.Enabled)
                .Select(v => v.VoiceInfo.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static async Task SynthesizeAsync(string text, string voiceName, double speed,
        string outputPath, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var synth = new SpeechSynthesizer();
                if (!string.IsNullOrWhiteSpace(voiceName))
                {
                    try { synth.SelectVoice(voiceName); } catch { }
                }

                synth.Rate = Math.Clamp((int)Math.Round((speed - 1) * 8), -10, 10);
                synth.Volume = 100;
                synth.SetOutputToWaveFile(outputPath);
                synth.Speak(text);
                synth.SetOutputToNull();
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }
}

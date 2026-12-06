using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace NovelReader.Services.Tts;

/// <summary>没有任何可用语音时抛出，调用方可以直接把 Message 展示给用户。</summary>
public sealed class TtsUnavailableException : Exception
{
    public TtsUnavailableException(string message) : base(message) { }
}

/// <summary>优先 Edge 在线语音，失败时自动切换到 Windows SAPI 离线语音。</summary>
public sealed class TtsSynthesizer
{
    private DateTime _edgeFailedAt = DateTime.MinValue;
    private DateTime _edgeOkUntil = DateTime.MinValue;
    private readonly TimeSpan _edgeRetryAfter = TimeSpan.FromMinutes(5);

    public event Action<string>? Notice;

    static TtsSynthesizer()
    {
        _ = Task.Run(() => TtsAudioCache.Cleanup());
    }

    public async Task<string> GetAudioAsync(TtsSegment segment, string narrator, double speed,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(narrator)) narrator = TtsVoiceCatalog.DefaultNarrator;
        bool forceOffline = narrator.StartsWith("sapi:", StringComparison.OrdinalIgnoreCase);

        if (!forceOffline && DateTime.UtcNow - _edgeFailedAt > _edgeRetryAfter)
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                _edgeFailedAt = DateTime.UtcNow;
                Notice?.Invoke("网络未连接，已自动切换为离线朗读");
                return await SynthesizeSapiAsync(segment, narrator, speed, ct).ConfigureAwait(false);
            }

            if (DateTime.UtcNow > _edgeOkUntil)
            {
                if (!await CanReachEdgeAsync(ct).ConfigureAwait(false))
                {
                    _edgeFailedAt = DateTime.UtcNow;
                    Notice?.Invoke("网络不可用，已自动切换为离线朗读");
                    return await SynthesizeSapiAsync(segment, narrator, speed, ct).ConfigureAwait(false);
                }
                _edgeOkUntil = DateTime.UtcNow.AddMinutes(2);
            }

            string voice = TtsVoiceCatalog.GetEdgeVoice(narrator, segment.Role);
            string key = TtsAudioCache.Hash("edge", voice, speed.ToString("0.00"), segment.Text);
            string path = TtsAudioCache.GetPath(key, ".mp3");
            if (IsUsable(path)) return path;

            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await EdgeTtsClient.SynthesizeAsync(segment.Text, voice, tmp,
                    RateToEdge(speed), "+0Hz", ct).ConfigureAwait(false);
                if (!IsUsable(tmp)) throw new InvalidOperationException("在线语音没有返回有效音频");
                File.Move(tmp, path, true);
                return path;
            }
            catch (OperationCanceledException)
            {
                TryDelete(tmp);
                throw;
            }
            catch (Exception)
            {
                TryDelete(tmp);
                _edgeFailedAt = DateTime.UtcNow;
                Notice?.Invoke("在线朗读暂不可用，已自动切换为离线朗读");
            }
        }

        return await SynthesizeSapiAsync(segment, narrator, speed, ct).ConfigureAwait(false);
    }

    private static async Task<string> SynthesizeSapiAsync(TtsSegment segment, string narrator,
        double speed, CancellationToken ct)
    {
        string voice = TtsVoiceCatalog.ResolveSapiVoice(narrator, segment.Role);
        string key = TtsAudioCache.Hash("sapi", voice, speed.ToString("0.00"), segment.Text);
        string path = TtsAudioCache.GetPath(key, ".wav");
        if (IsUsable(path)) return path;

        if (!SapiTts.GetInstalledVoiceNames().Any())
            throw new TtsUnavailableException(
                "这台电脑没有可用的中文离线语音，请联网使用在线朗读，或在 Windows 设置中安装中文语音包");

        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await SapiTts.SynthesizeAsync(segment.Text, voice, speed, tmp, ct).ConfigureAwait(false);
            if (!IsUsable(tmp)) throw new InvalidOperationException("离线语音没有生成有效音频");
            File.Move(tmp, path, true);
            return path;
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private static bool IsUsable(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length > 512; }
        catch { return false; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>先做一次 3 秒 TCP 探测，断网时无需等 WebSocket 超时。</summary>
    private static async Task<bool> CanReachEdgeAsync(CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await client.ConnectAsync("speech.platform.bing.com", 443, timeout.Token)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string RateToEdge(double speed)
    {
        int percent = Math.Clamp((int)Math.Round((speed - 1) * 100), -50, 100);
        return (percent >= 0 ? "+" : "") + percent + "%";
    }
}

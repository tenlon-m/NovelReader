using System.Globalization;
using System.Net.WebSockets;
using System.Text;

namespace NovelReader.Services.Tts;

public static class EdgeTtsClient
{
    private const string TrustedToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    private const string WssBase = "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1";
    private const string ChromiumVersion = "143.0.3650.75";

    public static async Task SynthesizeAsync(string text, string voice, string outputPath,
        string rate = "+0%", string pitch = "+0Hz", CancellationToken ct = default)
    {
        string connectionId = Guid.NewGuid().ToString("N");
        string token = EdgeToken.Generate();
        string url = $"{WssBase}?TrustedClientToken={TrustedToken}&ConnectionId={connectionId}"
                     + $"&Sec-MS-GEC={token}&Sec-MS-GEC-Version=2-{ChromiumVersion}";

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Pragma", "no-cache");
        ws.Options.SetRequestHeader("Cache-Control", "no-cache");
        ws.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");
        ws.Options.SetRequestHeader("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) "
            + "Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0");
        ws.Options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
        ws.Options.SetRequestHeader("Cookie", "muid=" + Convert.ToHexString(Guid.NewGuid().ToByteArray()));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        await ws.ConnectAsync(new Uri(url), timeout.Token).ConfigureAwait(false);

        string timestamp = DateTime.UtcNow.ToString(
            "ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'",
            CultureInfo.InvariantCulture);

        string config = "X-Timestamp:" + timestamp + "\r\n"
            + "Content-Type:application/json; charset=utf-8\r\n"
            + "Path:speech.config\r\n\r\n"
            + "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{"
            + "\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"false\"},"
            + "\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}\r\n";
        await SendTextAsync(ws, config, timeout.Token).ConfigureAwait(false);

        string escaped = text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        string ssml = "<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='zh-CN'>"
            + $"<voice name='{voice}'><prosody pitch='{pitch}' rate='{rate}' volume='+100%'>"
            + escaped + "</prosody></voice></speak>";
        string requestId = Guid.NewGuid().ToString("N");
        string ssmlMessage = "X-RequestId:" + requestId + "\r\n"
            + "Content-Type:application/ssml+xml\r\n"
            + "X-Timestamp:" + timestamp + "Z\r\n"
            + "Path:ssml\r\n\r\n" + ssml;
        await SendTextAsync(ws, ssmlMessage, timeout.Token).ConfigureAwait(false);

        var audio = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var message = new MemoryStream();

        while (!timeout.IsCancellationRequested)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    throw new InvalidOperationException("Edge TTS closed the connection: " + result.CloseStatus);
                }
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            byte[] payload = message.ToArray();
            if (result.MessageType == WebSocketMessageType.Text)
            {
                string textMessage = Encoding.UTF8.GetString(payload);
                int split = textMessage.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                string headers = split >= 0 ? textMessage[..split] : textMessage;
                if (headers.Contains("Path:turn.end", StringComparison.OrdinalIgnoreCase)) break;
            }
            else
            {
                if (payload.Length < 2) continue;
                int headerLength = (payload[0] << 8) | payload[1];
                if (headerLength + 2 > payload.Length) continue;
                string headers = Encoding.ASCII.GetString(payload, 0, headerLength);
                if (headers.Contains("Path:audio", StringComparison.OrdinalIgnoreCase))
                {
                    int dataStart = headerLength + 2;
                    if (dataStart < payload.Length)
                    {
                        audio.Write(payload, dataStart, payload.Length - dataStart);
                    }
                }
            }
        }

        if (audio.Length == 0) throw new InvalidOperationException("Edge TTS 未返回音频数据");
        await File.WriteAllBytesAsync(outputPath, audio.ToArray(), ct).ConfigureAwait(false);
    }

    private static Task SendTextAsync(ClientWebSocket ws, string text, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);
}

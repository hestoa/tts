using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Security;
using System.Text;

namespace Tts;

internal sealed class EdgeTtsNoAudioException(string message) : Exception(message);

internal static class EdgeTtsClient
{
    private const string WssBase         = "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1";
    private const string ChromiumFull    = "143.0.3650.75";
    private const string ChromiumMajor   = "143";
    private const string SecMsGecVersion = "2-" + ChromiumFull;

    private static readonly string UserAgent =
        $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{ChromiumMajor}.0.0.0 Safari/537.36 Edg/{ChromiumMajor}.0.0.0";

    public static async Task<byte[]> SynthesizeAsync(string text, string voice, CancellationToken ct)
    {
        var escaped     = EscapeText(text);
        var skewRetried = false;

        for (var attempt = 0;; attempt++)
        {
            try
            {
                return await RunOnce(escaped, voice, ct).ConfigureAwait(false);
            }
            catch (ClockSkewException) when (!skewRetried)
            {
                skewRetried = true;
            }
            catch (ClosedBeforeAudioException) when (attempt < 2)
            {
                await Task.Delay(1000 * (1 << attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private sealed class ClockSkewException : Exception;

    private sealed class ClosedBeforeAudioException(string m) : Exception(m);

    private static async Task<byte[]> RunOnce(string escapedText, string voice, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        ws.Options.SetRequestHeader("Pragma", "no-cache");
        ws.Options.SetRequestHeader("Cache-Control", "no-cache");
        ws.Options.SetRequestHeader("Origin", "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold");
        ws.Options.SetRequestHeader("User-Agent", UserAgent);
        ws.Options.SetRequestHeader("Accept-Language", "en-US,en;q=0.9");
        ws.Options.SetRequestHeader("Cookie", $"muid={Guid.NewGuid().ToString("N").ToUpperInvariant()};");

        var url = $"{WssBase}?TrustedClientToken={EdgeTtsDrm.TrustedClientToken}&ConnectionId={Guid.NewGuid():N}&Sec-MS-GEC={EdgeTtsDrm.Generate()}&Sec-MS-GEC-Version={SecMsGecVersion}";

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));

            try
            {
                await ws.ConnectAsync(new Uri(url), connectCts.Token).ConfigureAwait(false);
            }
            catch (WebSocketException) when (ws.HttpStatusCode == HttpStatusCode.Forbidden)
            {
                if (ws.HttpResponseHeaders is { } headers && headers.TryGetValue("Date", out var dates) && DateTimeOffset.TryParse(dates.FirstOrDefault(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var serverDate))
                {
                    EdgeTtsDrm.ClockSkewSeconds = (serverDate - DateTimeOffset.UtcNow).TotalSeconds;
                    throw new ClockSkewException();
                }

                throw;
            }
        }

        var date = DateString();

        var config = "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{\"sentenceBoundaryEnabled\":\"true\",\"wordBoundaryEnabled\":\"false\"},\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}";
        var ssml   = $"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='en-US'><voice name='{SecurityElement.Escape(voice)}'><prosody pitch='+0Hz' rate='+0%' volume='+0%'>{escapedText}</prosody></voice></speak>";

        await SendText(ws, $"X-Timestamp:{date}\r\nContent-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n{config}\r\n", ct).ConfigureAwait(false);
        await SendText(ws, $"X-RequestId:{Guid.NewGuid():N}\r\nContent-Type:application/ssml+xml\r\nX-Timestamp:{date}Z\r\nPath:ssml\r\n\r\n{ssml}", ct).ConfigureAwait(false);

        using var audio   = new MemoryStream();
        using var message = new MemoryStream();

        var buffer  = new byte[16 * 1024];
        var turnEnd = false;
        var paths   = new List<string>();

        while (ws.State == WebSocketState.Open)
        {
            message.SetLength(0);
            WebSocketReceiveResult r;

            using var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            receiveCts.CancelAfter(TimeSpan.FromSeconds(60));

            do
            {
                r = await ws.ReceiveAsync(buffer, receiveCts.Token).ConfigureAwait(false);

                if (r.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                message.Write(buffer, 0, r.Count);
            }
            while (!r.EndOfMessage);

            if (r.MessageType == WebSocketMessageType.Close)
            {
                break;
            }

            var data = message.ToArray();

            if (r.MessageType == WebSocketMessageType.Text)
            {
                var str  = Encoding.UTF8.GetString(data);
                var hEnd = str.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                var path = Header(hEnd < 0 ? str : str[..hEnd], "Path");

                if (path is not null)
                {
                    paths.Add(path);
                }

                if (path == "turn.end")
                {
                    turnEnd = true;

                    break;
                }

                continue;
            }

            if (data.Length < 2)
            {
                continue;
            }

            var headerLength = (data[0] << 8) | data[1];

            if (headerLength > data.Length)
            {
                continue;
            }

            var headerText = Encoding.UTF8.GetString(data, 0, headerLength);

            if (Header(headerText, "Path") != "audio")
            {
                continue;
            }

            var payloadStart = headerLength + 2;

            if (Header(headerText, "Content-Type") == "audio/mpeg" && data.Length > payloadStart)
            {
                audio.Write(data, payloadStart, data.Length - payloadStart);
            }
        }

        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (WebSocketException)
        {
        }

        if (!turnEnd)
        {
            if (audio.Length == 0)
            {
                throw new ClosedBeforeAudioException($"connection closed before audio (received: {string.Join(", ", paths)})");
            }

            throw new IOException("connection closed before the audio was complete");
        }

        if (audio.Length == 0)
        {
            throw new EdgeTtsNoAudioException("the voice produced no audio for this text");
        }

        return audio.ToArray();
    }

    private static Task SendText(ClientWebSocket ws, string text, CancellationToken ct)
        => ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

    private static string? Header(string headers, string name)
    {
        foreach (var line in headers.Split("\r\n"))
        {
            var i = line.IndexOf(':');

            if (i > 0 && line.AsSpan(0, i).EndsWith(name, StringComparison.Ordinal))
            {
                return line[(i + 1)..];
            }
        }

        return null;
    }

    private static string DateString()
        => DateTime.UtcNow.ToString("ddd MMM dd yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " GMT+0000 (Coordinated Universal Time)";

    private static string EscapeText(string text)
    {
        var sb = new StringBuilder(text.Length);

        foreach (var ch in text)
        {
            int c = ch;
            sb.Append(c is >= 0 and <= 8 or 11 or 12 or >= 14 and <= 31 ? ' ' : ch);
        }

        return SecurityElement.Escape(sb.ToString()) ?? "";
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Tts;

internal sealed partial class MediaFetcher
{
    public const int SampleRate = 48000;

    private const int MaxBuffered = SampleRate * 10;

    private readonly TtsConfig      _cfg;
    private readonly string         _moduleDir;
    private readonly string         _tempDir;
    private readonly Action<string> _log;

    public MediaFetcher(TtsConfig cfg, string moduleDir, Action<string> log)
    {
        _cfg       = cfg;
        _moduleDir = moduleDir;
        _log       = log;
        _tempDir   = Path.Combine(Path.GetTempPath(), "cs2-tts");
        Directory.CreateDirectory(_tempDir);
    }

    [GeneratedRegex(@"^https?://((www|m|music)\.)?(youtube\.com/(watch\?|shorts/|live/|embed/)|youtu\.be/)[A-Za-z0-9_\-?=&%./#]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YoutubeUrlRegex();

    public static bool IsYoutubeUrl(string url) => url.Length < 300 && YoutubeUrlRegex().IsMatch(url);

    public string Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!Path.IsPathRooted(path) && !path.Contains('/') && !path.Contains('\\')))
        {
            return path;
        }

        var full = Path.GetFullPath(Path.Combine(_moduleDir, path));

        if (OperatingSystem.IsWindows())
        {
            return full;
        }

        if (!File.Exists(full) && full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(full[..^4]))
        {
            full = full[..^4];
        }

        if (!File.Exists(full))
        {
            return full;
        }

        try
        {
            var mode = File.GetUnixFileMode(full);

            if ((mode & UnixFileMode.UserExecute) == 0)
            {
                File.SetUnixFileMode(full, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"could not make {full} executable: {e.Message}");
        }

        return full;
    }

    private static bool ProcessGone(Exception e) => e is InvalidOperationException or Win32Exception or IOException or OperationCanceledException;

    private static Process StartProcess(string file, IEnumerable<string> args, bool stdin = false)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardInput  = stdin,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            StandardErrorEncoding  = Encoding.UTF8,
        };

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        var p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {file}");

        try
        {
            p.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception e) when (ProcessGone(e))
        {
        }

        return p;
    }

    private static void Kill(Process? p)
    {
        try
        {
            if (p is { HasExited: false })
            {
                p.Kill(true);
            }
        }
        catch (Exception e) when (ProcessGone(e))
        {
        }
    }

    private static void CloseInput(Process p)
    {
        try
        {
            p.StandardInput.Close();
        }
        catch (Exception e) when (ProcessGone(e))
        {
        }
    }

    private void TryDelete(string? path)
    {
        try
        {
            if (path is not null)
            {
                File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"could not delete {path}: {e.Message}");
        }
    }

    private static async Task<string> ReadStderr(Process p)
    {
        try
        {
            var text = await p.StandardError.ReadToEndAsync().ConfigureAwait(false);

            return text.Trim();
        }
        catch (Exception e) when (ProcessGone(e))
        {
            return "";
        }
    }

    private static string FirstLine(string s)
    {
        var lines = s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line  = lines.FirstOrDefault(x => x.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) ?? lines.LastOrDefault() ?? "";

        return line.Length > 200 ? line[..200] : line;
    }

    private static List<string> FfmpegArgs(string input, int maxSeconds)
    {
        List<string> args = ["-hide_banner", "-loglevel", "error"];

        if (input != "pipe:0")
        {
            args.Add("-nostdin");
        }

        args.AddRange(["-i", input, "-vn"]);

        if (maxSeconds > 0)
        {
            args.AddRange(["-t", maxSeconds.ToString()]);
        }

        args.AddRange(["-f", "f32le", "-acodec", "pcm_f32le", "-ac", "1", "-ar", SampleRate.ToString(), "pipe:1"]);

        return args;
    }

    private static async Task<long> PumpPcm(Process ffmpeg, PcmStream stream, CancellationToken ct, Action? beforeWrite = null)
    {
        var buffer  = new byte[SampleRate * 4 / 10];
        var floats  = new float[buffer.Length / 4];
        var pending = 0;
        var total   = 0L;
        var src     = ffmpeg.StandardOutput.BaseStream;

        while (!ct.IsCancellationRequested && !stream.Cancelled)
        {
            if (stream.Available > MaxBuffered)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);

                continue;
            }

            var read = await src.ReadAsync(buffer.AsMemory(pending), ct).ConfigureAwait(false);

            if (read <= 0)
            {
                break;
            }

            pending += read;
            var whole = pending / 4 * 4;

            if (whole == 0)
            {
                continue;
            }

            Buffer.BlockCopy(buffer, 0, floats, 0, whole);
            beforeWrite?.Invoke();
            stream.Write(floats, whole / 4);
            total += whole / 4;

            pending -= whole;
            Buffer.BlockCopy(buffer, whole, buffer, 0, pending);
        }

        return total;
    }

    public async Task<string?> StreamYoutube(string url, int maxSeconds, PcmStream stream, Action<string, int> onMeta, CancellationToken ct)
    {
        var titleFile = Path.Combine(_tempDir, $"yt_{Guid.NewGuid():N}.txt");
        Process? ytdlp  = null;
        Process? ffmpeg = null;

        try
        {
            List<string> ytArgs =
            [
                "--no-playlist", "--no-warnings", "--quiet", "--no-progress", "--no-part", "--no-cache-dir",
                "-f", "bestaudio/best", "--match-filter", "!is_live", "--no-simulate", "--print-to-file", "%(duration)s|%(title)s", titleFile,
            ];

            var deno = Resolve(_cfg.DenoPath);

            if (File.Exists(deno))
            {
                ytArgs.AddRange(["--js-runtimes", $"deno:{deno}"]);
            }

            ytArgs.AddRange(["-o", "-", "--", url]);

            ytdlp  = StartProcess(Resolve(_cfg.YtDlpPath), ytArgs);
            ffmpeg = StartProcess(Resolve(_cfg.FfmpegPath), FfmpegArgs("pipe:0", maxSeconds), true);

            await using var reg = ct.Register(() =>
            {
                Kill(ytdlp);
                Kill(ffmpeg);
            });

            var ytErr = ReadStderr(ytdlp);
            var ffErr = ReadStderr(ffmpeg);

            var pipe = Task.Run(async () =>
            {
                try
                {
                    await ytdlp.StandardOutput.BaseStream.CopyToAsync(ffmpeg.StandardInput.BaseStream, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (ProcessGone(e))
                {
                }
                finally
                {
                    CloseInput(ffmpeg);
                }
            });

            var hasMeta = false;

            var total = await PumpPcm(ffmpeg, stream, ct, () =>
            {
                if (!hasMeta && ReadMeta(titleFile) is { } meta)
                {
                    hasMeta = true;
                    onMeta(meta.Title, meta.Seconds);
                }
            }).ConfigureAwait(false);

            await Task.WhenAny(pipe, Task.Delay(2000)).ConfigureAwait(false);
            Kill(ytdlp);

            if (total > 0 || ct.IsCancellationRequested || stream.Cancelled)
            {
                return null;
            }

            var err = await ytErr.ConfigureAwait(false);
            _log($"yt-dlp produced no audio for {url}\nyt-dlp: {err}\nffmpeg: {await ffErr.ConfigureAwait(false)}");

            return err.Length == 0 ? "Error.YtUnavailable" : "Error.YtLoad|" + FirstLine(err);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception e)
        {
            _log($"StreamYoutube error: {e}");

            return "Error.Audio|" + e.Message;
        }
        finally
        {
            Kill(ytdlp);
            Kill(ffmpeg);
            ytdlp?.Dispose();
            ffmpeg?.Dispose();
            TryDelete(titleFile);
        }
    }

    private static (string Title, int Seconds)? ReadMeta(string file)
    {
        try
        {
            var line = File.Exists(file) ? File.ReadAllText(file, Encoding.UTF8).Trim() : "";
            var sep  = line.IndexOf('|');

            if (sep < 0)
            {
                return null;
            }

            double.TryParse(line[..sep], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds);

            return (line[(sep + 1)..], (int) seconds);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public async Task<string?> Synthesize(string text, string voice, int maxSeconds, PcmStream stream, CancellationToken ct)
    {
        var id        = Guid.NewGuid().ToString("N");
        var audioFile = Path.Combine(_tempDir, $"tts_{id}.mp3");
        var textFile  = Path.Combine(_tempDir, $"tts_{id}.txt");
        var useSapi   = !_cfg.TtsEngine.Equals("edge", StringComparison.OrdinalIgnoreCase);

        try
        {
            if (!useSapi)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));

                    var mp3 = await EdgeTtsClient.SynthesizeAsync(text, voice, timeout.Token).ConfigureAwait(false);
                    await File.WriteAllBytesAsync(audioFile, mp3, ct).ConfigureAwait(false);
                }
                catch (EdgeTtsNoAudioException)
                {
                    return "Error.NoSpeech";
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    _log($"edge TTS failed for \"{text}\": {e.Message}");

                    if (!_cfg.TtsFallbackToSapi || !OperatingSystem.IsWindows())
                    {
                        return "Error.TtsFailed";
                    }

                    useSapi = true;
                }
            }

            if (useSapi)
            {
                TryDelete(audioFile);
                audioFile = Path.Combine(_tempDir, $"tts_{id}.wav");
                await File.WriteAllTextAsync(textFile, text, new UTF8Encoding(false), ct).ConfigureAwait(false);

                List<string> args = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(_moduleDir, "sapi_tts.ps1"), "-InFile", textFile, "-OutFile", audioFile];

                if (!string.IsNullOrWhiteSpace(_cfg.SapiVoice))
                {
                    args.AddRange(["-Voice", _cfg.SapiVoice]);
                }

                var error = await RunTool("powershell.exe", args, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

                if (error is not null || !File.Exists(audioFile) || new FileInfo(audioFile).Length == 0)
                {
                    _log($"SAPI TTS failed: {error}");

                    return "Error.TtsFailed";
                }
            }

            using var ffmpeg = StartProcess(Resolve(_cfg.FfmpegPath), FfmpegArgs(audioFile, maxSeconds));
            await using var reg = ct.Register(() => Kill(ffmpeg));

            var ffErr = ReadStderr(ffmpeg);
            var total = await PumpPcm(ffmpeg, stream, ct).ConfigureAwait(false);
            await ffmpeg.WaitForExitAsync(ct).ConfigureAwait(false);

            if (total > 0)
            {
                return null;
            }

            var err = await ffErr.ConfigureAwait(false);
            _log($"TTS produced no audio for \"{text}\" (ffmpeg: {(err.Length == 0 ? "empty audio" : err)})");

            return err.Length == 0 ? "Error.NoSpeech" : "Error.TtsDecode";
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception e)
        {
            _log($"Synthesize error: {e}");

            return "Error.Tts|" + e.Message;
        }
        finally
        {
            TryDelete(textFile);
            TryDelete(audioFile);
        }
    }

    private static async Task<string?> RunTool(string file, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        Process p;

        try
        {
            p = StartProcess(file, args);
        }
        catch (Exception e)
        {
            return $"cannot start {file}: {e.Message}";
        }

        using (p)
        {
            var err = ReadStderr(p);
            _ = p.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            try
            {
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Kill(p);

                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                return "timeout";
            }

            return p.ExitCode == 0 ? null : $"exit {p.ExitCode}: {FirstLine(await err.ConfigureAwait(false))}";
        }
    }
}

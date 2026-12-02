using System.Text.Encodings.Web;
using System.Text.Json;

namespace Tts;

internal sealed class TtsConfig
{
    public string YtDlpPath  { get; set; } = "bin/yt-dlp.exe";
    public string FfmpegPath { get; set; } = "bin/ffmpeg.exe";
    public string DenoPath   { get; set; } = "bin/deno.exe";

    public string TtsEngine { get; set; } = "edge";
    public string EdgeVoice { get; set; } = "ko-KR-SunHiNeural";

    public List<TtsVoiceOption> TtsVoices { get; set; } =
    [
        new("선희 (여)", "ko-KR-SunHiNeural"),
        new("인준 (남)", "ko-KR-InJoonNeural"),
        new("현수 (남, 다국어)", "ko-KR-HyunsuMultilingualNeural"),
        new("Emma (여, 다국어)", "en-US-EmmaMultilingualNeural"),
        new("Andrew (남, 다국어)", "en-US-AndrewMultilingualNeural"),
    ];

    public string SapiVoice         { get; set; } = "";
    public bool   TtsFallbackToSapi { get; set; } = true;

    public string ChatPrefix       { get; set; } = "[TTS]";
    public string FallbackLanguage { get; set; } = "en-US";

    public string HudLayout        { get; set; } = "panorama/layout/custom_game/tts/tts.xml";
    public string HudMusicName     { get; set; } = "DJ · {requester}";
    public string HudTtsName       { get; set; } = "TTS · {requester}";
    public string HudMusicAvatar   { get; set; } = "AvatarMusic";
    public string HudTtsAvatar     { get; set; } = "AvatarTts";
    public int    HudSpeakerHoldMs { get; set; } = 600;
    public int    HudOffsetY       { get; set; } = 0;
    public int    HudMaxRows       { get; set; } = 3;
    public int    MuteAllPollMs    { get; set; } = 2000;

    public float MusicVolume { get; set; } = 0.35f;
    public float TtsVolume   { get; set; } = 1.0f;

    public int OpusBitrate    { get; set; } = 128000;
    public int OpusComplexity { get; set; } = 10;
    public int LeadFrames     { get; set; } = 4;
    public int StartBufferMs  { get; set; } = 400;

    public string AdminPermission { get; set; } = "tts:admin";

    public sealed record TtsVoiceOption(string Name, string Voice);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
        PropertyNameCaseInsensitive = true,
        WriteIndented               = true,
        Encoder                     = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static TtsConfig Load(string path, Action<string> warn)
    {
        try
        {
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<TtsConfig>(File.ReadAllText(path), JsonOptions) ?? new TtsConfig();
            }

            var cfg = new TtsConfig();
            File.WriteAllText(path, JsonSerializer.Serialize(cfg, JsonOptions));

            return cfg;
        }
        catch (Exception e)
        {
            warn($"Failed to load config {path}: {e.Message}. Using defaults.");

            return new TtsConfig();
        }
    }
}

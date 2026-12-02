using Sharp.Shared.Objects;

namespace Tts.Shared;

public enum CastKind
{
    Tts = 0,
    Yt  = 1,
}

public enum CastResult
{
    Ok = 0,
    FeatureDisabled,
    InvalidInput,
    AlreadyPlaying,
    CapacityFull,
    PersonalCooldown,
    GlobalCooldown,
    AutoDisabled,
    NotAllowed,
    Blocked,
}

public enum CastEndReason
{
    Finished = 0,
    Stopped,
    Failed,
}

[Flags]
public enum CastBypass
{
    None        = 0,
    Cooldown    = 1,
    Concurrency = 2,
    Disabled    = 4,
    All         = Cooldown | Concurrency | Disabled,
}

public sealed class CastOptions
{
    public string?    Voice       { get; set; }
    public string?    DisplayName { get; set; }
    public int        Volume      { get; set; } = 100;
    public CastBypass Bypass      { get; set; }
    public IReadOnlyCollection<ulong>? Recipients { get; set; }
}

public sealed class CastRequest(CastKind kind, IGameClient? requester, string input, CastOptions options)
{
    public CastKind     Kind      { get; } = kind;
    public IGameClient? Requester { get; } = requester;
    public string       Input     { get; } = input;
    public CastOptions  Options   { get; } = options;
}

public delegate CastResult CastRequestHandler(CastRequest request);

public readonly record struct CastInfo(int Id, CastKind Kind, ulong RequesterSteamId, string RequesterName, string Label, bool Playing, double PlayedSeconds, int DurationSeconds);

public readonly record struct TtsVoice(string Name, string Voice);

public readonly record struct CastSettings(bool Enabled, int MaxSeconds, int MaxConcurrent, int GlobalCooldownSeconds, int PersonalCooldownSeconds, bool AutoDisable, int AutoDisablePlayers, bool AutoDisabledNow);

public readonly record struct GeneralSettings(int TtsMaxChars, bool FollowMuteAll, int YtLoadTimeoutSeconds);

public readonly record struct ListenerSettings(bool TtsMuted, bool YtMuted, int TtsVolume, int YtVolume, string TtsVoice, IReadOnlyList<ulong> TtsMutedPlayers, IReadOnlyList<ulong> YtMutedPlayers);

public interface ITtsApi
{
    const string Identity = "Tts.Shared.ITtsApi";

    int ApiVersion { get; }

    CastResult SpeakTts(IGameClient? requester, string text, CastOptions? options = null);
    CastResult PlayYoutube(IGameClient? requester, string url, CastOptions? options = null);
    CastResult SpeakTts(IGameClient? requester, string text, CastOptions? options, out int castId);
    CastResult PlayYoutube(IGameClient? requester, string url, CastOptions? options, out int castId);

    IReadOnlyList<CastInfo> GetActiveCasts(CastKind? kind = null);
    bool StopCast(int castId);
    int  StopAll(CastKind? kind = null);
    int  StopByRequester(ulong requesterSteamId, CastKind? kind = null);

    CastSettings GetSettings(CastKind kind);
    void         SetEnabled(CastKind kind, bool enabled);
    CastResult   SetMaxSeconds(CastKind kind, int seconds);
    CastResult   SetMaxConcurrent(CastKind kind, int count);
    CastResult   SetGlobalCooldown(CastKind kind, int seconds);
    CastResult   SetPersonalCooldown(CastKind kind, int seconds);
    void         SetAutoDisable(CastKind kind, bool enabled);
    CastResult   SetAutoDisablePlayers(CastKind kind, int players);
    bool         IsAutoDisabled(CastKind kind);

    GeneralSettings GetGeneralSettings();
    CastResult      SetTtsMaxChars(int chars);
    void            SetFollowMuteAll(bool follow);
    CastResult      SetYtLoadTimeout(int seconds);

    double           GetCooldownRemaining(ulong steamId, CastKind kind);
    ListenerSettings GetListenerSettings(ulong steamId);
    void             SetKindMuted(ulong steamId, CastKind kind, bool muted);
    void             SetPlayerMuted(ulong steamId, CastKind kind, ulong targetSteamId, bool muted);
    CastResult       SetVolume(ulong steamId, CastKind kind, int volume);

    IReadOnlyList<TtsVoice> GetTtsVoices();
    CastResult              SetTtsVoice(ulong steamId, string voice);

    event CastRequestHandler?              CastRequesting;
    event Action<CastInfo>?                CastStarted;
    event Action<CastInfo, CastEndReason>? CastEnded;
    event Action<CastKind>?                SettingsChanged;
    event Action<ulong>?                   ListenerSettingsChanged;
}

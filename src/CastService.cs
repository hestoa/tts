using System.Collections.Concurrent;
using System.Text;
using Sharp.Shared.Managers;
using Sharp.Shared.Objects;
using Tts.Shared;

namespace Tts;

internal sealed class CastService : ITtsApi
{
    private const string JamoConsonants = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";
    private const string JamoVowels     = "ㅏㅐㅑㅒㅓㅔㅕㅖㅗㅘㅙㅚㅛㅜㅝㅞㅟㅠㅡㅢㅣ";

    private readonly IClientManager _clients;
    private readonly TtsConfig      _cfg;
    private readonly CastConVars    _cv;
    private readonly MediaFetcher   _fetcher;
    private readonly PlayerPrefs    _prefs;
    private readonly AudioEngine    _engine;

    private readonly long[] _lastStart = new long[2];
    private readonly ConcurrentDictionary<(ulong, CastKind), long> _personalUntil = new();

    public readonly ConcurrentDictionary<ulong, byte> VoiceOff = new();

    public CastService(IClientManager clients, TtsConfig cfg, CastConVars cv, MediaFetcher fetcher, PlayerPrefs prefs, AudioEngine engine)
    {
        _clients = clients;
        _cfg     = cfg;
        _cv      = cv;
        _fetcher = fetcher;
        _prefs   = prefs;
        _engine  = engine;

        _engine.CastStarted  += c => Raise(CastStarted, h => h(c.Info));
        _engine.CastFinished += OnFinished;
        _cv.Changed          += OnConVarChanged;
    }

    public int ApiVersion => 4;

    public event CastRequestHandler?              CastRequesting;
    public event Action<CastInfo>?                CastStarted;
    public event Action<CastInfo, CastEndReason>? CastEnded;
    public event Action<CastKind>?                SettingsChanged;
    public event Action<ulong>?                   ListenerSettingsChanged;

    public event Action<Cast>?         RequestAccepted;
    public event Action<Cast, string>? CastFailed;

    public Action<string>? Warn { get; set; }

    private static long Now => Environment.TickCount64;

    private void Raise<T>(T? handlers, Action<T> call) where T : Delegate
    {
        foreach (var handler in handlers?.GetInvocationList() ?? [])
        {
            try
            {
                call((T) handler);
            }
            catch (Exception e)
            {
                Warn?.Invoke($"API event handler failed: {e.Message}");
            }
        }
    }

    private void OnConVarChanged(CastKind? kind)
    {
        if (kind is not { } k)
        {
            Raise(SettingsChanged, h => h(CastKind.Tts));
            Raise(SettingsChanged, h => h(CastKind.Yt));

            return;
        }

        if (!_cv.Enabled(k))
        {
            StopAll(k);
        }

        Raise(SettingsChanged, h => h(k));
    }

    private void OnFinished(Cast c)
    {
        var cd = _cv.PersonalCooldown(c.Kind);

        if (cd > 0 && c.RequesterSteamId != 0 && !c.IgnoreCooldown)
        {
            _personalUntil[(c.RequesterSteamId, c.Kind)] = Now + cd * 1000L;
        }

        var failed = c.Error is not null && !c.Started;

        if (failed)
        {
            CastFailed?.Invoke(c, c.Error!);
        }

        var reason = failed ? CastEndReason.Failed : c.Stopped ? CastEndReason.Stopped : CastEndReason.Finished;

        Raise(CastEnded, h => h(c.Info, reason));
    }

    public CastResult SpeakTts(IGameClient? requester, string text, CastOptions? options = null) => Request(CastKind.Tts, requester, text, options, out _);

    public CastResult PlayYoutube(IGameClient? requester, string url, CastOptions? options = null) => Request(CastKind.Yt, requester, url, options, out _);

    public CastResult SpeakTts(IGameClient? requester, string text, CastOptions? options, out int castId) => Request(CastKind.Tts, requester, text, options, out castId);

    public CastResult PlayYoutube(IGameClient? requester, string url, CastOptions? options, out int castId) => Request(CastKind.Yt, requester, url, options, out castId);

    private CastResult AskHandlers(CastRequest request)
    {
        foreach (var handler in CastRequesting?.GetInvocationList() ?? [])
        {
            try
            {
                var r = ((CastRequestHandler) handler)(request);

                if (r != CastResult.Ok)
                {
                    return r;
                }
            }
            catch (Exception e)
            {
                Warn?.Invoke($"CastRequesting handler failed: {e.Message}");
            }
        }

        return CastResult.Ok;
    }

    public CastResult Request(CastKind kind, IGameClient? requester, string input, CastOptions? options, out int castId)
    {
        castId = 0;

        if (requester is { IsFakeClient: true } or { IsInGame: false })
        {
            return CastResult.NotAllowed;
        }

        input = kind == CastKind.Tts ? SanitizeTts(input) : input.Trim().Trim('"');
        options ??= new CastOptions();

        var asked = AskHandlers(new CastRequest(kind, requester, input, options));

        if (asked != CastResult.Ok)
        {
            return asked;
        }

        var bypass = options.Bypass;

        if (!bypass.HasFlag(CastBypass.Disabled))
        {
            if (!_cv.Enabled(kind))
            {
                return CastResult.FeatureDisabled;
            }

            if (IsAutoDisabled(kind))
            {
                return CastResult.AutoDisabled;
            }
        }

        if (input.Length == 0 || (kind == CastKind.Tts ? input.Length > _cv.TtsMaxChars : !MediaFetcher.IsYoutubeUrl(input)))
        {
            return CastResult.InvalidInput;
        }

        var id = requester?.SteamId.AsPrimitive() ?? 0;

        if (!bypass.HasFlag(CastBypass.Concurrency))
        {
            var active = _engine.Snapshot().Where(c => c.Kind == kind && !c.Finished).ToList();

            if (id != 0 && active.Any(c => c.RequesterSteamId == id))
            {
                return CastResult.AlreadyPlaying;
            }

            if (active.Count >= _cv.MaxConcurrent(kind))
            {
                return CastResult.CapacityFull;
            }
        }

        if (!bypass.HasFlag(CastBypass.Cooldown))
        {
            if (id != 0 && _personalUntil.TryGetValue((id, kind), out var until) && until > Now)
            {
                return CastResult.PersonalCooldown;
            }

            if (GlobalRemaining(kind) > 0)
            {
                return CastResult.GlobalCooldown;
            }

            _lastStart[(int) kind] = Now;
        }

        var cast = new Cast(kind, id, options.DisplayName ?? requester?.Name ?? "Server", input)
        {
            Recipients     = options.Recipients is { } list ? [.. list] : null,
            IgnoreCooldown = bypass.HasFlag(CastBypass.Cooldown),
            Volume         = Math.Clamp(options.Volume, 0, 100) / 100f,
        };

        castId = cast.Id;
        _engine.Add(cast);
        RequestAccepted?.Invoke(cast);

        var voice = options.Voice ?? _prefs.Get(id).TtsVoice;

        if (options.Voice is null && _cfg.TtsVoices.All(v => v.Voice != voice))
        {
            voice = _cfg.EdgeVoice;
        }

        var maxSeconds = _cv.MaxSeconds(kind);

        _ = Task.Run(async () =>
        {
            var ct  = cast.Cts.Token;
            var err = kind == CastKind.Yt
                ? await _fetcher.StreamYoutube(input, maxSeconds, cast.Stream, cast.SetMeta, ct).ConfigureAwait(false)
                : await _fetcher.Synthesize(input, voice, maxSeconds, cast.Stream, ct).ConfigureAwait(false);

            if (err is not null && !ct.IsCancellationRequested)
            {
                cast.Error = err;
            }

            cast.Stream.Complete();
        });

        return CastResult.Ok;
    }

    public IReadOnlyList<CastInfo> GetActiveCasts(CastKind? kind = null)
        => _engine.Snapshot().Where(c => !c.Finished && (kind is null || c.Kind == kind)).Select(c => c.Info).ToList();

    public bool StopCast(int castId) => _engine.Stop(c => c.Id == castId) > 0;

    public int StopAll(CastKind? kind = null) => _engine.Stop(c => kind is null || c.Kind == kind);

    public int StopByRequester(ulong requesterSteamId, CastKind? kind = null)
        => _engine.Stop(c => c.RequesterSteamId == requesterSteamId && (kind is null || c.Kind == kind));

    public CastSettings GetSettings(CastKind kind)
        => new(_cv.Enabled(kind), _cv.MaxSeconds(kind), _cv.MaxConcurrent(kind), _cv.GlobalCooldown(kind), _cv.PersonalCooldown(kind), _cv.AutoDisable(kind), _cv.AutoDisablePlayers(kind), IsAutoDisabled(kind));

    public void SetEnabled(CastKind kind, bool enabled) => _cv.SetEnabled(kind, enabled);

    public CastResult SetMaxSeconds(CastKind kind, int seconds)
        => SetInRange(seconds, 1, kind == CastKind.Tts ? 600 : 3600, v => _cv.SetMaxSeconds(kind, v));

    public CastResult SetMaxConcurrent(CastKind kind, int count) => SetInRange(count, 1, 5, v => _cv.SetMaxConcurrent(kind, v));

    public CastResult SetGlobalCooldown(CastKind kind, int seconds) => SetInRange(seconds, 0, 3600, v => _cv.SetGlobalCooldown(kind, v));

    public CastResult SetPersonalCooldown(CastKind kind, int seconds) => SetInRange(seconds, 0, 3600, v => _cv.SetPersonalCooldown(kind, v));

    public void SetAutoDisable(CastKind kind, bool enabled) => _cv.SetAutoDisable(kind, enabled);

    public CastResult SetAutoDisablePlayers(CastKind kind, int players) => SetInRange(players, 1, 64, v => _cv.SetAutoDisablePlayers(kind, v));

    public bool IsAutoDisabled(CastKind kind)
        => _cv.AutoDisable(kind) && _clients.GetGameClients(true).Count(c => !c.IsFakeClient && !c.IsHltv) >= _cv.AutoDisablePlayers(kind);

    public GeneralSettings GetGeneralSettings() => new(_cv.TtsMaxChars, _cv.FollowMuteAll, _cv.YtLoadTimeout);

    public CastResult SetYtLoadTimeout(int seconds) => SetInRange(seconds, 0, 600, _cv.SetYtLoadTimeout);

    public CastResult SetTtsMaxChars(int chars) => SetInRange(chars, 1, 1000, _cv.SetTtsMaxChars);

    public void SetFollowMuteAll(bool follow) => _cv.SetFollowMuteAll(follow);

    private static CastResult SetInRange(int value, int min, int max, Action<int> set)
    {
        if (value < min || value > max)
        {
            return CastResult.InvalidInput;
        }

        set(value);

        return CastResult.Ok;
    }

    private double GlobalRemaining(CastKind kind)
    {
        var cd   = _cv.GlobalCooldown(kind);
        var last = _lastStart[(int) kind];

        return cd > 0 && last != 0 ? cd - (Now - last) / 1000.0 : 0;
    }

    public double GetCooldownRemaining(ulong steamId, CastKind kind)
    {
        var personal = _personalUntil.TryGetValue((steamId, kind), out var until) ? (until - Now) / 1000.0 : 0;

        return Math.Max(0, Math.Max(personal, GlobalRemaining(kind)));
    }

    public ListenerSettings GetListenerSettings(ulong steamId)
    {
        var p = _prefs.Get(steamId);

        return new ListenerSettings(p.TtsMuted, p.YtMuted, p.TtsVolume, p.YtVolume, p.TtsVoice.Length == 0 ? _cfg.EdgeVoice : p.TtsVoice, [.. p.TtsMutedPlayers], [.. p.YtMutedPlayers]);
    }

    public void SetKindMuted(ulong steamId, CastKind kind, bool muted)
    {
        var p = _prefs.Get(steamId);

        if (kind == CastKind.Tts)
        {
            p.TtsMuted = muted;
        }
        else
        {
            p.YtMuted = muted;
        }

        Changed(steamId);
    }

    public void SetPlayerMuted(ulong steamId, CastKind kind, ulong targetSteamId, bool muted)
    {
        var list = _prefs.Get(steamId).MutedPlayers(kind);

        if (muted)
        {
            list.Add(targetSteamId);
        }
        else
        {
            list.Remove(targetSteamId);
        }

        Changed(steamId);
    }

    public CastResult SetVolume(ulong steamId, CastKind kind, int volume)
    {
        if (volume is < 0 or > 100)
        {
            return CastResult.InvalidInput;
        }

        var p = _prefs.Get(steamId);
        volume = PlayerPrefs.SnapVolume(volume);

        if (kind == CastKind.Tts)
        {
            p.TtsVolume = volume;
        }
        else
        {
            p.YtVolume = volume;
        }

        Changed(steamId);

        return CastResult.Ok;
    }

    public IReadOnlyList<TtsVoice> GetTtsVoices() => _cfg.TtsVoices.Select(v => new TtsVoice(v.Name, v.Voice)).ToList();

    public CastResult SetTtsVoice(ulong steamId, string voice)
    {
        if (_cfg.TtsVoices.All(v => v.Voice != voice))
        {
            return CastResult.InvalidInput;
        }

        _prefs.Get(steamId).TtsVoice = voice;
        Changed(steamId);

        return CastResult.Ok;
    }

    private void Changed(ulong steamId)
    {
        _prefs.Save(steamId);
        Raise(ListenerSettingsChanged, h => h(steamId));
    }

    public bool Audible(ulong listener, Cast cast)
    {
        var p = _prefs.Get(listener);

        if (cast.Recipients?.Contains(listener) == false || p.KindMuted(cast.Kind) || p.MutedPlayers(cast.Kind).Contains(cast.RequesterSteamId))
        {
            return false;
        }

        return !(_cv.FollowMuteAll && VoiceOff.ContainsKey(listener));
    }

    public float Gain(ulong listener, Cast cast)
    {
        if (!Audible(listener, cast))
        {
            return 0f;
        }

        var volume = cast.Kind == CastKind.Tts ? _cfg.TtsVolume : _cfg.MusicVolume;

        return volume * cast.Volume * _prefs.Get(listener).Volume(cast.Kind) / 100f;
    }

    public static string ResultKey(CastResult r, CastKind kind)
    {
        if (r == CastResult.InvalidInput)
        {
            return kind == CastKind.Tts ? "TTS.Result.InvalidTts" : "TTS.Result.InvalidYt";
        }

        return "TTS.Result." + r;
    }

    private static string SanitizeTts(string raw)
    {
        var sb = new StringBuilder(raw.Length);

        foreach (var ch in raw.Trim().Trim('"'))
        {
            if (char.IsControl(ch))
            {
                continue;
            }

            var c = JamoConsonants.IndexOf(ch);
            var v = JamoVowels.IndexOf(ch);

            if (c >= 0)
            {
                sb.Append((char) (0xAC00 + (c * 21 + 18) * 28));
            }
            else if (v >= 0)
            {
                sb.Append((char) (0xAC00 + (11 * 21 + v) * 28));
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString().Trim();
    }
}

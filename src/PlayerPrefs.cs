using System.Collections.Concurrent;
using Sharp.Modules.ClientPreferences.Shared;
using Sharp.Shared.Units;
using Tts.Shared;

namespace Tts;

internal sealed class ListenerPrefs
{
    public bool   TtsMuted;
    public bool   YtMuted;
    public int    TtsVolume = 100;
    public int    YtVolume  = 100;
    public string TtsVoice  = "";
    public readonly HashSet<ulong> TtsMutedPlayers = [];
    public readonly HashSet<ulong> YtMutedPlayers  = [];

    public bool KindMuted(CastKind k)             => k == CastKind.Tts ? TtsMuted : YtMuted;
    public int  Volume(CastKind k)                => k == CastKind.Tts ? TtsVolume : YtVolume;
    public HashSet<ulong> MutedPlayers(CastKind k) => k == CastKind.Tts ? TtsMutedPlayers : YtMutedPlayers;
}

internal sealed class PlayerPrefs
{
    private const string KTtsMute = "tts.mute", KYtMute = "yt.mute";
    private const string KTtsVol  = "tts.volume", KYtVol = "yt.volume";
    private const string KVoice   = "tts.voice";
    private const string KTtsList = "tts.mutelist", KYtList = "yt.mutelist";

    private readonly ConcurrentDictionary<ulong, ListenerPrefs> _prefs = new();
    private readonly Func<IClientPreference?> _cookies;

    public PlayerPrefs(Func<IClientPreference?> cookies) => _cookies = cookies;

    public ListenerPrefs Get(ulong steamId) => _prefs.GetOrAdd(steamId, _ => new ListenerPrefs());

    public static int SnapVolume(int volume) => volume <= 0 ? 0 : Math.Clamp((int) Math.Round(volume / 5.0) * 5, 5, 100);

    public void Load(ulong steamId)
    {
        if (_cookies() is not { } cp)
        {
            return;
        }

        SteamID id = steamId;

        if (!cp.IsLoaded(id))
        {
            return;
        }

        var p = Get(steamId);

        p.TtsMuted  = cp.GetCookie(id, KTtsMute)?.GetNumber() is > 0;
        p.YtMuted   = cp.GetCookie(id, KYtMute)?.GetNumber() is > 0;
        p.TtsVolume = SnapVolume((int) Math.Clamp(cp.GetCookie(id, KTtsVol)?.GetNumber() ?? 100, 0, 100));
        p.YtVolume  = SnapVolume((int) Math.Clamp(cp.GetCookie(id, KYtVol)?.GetNumber() ?? 100, 0, 100));
        p.TtsVoice  = cp.GetCookie(id, KVoice)?.GetString() ?? "";
        ParseList(cp.GetCookie(id, KTtsList)?.GetString(), p.TtsMutedPlayers);
        ParseList(cp.GetCookie(id, KYtList)?.GetString(), p.YtMutedPlayers);
    }

    public void Save(ulong steamId)
    {
        if (_cookies() is not { } cp)
        {
            return;
        }

        SteamID id = steamId;

        if (!cp.IsLoaded(id))
        {
            return;
        }

        var p = Get(steamId);
        cp.SetCookie(id, KTtsMute, p.TtsMuted ? 1L : 0L);
        cp.SetCookie(id, KYtMute, p.YtMuted ? 1L : 0L);
        cp.SetCookie(id, KTtsVol, (long) p.TtsVolume);
        cp.SetCookie(id, KYtVol, (long) p.YtVolume);
        cp.SetCookie(id, KVoice, p.TtsVoice);
        cp.SetCookie(id, KTtsList, string.Join(',', p.TtsMutedPlayers));
        cp.SetCookie(id, KYtList, string.Join(',', p.YtMutedPlayers));
    }

    private static void ParseList(string? s, HashSet<ulong> into)
    {
        into.Clear();

        if (string.IsNullOrWhiteSpace(s))
        {
            return;
        }

        foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (ulong.TryParse(part, out var v))
            {
                into.Add(v);
            }
        }
    }
}

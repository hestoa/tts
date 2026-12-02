using Sharp.Shared.Enums;
using Sharp.Shared.Managers;
using Sharp.Shared.Objects;
using Tts.Shared;

namespace Tts;

internal sealed class CastConVars
{
    private readonly IConVarManager _cvars;
    private readonly List<IConVar>  _all = [];

    private readonly IConVar _ttsEnable, _ytEnable;
    private readonly IConVar _ttsMaxSeconds, _ytMaxSeconds;
    private readonly IConVar _ttsMaxConcurrent, _ytMaxConcurrent;
    private readonly IConVar _ttsCdGlobal, _ytCdGlobal;
    private readonly IConVar _ttsCdPersonal, _ytCdPersonal;
    private readonly IConVar _ttsAuto, _ytAuto;
    private readonly IConVar _ttsAutoPlayers, _ytAutoPlayers;

    private readonly IConVar _ttsMaxChars;
    private readonly IConVar _followMuteAll;
    private readonly IConVar _ytLoadTimeout;

    public CastConVars(IConVarManager cvars)
    {
        _cvars = cvars;

        _ttsEnable        = Bool("tts_enable", true, "1 = !tts enabled");
        _ytEnable         = Bool("yt_enable", true, "1 = !yt enabled");
        _ttsMaxSeconds    = Int("tts_max_seconds", 30, 1, 600, "Max seconds one !tts may speak (longer audio is cut)");
        _ytMaxSeconds     = Int("yt_max_seconds", 600, 1, 3600, "Max seconds one !yt may play (longer audio is cut)");
        _ttsMaxConcurrent = Int("tts_max_concurrent", 3, 1, 5, "How many !tts can play at the same time (1-5)");
        _ytMaxConcurrent  = Int("yt_max_concurrent", 1, 1, 5, "How many !yt can play at the same time (1-5)");
        _ttsCdGlobal      = Int("tts_cooldown_global", 0, 0, 3600, "Seconds between any two !tts (from the start of the last one)");
        _ytCdGlobal       = Int("yt_cooldown_global", 0, 0, 3600, "Seconds between any two !yt (from the start of the last one)");
        _ttsCdPersonal    = Int("tts_cooldown_personal", 3, 0, 3600, "Seconds a player waits after their own !tts ended");
        _ytCdPersonal     = Int("yt_cooldown_personal", 10, 0, 3600, "Seconds a player waits after their own !yt ended");
        _ttsAuto          = Bool("tts_auto_disable", false, "1 = block new !tts while the server has tts_auto_disable_players or more players");
        _ytAuto           = Bool("yt_auto_disable", false, "1 = block new !yt while the server has yt_auto_disable_players or more players");
        _ttsAutoPlayers   = Int("tts_auto_disable_players", 20, 1, 64, "Player count (humans) at which !tts is auto-disabled");
        _ytAutoPlayers    = Int("yt_auto_disable_players", 20, 1, 64, "Player count (humans) at which !yt is auto-disabled");

        _ttsMaxChars   = Int("tts_max_chars", 200, 1, 1000, "Max characters of one !tts text");
        _followMuteAll = Bool("tts_follow_muteall", true, "1 = scoreboard 'mute all' (voice_modenable 0) also mutes TTS/YT for that player");
        _ytLoadTimeout = Int("yt_load_timeout", 15, 0, 600, "Seconds a !yt may take to load before it is cancelled (0 = no limit)");
    }

    public event Action<CastKind?>? Changed;

    public IReadOnlyList<IConVar> All => _all;

    private IConVar Bool(string name, bool def, string help)
        => Hook(_cvars.FindConVar(name) ?? _cvars.CreateConVar(name, def, help, ConVarFlags.Release), name);

    private IConVar Int(string name, int def, int min, int max, string help)
        => Hook(_cvars.FindConVar(name) ?? _cvars.CreateConVar(name, def, min, max, help, ConVarFlags.Release), name);

    private IConVar Hook(IConVar? cv, string name)
    {
        if (cv is null)
        {
            throw new InvalidOperationException($"cannot create convar {name}");
        }

        _cvars.InstallChangeHook(cv, OnChanged);
        _all.Add(cv);

        return cv;
    }

    private void OnChanged(IConVar cv)
    {
        if (cv.Name is "tts_max_chars" or "tts_follow_muteall")
        {
            Changed?.Invoke(null);

            return;
        }

        Changed?.Invoke(cv.Name.StartsWith("yt_", StringComparison.Ordinal) ? CastKind.Yt : CastKind.Tts);
    }

    public void Unhook()
    {
        foreach (var cv in _all)
        {
            _cvars.RemoveChangeHook(cv, OnChanged);
        }
    }

    private IConVar Pick(CastKind k, IConVar tts, IConVar yt) => k == CastKind.Tts ? tts : yt;

    public bool Enabled(CastKind k)            => Pick(k, _ttsEnable, _ytEnable).GetBool();
    public int  MaxSeconds(CastKind k)         => Pick(k, _ttsMaxSeconds, _ytMaxSeconds).GetInt32();
    public int  MaxConcurrent(CastKind k)      => Math.Clamp(Pick(k, _ttsMaxConcurrent, _ytMaxConcurrent).GetInt32(), 1, 5);
    public int  GlobalCooldown(CastKind k)     => Pick(k, _ttsCdGlobal, _ytCdGlobal).GetInt32();
    public int  PersonalCooldown(CastKind k)   => Pick(k, _ttsCdPersonal, _ytCdPersonal).GetInt32();
    public bool AutoDisable(CastKind k)        => Pick(k, _ttsAuto, _ytAuto).GetBool();
    public int  AutoDisablePlayers(CastKind k) => Pick(k, _ttsAutoPlayers, _ytAutoPlayers).GetInt32();
    public int  TtsMaxChars                    => _ttsMaxChars.GetInt32();
    public bool FollowMuteAll                  => _followMuteAll.GetBool();
    public int  YtLoadTimeout                  => _ytLoadTimeout.GetInt32();

    public void SetEnabled(CastKind k, bool v)           => Pick(k, _ttsEnable, _ytEnable).Set(v);
    public void SetMaxSeconds(CastKind k, int v)         => Pick(k, _ttsMaxSeconds, _ytMaxSeconds).Set(v);
    public void SetMaxConcurrent(CastKind k, int v)      => Pick(k, _ttsMaxConcurrent, _ytMaxConcurrent).Set(v);
    public void SetGlobalCooldown(CastKind k, int v)     => Pick(k, _ttsCdGlobal, _ytCdGlobal).Set(v);
    public void SetPersonalCooldown(CastKind k, int v)   => Pick(k, _ttsCdPersonal, _ytCdPersonal).Set(v);
    public void SetAutoDisable(CastKind k, bool v)       => Pick(k, _ttsAuto, _ytAuto).Set(v);
    public void SetAutoDisablePlayers(CastKind k, int v) => Pick(k, _ttsAutoPlayers, _ytAutoPlayers).Set(v);
    public void SetTtsMaxChars(int v)                    => _ttsMaxChars.Set(v);
    public void SetFollowMuteAll(bool v)                 => _followMuteAll.Set(v);
    public void SetYtLoadTimeout(int v)                  => _ytLoadTimeout.Set(v);
}

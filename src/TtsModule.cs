using System.Collections.Immutable;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Sharp.Modules.AdminManager.Shared;
using Sharp.Modules.ClientPreferences.Shared;
using Sharp.Modules.LocalizerManager.Shared;
using Sharp.Modules.TargetingManager.Shared;
using Sharp.Shared;
using Sharp.Shared.Definition;
using Sharp.Shared.Enums;
using Sharp.Shared.HookParams;
using Sharp.Shared.Listeners;
using Sharp.Shared.Managers;
using Sharp.Shared.Objects;
using Sharp.Shared.Types;
using Sharp.Shared.Units;
using Tts.Shared;

namespace Tts;

public sealed class TtsModule : IModSharpModule, IGameListener, IClientListener
{
    private const string ModuleIdentity = "TTS";
    private const string LocaleName     = "tts";

    private readonly ISharedSystem      _shared;
    private readonly IModSharp          _modSharp;
    private readonly IClientManager     _clients;
    private readonly ILogger<TtsModule> _logger;
    private readonly string             _moduleDir;
    private readonly TtsConfig          _cfg;
    private readonly MediaFetcher       _fetcher;
    private readonly PlayerPrefs        _prefs;
    private readonly Lang               _lang;

    private CastConVars?  _cv;
    private AudioEngine?  _engine;
    private CastService?  _svc;
    private HudIndicator? _hud;

    private IModSharpModuleInterface<IClientPreference>? _cookies;
    private IDisposable?                                  _cookieListener;
    private IModSharpModuleInterface<IAdminManager>?     _admin;
    private bool                                          _adminRegistered;
    private IModSharpModuleInterface<ILocalizerManager>? _localizer;
    private IModSharpModuleInterface<ITargetingManager>? _targeting;

    private readonly (string Name, IClientManager.DelegateClientCommand Callback)[] _commands;

    public TtsModule(ISharedSystem sharedSystem, string dllPath, string sharpPath, Version version, IConfiguration coreConfiguration, bool hotReload)
    {
        _shared    = sharedSystem;
        _modSharp  = sharedSystem.GetModSharp();
        _clients   = sharedSystem.GetClientManager();
        _logger    = sharedSystem.GetLoggerFactory().CreateLogger<TtsModule>();
        _moduleDir = Directory.Exists(dllPath) ? dllPath : Path.GetDirectoryName(dllPath)!;
        _cfg       = TtsConfig.Load(Path.Combine(sharpPath, "configs", "tts.jsonc"), m => _logger.LogWarning("{Message}", m));
        _fetcher   = new MediaFetcher(_cfg, _moduleDir, m => _logger.LogWarning("{Message}", m));
        _prefs     = new PlayerPrefs(() => _cookies?.Instance);
        _lang      = new Lang(() => _localizer?.Instance, _clients, _logger, _cfg);

        _commands =
        [
            ("tts", (c, a) => OnPlay(c, a, CastKind.Tts)),
            ("yt", (c, a) => OnPlay(c, a, CastKind.Yt)),
            ("ttsmute", (c, a) => OnMute(c, a, CastKind.Tts)),
            ("ytmute", (c, a) => OnMute(c, a, CastKind.Yt)),
            ("ttsvolume", (c, a) => OnVolume(c, a, CastKind.Tts)),
            ("ytvolume", (c, a) => OnVolume(c, a, CastKind.Yt)),
            ("ttsvoice", OnVoice),
            ("ttsskip", (c, a) => OnSkip(c, CastKind.Tts)),
            ("ytskip", (c, a) => OnSkip(c, CastKind.Yt)),
            ("ytnow", OnNow),
        ];
    }

    public string DisplayName   => "TTS";
    public string DisplayAuthor => "ptptpt";

    int IGameListener.ListenerVersion    => IGameListener.ApiVersion;
    int IGameListener.ListenerPriority   => 0;
    int IClientListener.ListenerVersion  => IClientListener.ApiVersion;
    int IClientListener.ListenerPriority => 0;

    private static Loc KindName(CastKind k) => new(k == CastKind.Tts ? "TTS.Kind.Tts" : "TTS.Kind.Yt");
    private static string KindCmd(CastKind k)  => k == CastKind.Tts ? "tts" : "yt";

    public bool Init()
    {
        try
        {
            OpusEncoder.InstallResolver(Path.GetFullPath(Path.Combine(_modSharp.GetGamePath(), "..", "bin")));

            _cv     = new CastConVars(_shared.GetConVarManager());
            _engine = new AudioEngine(_modSharp, _cfg, BuildListeners, (id, c) => _svc!.Gain(id, c), k => _cv.MaxSeconds(k), () => _cv.YtLoadTimeout);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "init failed (engine2 opus / convars)");

            return false;
        }

        Action<string> warn = m => _logger.LogWarning("{Message}", m);

        _svc = new CastService(_clients, _cfg, _cv, _fetcher, _prefs, _engine) { Warn = warn };
        _hud = new HudIndicator(_shared.GetPanoramaManager(), _cfg) { Warn = warn };

        _engine.Warn = warn;
        Task.Run(() => Warmup.Run(_cfg));

        _svc.ListenerSettingsChanged += _ => _engine.Invalidate();
        _svc.SettingsChanged         += _ => _engine.Invalidate();

        _svc.RequestAccepted += OnRequestAccepted;
        _svc.CastFailed      += (c, err) => _lang.ErrorTo(c.Recipients, err);
        _engine.CastStarted  += OnCastStarted;
        _engine.CastFinished += _hud.OnCastFinished;

        _shared.GetHookManager().ClientSpeaking.InstallHookPost(OnClientSpeaking);

        foreach (var (name, cb) in _commands)
        {
            _clients.InstallCommandCallback(name, cb);
        }

        _modSharp.InstallGameFrameHook(null, OnGameFramePost);
        _modSharp.InstallGameListener(this);
        _clients.InstallClientListener(this);
        WriteDefaultCfg();

        _logger.LogInformation("loaded. yt-dlp={YtDlp} ffmpeg={Ffmpeg} tts={Engine}", _fetcher.Resolve(_cfg.YtDlpPath), _fetcher.Resolve(_cfg.FfmpegPath), _cfg.TtsEngine);

        return true;
    }

    public void PostInit()
    {
        _shared.GetSharpModuleManager().RegisterSharpModuleInterface<ITtsApi>(this, ITtsApi.Identity, _svc!);
    }

    public void OnClientPutInServer(IGameClient client)
    {
        if (client.IsFakeClient || client.IsHltv)
        {
            return;
        }

        _engine?.Invalidate();
        _hud?.Prepare(client.Slot);
        _ = _lang.Text(client, "TTS.Yt.Loading", "");
    }

    public void OnClientDisconnecting(IGameClient client, NetworkDisconnectionReason reason)
    {
        if (client.IsFakeClient || _engine is null)
        {
            return;
        }

        var steamId = client.SteamId.AsPrimitive();

        _engine.Stop(c => c.RequesterSteamId == steamId);
        _engine.Forget(client.Slot);
        _svc?.VoiceOff.TryRemove(steamId, out _);
        _hud?.Forget(client.Slot);
    }

    public void OnAllModulesLoaded() => ResolveOptionalModules();

    public void OnLibraryConnected(string name) => ResolveOptionalModules();

    public void OnLibraryDisconnect(string name)
    {
        if (name.Contains("ClientPreferences", StringComparison.OrdinalIgnoreCase))
        {
            _cookieListener?.Dispose();
            _cookieListener = null;
            _cookies        = null;
        }

        if (name.Contains("AdminManager", StringComparison.OrdinalIgnoreCase))
        {
            _admin           = null;
            _adminRegistered = false;
        }

        if (name.Contains("LocalizerManager", StringComparison.OrdinalIgnoreCase))
        {
            _localizer = null;
        }

        if (name.Contains("TargetingManager", StringComparison.OrdinalIgnoreCase))
        {
            _targeting = null;
        }
    }

    public void Shutdown()
    {
        _modSharp.RemoveGameFrameHook(null, OnGameFramePost);
        _modSharp.RemoveGameListener(this);
        _clients.RemoveClientListener(this);
        _shared.GetHookManager().ClientSpeaking.RemoveHookPost(OnClientSpeaking);

        foreach (var (name, cb) in _commands)
        {
            _clients.RemoveCommandCallback(name, cb);
        }

        _cookieListener?.Dispose();
        _cv?.Unhook();
        _engine?.Dispose();
        _hud?.Dispose();
    }

    private void ResolveOptionalModules()
    {
        var modules = _shared.GetSharpModuleManager();

        if (_localizer?.Instance is null)
        {
            _localizer = modules.GetOptionalSharpModuleInterface<ILocalizerManager>(ILocalizerManager.Identity);

            if (_localizer?.Instance is { } lm)
            {
                try
                {
                    lm.LoadLocaleFile(LocaleName, true);
                }
                catch (Exception e)
                {
                    _logger.LogWarning("locales/{Name}.json not loaded ({Error}); using built-in texts", LocaleName, e.Message);
                }
            }
        }

        if (_targeting?.Instance is null)
        {
            _targeting = modules.GetOptionalSharpModuleInterface<ITargetingManager>(ITargetingManager.Identity);
        }

        if (_cookies?.Instance is null)
        {
            _cookies = modules.GetOptionalSharpModuleInterface<IClientPreference>(IClientPreference.Identity);

            if (_cookies?.Instance is { } cp)
            {
                _cookieListener?.Dispose();
                _cookieListener = cp.ListenOnLoad(c => _prefs.Load(c.SteamId.AsPrimitive()));
                _logger.LogInformation("ClientPreferences connected: personal settings are saved");

                try
                {
                    foreach (var c in _clients.GetGameClients())
                    {
                        _prefs.Load(c.SteamId.AsPrimitive());
                    }
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        if (_admin?.Instance is null)
        {
            _admin           = modules.GetOptionalSharpModuleInterface<IAdminManager>(IAdminManager.Identity);
            _adminRegistered = false;
        }

        if (!_adminRegistered && _admin?.Instance is { } am)
        {
            try
            {
                RegisterAdminCommands(am.GetCommandRegistry(ModuleIdentity));
                _adminRegistered = true;
                _logger.LogInformation("admin commands registered (permission {Permission})", _cfg.AdminPermission);

                _modSharp.ServerCommand("ms_reload_admins");
            }
            catch (InvalidOperationException)
            {
            }
            catch (Exception e)
            {
                _logger.LogWarning("admin commands not registered: {Error}", e.Message);
            }
        }
    }

    public void OnServerSpawn()
        => _modSharp.ServerCommand("exec tts.cfg");

    public void OnResourcePrecache()
    {
        if (!string.IsNullOrWhiteSpace(_cfg.HudLayout))
        {
            _modSharp.PrecacheResource(_cfg.HudLayout);
        }
    }

    private void WriteDefaultCfg()
    {
        try
        {
            var dir  = Path.Combine(_modSharp.GetGamePath(), "cfg");
            var path = Path.Combine(dir, "tts.cfg");

            if (!Directory.Exists(dir) || File.Exists(path))
            {
                return;
            }

            var sb = new StringBuilder("// TTS settings (executed on every map start)\n");

            foreach (var cv in _cv!.All)
            {
                var v = cv.GetString().ToLowerInvariant() switch
                {
                    "true"  => "1",
                    "false" => "0",
                    var s   => s,
                };

                sb.Append($"{cv.Name} \"{v}\"\n");
            }

            File.WriteAllText(path, sb.ToString());
        }
        catch (Exception e)
        {
            _logger.LogWarning("could not write tts.cfg: {Error}", e.Message);
        }
    }

    private void OnGameFramePost(bool simulating, bool firstTick, bool lastTick)
    {
        try
        {
            _engine?.OnGameFrame();
            PollVoiceModEnable();
            UpdateHudRows();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "frame error, stopping all casts");
            _engine?.Stop(_ => true);
        }
    }

    private List<(PlayerSlot, ulong)> BuildListeners()
    {
        var list = new List<(PlayerSlot, ulong)>();

        foreach (var c in _clients.GetGameClients(true))
        {
            if (!c.IsFakeClient && !c.IsHltv)
            {
                list.Add((c.Slot, c.SteamId.AsPrimitive()));
            }
        }

        return list;
    }

    private long _nextVoicePoll;
    private int  _voicePollPart;

    private void PollVoiceModEnable()
    {
        if (_engine is null || _engine.Idle || _cv is not { FollowMuteAll: true })
        {
            return;
        }

        var now = Environment.TickCount64;

        if (now < _nextVoicePoll)
        {
            return;
        }

        var interval = Math.Max(_cfg.MuteAllPollMs, 500);
        var everyone = now - _nextVoicePoll > interval;

        _nextVoicePoll = now + interval / 8;
        _voicePollPart = (_voicePollPart + 1) & 7;

        foreach (var c in _clients.GetGameClients(true))
        {
            if (c.IsFakeClient || c.IsHltv || (!everyone && (c.Slot.AsPrimitive() & 7) != _voicePollPart))
            {
                continue;
            }

            _clients.QueryConVar(c, "voice_modenable", OnVoiceModEnable);
        }
    }

    private void OnVoiceModEnable(IGameClient client, QueryConVarValueStatus status, string name, string value)
    {
        var id  = client.SteamId.AsPrimitive();
        var off = status == QueryConVarValueStatus.ValueIntact && (value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0");

        if (off ? _svc!.VoiceOff.TryAdd(id, 0) : _svc!.VoiceOff.TryRemove(id, out _))
        {
            _engine!.Invalidate();
        }
    }

    private readonly long[] _lastSpoke = new long[64];
    private long     _nextRowUpdate;
    private IConVar? _allTalk;

    private void OnClientSpeaking(IClientSpeakingHookParams param, HookReturnValue<EmptyHookReturn> ret)
    {
        var slot = param.Client.Slot.AsPrimitive();

        if ((uint) slot < (uint) _lastSpoke.Length)
        {
            _lastSpoke[slot] = Environment.TickCount64;
        }
    }

    private void UpdateHudRows()
    {
        if (_hud is null || _cv is null || !_hud.IsShown)
        {
            return;
        }

        var now = Environment.TickCount64;

        if (now < _nextRowUpdate)
        {
            return;
        }

        _nextRowUpdate = now + 100;
        _hud.ApplyOffset(_cfg.HudOffsetY);

        _allTalk ??= _shared.GetConVarManager().FindConVar("sv_alltalk");

        var clients = _clients.GetGameClientList(true);
        var allTalk = _allTalk?.GetBool() ?? false;
        var total   = 0;

        Array.Clear(_speakersByTeam);

        foreach (var c in clients)
        {
            var s = c.Slot.AsPrimitive();

            if (!c.IsFakeClient && (uint) s < (uint) _lastSpoke.Length && now - _lastSpoke[s] < _cfg.HudSpeakerHoldMs)
            {
                _speakersByTeam[TeamIndex(c)]++;
                total++;
            }
        }

        foreach (var c in clients)
        {
            if (!c.IsFakeClient && !c.IsHltv)
            {
                _hud.PlaceForPlayer(c.Slot, c.SteamId.AsPrimitive(), allTalk ? total : _speakersByTeam[TeamIndex(c)], _cfg.HudMaxRows, _svc!.Audible);
            }
        }
    }

    private readonly int[] _speakersByTeam = new int[8];

    private static int TeamIndex(IGameClient client) => (int) (client.GetPlayerController()?.Team ?? CStrikeTeam.UnAssigned) & 7;

    private void OnRequestAccepted(Cast c)
    {
        if (c.Kind == CastKind.Yt)
        {
            _lang.To(c.Recipients, "TTS.Yt.Loading", c.RequesterName);
        }
    }

    private void OnCastStarted(Cast c)
    {
        _hud!.OnCastStarted(c);
        _nextRowUpdate = 0;

        if (c.Kind == CastKind.Yt)
        {
            _lang.To(c.Recipients, "TTS.Yt.NowPlaying", c.Stream.Label, c.RequesterName);
        }
    }

    private List<IGameClient> FindTargets(IGameClient? caller, string query)
    {
        query = query.Trim().Trim('"');

        IEnumerable<IGameClient> found;

        if (_targeting?.Instance is { } targeting)
        {
            found = targeting.GetByTarget(caller, query);
        }
        else
        {
            var clients = _clients.GetGameClientList(true);
            var exact   = clients.Where(c => c.Name.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();

            found = exact.Count > 0 ? exact : clients.Where(c => c.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var humans = found.Where(c => !c.IsFakeClient && !c.IsHltv).ToList();

        if (humans.Count == 0)
        {
            _lang.Tell(caller, "TTS.Target.NotFound", query);
        }

        return humans;
    }

    private IGameClient? FindTarget(IGameClient? caller, string query)
    {
        var found = FindTargets(caller, query);

        if (found.Count > 1)
        {
            _lang.Tell(caller, "TTS.Target.Multiple", string.Join(", ", found.Select(f => f.Name)));
        }

        return found.Count == 1 ? found[0] : null;
    }

    private ECommandAction OnPlay(IGameClient client, StringCommand command, CastKind kind)
    {
        if (command.ArgString.Trim().Length == 0)
        {
            _lang.Tell(client, kind == CastKind.Tts ? "TTS.Usage.Tts" : "TTS.Usage.Yt");

            return ECommandAction.Stopped;
        }

        var r = _svc!.Request(kind, client, command.ArgString, null, out _);

        if (r != CastResult.Ok && r != CastResult.Blocked)
        {
            var left = Math.Ceiling(_svc.GetCooldownRemaining(client.SteamId.AsPrimitive(), kind));
            _lang.Tell(client, CastService.ResultKey(r, kind), KindName(kind), left);
        }

        return ECommandAction.Stopped;
    }

    private ECommandAction OnMute(IGameClient client, StringCommand command, CastKind kind)
    {
        var id  = client.SteamId.AsPrimitive();
        var arg = command.ArgString.Trim();

        if (arg.Length == 0)
        {
            var muted = !_prefs.Get(id).KindMuted(kind);
            _svc!.SetKindMuted(id, kind, muted);
            _lang.Tell(client, muted ? "TTS.Mute.AllOn" : "TTS.Mute.AllOff", KindName(kind), KindCmd(kind));

            return ECommandAction.Stopped;
        }

        if (FindTarget(client, arg) is not { } target)
        {
            return ECommandAction.Stopped;
        }

        var tid    = target.SteamId.AsPrimitive();
        var nowOff = !_prefs.Get(id).MutedPlayers(kind).Contains(tid);
        _svc!.SetPlayerMuted(id, kind, tid, nowOff);
        _lang.Tell(client, nowOff ? "TTS.Mute.PlayerOn" : "TTS.Mute.PlayerOff", target.Name, KindName(kind));

        return ECommandAction.Stopped;
    }

    private ECommandAction OnVolume(IGameClient client, StringCommand command, CastKind kind)
    {
        var id = client.SteamId.AsPrimitive();

        if (!int.TryParse(command.ArgString.Trim(), out var v))
        {
            _lang.Tell(client, "TTS.Volume.Usage", KindCmd(kind), _prefs.Get(id).Volume(kind));

            return ECommandAction.Stopped;
        }

        if (_svc!.SetVolume(id, kind, v) == CastResult.Ok)
        {
            _lang.Tell(client, "TTS.Volume.Set", KindName(kind), _prefs.Get(id).Volume(kind));
        }
        else
        {
            _lang.Tell(client, "TTS.Volume.Range");
        }

        return ECommandAction.Stopped;
    }

    private ECommandAction OnVoice(IGameClient client, StringCommand command)
    {
        var voices  = _cfg.TtsVoices;
        var id      = client.SteamId.AsPrimitive();
        var current = _svc!.GetListenerSettings(id).TtsVoice;

        if (!int.TryParse(command.ArgString.Trim(), out var n) || n < 1 || n > voices.Count)
        {
            var list = string.Join("  ", voices.Select((x, i) => $"{(x.Voice == current ? ChatColor.Gold : ChatColor.White)}{i + 1}.{x.Name}{ChatColor.White}"));
            _lang.Tell(client, "TTS.Voice.Usage", list);

            return ECommandAction.Stopped;
        }

        _svc.SetTtsVoice(id, voices[n - 1].Voice);
        _lang.Tell(client, "TTS.Voice.Set", voices[n - 1].Name);

        return ECommandAction.Stopped;
    }

    private ECommandAction OnSkip(IGameClient client, CastKind kind)
    {
        var n = _svc!.StopByRequester(client.SteamId.AsPrimitive(), kind);
        _lang.Tell(client, n > 0 ? "TTS.Skip.Done" : "TTS.Skip.None", KindName(kind));

        return ECommandAction.Stopped;
    }

    private static string Clock(long seconds) => $"{seconds / 60}:{seconds % 60:00}";

    private ECommandAction OnNow(IGameClient client, StringCommand command)
    {
        var id    = client.SteamId.AsPrimitive();
        var casts = _engine!.Snapshot().Where(c => c.Kind == CastKind.Yt && c.Recipients?.Contains(id) != false).ToList();

        if (casts.Count == 0)
        {
            _lang.Tell(client, "TTS.Skip.None", KindName(CastKind.Yt));
        }

        foreach (var c in casts)
        {
            if (!c.Started)
            {
                _lang.Tell(client, "TTS.Now.Loading", c.RequesterName);

                continue;
            }

            var length = c.DurationSeconds > 0 ? Clock(c.DurationSeconds) : "?";
            _lang.Tell(client, "TTS.Now.Playing", c.RequesterName, c.Stream.Label, Clock(c.SamplesPlayed / MediaFetcher.SampleRate), length);
        }

        return ECommandAction.Stopped;
    }

    private void RegisterAdminCommands(IAdminCommandRegistry reg)
    {
        var perm = ImmutableArray.Create(_cfg.AdminPermission);
        reg.RegisterPermissions(perm);

        foreach (var k in (CastKind[]) [CastKind.Tts, CastKind.Yt])
        {
            var p = KindCmd(k);

            reg.RegisterAdminCommand($"{p}toggle", (_, a) => AdminToggle(a, k), perm);
            reg.RegisterAdminCommand($"{p}stop", (c, a) => AdminStop(c, a, k), perm);
            reg.RegisterAdminCommand($"{p}maxlen", (c, a) => AdminInt(c, a, k, "TTS.Label.MaxSeconds", _cv!.MaxSeconds, v => _svc!.SetMaxSeconds(k, v)), perm);
            reg.RegisterAdminCommand($"{p}maxplayers", (c, a) => AdminInt(c, a, k, "TTS.Label.MaxConcurrent", _cv!.MaxConcurrent, v => _svc!.SetMaxConcurrent(k, v)), perm);
            reg.RegisterAdminCommand($"{p}gcd", (c, a) => AdminInt(c, a, k, "TTS.Label.GlobalCooldown", _cv!.GlobalCooldown, v => _svc!.SetGlobalCooldown(k, v)), perm);
            reg.RegisterAdminCommand($"{p}cd", (c, a) => AdminInt(c, a, k, "TTS.Label.PersonalCooldown", _cv!.PersonalCooldown, v => _svc!.SetPersonalCooldown(k, v)), perm);
            reg.RegisterAdminCommand($"{p}auto", (c, a) => AdminBool(c, a, "TTS.Label.AutoDisable", KindName(k), _cv!.AutoDisable(k), v => _svc!.SetAutoDisable(k, v)), perm);
            reg.RegisterAdminCommand($"{p}autoplayers", (c, a) => AdminInt(c, a, k, "TTS.Label.AutoPlayers", _cv!.AutoDisablePlayers, v => _svc!.SetAutoDisablePlayers(k, v)), perm);
        }

        reg.RegisterAdminCommand("ttsmaxchars", (c, a) => AdminInt(c, a, CastKind.Tts, "TTS.Label.MaxChars", _ => _cv!.TtsMaxChars, v => _svc!.SetTtsMaxChars(v)), perm);
        reg.RegisterAdminCommand("ytloadtimeout", (c, a) => AdminInt(c, a, CastKind.Yt, "TTS.Label.LoadTimeout", _ => _cv!.YtLoadTimeout, v => _svc!.SetYtLoadTimeout(v)), perm);
        reg.RegisterAdminCommand("ttsfollowmute", (c, a) => AdminBool(c, a, "TTS.Label.FollowMuteAll", null, _cv!.FollowMuteAll, _svc!.SetFollowMuteAll), perm);
    }

    private static bool ParseToggle(string arg, bool current)
        => arg.Trim() switch
        {
            "1" or "on"  => true,
            "0" or "off" => false,
            _            => !current,
        };

    private void AdminToggle(StringCommand cmd, CastKind kind)
    {
        var on = ParseToggle(cmd.ArgString, _cv!.Enabled(kind));
        _svc!.SetEnabled(kind, on);
        _lang.All(on ? "TTS.Admin.Enabled" : "TTS.Admin.Disabled", KindName(kind));
    }

    private void AdminStop(IGameClient? issuer, StringCommand cmd, CastKind kind)
    {
        var arg = cmd.ArgString.Trim();

        if (arg.Length == 0 || arg.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            _lang.All("TTS.Admin.Stopped", KindName(kind), _svc!.StopAll(kind));

            return;
        }

        var targets = FindTargets(issuer, arg);

        if (targets.Count > 0)
        {
            _lang.All("TTS.Admin.Stopped", KindName(kind), targets.Sum(t => _svc!.StopByRequester(t.SteamId.AsPrimitive(), kind)));
        }
    }

    private void AdminInt(IGameClient? issuer, StringCommand cmd, CastKind kind, string labelKey, Func<CastKind, int> get, Func<int, CastResult> set)
    {
        var label = _lang.Text(issuer, labelKey);

        if (!int.TryParse(cmd.ArgString.Trim(), out var v))
        {
            _lang.Tell(issuer, "TTS.Admin.Current", KindName(kind), label, get(kind));

            return;
        }

        if (set(v) == CastResult.Ok)
        {
            _lang.Tell(issuer, "TTS.Admin.Set", KindName(kind), label, v);
        }
        else
        {
            _lang.Tell(issuer, "TTS.Admin.OutOfRange", v);
        }
    }

    private void AdminBool(IGameClient? issuer, StringCommand cmd, string labelKey, Loc? labelArg, bool current, Action<bool> set)
    {
        var on = ParseToggle(cmd.ArgString, current);
        set(on);
        _lang.Tell(issuer, "TTS.Admin.Bool", _lang.Text(issuer, labelKey, labelArg), _lang.Text(issuer, on ? "TTS.State.On" : "TTS.State.Off"));
    }
}

using Sharp.Shared;
using Sharp.Shared.Enums;
using Sharp.Shared.GameEntities;
using Sharp.Shared.Managers;
using Sharp.Shared.Units;
using Tts.Shared;

namespace Tts;

internal sealed class HudIndicator
{
    private const int    RowsPerKind = 5;
    private const string NameVar     = "vc_name";
    private const string Speaking    = "Speaking";
    private const string RootId      = "vc_root";

    private static readonly string[] AvatarClasses = ["AvatarMusic", "AvatarTts"];
    private static readonly string[] SlotClasses   = ["Slot1", "Slot2", "Slot3", "Slot4", "SlotOff"];

    private sealed class Row(string panelId, CastKind kind)
    {
        public readonly string   PanelId = panelId;
        public readonly CastKind Kind    = kind;
        public readonly Dictionary<int, int> AppliedSlot = new();

        public Cast? Cast;
        public long  ShownAt;
    }

    private readonly IPanoramaManager _panorama;
    private readonly TtsConfig        _cfg;
    private readonly List<Row>        _rows = [];

    private List<Row>         _shown = [];

    private ICustomHudLayout? _layout;
    private ICustomHudLayout? _stateLayout;
    private int               _appliedOffset;

    public HudIndicator(IPanoramaManager panorama, TtsConfig cfg)
    {
        _panorama = panorama;
        _cfg      = cfg;

        for (var i = 0; i < RowsPerKind; i++)
        {
            _rows.Add(new Row($"vc_yt_{i}", CastKind.Yt));
            _rows.Add(new Row($"vc_tts_{i}", CastKind.Tts));
        }
    }

    public Action<string>? Warn { get; set; }

    public bool IsShown => _shown.Count > 0;

    private bool Valid() => _layout is not null && _layout.IsValid();

    private ICustomHudLayout? Layout()
    {
        if (Valid())
        {
            return _layout;
        }

        _layout = _panorama.CreateLayout(_cfg.HudLayout, "tts_hud");

        if (_layout is null)
        {
            Warn?.Invoke($"custom_hud_layout '{_cfg.HudLayout}' could not be created");
        }

        return _layout;
    }

    public void Prepare(PlayerSlot player)
    {
        if (Valid() || Layout() is null)
        {
            return;
        }

        SyncLayout();
        SetRowSlot(_rows[0], player, SlotClasses.Length);
    }

    private void SyncLayout()
    {
        if (ReferenceEquals(_stateLayout, _layout))
        {
            return;
        }

        foreach (var r in _rows)
        {
            r.AppliedSlot.Clear();
        }

        _appliedOffset = 0;
        _stateLayout   = _layout;
    }

    public void OnCastStarted(Cast cast)
    {
        if (_rows.Any(r => r.Cast == cast) || Layout() is not { } layout)
        {
            return;
        }

        SyncLayout();

        if (_rows.FirstOrDefault(r => r.Kind == cast.Kind && r.Cast is null) is not { } row)
        {
            return;
        }

        var isTts  = cast.Kind == CastKind.Tts;
        var name   = (isTts ? _cfg.HudTtsName : _cfg.HudMusicName).Replace("{requester}", cast.RequesterName).Replace("{title}", cast.Stream.Label);
        var avatar = isTts ? _cfg.HudTtsAvatar : _cfg.HudMusicAvatar;

        layout.SetDialogVariableString(row.PanelId, NameVar, name);

        foreach (var cls in AvatarClasses)
        {
            layout.SetClassOverride(row.PanelId, cls, cls == avatar ? HudPanelClassStatus.ForceEnable : HudPanelClassStatus.ForceDisable);
        }

        layout.SetClassOverride(row.PanelId, Speaking, HudPanelClassStatus.ForceEnable);

        row.AppliedSlot.Clear();
        row.Cast    = cast;
        row.ShownAt = Environment.TickCount64;
        Reorder();
    }

    public void OnCastFinished(Cast cast)
    {
        foreach (var row in _rows.Where(r => r.Cast == cast))
        {
            row.Cast = null;

            if (Valid())
            {
                _layout!.SetClassOverride(row.PanelId, Speaking, HudPanelClassStatus.ForceDisable);
            }
        }

        Reorder();
    }

    private void Reorder() => _shown = [.. _rows.Where(r => r.Cast is not null).OrderBy(r => r.Kind == CastKind.Tts).ThenBy(r => r.ShownAt)];

    public void Forget(PlayerSlot player)
    {
        foreach (var row in _rows)
        {
            row.AppliedSlot.Remove(player.AsPrimitive());
        }
    }

    public void PlaceForPlayer(PlayerSlot player, ulong steamId, int realSpeakers, int maxRows, Func<ulong, Cast, bool> audible)
    {
        if (!Valid())
        {
            return;
        }

        SyncLayout();

        var next  = realSpeakers;
        var limit = Math.Clamp(maxRows, 1, SlotClasses.Length);

        foreach (var row in _shown)
        {
            if (!audible(steamId, row.Cast!) || next >= limit)
            {
                SetRowSlot(row, player, SlotClasses.Length);
            }
            else
            {
                SetRowSlot(row, player, next++);
            }
        }
    }

    private void SetRowSlot(Row row, PlayerSlot player, int index)
    {
        var key = player.AsPrimitive();

        if (row.AppliedSlot.TryGetValue(key, out var cur) && cur == index)
        {
            return;
        }

        for (var i = 0; i < SlotClasses.Length; i++)
        {
            _layout!.SetClassOverrideForPlayer(player, row.PanelId, SlotClasses[i], i + 1 == index ? HudPanelClassStatus.ForceEnable : HudPanelClassStatus.ForceDisable);
        }

        row.AppliedSlot[key] = index;
    }

    private static string? OffsetClass(int px) => px == 0 ? null : px > 0 ? $"Off{px}" : $"Offm{-px}";

    public void ApplyOffset(int px)
    {
        if (!Valid())
        {
            return;
        }

        SyncLayout();
        px = Math.Clamp(px / 2 * 2, -80, 80);

        if (px == _appliedOffset)
        {
            return;
        }

        if (OffsetClass(_appliedOffset) is { } old)
        {
            _layout!.SetClassOverride(RootId, old, HudPanelClassStatus.ForceDisable);
        }

        if (OffsetClass(px) is { } cls)
        {
            _layout!.SetClassOverride(RootId, cls, HudPanelClassStatus.ForceEnable);
        }

        _appliedOffset = px;
    }

    public void Dispose()
    {
        if (Valid())
        {
            _layout!.Kill();
        }

        _layout = null;
    }
}

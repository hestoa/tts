using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Sharp.Modules.LocalizerManager.Shared;
using Sharp.Shared.Definition;
using Sharp.Shared.Enums;
using Sharp.Shared.Managers;
using Sharp.Shared.Objects;

namespace Tts;

internal readonly record struct Loc(string Key);

internal sealed class Lang
{
    private readonly Func<ILocalizerManager?> _localizer;
    private readonly IClientManager           _clients;
    private readonly ILogger                  _logger;
    private readonly TtsConfig                _cfg;
    private readonly Dictionary<string, Dictionary<string, string>> _embedded;

    public Lang(Func<ILocalizerManager?> localizer, IClientManager clients, ILogger logger, TtsConfig cfg)
    {
        _localizer = localizer;
        _clients   = clients;
        _logger    = logger;
        _cfg       = cfg;
        _embedded  = LoadEmbedded();
    }

    private static Dictionary<string, Dictionary<string, string>> LoadEmbedded()
    {
        using var s = typeof(Lang).Assembly.GetManifestResourceStream("Tts.locales.tts.json");

        return s is null ? [] : JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(s) ?? [];
    }

    private string Embedded(string key, string culture, object?[] args)
    {
        if (!_embedded.TryGetValue(key, out var byCulture))
        {
            return key;
        }

        var format = byCulture.FirstOrDefault(kv => kv.Key.Equals(culture, StringComparison.OrdinalIgnoreCase)).Value
                  ?? byCulture.FirstOrDefault(kv => kv.Key.Equals("en-US", StringComparison.OrdinalIgnoreCase)).Value
                  ?? byCulture.Values.FirstOrDefault()
                  ?? key;

        try
        {
            return string.Format(CultureInfo.InvariantCulture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    public string Text(IGameClient? client, string key, params object?[] args)
    {
        args = Array.ConvertAll(args, a => a is Loc loc ? Text(client, loc.Key) : a);

        string? s = null;

        if (client is not null && _localizer() is { } lm)
        {
            try
            {
                if (lm.For(client).TryText(key, out var v, args))
                {
                    s = v;
                }
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "localizer failed for {Key}", key);
            }
        }

        return Colorize(s ?? Embedded(key, client is null ? "en-US" : _cfg.FallbackLanguage, args));
    }

    public string Error(IGameClient? client, string keyAndDetail)
    {
        var sep = keyAndDetail.IndexOf('|');

        return sep < 0 ? Text(client, "TTS." + keyAndDetail) : Text(client, "TTS." + keyAndDetail[..sep], keyAndDetail[(sep + 1)..]);
    }

    private string Prefix => $" {ChatColor.Green}{_cfg.ChatPrefix}{ChatColor.White} ";

    public void Tell(IGameClient? client, string key, params object?[] args)
    {
        if (client is null)
        {
            _logger.LogInformation("{Message}", StripColors(Text(null, key, args)));

            return;
        }

        client.Print(HudPrintChannel.Chat, Prefix + Text(client, key, args));
    }

    private IEnumerable<IGameClient> Audience(HashSet<ulong>? only)
        => _clients.GetGameClients(true).Where(c => !c.IsFakeClient && !c.IsHltv && only?.Contains(c.SteamId.AsPrimitive()) != false);

    public void All(string key, params object?[] args) => To(null, key, args);

    public void To(HashSet<ulong>? only, string key, params object?[] args)
    {
        foreach (var c in Audience(only))
        {
            c.Print(HudPrintChannel.Chat, Prefix + Text(c, key, args));
        }

        _logger.LogInformation("{Message}", StripColors(Text(null, key, args)));
    }

    public void ErrorTo(HashSet<ulong>? only, string keyAndDetail)
    {
        foreach (var c in Audience(only))
        {
            c.Print(HudPrintChannel.Chat, Prefix + ChatColor.Red + Error(c, keyAndDetail));
        }

        _logger.LogWarning("{Message}", StripColors(Error(null, keyAndDetail)));
    }

    private static readonly (string Tag, string Code)[] Colors = [("<white>", ChatColor.White), ("<green>", ChatColor.Green), ("<lightgreen>", ChatColor.LightGreen), ("<red>", ChatColor.Red), ("<gold>", ChatColor.Gold)];

    private static string Colorize(string s)
    {
        foreach (var (tag, code) in Colors)
        {
            s = s.Replace(tag, code, StringComparison.OrdinalIgnoreCase);
        }

        return s;
    }

    private static string StripColors(string s) => string.Concat(s.Where(ch => ch >= ' '));
}

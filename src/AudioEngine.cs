using System.Collections.Concurrent;
using System.Diagnostics;
using Google.Protobuf;
using Sharp.Shared;
using Sharp.Shared.Types;
using Sharp.Shared.Units;
using Tts.Shared;

namespace Tts;

internal sealed class AudioEngine : IDisposable
{
    private const int FrameSamples    = MediaFetcher.SampleRate / 100;
    private const int MaxOpusPacket   = 1275;
    private const int MaxFramesPerMsg = 8;
    private const int FramesAhead     = 10;

    private sealed class Route(string key, int[] castIds, float[] gains)
    {
        public readonly string  Key     = key;
        public readonly int[]   CastIds = castIds;
        public readonly float[] Gains   = gains;
        public readonly List<PlayerSlot> Slots = [];
    }

    private sealed record Bundle(Route[] Routes, byte[][] Packets);

    private readonly IModSharp? _modSharp;
    private readonly TtsConfig  _cfg;
    private readonly Func<List<(PlayerSlot Slot, ulong SteamId)>> _listeners;
    private readonly Func<ulong, Cast, float> _gain;
    private readonly Func<CastKind, int>      _maxSeconds;
    private readonly Func<int>                _loadTimeout;

    private readonly object     _lock  = new();
    private readonly List<Cast> _casts = [];

    private readonly ConcurrentQueue<Bundle> _bundles = new();
    private readonly ConcurrentQueue<Cast>   _started = new();
    private readonly List<Bundle>            _batch   = [];
    private readonly byte[]                  _packet  = new byte[MaxOpusPacket * MaxFramesPerMsg];

    private readonly Stopwatch      _clock = Stopwatch.StartNew();
    private readonly AutoResetEvent _wake  = new(false);
    private readonly Thread         _mixer;

    private volatile Route[] _routes = [];
    private volatile int     _count;
    private volatile bool    _dirty;
    private volatile bool    _stopping;

    private int  _queued;
    private long _bufferedUntil;
    private long _routesAt;
    private uint _section;

    public AudioEngine(IModSharp? modSharp, TtsConfig cfg, Func<List<(PlayerSlot Slot, ulong SteamId)>> listeners, Func<ulong, Cast, float> gain, Func<CastKind, int> maxSeconds, Func<int> loadTimeout)
    {
        _modSharp    = modSharp;
        _cfg         = cfg;
        _listeners   = listeners;
        _gain        = gain;
        _maxSeconds  = maxSeconds;
        _loadTimeout = loadTimeout;

        using var probe = new OpusEncoder(MediaFetcher.SampleRate, 1, cfg.OpusBitrate, cfg.OpusComplexity);

        _mixer = new Thread(MixLoop) { IsBackground = true, Name = "TTS mixer" };
        _mixer.Start();
    }

    public Action<string>? Warn { get; set; }

    public event Action<Cast>? CastStarted;
    public event Action<Cast>? CastFinished;

    public bool Idle => _count == 0;

    public void Invalidate() => _dirty = true;

    public void Add(Cast cast)
    {
        lock (_lock)
        {
            _casts.Add(cast);
            _count = _casts.Count;
        }

        _dirty = true;
        _wake.Set();
    }

    public List<Cast> Snapshot()
    {
        lock (_lock)
        {
            return [.. _casts];
        }
    }

    public int Stop(Func<Cast, bool> match)
    {
        var n = 0;

        foreach (var c in Snapshot().Where(match))
        {
            c.Stopped = true;
            c.Stop();
            Retire(c);
            n++;
        }

        return n;
    }

    public void Forget(PlayerSlot slot)
    {
        foreach (var route in _routes)
        {
            route.Slots.Remove(slot);
        }

        foreach (var bundle in _bundles)
        {
            foreach (var route in bundle.Routes)
            {
                route.Slots.Remove(slot);
            }
        }

        _dirty = true;
    }

    private bool IsReady(Cast c)
        => c.Stream.Started || c.Stream.Completed || c.Stream.Available >= _cfg.StartBufferMs * (MediaFetcher.SampleRate / 1000);

    public void OnGameFrame()
    {
        while (_started.TryDequeue(out var started))
        {
            if (!started.Finished)
            {
                CastStarted?.Invoke(started);
            }
        }

        if (_count == 0 && Volatile.Read(ref _queued) == 0)
        {
            return;
        }

        var now     = _clock.ElapsedMilliseconds;
        var timeout = _loadTimeout() * 1000L;

        foreach (var c in Snapshot())
        {
            if (c.Stream.Started && c.SamplesPlayed >= (long) _maxSeconds(c.Kind) * MediaFetcher.SampleRate)
            {
                c.Stop();
            }

            if (c.Kind == CastKind.Yt && timeout > 0 && !c.Stream.Started && !c.Stream.Completed && Environment.TickCount64 - c.CreatedAt > timeout)
            {
                c.Error = "Error.YtTimeout";
                c.Stop();
            }

            if (c.Stream.Cancelled || (c.Stream.Completed && c.Stream.Available == 0))
            {
                Retire(c);
            }
        }

        if (_dirty || now - _routesAt >= 1000)
        {
            BuildRoutes(now);
        }

        if (_bufferedUntil < now)
        {
            _bufferedUntil = now;
        }

        var frames = Math.Min((now + Math.Max(_cfg.LeadFrames, 2) * 10 - _bufferedUntil) / 10, MaxFramesPerMsg);

        while (_batch.Count < frames && _bundles.TryDequeue(out var bundle))
        {
            Interlocked.Decrement(ref _queued);
            _batch.Add(bundle);
        }

        if (_batch.Count == 0)
        {
            return;
        }

        _bufferedUntil += _batch.Count * 10;
        Send();
        _batch.Clear();
        _wake.Set();
    }

    private void BuildRoutes(long now)
    {
        _dirty    = false;
        _routesAt = now;

        var casts  = Snapshot();
        var ids    = casts.Select(c => c.Id).ToArray();
        var routes = new Dictionary<string, Route>();

        foreach (var (slot, steamId) in _listeners())
        {
            var gains = new float[casts.Count];

            for (var i = 0; i < casts.Count; i++)
            {
                gains[i] = MathF.Round(Math.Clamp(_gain(steamId, casts[i]), 0f, 2f), 2);
            }

            if (gains.All(x => x <= 0f))
            {
                continue;
            }

            var key = string.Join(',', gains.Select((x, i) => $"{ids[i]}:{x:0.00}"));

            if (!routes.TryGetValue(key, out var route))
            {
                routes[key] = route = new Route(key, ids, gains);
            }

            route.Slots.Add(slot);
        }

        _routes = [.. routes.Values];
    }

    private void Send()
    {
        for (var start = 0; start < _batch.Count;)
        {
            var routes = _batch[start].Routes;
            var end    = start + 1;

            while (end < _batch.Count && ReferenceEquals(_batch[end].Routes, routes))
            {
                end++;
            }

            for (var j = 0; j < routes.Length; j++)
            {
                if (routes[j].Slots.Count > 0)
                {
                    Send(routes[j], j, start, end);
                }
            }

            start = end;
        }
    }

    private void Send(Route route, int index, int start, int end)
    {
        var audio = new CMsgVoiceAudio
        {
            Format        = VoiceDataFormat_t.VoicedataFormatOpus,
            SampleRate    = MediaFetcher.SampleRate,
            SequenceBytes = 0,
            SectionNumber = ++_section,
            NumPackets    = (uint) (end - start),
        };

        var bytes = 0;

        for (var i = start; i < end; i++)
        {
            var packet = _batch[i].Packets[index];
            packet.CopyTo(_packet, bytes);
            bytes += packet.Length;
            audio.PacketOffsets.Add((uint) bytes);
        }

        audio.VoiceData = ByteString.CopyFrom(_packet, 0, bytes);

        var message = new CSVCMsg_VoiceData { Audio = audio, Entity = -1 };

        if (_modSharp is null)
        {
            return;
        }

        try
        {
            _modSharp.SendNetMessage(new RecipientFilter(route.Slots), message);
        }
        catch (Exception e)
        {
            Warn?.Invoke($"SendNetMessage failed: {e.Message}");
        }
    }

    private void MixLoop()
    {
        var encoders = new Dictionary<string, OpusEncoder>();
        var ready    = new List<Cast>();
        var mix      = new float[FrameSamples];
        var packet   = new byte[MaxOpusPacket];

        while (!_stopping)
        {
            if (_count == 0 || Volatile.Read(ref _queued) >= FramesAhead)
            {
                _wake.WaitOne(20);

                continue;
            }

            var any = false;
            ready.Clear();

            foreach (var c in Snapshot())
            {
                if (!c.Finished && IsReady(c))
                {
                    ready.Add(c);
                    any |= NextFrame(c);
                }
            }

            if (!any)
            {
                _wake.WaitOne(5);

                continue;
            }

            var routes  = _routes;
            var packets = new byte[routes.Length][];

            for (var j = 0; j < routes.Length; j++)
            {
                var route = routes[j];

                if (!encoders.TryGetValue(route.Key, out var encoder))
                {
                    encoders[route.Key] = encoder = new OpusEncoder(MediaFetcher.SampleRate, 1, _cfg.OpusBitrate, _cfg.OpusComplexity);
                }

                Mix(route, ready, mix);
                packets[j] = packet.AsSpan(0, encoder.Encode(mix, FrameSamples, packet)).ToArray();
            }

            _bundles.Enqueue(new Bundle(routes, packets));
            Interlocked.Increment(ref _queued);

            if (encoders.Count > routes.Length + 16)
            {
                foreach (var key in encoders.Keys.Where(k => routes.All(r => r.Key != k)).ToList())
                {
                    encoders[key].Dispose();
                    encoders.Remove(key);
                }
            }
        }

        foreach (var encoder in encoders.Values)
        {
            encoder.Dispose();
        }
    }

    private bool NextFrame(Cast c)
    {
        c.HasFrame = c.Stream.Read(c.Frame) > 0;

        if (!c.HasFrame)
        {
            return false;
        }

        if (!c.Stream.Started)
        {
            c.Stream.Started = true;
            _started.Enqueue(c);
        }

        Interlocked.Add(ref c.SamplesPlayed, FrameSamples);

        return true;
    }

    private static void Mix(Route route, List<Cast> ready, float[] mix)
    {
        Array.Clear(mix);

        foreach (var c in ready)
        {
            var k    = c.HasFrame ? Array.IndexOf(route.CastIds, c.Id) : -1;
            var gain = k < 0 ? 0f : route.Gains[k];

            if (gain <= 0f)
            {
                continue;
            }

            for (var s = 0; s < FrameSamples; s++)
            {
                mix[s] += c.Frame[s] * gain;
            }
        }

        for (var s = 0; s < FrameSamples; s++)
        {
            mix[s] = Math.Clamp(mix[s], -1f, 1f);
        }
    }

    private void Retire(Cast c)
    {
        if (c.Finished)
        {
            return;
        }

        c.Finished = true;

        lock (_lock)
        {
            _casts.Remove(c);
            _count = _casts.Count;
        }

        _dirty = true;
        CastFinished?.Invoke(c);
    }

    public void Dispose()
    {
        Stop(_ => true);

        _stopping = true;
        _wake.Set();
        _mixer.Join(1000);
    }
}

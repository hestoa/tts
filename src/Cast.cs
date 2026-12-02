using Tts.Shared;

namespace Tts;

internal sealed class Cast
{
    private static int _nextId;

    public Cast(CastKind kind, ulong requesterSteamId, string requesterName, string label)
    {
        Id               = Interlocked.Increment(ref _nextId);
        Kind             = kind;
        RequesterSteamId = requesterSteamId;
        RequesterName    = requesterName;
        Stream           = new PcmStream(label);
    }

    public int       Id               { get; }
    public CastKind  Kind             { get; }
    public ulong     RequesterSteamId { get; }
    public string    RequesterName    { get; }
    public PcmStream Stream           { get; }

    public CancellationTokenSource Cts { get; } = new();

    public readonly long CreatedAt = Environment.TickCount64;

    public HashSet<ulong>? Recipients;
    public bool            IgnoreCooldown;
    public float           Volume = 1f;
    public int             DurationSeconds;

    public readonly float[] Frame = new float[MediaFetcher.SampleRate / 100];
    public bool HasFrame;
    public long SamplesPlayed;
    public bool Stopped;

    public volatile bool    Finished;
    public volatile string? Error;

    public bool Started => Stream.Started;

    public CastInfo Info => new(Id, Kind, RequesterSteamId, RequesterName, Stream.Label, Stream.Started, SamplesPlayed / (double) MediaFetcher.SampleRate, DurationSeconds);

    public void SetMeta(string title, int seconds)
    {
        Stream.Label    = title;
        DurationSeconds = seconds;
    }

    public void Stop()
    {
        Stream.Cancel();
        _ = Cts.CancelAsync();
    }
}

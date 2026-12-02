namespace Tts;

internal sealed class PcmStream(string label)
{
    private readonly object         _lock   = new();
    private readonly Queue<float[]> _chunks = new();

    private float[]? _current;
    private int      _currentPos;
    private long     _available;

    private volatile bool _started;
    private volatile bool _completed;
    private volatile bool _cancelled;

    public string Label { get; set; } = label;

    public bool Started
    {
        get => _started;
        set => _started = value;
    }

    public bool Completed => _completed;
    public bool Cancelled => _cancelled;

    public long Available
    {
        get
        {
            lock (_lock)
            {
                return _available;
            }
        }
    }

    public void Write(float[] samples, int count)
    {
        if (count <= 0 || _cancelled)
        {
            return;
        }

        var copy = new float[count];
        Array.Copy(samples, copy, count);

        lock (_lock)
        {
            _chunks.Enqueue(copy);
            _available += count;
        }
    }

    public void Complete() => _completed = true;

    public void Cancel()
    {
        _cancelled = true;
        _completed = true;

        lock (_lock)
        {
            _chunks.Clear();
            _current   = null;
            _available = 0;
        }
    }

    public int Read(Span<float> dest)
    {
        var read = 0;

        lock (_lock)
        {
            while (read < dest.Length)
            {
                if (_current is null || _currentPos >= _current.Length)
                {
                    if (!_chunks.TryDequeue(out _current))
                    {
                        break;
                    }

                    _currentPos = 0;
                }

                var n = Math.Min(dest.Length - read, _current.Length - _currentPos);
                _current.AsSpan(_currentPos, n).CopyTo(dest[read..]);

                _currentPos += n;
                read        += n;
            }

            _available -= read;
        }

        dest[read..].Clear();

        return read;
    }
}

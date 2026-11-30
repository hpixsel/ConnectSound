namespace ConnectSound.Core.Audio;

/// <summary>
/// Queue of decoded 20 ms frames for one remote device. It prebuffers before playing and adapts
/// how much it prebuffers to the network: phones on Wi-Fi often stall for a few hundred
/// milliseconds (power saving, background scans) and then deliver everything at once, so after
/// each dropout the buffer grows to ride out one of that length, and it shrinks back slowly while
/// the network behaves. Frames are dropped only when far more pile up than needed, which keeps
/// latency bounded when the sender's clock runs ahead of ours.
/// </summary>
public sealed class JitterBuffer
{
    /// <summary>Frames played without a dropout before the target shrinks by one frame (about a minute).</summary>
    public const int StableFramesBeforeShrink = 3000;

    private readonly Queue<float[]> _frames = new();
    private readonly Stack<float[]> _pool = new();
    private readonly Lock _lock = new();
    private bool _playing;
    private bool _starving;
    private int _starvedFrames;
    private int _stableFrames;

    public JitterBuffer(int minFrames = 4, int maxTargetFrames = 25)
    {
        if (minFrames < 1 || maxTargetFrames < minFrames) throw new ArgumentOutOfRangeException(nameof(maxTargetFrames));
        MinFrames = minFrames;
        MaxTargetFrames = maxTargetFrames;
        TargetFrames = minFrames;
    }

    public int MinFrames { get; }
    public int MaxTargetFrames { get; }

    /// <summary>How many frames are buffered before playback (re)starts; grows after dropouts.</summary>
    public int TargetFrames { get; private set; }

    /// <summary>Above this many queued frames the oldest are dropped back down to <see cref="TargetFrames"/>.</summary>
    public int OverflowFrames => TargetFrames + Math.Max(TargetFrames, 8);

    public int Count { get { lock (_lock) return _frames.Count; } }

    public long Underruns { get; private set; }
    public long Dropped { get; private set; }

    public void Enqueue(ReadOnlySpan<float> frame)
    {
        if (frame.Length != AudioFormat.FrameSamples) throw new ArgumentException("Expected one 20 ms stereo frame.", nameof(frame));

        lock (_lock)
        {
            if (_starving)
            {
                // The dropout is over. It lasted as long as the frames we had queued plus the time we
                // sat empty, so buffer that much (and a frame more) to play through the next one.
                _starving = false;
                TargetFrames = Math.Clamp(TargetFrames + _starvedFrames + 1, MinFrames, MaxTargetFrames);
            }

            var buffer = _pool.Count > 0 ? _pool.Pop() : new float[AudioFormat.FrameSamples];
            frame.CopyTo(buffer);
            _frames.Enqueue(buffer);

            if (_frames.Count > OverflowFrames)
            {
                while (_frames.Count > TargetFrames)
                {
                    _pool.Push(_frames.Dequeue());
                    Dropped++;
                }
            }
        }
    }

    /// <summary>
    /// Copies the next frame into <paramref name="destination"/>; returns false (and leaves it untouched) while buffering.
    /// Call once per 20 ms of playback: missed calls measure how long a dropout lasted.
    /// </summary>
    public bool TryDequeue(Span<float> destination)
    {
        lock (_lock)
        {
            if (_starving) _starvedFrames++;

            if (!_playing)
            {
                if (_frames.Count < TargetFrames) return false;
                _playing = true;
            }

            if (_frames.Count == 0)
            {
                _playing = false;
                _starving = true;
                _starvedFrames = 1;
                _stableFrames = 0;
                Underruns++;
                return false;
            }

            if (++_stableFrames >= StableFramesBeforeShrink)
            {
                _stableFrames = 0;
                if (TargetFrames > MinFrames) TargetFrames--;
            }

            var frame = _frames.Dequeue();
            frame.CopyTo(destination);
            _pool.Push(frame);
            return true;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            while (_frames.Count > 0) _pool.Push(_frames.Dequeue());
            _playing = false;
            _starving = false;
        }
    }
}

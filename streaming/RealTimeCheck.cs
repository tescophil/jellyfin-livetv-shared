namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>
/// Decides whether a re-encode is too much for the server: it falls further and further behind real time while the CPU is
/// fully used.
/// </summary>
/// <remarks>
/// Both are needed. A channel whose own stream pauses or arrives slowly leaves ffmpeg just as far behind, but waiting, with
/// the CPU free. And a re-encode that uses a lot of CPU but keeps up plays fine, so it is left alone.
/// </remarks>
internal sealed class RealTimeCheck
{
    /// <summary>This far behind, in seconds, is too far.</summary>
    public const double TooFar = 4;

    /// <summary>The share of the machine ffmpeg itself has to use to be what makes it slow.</summary>
    private const double OwnShare = 0.25;

    /// <summary>Below this share ffmpeg is waiting for its source.</summary>
    private const double Idle = 0.1;

    /// <summary>The share of the machine in use, by anything, from which it counts as fully used.</summary>
    private const double Full = 0.8;

    /// <summary>The share of ffmpeg itself that counts as fully used, where the machine's use can't be read.</summary>
    private const double OwnFull = 0.7;

    /// <summary>What the time before anything comes out counts for.</summary>
    private readonly double _waiting;

    private double _time;
    private double? _position;
    private bool _started;
    private double _busySeconds;
    private double _busyProgress;

    /// <param name="bigSource">
    /// True for a picture larger than 1080p. An encoder takes in a second or more before anything comes out, so that time counts
    /// for half; but not when it is likely to be too much anyway, as every second of that holds up the whole server.
    /// </param>
    public RealTimeCheck(bool bigSource = false) => _waiting = bigSource ? 1 : 0.5;

    /// <summary>How far it has fallen behind while the CPU was fully used, in seconds.</summary>
    public double Behind { get; private set; }

    /// <summary>The speed since it began to fall behind: 1 is real time.</summary>
    public double Speed => _busySeconds <= 0 ? 1 : _busyProgress / _busySeconds;

    /// <summary>Takes a look at it, about once a second.</summary>
    /// <param name="time">The time, in seconds.</param>
    /// <param name="position">How far ffmpeg's output is, in seconds, or null when there is none yet.</param>
    /// <param name="own">The share of the whole machine ffmpeg used since the last look (0 to 1).</param>
    /// <param name="machine">The share of the machine in use since the last look, or null when not known.</param>
    /// <returns>True when it is too much for the server.</returns>
    public bool TooSlow(double time, double? position, double own, double? machine)
    {
        var passed = time - _time;
        var made = position - _position ?? 0;
        var first = !_started;
        var waiting = _position == null;
        _time = time;
        _position = position ?? _position;
        _started = true;
        if (first || passed <= 0)
        {
            return false;
        }

        if (own < Idle)
        {
            // ffmpeg has done all there was to do, or something else uses the CPU.
            Behind = 0;
            _busySeconds = _busyProgress = 0;
            return false;
        }

        if (own < OwnShare || (machine is { } m ? m < Full : own < OwnFull))
        {
            // Working, but not at full stretch: if it falls behind now, that isn't its own doing. It can catch up, though.
            Behind = Math.Max(0, Behind + Math.Min(0, passed - made));
            return false;
        }

        _busySeconds += passed;
        _busyProgress += made;
        Behind = Math.Max(0, Behind + (waiting ? passed * _waiting : passed - made));
        if (Behind <= 0)
        {
            _busySeconds = _busyProgress = 0;
        }

        return Behind >= TooFar;
    }
}

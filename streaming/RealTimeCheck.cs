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
    private const double OwnShare = 0.4;

    /// <summary>The share of the machine in use, by anything, from which it counts as fully used.</summary>
    private const double Full = 0.8;

    /// <summary>The share of ffmpeg itself that counts as fully used, where the machine's use can't be read.</summary>
    private const double OwnFull = 0.7;

    private double _time;
    private double? _position;
    private bool _started;
    private double _busySeconds;
    private double _busyProgress;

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

        if (own < OwnShare)
        {
            // ffmpeg has done all there was to do, or something else uses the CPU.
            Behind = 0;
            _busySeconds = _busyProgress = 0;
            return false;
        }

        if (machine is { } m ? m < Full : own < OwnFull)
        {
            // Working, with CPU to spare: if it falls behind now, that is its source.
            Behind = Math.Max(0, Behind + Math.Min(0, passed - made));
            return false;
        }

        _busySeconds += passed;
        _busyProgress += made;

        // An encoder takes in a second or more before anything comes out, so the time before that counts for half.
        Behind = Math.Max(0, Behind + (waiting ? passed / 2 : passed - made));
        if (Behind <= 0)
        {
            _busySeconds = _busyProgress = 0;
        }

        return Behind >= TooFar;
    }
}

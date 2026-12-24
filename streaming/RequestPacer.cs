namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>
/// Spreads out the requests a plugin makes in bulk (guide days, stream checks), for a service that allows only so many
/// a minute from one address. Someone watching comes first: the checks go slower while a stream runs, and everything
/// in bulk stops for a while when the service says there were too many requests.
/// </summary>
public sealed class RequestPacer
{
    private readonly Func<int> _perMinute;
    private readonly Func<bool> _watching;
    private readonly int _checksWhileWatching;
    private readonly object _lock = new();
    private DateTime _nextSlot = DateTime.MinValue;
    private DateTime _pausedUntil = DateTime.MinValue;

    /// <summary>Initializes a new instance of the <see cref="RequestPacer"/> class.</summary>
    /// <param name="perMinute">Most requests a minute; read each time, as it can be a setting.</param>
    /// <param name="watching">Whether a stream is running now.</param>
    /// <param name="checksWhileWatching">Most requests a minute for stream checks while one is.</param>
    public RequestPacer(Func<int> perMinute, Func<bool> watching, int checksWhileWatching)
    {
        _perMinute = perMinute;
        _watching = watching;
        _checksWhileWatching = checksWhileWatching;
    }

    /// <summary>Gets how long to stop after a refusal. The limit is per minute, so that is the default.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Waits until <paramref name="requests"/> more requests may be made.</summary>
    /// <param name="requests">How many requests the caller is about to make.</param>
    /// <param name="check">Whether they are for a stream check, which gives way to someone watching.</param>
    /// <param name="ct">Stops the wait.</param>
    /// <returns>A task that ends when it is the caller's turn.</returns>
    public async Task WaitAsync(int requests, bool check, CancellationToken ct)
    {
        while (true)
        {
            TimeSpan wait;
            bool turn;
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                turn = _pausedUntil <= now;
                if (turn)
                {
                    var perMinute = Math.Max(1, _perMinute());
                    if (check && _watching())
                    {
                        perMinute = Math.Min(perMinute, _checksWhileWatching);
                    }

                    var start = _nextSlot > now ? _nextSlot : now;
                    _nextSlot = start + (TimeSpan.FromMinutes(1.0 / perMinute) * Math.Max(1, requests));
                    wait = start - now;
                }
                else
                {
                    wait = _pausedUntil - now;
                }
            }

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }

            // A pause that began while we waited for our turn: wait it out and queue again.
            if (turn && !Paused)
            {
                return;
            }
        }
    }

    /// <summary>Gets a value indicating whether bulk requests are stopped at the moment.</summary>
    public bool Paused
    {
        get
        {
            lock (_lock)
            {
                return _pausedUntil > DateTime.UtcNow;
            }
        }
    }

    /// <summary>The service refused a request because there were too many: stop everything in bulk for a while.</summary>
    /// <returns>True when this starts a pause, false when one was already running (it is then made longer).</returns>
    public bool TooMany()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var started = _pausedUntil <= now;
            _pausedUntil = now + Pause;
            return started;
        }
    }
}

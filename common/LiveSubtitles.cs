using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace Jellyfin.Plugin.Shared.Streaming;

// Every plugin has its own copy of this code: only an object of the runtime itself is the same for all of them to lock on.
#pragma warning disable CA2002

/// <summary>
/// The last few minutes of subtitles of one running stream, timed on the clock of the stream the plugin sends, for the
/// Now and Next plugin to draw over the picture, and for <see cref="RecordingSubtitles"/> to save with recordings.
/// Jellyfin itself can't show subtitles on live channels.
/// </summary>
/// <remarks>
/// Plugins can't see each other's types, so the streams are shared as plain functions in a dictionary that hangs on the
/// process: the stream's id, which is also its service name in the MPEG-TS, and a function that takes the last revision
/// the caller has and answers with JSON.
/// </remarks>
public sealed class LiveSubtitles : IDisposable
{
    /// <summary>Where the dictionary hangs (<see cref="AppDomain.GetData(string)"/>). Now and Next knows this name too.</summary>
    public const string SharedName = "LiveTvSubtitles.v1";

    /// <summary>Where the plugins' lists of channels that have subtitles hang.</summary>
    public const string SharedChannelsName = "LiveTvSubtitleChannels.v1";

    /// <summary>Where the lists of channels hang that say they have subtitles, but had no words in them when they were checked.</summary>
    public const string SharedListedName = "LiveTvListedSubtitleChannels.v1";

    /// <summary>How long after the last question the subtitles are still fetched.</summary>
    private static readonly TimeSpan WantedFor = TimeSpan.FromSeconds(45);

    /// <summary>How long subtitles are kept after they were on screen: players run behind, and can be paused.</summary>
    private const double KeepSeconds = 300;

    private readonly object _lock = new();
    private readonly List<Recorder> _recorders = new();
    private readonly List<Cue> _cues = new();
    private long _revision;
    private long _asked = long.MinValue;
    private Action? _firstWords;
    private bool? _hasTrack;
    private double _edge;
    private string? _language;
    private bool _closed;

    /// <summary>Initializes a new instance of the <see cref="LiveSubtitles"/> class and shares it.</summary>
    /// <param name="service">The service's name, for the id.</param>
    /// <param name="firstWords">Told once, when the first subtitle arrives.</param>
    public LiveSubtitles(string service, Action? firstWords = null)
    {
        _firstWords = firstWords;
        Id = "livetv-" + string.Concat(service.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant() + "-"
            + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        Shared()[Id] = Answer;
        Running[Id] = this;
    }

    /// <summary>Gets this plugin's own running streams, by id.</summary>
    public static ConcurrentDictionary<string, LiveSubtitles> Running { get; } = new();

    /// <summary>Gets the stream's id.</summary>
    public string Id { get; }

    /// <summary>Gets a value indicating whether the subtitles are being saved with a recording.</summary>
    public bool Recorded
    {
        get
        {
            lock (_lock)
            {
                return _recorders.Count > 0;
            }
        }
    }

    /// <summary>Gets a value indicating whether the stream has stopped.</summary>
    public bool Closed
    {
        get
        {
            lock (_lock)
            {
                return _closed;
            }
        }
    }

    /// <summary>Gets how far the stream has got, in seconds.</summary>
    public double Edge
    {
        get
        {
            lock (_lock)
            {
                return _edge;
            }
        }
    }

    /// <summary>Gets or sets the subtitles' language, such as "en", or null when the service doesn't say.</summary>
    public string? Language
    {
        get
        {
            lock (_lock)
            {
                return _language;
            }
        }

        set
        {
            // "en-GB" is just "en" here, and "und" says nothing.
            var code = value?.Split('-', '_')[0].Trim().ToLowerInvariant();
            lock (_lock)
            {
                _language = code is { Length: 2 or 3 } and not "und" && code.All(char.IsAsciiLetter) ? code : null;
            }
        }
    }

    /// <summary>Gets a value indicating whether someone asked for the subtitles lately, or they are being recorded; without that they aren't fetched.</summary>
    public bool Wanted
    {
        get
        {
            lock (_lock)
            {
                return _recorders.Count > 0 || (_asked != long.MinValue && Environment.TickCount64 - _asked < WantedFor.TotalMilliseconds);
            }
        }
    }

    /// <summary>The streams shared by every plugin that has any.</summary>
    /// <returns>The functions by stream id.</returns>
    public static ConcurrentDictionary<string, Func<long, string>> Shared()
    {
        lock (typeof(AppDomain))
        {
            if (AppDomain.CurrentDomain.GetData(SharedName) is not ConcurrentDictionary<string, Func<long, string>> shared)
            {
                shared = new ConcurrentDictionary<string, Func<long, string>>();
                AppDomain.CurrentDomain.SetData(SharedName, shared);
            }

            return shared;
        }
    }

    /// <summary>
    /// Shares which of a plugin's channels have subtitles that can be shown, for the CC badge in Now and Next. Channels go
    /// by the stream address in the plugin's playlist, which Jellyfin makes its own channel id from.
    /// </summary>
    /// <param name="path">The first part of the plugin's addresses, such as "PlutoTV".</param>
    /// <param name="channels">Takes the server's address, as in the plugin's tuner, and returns the stream addresses of the channels where words were seen.</param>
    /// <param name="listed">The same for the channels that only say they have subtitles.</param>
    public static void ShareChannels(string path, Func<string, string[]> channels, Func<string, string[]> listed)
    {
        Share(SharedChannelsName, path, channels);
        Share(SharedListedName, path, listed);
    }

    private static void Share(string name, string path, Func<string, string[]> channels)
    {
        lock (typeof(AppDomain))
        {
            if (AppDomain.CurrentDomain.GetData(name) is not ConcurrentDictionary<string, Func<string, string[]>> shared)
            {
                shared = new ConcurrentDictionary<string, Func<string, string[]>>();
                AppDomain.CurrentDomain.SetData(name, shared);
            }

            shared[path] = channels;
        }
    }

    /// <summary>Notes whether the channel has a subtitle track.</summary>
    /// <param name="has">Whether it does.</param>
    public void SetTrack(bool has)
    {
        lock (_lock)
        {
            _hasTrack = has;
        }
    }

    /// <summary>Notes how far the stream sent to Jellyfin has got.</summary>
    /// <param name="seconds">The latest picture's timestamp.</param>
    public void SetEdge(double seconds)
    {
        lock (_lock)
        {
            _edge = seconds;
        }
    }

    /// <summary>Adds a subtitle. The same words carrying on from one piece of the track to the next are one subtitle.</summary>
    /// <param name="start">When it appears, on the clock of the stream sent to Jellyfin.</param>
    /// <param name="end">When it goes.</param>
    /// <param name="text">The words.</param>
    /// <param name="parts">The words again in parts of one colour each ("#ffff00", or null for white), when some are coloured.</param>
    public void Add(double start, double end, string text, IReadOnlyList<(string Text, string? Colour)>? parts = null)
    {
        Interlocked.Exchange(ref _firstWords, null)?.Invoke();
        lock (_lock)
        {
            var same = _cues.FindLast(c => c.Text == text && start <= c.End + 0.3 && end >= c.Start - 0.3);
            if (same == null)
            {
                same = new Cue { Id = ++_revision, Revision = _revision, Start = start, End = end, Text = text, Parts = parts?.Select(p => new[] { p.Text, p.Colour }).ToArray() };
                _cues.Add(same);
            }
            else if (start < same.Start - 0.01 || end > same.End + 0.01)
            {
                same.Start = Math.Min(start, same.Start);
                same.End = Math.Max(end, same.End);
                same.Revision = ++_revision;
            }
            else
            {
                return;
            }

            foreach (var recorder in _recorders)
            {
                recorder.Heard(same.Id, same.Start, same.End, same.Text);
            }

            _cues.RemoveAll(c => c.End < Math.Max(_edge, start) - KeepSeconds);
        }
    }

    /// <summary>Answers Now and Next: what is new since a revision. Asking is also what gets the subtitles fetched.</summary>
    /// <param name="since">The last revision the caller has, 0 for everything kept.</param>
    /// <returns>JSON: rev, track (null until known), edge, and cues with id, start, end, text and coloured parts.</returns>
    public string Answer(long since)
    {
        lock (_lock)
        {
            _asked = Environment.TickCount64;
            return JsonSerializer.Serialize(new
            {
                rev = _revision,
                track = _hasTrack,
                edge = _edge,
                cues = _cues.Where(c => c.Revision > since).OrderBy(c => c.Start).Select(c => new { i = c.Id, s = Math.Round(c.Start, 3), e = Math.Round(c.End, 3), t = c.Text, p = c.Parts })
            });
        }
    }

    /// <summary>
    /// Passes on every subtitle from now until the result is disposed, starting with those still kept, and has them
    /// fetched meanwhile. Any number can do this at once, whether or not someone is also watching with subtitles on.
    /// </summary>
    /// <param name="heard">Told the subtitle's id, start, end and words. Told again with the same id when its times change.</param>
    /// <returns>Dispose it to stop.</returns>
    public IDisposable Record(Action<long, double, double, string> heard)
    {
        var recorder = new Recorder(this, heard);
        lock (_lock)
        {
            foreach (var cue in _cues)
            {
                heard(cue.Id, cue.Start, cue.End, cue.Text);
            }

            _recorders.Add(recorder);
        }

        return recorder;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            _closed = true;
        }

        Shared().TryRemove(Id, out _);
        Running.TryRemove(Id, out _);
    }

    private sealed class Recorder(LiveSubtitles live, Action<long, double, double, string> heard) : IDisposable
    {
        public Action<long, double, double, string> Heard { get; } = heard;

        public void Dispose()
        {
            lock (live._lock)
            {
                live._recorders.Remove(this);
            }
        }
    }

    private sealed class Cue
    {
        public long Id { get; init; }

        public long Revision { get; set; }

        public double Start { get; set; }

        public double End { get; set; }

        public string Text { get; init; } = string.Empty;

        public string?[][]? Parts { get; init; }
    }
}

using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>
/// Follows a channel's WebVTT track next to its picture and puts each subtitle on the clock of the stream the plugin
/// sends. It runs beside <see cref="HlsFeeder"/> and only when someone wants subtitles, so it never holds up the picture.
/// </summary>
public sealed class SubtitleFollower : ISubtitleFollower
{
    /// <summary>How far outside its piece a subtitle may lie and still be believed.</summary>
    private const double Slack = 2;
    private const int KeepMarks = 40;

    private readonly HttpClient _http;
    private readonly StreamSource _source;
    private readonly LiveSubtitles _live;
    private readonly Func<double?> _sent;
    private readonly string _label;
    private readonly object _lock = new();
    private readonly List<Mark> _marks = new();
    private readonly HashSet<string> _done = new();
    private readonly Dictionary<string, int> _tries = new();
    private readonly Dictionary<string, byte[]> _keys = new();
    private string? _playlist;
    private Way? _way;
    private bool _announced;
    private bool _misfitNoted;
    private string? _problem;

    /// <summary>Initializes a new instance of the <see cref="SubtitleFollower"/> class.</summary>
    /// <param name="http">For the requests.</param>
    /// <param name="source">The service.</param>
    /// <param name="live">Where the subtitles go.</param>
    /// <param name="sent">What ffmpeg adds to the feeder's timestamps, in seconds; null until its first picture is out.</param>
    /// <param name="label">The channel's name, for the log.</param>
    public SubtitleFollower(HttpClient http, StreamSource source, LiveSubtitles live, Func<double?> sent, string label)
    {
        _http = http;
        _source = source;
        _live = live;
        _sent = sent;
        _label = label;
    }

    /// <summary>The ways a piece's times can relate to the picture. The first is the standard one.</summary>
    private enum Way
    {
        /// <summary>By the piece's own X-TIMESTAMP-MAP.</summary>
        Mapped,

        /// <summary>The times are the picture's own timestamps.</summary>
        SameClock,

        /// <summary>The times count from the start of the piece.</summary>
        FromPieceStart
    }

    /// <summary>Gets how the last subtitles were timed, for tests.</summary>
    public string? Timing => _way?.ToString();

    /// <summary>Says which track to follow.</summary>
    /// <param name="playlist">The track's playlist, or null when the channel has none.</param>
    /// <param name="language">Its language, if the service says.</param>
    public void Follow(string? playlist, string? language = null)
    {
        _live.SetTrack(playlist != null);
        _live.Language = language ?? _live.Language;
        lock (_lock)
        {
            _playlist = playlist;
        }
    }

    /// <summary>Notes a picture segment that was sent on.</summary>
    /// <param name="segment">The segment.</param>
    /// <param name="raw">Its first picture's timestamp as the service sent it (90 kHz).</param>
    /// <param name="output">The same picture's timestamp as the feeder wrote it.</param>
    public void Sent(HlsFeeder.Segment segment, long raw, long output)
    {
        lock (_lock)
        {
            _marks.Add(new Mark(segment.Sequence, segment.Start, segment.Duration, raw, output));
            if (_marks.Count > KeepMarks)
            {
                _marks.RemoveAt(0);
            }
        }
    }

    /// <summary>Follows the track until cancelled.</summary>
    /// <param name="ct">Stops it.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var wait = 0.5;
            string? playlist;
            lock (_lock)
            {
                playlist = _marks.Count == 0 ? null : _playlist;
            }

            if (playlist != null && _live.Wanted && _sent() is { } added)
            {
                try
                {
                    wait = await LookAsync(playlist, added, ct).ConfigureAwait(false);
                    _problem = null;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or CryptographicException or UriFormatException && !ct.IsCancellationRequested)
                {
                    if (ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
                    {
                        _source.TooManyRequests?.Invoke();
                    }

                    var problem = _source.Sanitize(ex.Message);
                    if (problem != _problem)
                    {
                        Activity.Add(ActivityKind.Warning, "Subtitles unreadable: " + problem, _label);
                    }

                    _problem = problem;
                    wait = 5;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Reads the playlist and the pieces in it that go with picture already sent. Returns how long to wait.</summary>
    private async Task<double> LookAsync(string playlist, double added, CancellationToken ct)
    {
        var (bytes, uri) = await GetAsync(new Uri(playlist), ct).ConfigureAwait(false);
        var list = HlsFeeder.Parse(Encoding.UTF8.GetString(bytes), uri);
        foreach (var piece in list.Segments)
        {
            var id = piece.Sequence + " " + piece.Uri.AbsolutePath;
            if (_done.Contains(id) || Find(piece) is not { } mark)
            {
                continue;
            }

            // Once tried, a piece is done with: a late subtitle is no use to a viewer, and the next piece is on its way.
            // A recording can still use it, so then a piece that failed gets two more tries.
            _done.Add(id);
            byte[] data;
            try
            {
                data = await DownloadAsync(piece, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && _live.Recorded)
            {
                if ((_tries[id] = _tries.GetValueOrDefault(id) + 1) < 3)
                {
                    _done.Remove(id);
                }

                throw;
            }

            if (WebVtt.Parse(Encoding.UTF8.GetString(data)) is { } vtt)
            {
                Add(vtt, piece, mark, added);
            }
            else if (data.Length > 0)
            {
                throw new IOException("the track is not WebVTT text");
            }
        }

        if (_done.Count > 2000)
        {
            _done.Clear();
            _tries.Clear();
        }

        return Math.Clamp(list.TargetDuration / 2.0, 1, 4);
    }

    /// <summary>The sent picture segment that a piece of the track goes with, or null when it isn't sent yet, or long gone.</summary>
    private Mark? Find(HlsFeeder.Segment piece)
    {
        lock (_lock)
        {
            // The wall clock is surest; the numbers of the two playlists can drift apart.
            if (piece.Start is { } start && _marks.All(m => m.Start != null))
            {
                var at = _marks.FindLast(m => m.Start!.Value.AddSeconds(-0.25) <= start && m.Start.Value.AddSeconds(m.Duration - 0.25) > start);
                if (at != null)
                {
                    return at;
                }

                // A long piece that began before the first picture did.
                return _marks.Find(m => m.Start > start && m.Start < start.AddSeconds(piece.Duration - 0.25));
            }

            return _marks.FindLast(m => m.Sequence == piece.Sequence);
        }
    }

    private void Add(WebVtt vtt, HlsFeeder.Segment piece, Mark mark, double added)
    {
        if (vtt.Cues.Count == 0)
        {
            return;
        }

        var markAt = mark.Output / 90000.0;
        var pieceAt = markAt + (piece.Start != null && mark.Start != null ? (piece.Start.Value - mark.Start.Value).TotalSeconds : 0);
        var length = piece.Duration > 0 ? piece.Duration : mark.Duration;

        // Where a time in the piece falls on the feeder's clock, or null if the way needs something the piece lacks.
        double? At(Way way, double time) => way switch
        {
            Way.Mapped => vtt.MpegTs is { } map ? markAt + (TsRemapper.Signed(map + (long)Math.Round((time - vtt.Local) * 90000) - mark.Raw) / 90000.0) : null,
            Way.SameClock => markAt + (TsRemapper.Signed((long)Math.Round(time * 90000) - mark.Raw) / 90000.0),
            _ => pieceAt + time
        };
        int Fits(Way way) => vtt.Cues.Count(c => At(way, c.Start) is { } s && s < pieceAt + length + Slack && s + (c.End - c.Start) > pieceAt - Slack);

        // Some services' maps are wrong, so a way counts only when it puts the subtitles where their piece is.
        var best = Enum.GetValues<Way>().OrderByDescending(Fits).ThenByDescending(w => w == _way).ThenBy(w => w).First();
        var facts = FormattableString.Invariant(
            $"map {(vtt.MpegTs is { } ts ? $"{ts / 90000.0:0.000}s={vtt.Local:0.000}s" : "none")}, first subtitle {vtt.Cues[0].Start:0.000}s, picture {mark.Raw / 90000.0:0.000}s, piece {length:0.0}s");
        if (Fits(best) == 0)
        {
            if (!_misfitNoted)
            {
                _misfitNoted = true;
                Activity.Add(ActivityKind.Warning, $"Can't tell when these subtitles belong ({facts}); leaving them out", _label);
            }

            return;
        }

        if (!_announced || _way != best)
        {
            _announced = true;
            var how = best switch { Way.Mapped => "by their own time map", Way.SameClock => "on the picture's clock", _ => "from the start of each piece" };
            Activity.Add(ActivityKind.Stream, $"Subtitles found, timed {how} ({facts})", _label);
        }

        _way = best;
        foreach (var (start, end, text) in vtt.Cues)
        {
            var from = At(best, start)!.Value + added;
            _live.Add(from, from + end - start, text);
        }
    }

    private async Task<byte[]> DownloadAsync(HlsFeeder.Segment piece, CancellationToken ct)
    {
        var (data, _) = await GetAsync(piece.Uri, ct).ConfigureAwait(false);
        if (data.Length == 0 || piece.KeyUri == null || !string.Equals(piece.Method, "AES-128", StringComparison.OrdinalIgnoreCase))
        {
            return data;
        }

        var id = piece.KeyUri.ToString();
        if (!_keys.TryGetValue(id, out var key))
        {
            (key, _) = await GetAsync(piece.KeyUri, ct).ConfigureAwait(false);
            if (_keys.Count > 64)
            {
                _keys.Clear();
            }

            _keys[id] = key;
        }

        return HlsFeeder.Decrypt(data, key, piece.Iv ?? HlsFeeder.SequenceIv(piece.Sequence));
    }

    private async Task<(byte[] Data, Uri Uri)> GetAsync(Uri uri, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        using var req = _source.Request(uri);
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false), resp.RequestMessage?.RequestUri ?? uri);
    }

    private sealed record Mark(long Sequence, DateTimeOffset? Start, double Duration, long Raw, long Output);
}

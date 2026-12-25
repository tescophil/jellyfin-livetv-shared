// Subtitles.cs - shared by tescophil's Live TV plugins (BBC, Pluto TV, Plex TV).
//
// Finds out which channels carry subtitles, and in what form, from what the stream checks download anyway:
// - tracks listed in an HLS master playlist or a DASH manifest;
// - captions hidden inside the picture (CEA-608/708, in H.264 SEI messages), from the start of one segment. A segment is
//   only a few seconds, and nobody may be talking in it, so what is found is remembered from one check to the next.
// A playlist can list a track that never has anything in it, so the checks also open the WebVTT ones and look for words.
// This only says that a service sends subtitles. Whether Jellyfin can show them is another matter.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Jellyfin.Plugin.Shared.Subtitles;

/// <summary>One kind of subtitles a channel has.</summary>
public sealed class SubtitleTrack
{
    /// <summary>WebVTT, as separate text files.</summary>
    public const string WebVtt = "WebVTT";

    /// <summary>TTML (the BBC's EBU-TT-D is one kind of it), as separate text files.</summary>
    public const string Ttml = "TTML";

    /// <summary>CEA-608 or CEA-708 captions inside the picture.</summary>
    public const string InVideo = "Captions in the video";

    /// <summary>Gets or sets the format, one of the above.</summary>
    public string Format { get; set; } = string.Empty;

    /// <summary>Gets or sets the language code, or an empty string when the service doesn't say.</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets where it was found: HLS or DASH.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether words were really seen in it, not only the track listed.</summary>
    public bool Seen { get; set; }

    /// <summary>Gets or sets when it was last found.</summary>
    public DateTime Last { get; set; }

    /// <summary>Gets or sets when words were last seen in it.</summary>
    public DateTime LastSeen { get; set; }
}

/// <summary>What one check of one channel finds.</summary>
public sealed partial class SubtitleScan
{
    private readonly List<SubtitleTrack> _tracks = new();

    /// <summary>Gets a value indicating whether to open a listed WebVTT track and look for words in it.</summary>
    public bool ReadText { get; init; }

    /// <summary>Gets what to wait for before each request that takes, for services that limit them.</summary>
    public Func<CancellationToken, Task>? BeforeRequest { get; init; }

    /// <summary>Gets the first WebVTT track an HLS master playlist listed, English if there is one: its address and language.</summary>
    public (string Uri, string Language)? TextTrack { get; private set; }

    /// <summary>Gets a value indicating whether the WebVTT track was opened, whatever was in it.</summary>
    public bool TextOpened { get; set; }

    /// <summary>Gets or sets why the WebVTT track couldn't be opened.</summary>
    public string? TextProblem { get; set; }

    /// <summary>Gets the first words seen, shortened, for the log.</summary>
    public string? Words { get; private set; }

    /// <summary>Gets a value indicating whether a playlist or manifest could be read, so finding nothing means something.</summary>
    public bool Looked { get; private set; }

    /// <summary>Gets what was found.</summary>
    public IReadOnlyList<SubtitleTrack> Tracks => _tracks;

    /// <summary>Gets the first line that listed a subtitle track, without its address, for the log.</summary>
    public string? Example { get; private set; }

    /// <summary>Reads the subtitle tracks an HLS master playlist lists.</summary>
    /// <param name="playlist">The playlist.</param>
    public void AddHlsMaster(string playlist)
    {
        if (!playlist.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            return;
        }

        Looked = true;
        var ttml = playlist.Contains("stpp", StringComparison.Ordinal);
        foreach (var line in playlist.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)))
        {
            var type = TypeRx().Match(line).Groups[1].Value;
            var format = type switch { "SUBTITLES" => ttml ? SubtitleTrack.Ttml : SubtitleTrack.WebVtt, "CLOSED-CAPTIONS" => SubtitleTrack.InVideo, _ => null };
            if (format != null)
            {
                var language = LanguageRx().Match(line).Groups[1].Value;
                Add(format, language, "HLS", false);
                var uri = AddressRx().Match(line).Groups[1].Value;
                if (format == SubtitleTrack.WebVtt && uri.Length > 0
                    && (TextTrack == null || (language.StartsWith("en", StringComparison.OrdinalIgnoreCase) && !TextTrack.Value.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))))
                {
                    TextTrack = (uri, language);
                }

                Example ??= UriRx().Replace(line["#EXT-X-MEDIA:".Length..], string.Empty).Trim(',');
            }
        }
    }

    /// <summary>Notes subtitles that the service itself says a channel has, outside any playlist or manifest.</summary>
    /// <param name="format">The format, or just "Captions" when the service doesn't say.</param>
    /// <param name="source">Where they are: HLS or DASH.</param>
    /// <param name="example">What the service says, for the log.</param>
    public void AddListed(string format, string source, string example)
    {
        Looked = true;
        Add(format, string.Empty, source, false);
        Example ??= example;
    }

    /// <summary>Notes words that were seen in a track, for services whose tracks the plugin reads itself.</summary>
    /// <param name="format">The format.</param>
    /// <param name="source">Where they are: HLS or DASH.</param>
    /// <param name="words">The words.</param>
    public void AddWords(string format, string source, string words)
    {
        Looked = true;
        TextOpened = true;
        Add(format, string.Empty, source, true);
        Words ??= words.Length > 60 ? words[..60] + "..." : words;
    }

    /// <summary>Reads the subtitle tracks a DASH manifest lists.</summary>
    /// <param name="manifest">The manifest.</param>
    public void AddDash(string manifest)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(manifest);
        }
        catch (XmlException)
        {
            return;
        }

        Looked = true;
        foreach (var set in doc.Descendants().Where(e => e.Name.LocalName == "AdaptationSet"))
        {
            var facts = string.Join(' ', set.DescendantsAndSelf()
                .SelectMany(e => new[] { (string?)e.Attribute("mimeType"), (string?)e.Attribute("codecs"), (string?)e.Attribute("contentType") })
                .Where(v => !string.IsNullOrEmpty(v)).Distinct());
            var format = facts.Contains("stpp", StringComparison.Ordinal) || facts.Contains("ttml", StringComparison.Ordinal) ? SubtitleTrack.Ttml
                : facts.Contains("wvtt", StringComparison.Ordinal) || facts.Contains("text/vtt", StringComparison.Ordinal) ? SubtitleTrack.WebVtt
                : null;
            if (format != null)
            {
                Add(format, (string?)set.Attribute("lang") ?? string.Empty, "DASH", false);
                Example ??= facts;
            }
        }
    }

    /// <summary>Looks for words in one piece of the WebVTT track.</summary>
    /// <param name="vtt">The piece.</param>
    /// <returns>Whether there are any. Services often send pieces without words when nobody is talking.</returns>
    public bool AddText(string vtt)
    {
        var words = FirstWords(vtt);
        if (words == null)
        {
            return false;
        }

        Add(SubtitleTrack.WebVtt, TextTrack?.Language ?? string.Empty, "HLS", true);
        Words ??= words.Length > 60 ? words[..60] + "..." : words;
        return true;
    }

    /// <summary>The words of the first cue that has any.</summary>
    private static string? FirstWords(string vtt)
    {
        var inCue = false;
        foreach (var line in vtt.Split('\n').Select(l => l.Trim()))
        {
            if (line.Contains("-->", StringComparison.Ordinal))
            {
                inCue = true;
            }
            else if (line.Length == 0)
            {
                inCue = false;
            }
            else if (inCue)
            {
                // Without markup such as <c.white>, and "&nbsp;", which some services send to clear the screen.
                var words = System.Net.WebUtility.HtmlDecode(MarkupRx().Replace(line, string.Empty)).Trim();
                if (words.Any(char.IsLetterOrDigit))
                {
                    return words;
                }
            }
        }

        return null;
    }

    /// <summary>What the log says about the WebVTT tracks that were opened.</summary>
    /// <param name="scans">The checked channels' names and scans.</param>
    /// <returns>The lines, with the channel each is about if it is about one.</returns>
    public static IEnumerable<(string? Channel, string Message)> TextReport(IEnumerable<(string Name, SubtitleScan Scan)> scans)
    {
        var tried = scans.Where(s => s.Scan.TextOpened || s.Scan.TextProblem != null).ToList();
        if (tried.Count == 0)
        {
            yield break;
        }

        var failed = tried.Where(s => !s.Scan.TextOpened).ToList();
        var words = tried.Where(s => s.Scan.Words != null).ToList();
        yield return (null, string.Create(CultureInfo.InvariantCulture,
            $"WebVTT tracks looked into: {tried.Count}; words in {words.Count}, none just then in {tried.Count - failed.Count - words.Count}, couldn't open {failed.Count}"));
        foreach (var (name, scan) in words.Take(3))
        {
            yield return (name, "Subtitles say: " + scan.Words);
        }

        foreach (var problem in failed.GroupBy(s => s.Scan.TextProblem).OrderByDescending(g => g.Count()).Take(3))
        {
            yield return (problem.First().Name, string.Create(CultureInfo.InvariantCulture,
                $"Couldn't open the WebVTT track: {problem.Key} ({problem.Count()} channel{(problem.Count() == 1 ? string.Empty : "s")})"));
        }
    }

    /// <summary>Looks for captions inside the picture of an MPEG-TS segment, or the start of one.</summary>
    /// <param name="segment">The segment, decrypted.</param>
    public void AddVideo(ReadOnlySpan<byte> segment)
    {
        if (HasCaptions(segment))
        {
            Add(SubtitleTrack.InVideo, string.Empty, "HLS", true);
        }
    }

    /// <summary>Whether an MPEG-TS segment's H.264 picture carries captions with something in them.</summary>
    /// <param name="segment">The segment.</param>
    /// <returns>Whether it does. Encoders often send empty captions all the time; those don't count.</returns>
    public static bool HasCaptions(ReadOnlySpan<byte> segment)
    {
        var video = Picture(segment);
        ReadOnlySpan<byte> marker = [0xB5, 0x00, 0x31, (byte)'G', (byte)'A', (byte)'9', (byte)'4', 0x03];
        ReadOnlySpan<byte> rest = video;
        for (var at = rest.IndexOf(marker); at >= 0; at = rest.IndexOf(marker))
        {
            rest = rest[(at + marker.Length)..];
            if (rest.Length < 2 || (rest[0] & 0x40) == 0)
            {
                continue;
            }

            var count = rest[0] & 0x1F;
            for (var i = 0; i < count && 2 + (i * 3) + 3 <= rest.Length; i++)
            {
                var cc = rest.Slice(2 + (i * 3), 3);
                var valid = (cc[0] & 0x04) != 0;
                var kind = cc[0] & 0x03;

                // 608 (kinds 0 and 1) is padded with 0x80 0x80, a parity bit and nothing else; 708 (2 and 3) with zeros.
                var mask = kind < 2 ? 0x7F : 0xFF;
                if (valid && kind != 3 && ((cc[1] & mask) | (cc[2] & mask)) != 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The picture's bytes out of an MPEG-TS stream, without H.264's emulation prevention bytes.</summary>
    private static byte[] Picture(ReadOnlySpan<byte> ts)
    {
        var start = 0;
        while (start + 188 < ts.Length && !(ts[start] == 0x47 && ts[start + 188] == 0x47))
        {
            start++;
        }

        var pids = new HashSet<int>();
        var output = new List<byte>(ts.Length);
        var zeros = 0;
        for (var at = start; at + 188 <= ts.Length && ts[at] == 0x47; at += 188)
        {
            var p = ts.Slice(at, 188);
            var pid = ((p[1] & 0x1F) << 8) | p[2];
            var body = (p[3] & 0x20) != 0 ? 5 + p[4] : 4;
            if ((p[3] & 0x10) == 0 || body >= 188)
            {
                continue;
            }

            if ((p[1] & 0x40) != 0 && body + 4 <= 188 && p[body] == 0 && p[body + 1] == 0 && p[body + 2] == 1 && (p[body + 3] & 0xF0) == 0xE0)
            {
                pids.Add(pid);
            }

            if (!pids.Contains(pid))
            {
                continue;
            }

            foreach (var b in p[body..])
            {
                if (zeros >= 2 && b == 3)
                {
                    zeros = 0;
                    continue;
                }

                zeros = b == 0 ? zeros + 1 : 0;
                output.Add(b);
            }
        }

        return output.ToArray();
    }

    private void Add(string format, string language, string source, bool seen)
    {
        // Captions seen in the picture are the ones the playlist lists, when it lists any.
        var same = _tracks.Where(t => t.Format == format && t.Source == source && (language.Length == 0 || t.Language == language)).ToList();
        if (same.Count == 0)
        {
            _tracks.Add(new SubtitleTrack { Format = format, Language = language, Source = source, Seen = seen });
        }

        same.ForEach(t => t.Seen |= seen);
    }

    [GeneratedRegex("TYPE=([A-Z-]+)")]
    private static partial Regex TypeRx();

    [GeneratedRegex("LANGUAGE=\"([^\"]*)\"")]
    private static partial Regex LanguageRx();

    [GeneratedRegex("URI=\"([^\"]*)\"")]
    private static partial Regex AddressRx();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex MarkupRx();

    [GeneratedRegex(",?URI=\"[^\"]*\"")]
    private static partial Regex UriRx();
}

/// <summary>Remembers which channels have subtitles, in a small file of its own.</summary>
public sealed class SubtitleStore
{
    /// <summary>Subtitles that haven't been found for this long are forgotten.</summary>
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    /// <summary>How long words seen in a track count before the checks look into it again.</summary>
    private static readonly TimeSpan SureFor = TimeSpan.FromDays(7);

    private readonly object _lock = new();
    private readonly Func<string?> _path;
    private Dictionary<string, List<SubtitleTrack>>? _channels;

    /// <summary>Initializes a new instance of the <see cref="SubtitleStore"/> class.</summary>
    /// <param name="path">Says where the file is; null keeps everything in memory.</param>
    public SubtitleStore(Func<string?> path) => _path = path;

    /// <summary>Adds what the checks of some channels found.</summary>
    /// <param name="scans">The scans, by channel key.</param>
    /// <param name="now">The time (UTC).</param>
    public void Update(IEnumerable<KeyValuePair<string, SubtitleScan>> scans, DateTime now)
    {
        lock (_lock)
        {
            var all = Loaded();
            foreach (var (key, scan) in scans.Where(s => s.Value.Looked))
            {
                var tracks = all.TryGetValue(key, out var known) ? known : new List<SubtitleTrack>();
                foreach (var found in scan.Tracks)
                {
                    var old = tracks.FirstOrDefault(t => t.Format == found.Format && t.Source == found.Source && t.Language == found.Language);
                    if (old == null)
                    {
                        old = new SubtitleTrack { Format = found.Format, Source = found.Source, Language = found.Language };
                        tracks.Add(old);
                    }

                    old.Last = now;
                    if (found.Seen)
                    {
                        old.Seen = true;
                        old.LastSeen = now;
                    }
                }

                foreach (var old in tracks.Where(t => t.Seen))
                {
                    // Files from before this was kept don't say when.
                    old.LastSeen = old.LastSeen == default ? now : old.LastSeen;
                    old.Seen = now - old.LastSeen < KeepFor;
                }

                all[key] = tracks.Where(t => now - t.Last < KeepFor).ToList();
            }

            Save();
        }
    }

    /// <summary>What is known about each channel. A channel that was never checked isn't in it; one without subtitles has an empty list.</summary>
    /// <returns>A copy.</returns>
    public Dictionary<string, List<SubtitleTrack>> All()
    {
        lock (_lock)
        {
            return Loaded().ToDictionary(c => c.Key, c => c.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Whether the next check of a channel should look for words in its WebVTT track.</summary>
    /// <param name="key">The channel's key.</param>
    /// <param name="now">The time (UTC).</param>
    /// <returns>False when words were seen in the last few days: that saves the requests.</returns>
    public bool NeedsText(string key, DateTime now)
    {
        lock (_lock)
        {
            return !Loaded().TryGetValue(key, out var tracks)
                || !tracks.Any(t => t.Format == SubtitleTrack.WebVtt && t.Seen && now - t.LastSeen < SureFor);
        }
    }

    /// <summary>The channels with a text track that had words in it: those Now and Next can show subtitles for.</summary>
    /// <returns>Their keys.</returns>
    public IReadOnlySet<string> Showable()
    {
        lock (_lock)
        {
            return Loaded().Where(c => c.Value.Any(t => t.Format is SubtitleTrack.WebVtt or SubtitleTrack.Ttml && t.Seen)).Select(c => c.Key).ToHashSet();
        }
    }

    /// <summary>The channels that list a text track in which no words were seen yet.</summary>
    /// <returns>Their keys.</returns>
    public IReadOnlySet<string> Listed()
    {
        var showable = Showable();
        lock (_lock)
        {
            return Loaded().Where(c => !showable.Contains(c.Key) && c.Value.Any(t => t.Format is SubtitleTrack.WebVtt or SubtitleTrack.Ttml)).Select(c => c.Key).ToHashSet();
        }
    }

    /// <summary>Notes that words came by while the channel was played, which is as good as the checks finding them.</summary>
    /// <param name="key">The channel's key.</param>
    /// <param name="format">The track's format.</param>
    /// <param name="source">Where the track is from.</param>
    /// <param name="now">The time (UTC).</param>
    public void Saw(string key, string format, string source, DateTime now)
    {
        lock (_lock)
        {
            var all = Loaded();
            var tracks = all.TryGetValue(key, out var known) ? known : all[key] = new List<SubtitleTrack>();
            var track = tracks.FirstOrDefault(t => t.Format == format && t.Source == source);
            if (track == null)
            {
                track = new SubtitleTrack { Format = format, Source = source };
                tracks.Add(track);
            }

            track.Seen = true;
            track.Last = track.LastSeen = now;
            Save();
        }
    }

    /// <summary>One line for the log about a set of channels.</summary>
    /// <param name="keys">The channels' keys.</param>
    /// <returns>For example "Subtitles: 140 of 362 channels checked: 120 WebVTT in HLS (90 seen), 25 Captions in the video in HLS (12 seen)".</returns>
    public string Summary(IEnumerable<string> keys)
    {
        var all = All();
        var channels = keys.Where(all.ContainsKey).Select(k => all[k]).ToList();
        var with = channels.Count(c => c.Count > 0);
        var kinds = channels.SelectMany(c => c.DistinctBy(t => (t.Format, t.Source)).Select(t => (t.Format, t.Source, Seen: c.Any(x => x.Format == t.Format && x.Seen))))
            .GroupBy(t => (t.Format, t.Source)).OrderByDescending(g => g.Count())
            .Select(g => string.Create(CultureInfo.InvariantCulture, $"{g.Count()} {g.Key.Format} in {g.Key.Source}")
                + (g.Key.Source == "HLS" && g.Key.Format != SubtitleTrack.Ttml ? string.Create(CultureInfo.InvariantCulture, $" ({g.Count(t => t.Seen)} seen)") : string.Empty));
        return string.Create(CultureInfo.InvariantCulture, $"Subtitles: {with} of {channels.Count} channels checked") + (with == 0 ? string.Empty : ": " + string.Join(", ", kinds));
    }

    private Dictionary<string, List<SubtitleTrack>> Loaded()
    {
        if (_channels != null)
        {
            return _channels;
        }

        _channels = new Dictionary<string, List<SubtitleTrack>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (_path() is { } path && File.Exists(path))
            {
                foreach (var (key, tracks) in JsonSerializer.Deserialize<Dictionary<string, List<SubtitleTrack>>>(File.ReadAllText(path)) ?? new())
                {
                    _channels[key] = tracks;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Nothing lost: the next checks find them again.
        }

        return _channels;
    }

    private void Save()
    {
        try
        {
            if (_path() is { } path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(_channels));
                File.Move(path + ".tmp", path, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory until the next check.
        }
    }
}

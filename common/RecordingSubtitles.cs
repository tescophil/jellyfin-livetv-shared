using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>What a plugin tells <see cref="RecordingSubtitles"/> about itself.</summary>
public sealed class RecordingSubtitlesOptions
{
    /// <summary>Gets whether to save subtitles with recordings that start now.</summary>
    public required Func<bool> Enabled { get; init; }

    /// <summary>Gets the folder where subtitles are kept until their recording is finished.</summary>
    public required Func<string> Folder { get; init; }

    /// <summary>Gets where to note what happens: the message, the channel if known, and whether it is a problem.</summary>
    public required Action<string, string?, bool> Note { get; init; }
}

/// <summary>
/// Saves the subtitles of the plugin's channels as an .srt file next to each of Jellyfin's recordings of them.
/// </summary>
/// <remarks>
/// A recording is matched to a stream by the stream's own id, which is inside the recorded file (<see cref="LiveSubtitles.Id"/>),
/// and never by channel. So any number of recordings and viewers can be going at once: of different channels, of one
/// channel through a stream they share, or of one channel through streams of their own. Every recording has its own start
/// and its own copy of the subtitles.
/// </remarks>
public sealed class RecordingSubtitles : BackgroundService
{
    /// <summary>How much of a file is searched for the stream's id, which ffmpeg writes about twice a second.</summary>
    private const int HeadBytes = 4 * 1024 * 1024;
    private const string WorkingFiles = "*.subtitles";

    private readonly ILiveTvManager _liveTv;
    private readonly IRecordingsManager _recordings;
    private readonly ILibraryManager _library;
    private readonly ILibraryMonitor _monitor;
    private readonly IProviderManager _providers;
    private readonly IFileSystem _files;
    private readonly RecordingSubtitlesOptions _options;
    private readonly ILogger<RecordingSubtitles> _logger;
    private readonly Dictionary<string, Recording> _running = new(StringComparer.Ordinal);
    private readonly HashSet<string> _notOurs = new(StringComparer.Ordinal);
    private readonly List<(string Path, DateTime Due, int Tries)> _refreshes = new();

    /// <summary>Initializes a new instance of the <see cref="RecordingSubtitles"/> class.</summary>
    /// <param name="liveTv">For the recordings in progress.</param>
    /// <param name="recordings">For their files.</param>
    /// <param name="library">For the finished recording's item.</param>
    /// <param name="monitor">Told about the new file, so it doesn't start a scan of its own.</param>
    /// <param name="providers">For having Jellyfin look at the recording again.</param>
    /// <param name="files">For the same.</param>
    /// <param name="options">What the plugin says about itself.</param>
    /// <param name="logger">The log.</param>
    public RecordingSubtitles(
        ILiveTvManager liveTv,
        IRecordingsManager recordings,
        ILibraryManager library,
        ILibraryMonitor monitor,
        IProviderManager providers,
        IFileSystem files,
        RecordingSubtitlesOptions options,
        ILogger<RecordingSubtitles> logger)
    {
        _liveTv = liveTv;
        _recordings = recordings;
        _library = library;
        _monitor = monitor;
        _providers = providers;
        _files = files;
        _options = options;
        _logger = logger;
    }

    /// <summary>Gets or sets how often to look for recordings that started or ended.</summary>
    internal TimeSpan Every { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Gets or sets how long to wait for the last subtitles of a recording whose stream carries on for someone else.</summary>
    internal TimeSpan Linger { get; set; } = TimeSpan.FromSeconds(15);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        Recover();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await LookAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Saving subtitles with recordings: could not look at the recordings just now");
            }

            try
            {
                await Task.Delay(Every, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Jellyfin is stopping, in the middle of these recordings. What there is gets its .srt at the next start.
        foreach (var recording in _running.Values)
        {
            recording.Stop();
            Save(recording);
        }
    }

    private async Task LookAsync(CancellationToken ct)
    {
        Refresh();

        // Nothing of this plugin's is playing, so nothing of it can be recording either.
        if (_running.Count == 0 && LiveSubtitles.Running.IsEmpty)
        {
            _notOurs.Clear();
            return;
        }

        var timers = await _liveTv.GetTimers(new TimerQuery { IsActive = true }, ct).ConfigureAwait(false);
        var active = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var timer in timers.Items)
        {
            if (timer.ExternalId is { Length: > 0 } id && _recordings.GetActiveRecordingPath(id) is { Length: > 0 } path)
            {
                active[path] = timer.ChannelName;
            }
        }

        _notOurs.IntersectWith(active.Keys);
        foreach (var (path, channel) in active)
        {
            if (!_running.ContainsKey(path) && !_notOurs.Contains(path) && _options.Enabled())
            {
                Start(path, channel);
            }
        }

        foreach (var recording in _running.Values.ToList())
        {
            Save(recording);
            if (!active.ContainsKey(recording.Path))
            {
                recording.Ended ??= DateTime.UtcNow;
            }

            if (recording.Ended is { } ended && (recording.Live is not { Closed: false } || DateTime.UtcNow - ended >= Linger))
            {
                recording.Stop();
                Save(recording);
                _running.Remove(recording.Path);
                Finish(recording);
            }
        }
    }

    private void Start(string path, string? channel)
    {
        RecordedTs head;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[Math.Min(file.Length, HeadBytes)];
            head = RecordedTs.Read(bytes.AsSpan(0, file.ReadAtLeast(bytes, bytes.Length, false)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // Not there yet: the next look tries again.
        }

        var live = LiveSubtitles.Running.Values.FirstOrDefault(l => head.Contains(l.Id));
        if (live == null)
        {
            if (head.Length >= HeadBytes)
            {
                _notOurs.Add(path);
            }

            return;
        }

        // Players count from whichever starts first, the picture or the sound.
        if (head.Start is not { } start || (!head.Complete && head.Length < 1024 * 1024))
        {
            return;
        }

        var recording = new Recording(path, channel, RecordedTs.Near(start, live.Edge), live, NewWorkingFile());
        _running[path] = recording;
        recording.Listen();
        Save(recording);
        _logger.LogInformation("Saving the subtitles of {Channel} with the recording {Path}", channel, path);
        _options.Note("Saving subtitles with the recording " + Path.GetFileNameWithoutExtension(path), channel, false);
    }

    private string NewWorkingFile() => Path.Combine(_options.Folder(), Guid.NewGuid().ToString("N") + WorkingFiles[1..]);

    /// <summary>Adds what is new to the recording's working file.</summary>
    private void Save(Recording recording)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(recording.WorkingFile)!);
            recording.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // They are still in memory, which is enough unless Jellyfin stops halfway.
            _logger.LogWarning(ex, "Could not keep the subtitles of {Path} for a restart", recording.Path);
        }
    }

    /// <summary>Finishes the recordings that Jellyfin stopped in the middle of.</summary>
    private void Recover()
    {
        try
        {
            var folder = _options.Folder();
            foreach (var file in Directory.Exists(folder) ? Directory.GetFiles(folder, WorkingFiles) : [])
            {
                if (Recording.Load(file) is { } recording && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(7))
                {
                    Finish(recording);
                }
                else
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not finish the subtitles of recordings from before the restart");
        }
    }

    private void Finish(Recording recording)
    {
        try
        {
            if (Write(recording) is { } written)
            {
                _logger.LogInformation("Saved {Count} subtitles to {Path}", written.Count, written.File);
                _options.Note(string.Create(CultureInfo.InvariantCulture, $"Saved {written.Count} subtitles with the recording {Path.GetFileNameWithoutExtension(recording.Path)}"), recording.Channel, false);
                _refreshes.Add((written.Video, DateTime.UtcNow, 0));
            }

            File.Delete(recording.WorkingFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The working file stays, so the next start tries again.
            _logger.LogWarning(ex, "Could not save the subtitles next to {Path}", recording.Path);
            _options.Note("Couldn't save the subtitles next to the recording: " + ex.Message, recording.Channel, true);
        }
    }

    private (string Video, string File, int Count)? Write(Recording recording)
    {
        var name = Path.GetFileNameWithoutExtension(recording.Path);
        if (Video(recording.Path) is not { } video)
        {
            _options.Note("The recording " + name + " is gone, so its subtitles aren't saved", recording.Channel, false);
            return null;
        }

        var end = string.Equals(video, recording.Path, StringComparison.Ordinal) ? RecordedTs.End(video, recording.Start) : null;
        var text = recording.Srt(end, out var count);
        if (count == 0)
        {
            _options.Note("No subtitles came during the recording " + name, recording.Channel, false);
            return null;
        }

        // Jellyfin reads the language from the name. One that a service doesn't state is left out.
        var file = Path.Combine(Path.GetDirectoryName(recording.Path)!, name + (recording.Language is { Length: > 0 } language ? "." + language : string.Empty) + ".srt");
        if (File.Exists(file))
        {
            _options.Note("There already is a " + Path.GetFileName(file) + ", so it is left as it is", recording.Channel, false);
            return null;
        }

        _monitor.ReportFileSystemChangeBeginning(file);
        try
        {
            var unfinished = recording.WorkingFile + ".srt";
            File.WriteAllText(unfinished, text, new UTF8Encoding(false));
            File.Move(unfinished, file);
        }
        finally
        {
            _monitor.ReportFileSystemChangeComplete(file, false);
        }

        return (video, file, count);
    }

    /// <summary>The recorded file, or what Jellyfin's post-processing made of it, or null when it was deleted.</summary>
    private static string? Video(string path)
    {
        if (File.Exists(path))
        {
            return path;
        }

        var folder = Path.GetDirectoryName(path)!;
        string[] kinds = [".mkv", ".mp4", ".m4v", ".ts", ".mpg", ".avi", ".webm"];
        return Directory.Exists(folder)
            ? kinds.Select(k => Path.Combine(folder, Path.GetFileNameWithoutExtension(path) + k)).FirstOrDefault(File.Exists)
            : null;
    }

    /// <summary>Has Jellyfin look at finished recordings again, so the subtitles show up in the player.</summary>
    private void Refresh()
    {
        foreach (var entry in _refreshes.Where(r => r.Due <= DateTime.UtcNow).ToList())
        {
            _refreshes.Remove(entry);
            if (_library.FindByPath(entry.Path, false) is { } item)
            {
                _providers.QueueRefresh(item.Id, new MetadataRefreshOptions(new DirectoryService(_files)), RefreshPriority.High);
            }
            else if (entry.Tries < 5)
            {
                // Not in the library yet. When it gets there, Jellyfin finds the subtitles by itself, but it may be on its way in now.
                _refreshes.Add((entry.Path, DateTime.UtcNow.AddMinutes(1), entry.Tries + 1));
            }
        }
    }

    /// <summary>One recording, with the subtitles so far.</summary>
    private sealed class Recording
    {
        private readonly object _lock = new();
        private readonly Dictionary<long, Cue> _cues = new();
        private readonly HashSet<long> _new = new();
        private IDisposable? _listening;
        private bool _started;
        private string? _savedLanguage;

        public Recording(string path, string? channel, double start, LiveSubtitles? live, string workingFile)
        {
            Path = path;
            Channel = channel;
            Start = start;
            Live = live;
            WorkingFile = workingFile;
        }

        public string Path { get; }

        public string? Channel { get; }

        /// <summary>Gets the file's first timestamp, on the clock of the stream it is a copy of.</summary>
        public double Start { get; }

        public LiveSubtitles? Live { get; }

        public string WorkingFile { get; }

        public DateTime? Ended { get; set; }

        public string? Language { get; private set; }

        public static Recording? Load(string file)
        {
            Recording? recording = null;
            foreach (var line in File.ReadLines(file))
            {
                try
                {
                    if (recording == null)
                    {
                        var head = JsonSerializer.Deserialize<Head>(line)!;
                        recording = new Recording(head.Path, head.Channel, head.Start, null, file);
                    }
                    else if (JsonSerializer.Deserialize<Cue>(line) is { } cue)
                    {
                        recording.Language = cue.Language ?? recording.Language;
                        if (cue.Text != null)
                        {
                            recording._cues[cue.Id] = cue;
                        }
                    }
                }
                catch (JsonException)
                {
                    // Cut off when the server went down.
                }
            }

            return recording;
        }

        public void Listen() => _listening = Live!.Record((id, start, end, text) =>
        {
            lock (_lock)
            {
                _cues[id] = new Cue(id, start, end, text);
                _new.Add(id);
            }
        });

        public void Stop()
        {
            _listening?.Dispose();
            _listening = null;
        }

        public void Save()
        {
            var lines = new List<string>();
            long[] fresh;
            string? language;
            var starting = !_started;
            lock (_lock)
            {
                language = Language = Live?.Language ?? Language;
                fresh = _new.Order().ToArray();
                _new.Clear();
                if (starting)
                {
                    lines.Add(JsonSerializer.Serialize(new Head(Path, Channel, Start)));
                }

                if (language != _savedLanguage)
                {
                    lines.Add(JsonSerializer.Serialize(new Cue(0, 0, 0, null, language)));
                }

                lines.AddRange(fresh.Select(id => JsonSerializer.Serialize(_cues[id])));
            }

            if (lines.Count == 0)
            {
                return;
            }

            try
            {
                File.AppendAllLines(WorkingFile, lines);
                _started = true;
                _savedLanguage = language;
            }
            catch
            {
                lock (_lock)
                {
                    _new.UnionWith(fresh);
                }

                throw;
            }
        }

        public string Srt(double? end, out int count)
        {
            List<Cue> cues;
            lock (_lock)
            {
                cues = _cues.Values.ToList();
            }

            var text = new StringBuilder();
            count = 0;
            foreach (var cue in cues.OrderBy(c => c.Start).ThenBy(c => c.Id))
            {
                var from = Math.Max(0, cue.Start - Start);
                var to = Math.Min(cue.End, end ?? double.MaxValue) - Start;
                if (to - from < 0.05)
                {
                    continue; // Before the recording started, or after it ended.
                }

                text.Append(CultureInfo.InvariantCulture, $"{++count}\r\n{Time(from)} --> {Time(to)}\r\n{cue.Text!.ReplaceLineEndings("\r\n")}\r\n\r\n");
            }

            return text.ToString();
        }

        private static string Time(double seconds)
        {
            var time = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));
            return string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00},{time.Milliseconds:000}");
        }

        private sealed record Head(string Path, string? Channel, double Start);

        private sealed record Cue(long Id, double Start, double End, string? Text, string? Language = null);
    }
}

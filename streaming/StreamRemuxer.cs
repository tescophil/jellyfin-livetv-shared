using System.Diagnostics;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>
/// Turns an HLS stream into one continuous MPEG-TS byte stream with Jellyfin's own ffmpeg.
/// </summary>
/// <remarks>
/// The service stitches programmes, ads and filler together, and the timestamps jump (often backwards) at every
/// join. Jellyfin remuxes live TV with <c>-copyts</c>, so those jumps reach its output: the HLS it writes gets
/// segments hours long or stops producing frames, and clients freeze on the title card. Reading the stream
/// here without <c>-copyts</c> lets ffmpeg smooth every jump, so Jellyfin only ever sees steadily rising
/// timestamps. Video is copied (no CPU cost); audio is re-encoded so it can be stretched over the gaps.
/// <para>
/// ffmpeg does not read the service's playlist itself: the service's ad clips use different track ids, which ffmpeg treats as
/// new streams its output never follows, so output stops at the first ad. <see cref="HlsFeeder"/> follows the
/// playlist instead and feeds ffmpeg one MPEG-TS stream with fixed track ids (see <see cref="TsRemapper"/>).
/// </para>
/// </remarks>
public class StreamRemuxer
{
    private readonly IMediaEncoder _encoder;
    private readonly IHttpClientFactory _httpFactory;
    private readonly MediaBrowser.Common.Configuration.IApplicationPaths _paths;
    private readonly StreamSource _source;
    private readonly ILogger<StreamRemuxer> _logger;
    private readonly MediaBrowser.Common.Configuration.IConfigurationManager _config;

    private VideoPlan PlanVideo(bool software)
    {
        var mode = _source.VideoMode();
        MediaBrowser.Model.Configuration.EncodingOptions? encoding = null;
        try
        {
            encoding = MediaBrowser.Common.Configuration.EncodingConfigurationExtensions.GetEncodingOptions(_config);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read Jellyfin's encoding settings; using software encoding");
        }

        return VideoPlan.Create(mode, encoding, software);
    }

    public StreamRemuxer(
        IMediaEncoder encoder,
        IHttpClientFactory httpFactory,
        MediaBrowser.Common.Configuration.IApplicationPaths paths,
        MediaBrowser.Common.Configuration.IConfigurationManager config,
        StreamSource source,
        ILogger<StreamRemuxer> logger)
    {
        _config = config;
        _source = source;
        _encoder = encoder;
        _httpFactory = httpFactory;
        _paths = paths;
        _logger = logger;
    }

    private string? CaptureDir(string label)
    {
        if (!_source.CaptureStreams())
        {
            return null;
        }

        var safe = string.Concat(label.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_'));
        var dir = Path.Join(_paths.CachePath, _source.CaptureFolder, $"{DateTime.Now:yyyyMMdd-HHmmss}-{safe}");
        _logger.LogInformation(_source.Name + " stream {Channel}: saving the stream for troubleshooting in {Dir}", label, dir);
        return dir;
    }

    /// <summary>How long ffmpeg may send nothing, once it has started sending, before it is restarted.</summary>
    public static TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long ffmpeg may take to send its first data.</summary>
    public static TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the plugin may wait on the service (a slow playlist or segment) without writing anything to ffmpeg before
    /// the stream is restarted on a fresh session. Longer than <see cref="StallTimeout"/>: when ffmpeg has no input
    /// there is nothing a new ffmpeg would do better, and every restart is a break the player has to recover from.
    /// </summary>
    public static TimeSpan SourceWaitTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>How often a channel that shows the "unavailable" message is tried again.</summary>
    public static TimeSpan RetryEvery { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How far the message runs ahead of the clock, so the player has something to go on while the channel starts.</summary>
    private const double MessageLead = 10;

    /// <summary>Failures in a row before the message is shown.</summary>
    private const int FailuresBeforeMessage = 2;

    /// <summary>One failure is enough when it took this long: the viewer has waited long enough.</summary>
    private const int LongFailureMs = 10_000;

    private const string Stalled = "stalled (no data)";

    public bool Available => !string.IsNullOrWhiteSpace(_encoder.EncoderPath);

    /// <summary>The ffmpeg arguments, kept separate so they can be read and tested on their own.</summary>
    /// <param name="offsetSeconds">Added to every output timestamp, so a restarted ffmpeg carries on where the last one stopped.</param>
    /// <param name="video">How to handle the picture; copied when null.</param>
    /// <param name="id">The stream's id, sent along as its service name so that Now and Next can tell which stream a player has.</param>
    /// <param name="repeat">A file to send over and over instead of what comes in on stdin.</param>
    public static IReadOnlyList<string> BuildArguments(double offsetSeconds = 0, VideoPlan? video = null, string? id = null, string? repeat = null)
    {
        video ??= VideoPlan.CopyPlan;
        var args = new List<string> { "-hide_banner", "-nostats", "-loglevel", "warning" };
        args.AddRange(video.BeforeInput);
        if (repeat != null)
        {
            args.AddRange(["-stream_loop", "-1"]);
        }

        args.AddRange(new[]
        {
            // Input: the decrypted, remapped segments HlsFeeder writes to stdin.
            "-f", "mpegts",
            "-fflags", "+genpts+discardcorrupt",
            "-i", repeat ?? "pipe:0",
            "-map", "0:v:0", "-map", "0:a:0?"
        });
        args.AddRange(video.Output);
        args.AddRange(new[]
        {
            "-c:a", "aac", "-b:a", "192k", "-af", "aresample=async=1",
            // The plugin already joins the pieces seamlessly, so ffmpeg must not "correct" timestamps itself: a gap
            // left in one track (an ad with no sound) is real and is filled with silence by aresample instead.
            "-dts_delta_threshold", "100000",
            "-max_muxing_queue_size", "2048"
        });
        if (offsetSeconds > 0)
        {
            args.Add("-output_ts_offset");
            args.Add(offsetSeconds.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (id != null)
        {
            args.AddRange(new[] { "-metadata", "service_name=" + id });
        }

        args.AddRange(new[] { "-f", "mpegts", "-mpegts_flags", "+resend_headers", "pipe:1" });
        return args;
    }

    /// <summary>
    /// Copies the remuxed stream to <paramref name="output"/> until the client goes away. If ffmpeg stops while
    /// the client is still watching (the service ended the playlist, a network error...), a new ffmpeg is started on a
    /// fresh stream URL and its timestamps carry on from the old one, so Jellyfin sees one unbroken feed.
    /// While the channel can't be played at all, a message says so (see <see cref="UnavailableMessage"/>), until it can.
    /// </summary>
    /// <param name="getUrl">Returns a stream URL; the argument is true when a brand-new session is wanted.</param>
    /// <param name="wordsSeen">Told once, when the channel's first subtitle arrives.</param>
    /// <param name="opening">Gets the start of the stream when Jellyfin doesn't know the channel yet: see <see cref="FirstOpen"/>.</param>
    /// <param name="logo">Returns the channel's logo, for the message. Only asked for when it is needed.</param>
    /// <param name="follower">
    /// Makes the follower of the channel's subtitles, for a service that doesn't have them in its HLS playlist. It gets where they go, and
    /// what ffmpeg adds to the feeder's timestamps in seconds (null until its first picture is out). Called again for each new ffmpeg.
    /// </param>
    /// <param name="message">Whether to show the message; without it the stream ends when the channel can't be played.</param>
    public async Task CopyToAsync(
        Func<bool, CancellationToken, Task<string>> getUrl, Stream output, string label, CancellationToken ct, ActiveStream? active = null, Action? wordsSeen = null,
        ChannelOpening? opening = null, Func<byte[]?>? logo = null, bool message = true,
        Func<LiveSubtitles, Func<double?>, ISubtitleFollower>? follower = null)
    {
        using var live = new LiveSubtitles(_source.Name, wordsSeen);
        var offset = 0.0;
        var quickFailures = 0;
        string? ready = null;
        var messageFirst = false;

        // When the player will have played everything sent so far, on the clock of Environment.TickCount64.
        var playedAt = 0L;
        var video = PlanVideo(false);
        if (video.Encoder != "copy")
        {
            _logger.LogInformation(_source.Name + " stream {Channel}: re-encoding video to {Mode} with {Encoder}", label, video.Mode, video.Encoder);
            Activity.Add(ActivityKind.Stream, $"Re-encoding video to {video.Mode} with {video.Encoder}", label);
        }

        // Keeps Jellyfin's copy of the stream growing while the service is slow or ffmpeg restarts: Jellyfin gives up on a
        // Live TV stream that sends nothing for 30 seconds, and playback never comes back.
        await using var keepAlive = new KeepAliveOutput(output, _source, _logger, label, ct);
        for (var attempt = 0; !ct.IsCancellationRequested; attempt++)
        {
            var runStarted = Environment.TickCount64;
            string? url = ready;
            try
            {
                url ??= await getUrl(attempt > 0, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (message ? !ct.IsCancellationRequested : ex is HttpRequestException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Could not open a " + _source.Name + " session for {Channel}", label);
                Activity.Add(ActivityKind.Error, "Could not open a " + _source.Name + " session: " + _source.Sanitize(ex.Message), label);
                if (!message)
                {
                    return;
                }
            }

            ready = null;
            var sent = 0.0;
            if (url != null)
            {
                (sent, var exitCode, var errors) = await RunOnceAsync(url, offset, video, keepAlive, label, active, live, attempt == 0 ? opening : null, follower, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                _logger.LogWarning(
                    _source.Name + " stream for {Channel}: ffmpeg stopped after {Seconds:0.0}s (exit {Code}){Errors}; restarting it",
                    label,
                    sent,
                    exitCode,
                    errors.Length == 0 ? string.Empty : ": " + _source.Sanitize(errors.Length > 600 ? errors[^600..] : errors));
                Activity.Add(ActivityKind.Warning, FormattableString.Invariant($"ffmpeg stopped after {sent:0.0}s (exit {exitCode}); restarting on a fresh session"), label);
                if (errors.Length > 0 && errors != Stalled)
                {
                    // What ffmpeg said last, so the plugin's own log is enough to see why.
                    var said = _source.Sanitize(errors.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1].Trim());
                    Activity.Add(ActivityKind.Warning, "What ffmpeg said last: " + (said.Length > 300 ? said[..300] : said), label);
                }
            }

            // The next ffmpeg's first frame lands one frame after this one's last.
            offset += sent > 0 ? sent + (1 / 30.0) : 0;
            playedAt = Math.Max(runStarted, playedAt) + (long)(sent * 1000);
            quickFailures = sent < 5 ? quickFailures + 1 : 0;
            if (quickFailures > 0 && video.Hardware)
            {
                // The hardware encoder could not start (not available to ffmpeg, wrong device...): use software.
                video = PlanVideo(true);
                _logger.LogWarning(
                    _source.Name + " stream for {Channel}: the hardware encoder failed; re-encoding with {Encoder} instead", label, video.Encoder);
                Activity.Add(ActivityKind.Warning, $"Hardware encoder failed; using {video.Encoder} instead", label);
            }

            if (message && (quickFailures >= FailuresBeforeMessage || (quickFailures > 0 && Environment.TickCount64 - runStarted >= LongFailureMs)))
            {
                if (offset <= 0 && opening != null)
                {
                    messageFirst = true;
                    await opening.MessageFirstAsync().ConfigureAwait(false);
                }

                var messageStarted = Environment.TickCount64;
                (var shown, ready) = await ShowMessageAsync(getUrl, logo, offset, playedAt, video, keepAlive, label, active, live, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                playedAt = Math.Max(messageStarted, playedAt) + (long)(shown * 1000);

                // Its sound can be slightly ahead of its picture where it was cut off.
                offset += shown > 0 ? shown + 0.25 : 0;
                if (ready != null)
                {
                    continue;
                }

                // It couldn't be shown: go on without it.
                message = false;
            }

            if (quickFailures >= 5)
            {
                _logger.LogError(_source.Name + " stream for {Channel} keeps failing; giving up", label);
                Activity.Add(ActivityKind.Error, "Stream keeps failing; giving up", label);
                break;
            }

            // Never send video faster than real time overall: if this run sent more than it lasted (a playlist that
            // ended and is replayed from its start, for instance), wait out the difference.
            var ahead = sent - ((Environment.TickCount64 - runStarted) / 1000.0);
            var wait = Math.Max(Math.Min(quickFailures, 3), Math.Min(ahead, 30));
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, wait)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        if (messageFirst)
        {
            await opening!.ForgetMessageAsync().ConfigureAwait(false);
        }

        _logger.LogInformation(_source.Name + " stream stopped for {Channel}", label);
        Activity.Add(ActivityKind.Stream, "Stream stopped", label);
    }

    /// <summary>
    /// Opens a channel just long enough to save its details for Jellyfin, when it doesn't have them yet, the same way as when
    /// somebody opens it. For the stream checks, which have the channel open already.
    /// </summary>
    /// <param name="url">The stream's address, from a session that is still good.</param>
    /// <param name="label">The channel's name, for the log.</param>
    /// <param name="opening">From <see cref="FirstOpen.BeginAhead"/>.</param>
    /// <param name="ct">Stops it.</param>
    /// <returns>True when they were saved, false when that failed, null when Jellyfin has them or doesn't know the channel.</returns>
    public async Task<bool?> SaveDetailsAsync(string url, string label, ChannelOpening opening, CancellationToken ct)
    {
        if (!Available || _source.CaptureStreams() || !await opening.WantedAsync().ConfigureAwait(false))
        {
            return null;
        }

        var saved = false;
        opening.Report = (_, _) => saved = true;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(45));
        using var end = new EndAtFirstWrite(stop);
        var opened = false;
        Activity.Mute();
        await CopyToAsync(
            (_, _) =>
            {
                // Once is enough: what fails now can be tried again at the next check.
                if (opened)
                {
                    stop.Cancel();
                }

                opened = true;
                return Task.FromResult(url);
            },
            end,
            label,
            stop.Token,
            opening: opening,
            message: false).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return saved;
    }

    /// <summary>The first data arrives when the details have been dealt with, and nothing more is needed.</summary>
    private sealed class EndAtFirstWrite(CancellationTokenSource stop) : MemoryStream
    {
        public bool Written { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Note(buffer.Length);
            return ValueTask.CompletedTask;
        }

        // A MemoryStream that is copied into another one, which this is, goes by here even when asked to be asynchronous.
        public override void Write(byte[] buffer, int offset, int count) => Note(count);

        public override void Write(ReadOnlySpan<byte> buffer) => Note(buffer.Length);

        private void Note(int count)
        {
            Written |= count > 0;
            stop.Cancel();
        }
    }

    /// <summary>
    /// Sends the "channel unavailable" message until the channel can be played again. Returns the seconds of it that were
    /// sent, and a stream URL that works, or null when the message couldn't be shown (any longer).
    /// </summary>
    private async Task<(double Sent, string? Url)> ShowMessageAsync(
        Func<bool, CancellationToken, Task<string>> getUrl, Func<byte[]?>? logo, double offset, long playedAt, VideoPlan video, KeepAliveOutput output, string label,
        ActiveStream? active, LiveSubtitles live, CancellationToken ct)
    {
        string file;
        try
        {
            byte[]? picture = null;
            try
            {
                picture = logo?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "No logo for the message of {Channel}", label);
            }

            var folder = UnavailableMessage.Folder(_paths.CachePath);
            file = await UnavailableMessage.FileAsync(_encoder.EncoderPath, folder, picture, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, _source.Name + " stream for {Channel}: could not make the \"channel unavailable\" message", label);
            }

            return (0, null);
        }

        _logger.LogWarning(
            _source.Name + " stream for {Channel}: can't be played now; showing a message and trying again every {Seconds}s", label, (int)RetryEvery.TotalSeconds);
        Activity.Add(ActivityKind.Warning, $"Channel can't be played; showing a message and trying again every {(int)RetryEvery.TotalSeconds}s", label);

        output.NewSource();
        var psi = new ProcessStartInfo
        {
            FileName = _encoder.EncoderPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in BuildArguments(offset, video, live.Id, file))
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        active?.SetFfmpeg(proc);
        var stderr = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var back = WaitUntilItPlaysAsync(getUrl, label, stop.Token);
        var tracker = new TsPtsTracker();
        var started = 0L;
        try
        {
            var buffer = new byte[188 * 1024];
            var filled = 0;
            while (!back.IsCompleted && !ct.IsCancellationRequested)
            {
                // ffmpeg would send it as fast as it can. It waits by itself when nothing is read.
                // What the player still had to play counts, or every new try would put it further behind.
                var early = started == 0 ? 0 : tracker.Duration - MessageLead - ((Environment.TickCount64 - Math.Max(started, playedAt)) / 1000.0);
                if (early > 0)
                {
                    await Task.WhenAny(back, Task.Delay(TimeSpan.FromSeconds(early), ct)).ConfigureAwait(false);
                    continue;
                }

                var read = await proc.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    _logger.LogWarning(_source.Name + " stream for {Channel}: ffmpeg stopped sending the message", label);
                    break;
                }

                started = started == 0 ? Environment.TickCount64 : started;
                filled += read;

                // The message is cut off when the channel is back. Half a picture there could stop a player, so only
                // whole ones are sent: up to where the last one starts.
                var whole = LastStart(buffer.AsSpan(0, filled));
                if (whole == 0 && filled == buffer.Length)
                {
                    whole = filled; // never seen: a picture of this size
                }

                tracker.Feed(buffer.AsSpan(0, whole));
                live.SetEdge(tracker.LastSeconds ?? 0);
                await output.WriteAsync(buffer.AsMemory(0, whole), ct).ConfigureAwait(false);
                buffer.AsSpan(whole, filled - whole).CopyTo(buffer);
                filled -= whole;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The viewer stopped watching.
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                proc.Kill(true);
            }
            catch (InvalidOperationException)
            {
                // It has stopped already.
            }

            await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            active?.SetFfmpeg(null);
        }

        var said = (await stderr.ConfigureAwait(false)).Trim();
        if (said.Length > 0)
        {
            _logger.LogDebug(_source.Name + " stream {Channel} message ffmpeg: {Lines}", label, said);
        }

        var url = await back.ConfigureAwait(false);
        if (url != null && !ct.IsCancellationRequested)
        {
            _logger.LogInformation(_source.Name + " stream for {Channel}: can be played again after {Seconds:0}s of the message", label, tracker.Duration);
            Activity.Add(ActivityKind.Stream, FormattableString.Invariant($"Channel is back after showing the message for {(Environment.TickCount64 - started) / 1000}s"), label);
        }

        return (tracker.Duration, url);
    }

    /// <summary>Where the last picture, piece of sound or table starts in whole MPEG-TS packets; ffmpeg writes them one after the other.</summary>
    private static int LastStart(ReadOnlySpan<byte> packets)
    {
        for (var at = (packets.Length / 188 * 188) - 188; at > 0; at -= 188)
        {
            if ((packets[at + 1] & 0x40) != 0)
            {
                return at;
            }
        }

        return 0;
    }

    /// <summary>Tries the channel every now and then. Returns a URL a piece of the channel was just downloaded from, or null when stopped.</summary>
    private async Task<string?> WaitUntilItPlaysAsync(Func<bool, CancellationToken, Task<string>> getUrl, string label, CancellationToken ct)
    {
        // The same failure every time would fill the log.
        Activity.Mute();
        while (true)
        {
            try
            {
                await Task.Delay(RetryEvery, ct).ConfigureAwait(false);
                var url = await getUrl(true, ct).ConfigureAwait(false);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(30));
                using var piece = new EndAtFirstWrite(limit);
                try
                {
                    var http = _httpFactory.CreateClient(MediaBrowser.Common.Net.NamedClient.Default);
                    await new HlsFeeder(http, _source, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, label).RunAsync(url, piece, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // A piece arrived, or it took too long.
                }

                if (piece.Written)
                {
                    return url;
                }
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                {
                    return null;
                }

                _logger.LogDebug(ex, _source.Name + " stream for {Channel}: still can't be played", label);
            }
        }
    }

    /// <summary>Runs one ffmpeg. Returns the seconds of media it sent, its exit code and any error lines.</summary>
    private async Task<(double Sent, int ExitCode, string Errors)> RunOnceAsync(
        string url, double offset, VideoPlan video, KeepAliveOutput output, string label, ActiveStream? active, LiveSubtitles live, ChannelOpening? opening,
        Func<LiveSubtitles, Func<double?>, ISubtitleFollower>? follower, CancellationToken ct)
    {
        output.NewSource();
        var psi = new ProcessStartInfo
        {
            FileName = _encoder.EncoderPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in BuildArguments(offset, video, live.Id))
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        active?.SetFfmpeg(proc);
        _logger.LogInformation(
            _source.Name + " stream started for {Channel} (ffmpeg pid {Pid}, offset {Offset:0.0}s)", label, proc.Id, offset);
        Activity.Add(ActivityKind.Stream, offset > 0
            ? FormattableString.Invariant($"ffmpeg restarted (pid {proc.Id}), carrying on from {offset:0.0}s")
            : $"Stream started (ffmpeg pid {proc.Id})", label);

        // Follow the service's playlist and feed the segments to ffmpeg. When the playlist ends or fails, ffmpeg's input
        // closes, it finishes and exits, and the caller starts over on a fresh session.
        using var feedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var http = _httpFactory.CreateClient(MediaBrowser.Common.Net.NamedClient.Default);
        var tracker = new TsPtsTracker();
        var firstSent = double.NaN;
        var feeder = new HlsFeeder(http, _source, _logger, label, CaptureDir(label));
        double? Added() => Volatile.Read(ref firstSent) is var sent && !double.IsNaN(sent) && feeder.FirstWritten is { } written ? sent - written : null;
        var subtitles = follower?.Invoke(live, Added) ?? new SubtitleFollower(http, _source, live, Added, label);
        feeder.Subtitles = subtitles;
        var follow = Task.Run(async () =>
        {
            try
            {
                await subtitles.RunAsync(feedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, _source.Name + " stream {Channel}: following the subtitles failed", label);
            }
        });
        var feed = Task.Run(async () =>
        {
            Stream stdin = active == null ? proc.StandardInput.BaseStream : new ScannedStream(proc.StandardInput.BaseStream, active.Scan);
            try
            {
                await feeder.RunAsync(url, stdin, feedCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // ffmpeg went away or the viewer stopped watching.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, _source.Name + " stream {Channel}: reading the playlist failed", label);
            }
            finally
            {
                try
                {
                    stdin.Close();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                }
            }
        });

        var errors = new System.Text.StringBuilder();
        var stderr = Task.Run(async () =>
        {
            var logged = 0;
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false)) != null)
            {
                if (line.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(line, "^[a-z_0-9]+="))
                {
                    // The service's joins produce a few expected warnings; log the first ones only so the log stays readable.
                    if (++logged <= 20)
                    {
                        _logger.LogWarning(_source.Name + " stream {Channel} ffmpeg: {Line}", label, _source.Sanitize(line));
                    }

                    lock (errors)
                    {
                        errors.AppendLine(line);
                        if (errors.Length > 4000)
                        {
                            errors.Remove(0, errors.Length - 2000);
                        }
                    }
                }
            }
        });

        // Watchdog: a live HLS reader can sit waiting for playlist updates that never come without exiting.
        // If ffmpeg sends nothing for a while, stop it so the caller starts a fresh one.
        var lastData = Environment.TickCount64;
        var gotData = false;
        var stalled = false;
        var waitingNotedAt = 0L;
        using var done = new CancellationTokenSource();
        var watchdog = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1000, done.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var limit = Volatile.Read(ref gotData) ? StallTimeout : StartTimeout;
                var now = Environment.TickCount64;
                var quietFor = now - Interlocked.Read(ref lastData);
                if (quietFor <= limit.TotalMilliseconds)
                {
                    waitingNotedAt = 0;
                    continue;
                }

                // ffmpeg has had no new input for as long as it has sent nothing: the plugin is waiting on the service, not
                // ffmpeg stuck. Give the service longer before starting over.
                // A feeder blocked writing to ffmpeg means ffmpeg stopped reading: that is ffmpeg stuck, not the service.
                var noInputFor = now - feeder.LastInput;
                var waitingOnSource = noInputFor >= quietFor - 2000
                    && !feeder.Stage.StartsWith("writing", StringComparison.Ordinal);
                if (waitingOnSource && noInputFor < SourceWaitTimeout.TotalMilliseconds)
                {
                    // Noted again every 15s, so a long wait never looks like silence in the log.
                    if (now - waitingNotedAt >= 15000)
                    {
                        waitingNotedAt = now;
                        _logger.LogInformation(
                            _source.Name + " stream for {Channel}: nothing new for ffmpeg for {Seconds}s, still waiting on " + _source.Name + " ({Stage})",
                            label, (int)(noInputFor / 1000), feeder.Stage);
                        Activity.Add(ActivityKind.Warning, $"Waiting on {_source.Name} ({noInputFor / 1000}s): {feeder.Stage}", label);
                    }

                    continue;
                }

                Volatile.Write(ref stalled, true);
                var why = waitingOnSource
                    ? $"no new data from {_source.Name} for {noInputFor / 1000}s while {feeder.Stage}"
                    : $"no data from ffmpeg for {quietFor / 1000}s (plugin last fed it {noInputFor / 1000}s ago, now {feeder.Stage})";
                _logger.LogWarning(_source.Name + " stream for {Channel}: {Why}; restarting it", label, why);
                Activity.Add(ActivityKind.Warning, $"Watchdog: {why}; restarting it", label);
                try
                {
                    proc.Kill(true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, _source.Name + " stream for {Channel}: could not stop ffmpeg", label);
                }

                return;
            }
        });

        void Took(ReadOnlySpan<byte> data)
        {
            Interlocked.Exchange(ref lastData, Environment.TickCount64);
            Volatile.Write(ref gotData, true);
            tracker.Feed(data);
            Volatile.Write(ref firstSent, tracker.FirstSeconds ?? double.NaN);
            live.SetEdge(tracker.LastSeconds ?? 0);
        }

        try
        {
            var buffer = new byte[188 * 512];
            var stdout = proc.StandardOutput.BaseStream;
            int read;
            if (opening != null)
            {
                opening.Rate = () => video.Rate is { } set ? new StreamRate(set, true) : feeder.Rate;
                opening.Report ??= (message, channel) => Activity.Add(ActivityKind.Stream, message, channel);
                await opening.SendStartAsync(stdout, buffer, data => Took(data.Span), output.WriteAsync, ct).ConfigureAwait(false);
            }

            while ((read = await stdout.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                Took(buffer.AsSpan(0, read));
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The viewer stopped watching (Jellyfin closed the connection), or the watchdog stopped ffmpeg.
        }
        finally
        {
            done.Cancel();
            if (!proc.HasExited)
            {
                try
                {
                    proc.Kill(true);
                }
                catch (InvalidOperationException)
                {
                }
            }

            await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            active?.SetFfmpeg(null);
        }

        await feedCts.CancelAsync().ConfigureAwait(false);
        await feed.ConfigureAwait(false);
        await follow.ConfigureAwait(false);
        await watchdog.ConfigureAwait(false);
        await stderr.ConfigureAwait(false);
        string text;
        lock (errors)
        {
            text = ((Volatile.Read(ref stalled) ? Stalled + "\n" : string.Empty) + errors).Trim();
        }

        return (tracker.Duration, proc.ExitCode, text);
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Shared.Cpu;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>What a plugin tells <see cref="TooHeavyFilter"/>.</summary>
public sealed class TooHeavyOptions
{
    /// <summary>Part of the address of the plugin's tuner, such as /PlutoTV/playlist.m3u.</summary>
    public required string PlaylistPath { get; init; }

    /// <summary>Whether it is turned on; read for each request.</summary>
    public required Func<bool> Enabled { get; init; }

    /// <summary>The logo of the channel with this name in Jellyfin, for the message.</summary>
    public Func<IServiceProvider, string, byte[]?> Logo { get; init; } = (_, _) => null;

    /// <summary>Where to remember what was too much for the server, so a restart doesn't forget it.</summary>
    public Func<string?> Memory { get; init; } = () => null;

    /// <summary>Called with a message and the channel's name, for the plugin's own activity log.</summary>
    public Action<string, string>? Report { get; init; }
}

/// <summary>
/// Stops Jellyfin re-encoding one of the plugin's channels when the server can't do it in real time, and shows that viewer a
/// message instead.
/// </summary>
/// <remarks>
/// A 4K channel in a browser can take the whole CPU of a small server, which then does nothing else, and it still doesn't play.
/// <para>
/// The ffmpeg that does this is Jellyfin's own, one for each viewer, so the message can't go into the channel's stream: that is
/// shared with players that play it as it is, and with recordings. Instead this answers that one player's requests for its
/// playlist, with one that repeats the message's video. That was encoded once, so showing it costs nothing.
/// </para>
/// <para>
/// Jellyfin only answers the first request for the playlist when there are a few seconds of video, which a server that is too
/// slow takes long over. So usually the message is the first thing the player gets, and nothing is cut off.
/// </para>
/// </remarks>
public sealed partial class TooHeavyFilter : IAsyncActionFilter
{
    private const string SegmentFolder = "tooheavy-";

    /// <summary>Segments of the message in a playlist; the first ones are there at once.</summary>
    private const int InPlaylist = 6;

    /// <summary>How long a later re-encode, which isn't this plugin's, gets to go away before this one is stopped.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan Look = TimeSpan.FromSeconds(1);

    /// <summary>How long it is remembered that the server can't do a channel. Not for long: something else may have been busy too.</summary>
    private static readonly TimeSpan Remember = TimeSpan.FromHours(1);

    /// <summary>The same for pictures larger than 1080p, where there is little doubt.</summary>
    private static readonly TimeSpan RememberBig = TimeSpan.FromDays(7);

    private static readonly TimeSpan ForgetPlayback = TimeSpan.FromDays(1);

    /// <summary>How long after a player's last request its re-encodes are still stopped.</summary>
    private static readonly TimeSpan Guard = TimeSpan.FromMinutes(1);

    private readonly TooHeavyOptions _options;

    /// <summary>By playback (each has an id of its own).</summary>
    private readonly ConcurrentDictionary<string, Playback> _playbacks = new(StringComparer.Ordinal);

    /// <summary>What was too much for the server, and until when that is remembered.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _tooHeavy = new(StringComparer.Ordinal);

    private readonly object _memoryLock = new();
    private bool _memoryRead;

    /// <summary>Initializes a new instance of the <see cref="TooHeavyFilter"/> class.</summary>
    /// <param name="options">The plugin's.</param>
    public TooHeavyFilter(TooHeavyOptions options) => _options = options;

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        context.ActionDescriptor.RouteValues.TryGetValue("action", out var action);
        if (action == "GetHlsVideoSegmentLegacy" && Segment(context) is { } segment)
        {
            context.Result = segment;
            return;
        }

        if (action != "GetLiveHlsStream" || Begin(context) is not { } playback)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var services = context.HttpContext.RequestServices;
        var ct = context.HttpContext.RequestAborted;

        // One request at a time. A player that gives up waiting asks again, and Jellyfin would keep that request in a queue
        // behind the first: when the first one's ffmpeg is stopped, the next would start another.
        var turn = playback.Turn.WaitAsync(ct);
        if (!playback.Stopped)
        {
            await Task.WhenAny(turn, playback.WhenStopped).ConfigureAwait(false);
        }

        if (playback.Stopped)
        {
            _ = turn.ContinueWith(_ => playback.Turn.Release(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            if (await MessageAsync(playback, services, ct).ConfigureAwait(false) is { } message)
            {
                context.Result = message;
                return;
            }

            // Not even the message could be made. Better an error than the re-encode again.
            context.Result = new StatusCodeResult(503);
            return;
        }

        await turn.ConfigureAwait(false);
        try
        {
            var done = await next().ConfigureAwait(false);
            if (playback.Stopped)
            {
                // Stopping its ffmpeg makes Jellyfin's own answer an error, or a playlist whose files are gone.
                if (await MessageAsync(playback, services, ct).ConfigureAwait(false) is { } instead)
                {
                    done.Exception = null;
                    done.Result = instead;
                }
            }
            else if (done.Result is ContentResult { Content: { } playlist })
            {
                playback.Next = NextSegment(playlist);
            }
        }
        finally
        {
            playback.Turn.Release();
        }
    }

    /// <summary>The number of the segment after a playlist's last.</summary>
    internal static long NextSegment(string playlist)
    {
        var start = FirstNumber().Match(playlist);
        return (start.Success ? long.Parse(start.Groups[1].Value, CultureInfo.InvariantCulture) : 0)
            + playlist.Split('\n').Count(l => l.StartsWith("#EXTINF", StringComparison.Ordinal));
    }

    /// <summary>The live playlist that repeats the message.</summary>
    /// <param name="first">The number of its first segment.</param>
    /// <param name="shown">How long it has been shown.</param>
    /// <param name="address">The address of the message's video.</param>
    internal static string Playlist(long first, TimeSpan shown, string address)
    {
        // The video starts at the same time stamp each time, so every segment is a break.
        var made = InPlaylist + Math.Max(0, (long)(shown.TotalSeconds / UnavailableMessage.Length));
        var gone = made - InPlaylist;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:{UnavailableMessage.Length}\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA-SEQUENCE:{first + gone}\n#EXT-X-DISCONTINUITY-SEQUENCE:{gone}\n");
        for (var i = 0; i < InPlaylist; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"#EXT-X-DISCONTINUITY\n#EXTINF:{UnavailableMessage.Length}.000000,\n{address}\n");
        }

        return text.ToString();
    }

    /// <summary>The playback a request for a playlist belongs to, watched from its first request on; null when it isn't ours.</summary>
    private Playback? Begin(ActionExecutingContext context)
    {
        var services = context.HttpContext.RequestServices;
        var args = context.ActionArguments;
        if (!args.TryGetValue("playSessionId", out var p) || p is not string id || id.Length == 0
            || !args.TryGetValue("liveStreamId", out var l) || l is not string liveStreamId || liveStreamId.Length == 0)
        {
            return null;
        }

        if (_playbacks.TryGetValue(id, out var known))
        {
            known.Seen = DateTime.UtcNow;
            return known;
        }

#pragma warning disable CA1031 // Whatever goes wrong here, playback must carry on the way Jellyfin does it by itself.
        try
        {
            var stream = services.GetRequiredService<IMediaSourceManager>().GetLiveStreamInfo(liveStreamId);
            if (!_options.Enabled() || !Ours(services, stream?.TunerHostId))
            {
                return null;
            }

            foreach (var old in _playbacks.Where(x => DateTime.UtcNow - x.Value.Seen > ForgetPlayback && !x.Value.Watched).Select(x => x.Key).ToList())
            {
                _playbacks.TryRemove(old, out _);
            }

            var channel = args.TryGetValue("itemId", out var i) && i is Guid item
                ? services.GetRequiredService<ILibraryManager>().GetItemById(item)?.Name
                : null;
            var playback = new Playback(id, args.TryGetValue("deviceId", out var d) ? d as string ?? string.Empty : string.Empty, channel ?? string.Empty, Key(services, args, stream?.MediaSource, out var big), big);
            if (!_playbacks.TryAdd(id, playback))
            {
                return _playbacks[id];
            }

            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger<TooHeavyFilter>();
            ReadMemory(logger);
            if (_tooHeavy.TryGetValue(playback.Key, out var until) && DateTime.UtcNow < until)
            {
                playback.Stop();
                Say(logger, playback, "Still too much for this server to re-encode; showing a message straight away");
                return playback;
            }

            var transcodes = services.GetRequiredService<ITranscodeManager>();
            playback.Watched = true;
            var logs = services.GetRequiredService<IApplicationPaths>().LogDirectoryPath;
            var begun = DateTime.UtcNow.AddSeconds(-2);
            var sessions = services.GetRequiredService<ISessionManager>();
            _ = Task.Run(() => WatchAsync(playback, transcodes, sessions, logs, begun, logger));
            return playback;
        }
        catch (Exception ex)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger<TooHeavyFilter>().LogWarning(ex, "Could not check how heavy a live stream is; leaving it to Jellyfin");
            return null;
        }
#pragma warning restore CA1031
    }

    /// <summary>Follows a playback's ffmpeg until it ends or proves too much for the server.</summary>
    private async Task WatchAsync(Playback playback, ITranscodeManager transcodes, ISessionManager sessions, string logs, DateTime begun, ILogger logger)
    {
        try
        {
            var waited = Stopwatch.StartNew();
            TranscodingJob? job;
            while ((job = transcodes.GetTranscodingJob(playback.Id))?.Process == null)
            {
                if (waited.Elapsed > TimeSpan.FromMinutes(1))
                {
                    return;
                }

                await Task.Delay(200).ConfigureAwait(false);
            }

            var process = job.Process;
            var codec = VideoEncoder().Match(process.StartInfo.Arguments);
            if (!codec.Success || codec.Groups[1].Value == "copy")
            {
                return;
            }

            playback.Encoding = Stopwatch.GetTimestamp();
            var check = new RealTimeCheck(playback.Big);
            var clock = Stopwatch.StartNew();
            double time = 0;
            var used = TimeSpan.Zero;
            (long Busy, long Total)? machine = null;
            FfmpegLog? log = null;
            double? waiting = null;
            while (!job.HasExited && !playback.Stopped)
            {
                process.Refresh();
                var (now, nowUsed, nowMachine) = (clock.Elapsed.TotalSeconds, process.TotalProcessorTime, CpuUse.Machine());
                var own = now > time ? (nowUsed - used).TotalSeconds / (now - time) / Environment.ProcessorCount : 0;
                double? all = machine is { } m0 && nowMachine is { } m1 && m1.Total > m0.Total ? (double)(m1.Busy - m0.Busy) / (m1.Total - m0.Total) : null;
                (time, used, machine) = (now, nowUsed, nowMachine);
                log ??= FfmpegLog.Find(logs, job.Path, begun);
                if (log == null)
                {
                    // Without knowing how far it is, it is left alone.
                    await Task.Delay(Look).ConfigureAwait(false);
                    continue;
                }

                var position = log.Position();
                if (check.TooSlow(now, position, own, all))
                {
                    // With more than one going, the last to start is the one that was too many. That says nothing about its channel.
                    var going = _playbacks.Values.Where(x => x is { Encoding: not null, Stopped: false }).OrderBy(x => x.Encoding).ToList();
                    var last = going.Count == 0 ? playback : going[^1];

                    // The other plugins each stop their own, and a film's goes on. Either way this one may be fine without it.
                    var (others, later) = OtherReencodes(process, going.Count);
                    if (later && last == playback && now - (waiting ??= now) < Patience.TotalSeconds)
                    {
                        check = new RealTimeCheck(playback.Big);
                        await Task.Delay(Look).ConfigureAwait(false);
                        continue;
                    }

                    if (going.Count <= 1 && !others)
                    {
                        _tooHeavy[playback.Key] = DateTime.UtcNow + (playback.Big ? RememberBig : Remember);
                        WriteMemory(logger);
                    }

                    await StopAsync(last, transcodes, sessions, logger, going.Count, check.Speed, now).ConfigureAwait(false);
                    check = new RealTimeCheck(playback.Big);
                    continue;
                }

                await Task.Delay(Look).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Nothing waits for this, and the stream plays on without it.
        catch (Exception ex)
        {
            // Mostly: it ended while we looked.
            logger.LogDebug(ex, "Stopped following the re-encode of {Channel}", playback.Channel);
        }
#pragma warning restore CA1031
        finally
        {
            playback.Encoding = null;
            playback.Watched = false;
        }
    }

    /// <summary>Whether Jellyfin runs re-encodes besides this plugin's, and whether one of them started after this one.</summary>
    private static (bool Any, bool Later) OtherReencodes(Process own, int ours)
    {
        var (count, later) = (0, false);
        foreach (var p in Process.GetProcessesByName("ffmpeg"))
        {
            using (p)
            {
                try
                {
                    if (VideoEncoder().Match(CpuUse.CommandLine(p.Id)) is { Success: true } m && m.Groups[1].Value != "copy")
                    {
                        count++;
                        later |= p.Id != own.Id && p.StartTime > own.StartTime;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // It ended while we looked.
                }
            }
        }

        return (count > ours, later);
    }

    private async Task StopAsync(Playback playback, ITranscodeManager transcodes, ISessionManager sessions, ILogger logger, int going, double speed, double after)
    {
        playback.Stop();
        Say(logger, playback, string.Create(
            CultureInfo.InvariantCulture,
            $"This server can't re-encode the video in real time ({speed:0.0}x after {after:0}s{(going > 1 ? $", with {going} streams being re-encoded" : string.Empty)}); stopped it and showing a message"));
        await EndAsync(playback, transcodes, sessions).ConfigureAwait(false);

        // Whatever asks for it, this playback gets no other re-encode.
        _ = Task.Run(async () =>
        {
            try
            {
                while (DateTime.UtcNow - playback.Seen < Guard)
                {
                    await Task.Delay(Look).ConfigureAwait(false);
                    if (await EndAsync(playback, transcodes, sessions).ConfigureAwait(false))
                    {
                        logger.LogInformation("{Channel}: stopped another re-encode for the same player", playback.Channel);
                    }
                }
            }
#pragma warning disable CA1031 // Nothing waits for this.
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Stopped guarding {Channel}", playback.Channel);
            }
#pragma warning restore CA1031
        });
    }

    /// <summary>Ends a playback's ffmpeg. Returns whether there was one.</summary>
    private static async Task<bool> EndAsync(Playback playback, ITranscodeManager transcodes, ISessionManager sessions)
    {
        if (transcodes.GetTranscodingJob(playback.Id) is not { } job)
        {
            return false;
        }

        try
        {
            // Jellyfin asks ffmpeg to finish first, which takes one that is this far behind seconds of full CPU.
            job.Process?.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It hasn't started, or has ended.
        }

        await transcodes.KillTranscodingJobs(playback.Device, playback.Id, _ => true).ConfigureAwait(false);

        // Or Jellyfin's dashboard goes on showing the re-encode that was stopped.
        sessions.ClearTranscodingInfo(playback.Device);
        return true;
    }

    private void ReadMemory(ILogger logger)
    {
        lock (_memoryLock)
        {
            if (_memoryRead)
            {
                return;
            }

            _memoryRead = true;
            try
            {
                if (_options.Memory() is { } file && File.Exists(file))
                {
                    foreach (var (key, until) in JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(file)) ?? [])
                    {
                        _tooHeavy.TryAdd(key, until);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogDebug(ex, "Could not read what was too heavy to re-encode");
            }
        }
    }

    private void WriteMemory(ILogger logger)
    {
        lock (_memoryLock)
        {
            try
            {
                if (_options.Memory() is { } file)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, JsonSerializer.Serialize(_tooHeavy.Where(x => x.Value > DateTime.UtcNow).ToDictionary(x => x.Key, x => x.Value)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not save what was too heavy to re-encode");
            }
        }
    }

    private void Say(ILogger logger, Playback playback, string message)
    {
        logger.LogInformation("{Channel}: {Message}", playback.Channel, message);
        _options.Report?.Invoke(message, playback.Channel);
    }

    private async Task<IActionResult?> MessageAsync(Playback playback, IServiceProvider services, CancellationToken ct)
    {
        try
        {
            if (playback.Message == null)
            {
                byte[]? logo = null;
#pragma warning disable CA1031 // The message is what matters.
                try
                {
                    logo = _options.Logo(services, playback.Channel);
                }
                catch (Exception ex)
                {
                    services.GetRequiredService<ILoggerFactory>().CreateLogger<TooHeavyFilter>().LogDebug(ex, "No logo for the message of {Channel}", playback.Channel);
                }
#pragma warning restore CA1031

                var file = await UnavailableMessage.FileAsync(
                    services.GetRequiredService<IMediaEncoder>().EncoderPath,
                    UnavailableMessage.Folder(services.GetRequiredService<IApplicationPaths>().CachePath),
                    logo,
                    ct,
                    UnavailableMessage.TooHeavy).ConfigureAwait(false);

                // The address of Jellyfin's own segments, so it works wherever those do.
                playback.Message = $"hls/{SegmentFolder}{Path.GetFileNameWithoutExtension(file)}/0.ts";
                playback.Shown = Stopwatch.GetTimestamp();
            }

            return new ContentResult
            {
                Content = Playlist(playback.Next, Stopwatch.GetElapsedTime(playback.Shown), playback.Message),
                ContentType = "application/vnd.apple.mpegurl",
                StatusCode = 200
            };
        }
#pragma warning disable CA1031 // Then the player shows its own error.
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                services.GetRequiredService<ILoggerFactory>().CreateLogger<TooHeavyFilter>().LogWarning(ex, "Could not make the message for {Channel}", playback.Channel);
            }

            return null;
        }
#pragma warning restore CA1031
    }

    private static PhysicalFileResult? Segment(ActionExecutingContext context)
    {
        if (!context.ActionArguments.TryGetValue("playlistId", out var p) || p is not string id || !MessageName().IsMatch(id))
        {
            return null;
        }

        var file = Path.Join(
            UnavailableMessage.Folder(context.HttpContext.RequestServices.GetRequiredService<IApplicationPaths>().CachePath), id[SegmentFolder.Length..] + ".ts");
        return File.Exists(file) ? new PhysicalFileResult(Path.GetFullPath(file), "video/mp2t") : null;
    }

    /// <summary>
    /// What decides how heavy it is: the picture, what the player wants of it, and how Jellyfin is set to encode. Pictures larger
    /// than 1080p are all alike, so what is found for one channel goes for the others; smaller ones go by channel.
    /// </summary>
    private static string Key(IServiceProvider services, IDictionary<string, object?> args, MediaSourceInfo? source, out bool big)
    {
        var video = source?.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        big = video is { Width: > 1920 } or { Height: > 1088 };
        var key = new StringBuilder();
        key.Append(CultureInfo.InvariantCulture, $"{(big ? $"{video!.Codec} {video.Profile} {video.Level} {video.BitDepth} {video.VideoRange} {video.Width}x{video.Height} {video.RealFrameRate:0}" : args.TryGetValue("itemId", out var i) ? i : null)}|");
        foreach (var name in new[] { "videoCodec", "width", "height", "maxWidth", "maxHeight", "allowVideoStreamCopy" })
        {
            key.Append(CultureInfo.InvariantCulture, $"{(args.TryGetValue(name, out var v) ? v : null)}|");
        }

        // A player measures its connection each time, so only a clearly different bit rate is another choice.
        key.Append(args.TryGetValue("videoBitRate", out var b) && b is int rate and > 0 ? Math.Round(Math.Log2(rate)) : 0);
        key.Append('|').Append(JsonSerializer.Serialize(services.GetRequiredService<IConfigurationManager>().GetEncodingOptions()));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())), 0, 16);
    }

    private bool Ours(IServiceProvider services, string? tunerId) =>
        !string.IsNullOrEmpty(tunerId)
        && (((LiveTvOptions)services.GetRequiredService<IConfigurationManager>().GetConfiguration("livetv")).TunerHosts ?? []).Any(t =>
            string.Equals(t.Id, tunerId, StringComparison.OrdinalIgnoreCase)
            && (t.Url ?? string.Empty).Contains(_options.PlaylistPath, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"-codec:v:0 (\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex VideoEncoder();

    [GeneratedRegex(@"#EXT-X-MEDIA-SEQUENCE:(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex FirstNumber();

    [GeneratedRegex("^" + SegmentFolder + "[0-9a-f]{20}$", RegexOptions.CultureInvariant)]
    private static partial Regex MessageName();

    private sealed class Playback(string id, string device, string channel, string key, bool big)
    {
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id { get; } = id;

        public string Device { get; } = device;

        public string Channel { get; } = channel;

        public string Key { get; } = key;

        /// <summary>Its picture is larger than 1080p.</summary>
        public bool Big { get; } = big;

        /// <summary>Lets its requests in one at a time.</summary>
        public SemaphoreSlim Turn { get; } = new(1, 1);

        public Task WhenStopped => _stopped.Task;

        public DateTime Seen { get; set; } = DateTime.UtcNow;

        public bool Watched { get; set; }

        /// <summary>When its re-encode was first seen, or null while there is none.</summary>
        public long? Encoding { get; set; }

        /// <summary>The player gets the message from now on.</summary>
        public bool Stopped => _stopped.Task.IsCompleted;

        /// <summary>The number the message's first segment gets, after those the player has.</summary>
        public long Next { get; set; }

        public string? Message { get; set; }

        public long Shown { get; set; }

        public void Stop() => _stopped.TrySetResult();
    }
}

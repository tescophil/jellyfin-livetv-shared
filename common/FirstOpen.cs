// FirstOpen.cs - shared by tescophil's Live TV plugins (BBC, Pluto TV, Plex TV, Samsung TV).

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>
/// Makes the first time a channel is opened as fast as the times after it.
/// </summary>
/// <remarks>
/// Before it plays a Live TV channel, Jellyfin wants to know its codecs and picture size. It keeps what it finds in a file
/// for each channel (cache/mediainfo, for 30 days), but without that file it first waits three seconds, whatever the
/// stream, and then examines it. It looks for the file only once the plugin has sent the stream's first bytes. So when there
/// is none, those bytes are held back for a moment, examined with Jellyfin's own prober, and the file is written: the
/// same details from the same stream, without the wait. When anything goes wrong here Jellyfin does it all itself, as before.
/// <para>
/// Jellyfin keeps whatever it finds. If the stream was broken just then, that is a picture without a size, and the channel
/// doesn't start for 30 days, even when the stream is fine again. Such a file is removed; any other is never touched.
/// </para>
/// </remarks>
public sealed class FirstOpen
{
    /// <summary>Files Jellyfin may have written about the "channel unavailable" message instead of the channel itself.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> FromMessage = new(StringComparer.Ordinal);

    private readonly ILibraryManager _library;
    private readonly IMediaSourceManager _sources;
    private readonly IMediaEncoder _encoder;
    private readonly IConfigurationManager _config;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<FirstOpen> _logger;

    public FirstOpen(
        ILibraryManager library,
        IMediaSourceManager sources,
        IMediaEncoder encoder,
        IConfigurationManager config,
        IApplicationPaths paths,
        ILogger<FirstOpen> logger)
    {
        _library = library;
        _sources = sources;
        _encoder = encoder;
        _config = config;
        _paths = paths;
        _logger = logger;
    }

    /// <summary>How much of the stream is examined, the same as Jellyfin does.</summary>
    public static TimeSpan Sample { get; } = TimeSpan.FromSeconds(3);

    /// <summary>The longest the stream is held back. Jellyfin's own way takes longer than this.</summary>
    public static TimeSpan Limit { get; } = TimeSpan.FromSeconds(2.5);

    internal const int MostHeld = 16 * 1024 * 1024;

    /// <summary>Starts looking up whether Jellyfin has a channel's details, while the plugin opens the stream.</summary>
    /// <param name="playlistPath">Part of the address of the plugin's tuner, such as /PlutoTV/playlist.m3u.</param>
    /// <param name="addresses">The channel's stream address, as the playlist may have it.</param>
    /// <param name="label">The channel's name, for the log.</param>
    /// <returns>What to send the start of the stream with: see <see cref="ChannelOpening.SendStartAsync"/>.</returns>
    public ChannelOpening Begin(string playlistPath, IReadOnlyList<string> addresses, string label) =>
        new(this, Task.Run(() => FindMissingAsync(playlistPath, _ => addresses, label)), label, false);

    /// <summary>
    /// The same for a channel nobody is opening, so that its first time is fast as well. What is saved this way is given an
    /// age of up to two weeks: Jellyfin clears it out after 30 days, and this keeps that from happening to all in one night.
    /// </summary>
    /// <param name="playlistPath">Part of the address of the plugin's tuner, such as /PlutoTV/playlist.m3u.</param>
    /// <param name="address">The channel's stream address in the playlist, given the address Jellyfin has for this server.</param>
    /// <param name="label">The channel's name, for the log.</param>
    /// <returns>What to give to the plugin's stream.</returns>
    public ChannelOpening BeginAhead(string playlistPath, Func<string, string> address, string label) =>
        new(this, Task.Run(() => FindMissingAsync(playlistPath, tuner => [address(tuner[..tuner.IndexOf(playlistPath, StringComparison.OrdinalIgnoreCase)])], label)), label, true);

    /// <summary>The file Jellyfin will look for, or null when a good one is there already or it can't be worked out.</summary>
    private async Task<string?> FindMissingAsync(string playlistPath, Func<string, IReadOnlyList<string>> addresses, string label)
    {
        try
        {
            // An M3U channel's id is made from its tuner's address and its own.
            var options = (LiveTvOptions)_config.GetConfiguration("livetv");
            var ids = (options.TunerHosts ?? [])
                .Where(t => (t.Url ?? string.Empty).Contains(playlistPath, StringComparison.OrdinalIgnoreCase))
                .SelectMany(t => addresses(t.Url).Distinct(StringComparer.Ordinal).Select(a => "m3u_" + Md5(t.Url) + Md5(a)));
            foreach (var id in ids)
            {
                var found = _library.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.LiveTvChannel],
                    ExternalId = id,
                    DtoOptions = new DtoOptions(false) { EnableImages = false }
                });
                if (found.Count == 0)
                {
                    continue;
                }

                // Jellyfin names the file after the token it opens the stream with.
                var sources = await _sources.GetPlaybackMediaSources(found[0], null!, false, false, CancellationToken.None).ConfigureAwait(false);
                var token = sources.FirstOrDefault(s => !string.IsNullOrEmpty(s.OpenToken))?.OpenToken;
                if (token == null)
                {
                    break;
                }

                var file = Path.Join(_paths.CachePath, "mediainfo", Md5(token) + ".json");
                if (FromMessage.TryRemove(file, out _))
                {
                    File.Delete(file);
                }

                if (!File.Exists(file))
                {
                    return file;
                }

                if (!await LacksPictureSizeAsync(file).ConfigureAwait(false))
                {
                    return null;
                }

                _logger.LogInformation("Jellyfin's saved details of {Channel} have no picture size, so it can't start; examining it again", label);
                File.Delete(file);
                return file;
            }

            _logger.LogDebug("No Live TV channel found for {Channel}; Jellyfin examines the stream itself", label);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not look up the saved details of {Channel}; Jellyfin examines the stream itself", label);
        }

        return null;
    }

    /// <summary>Whether saved details have a picture whose size wasn't found. Without any picture it may be a radio station.</summary>
    private static async Task<bool> LacksPictureSizeAsync(string file)
    {
        try
        {
            await using var stream = File.OpenRead(file);
            var info = await JsonSerializer.DeserializeAsync<MediaInfo>(stream, JsonDefaults.Options).ConfigureAwait(false);
            return info?.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video) is { } video && video is not { Width: > 0, Height: > 0 };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static string Md5(string text) => text.GetMD5().ToString("N", CultureInfo.InvariantCulture);

    internal async Task SaveAsync(string file, ReadOnlyMemory<byte> start, string label, Action<string, string>? report, bool ahead, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var sample = file + "." + Guid.NewGuid().ToString("N") + ".ts";
        var made = Path.ChangeExtension(sample, ".tmp");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(sample, start, ct).ConfigureAwait(false);
            var info = await _encoder.GetMediaInfo(
                new MediaInfoRequest
                {
                    MediaSource = new MediaSourceInfo { Path = sample, Protocol = MediaProtocol.File, AnalyzeDurationMs = (int)Sample.TotalMilliseconds },
                    MediaType = DlnaProfileType.Video,
                    ExtractChapters = false
                },
                ct).ConfigureAwait(false);
            var video = info.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            if (video is not { Width: > 0, Height: > 0 } || string.IsNullOrEmpty(video.Codec)
                || info.MediaStreams!.All(s => s.Type != MediaStreamType.Audio))
            {
                _logger.LogInformation("The start of {Channel} doesn't show its picture and sound; Jellyfin examines the stream itself", label);
                return;
            }

            // What only a file has. Jellyfin finds none of it in a live stream, and then assumes a bit rate for the picture's size.
            info.Path = null;
            info.Size = null;
            info.RunTimeTicks = null;
            info.Bitrate = null;
            video.BitRate = null;
            await using (var stream = File.Create(made))
            {
                await JsonSerializer.SerializeAsync(stream, info, JsonDefaults.Options, ct).ConfigureAwait(false);
            }

            if (ahead)
            {
                File.SetLastWriteTimeUtc(made, DateTime.UtcNow.AddHours(-(Convert.ToInt32(Path.GetFileName(file)[..4], 16) % (14 * 24))));
            }

            File.Move(made, file, false);
            _logger.Log(
                ahead ? LogLevel.Debug : LogLevel.Information,
                "First time {Channel} is opened: saved its details for Jellyfin in {Seconds:0.0}s, which saves its three-second wait",
                label,
                clock.Elapsed.TotalSeconds);
            report?.Invoke(
                FormattableString.Invariant($"First time open: {video.Codec} {video.Width}x{video.Height} found in {clock.Elapsed.TotalSeconds:0.0}s, so Jellyfin skips its 3-second wait"),
                label);
        }
        finally
        {
            Remove(sample);
            Remove(made);
        }
    }

    /// <summary>From here on, what Jellyfin saves in this file is about the message, not the channel.</summary>
    internal static void MarkFromMessage(string file) => FromMessage[file] = true;

    /// <summary>Removes such a file. It stays marked, as Jellyfin may be about to write it.</summary>
    internal static void RemoveFromMessage(string file)
    {
        if (FromMessage.ContainsKey(file))
        {
            Remove(file);
        }
    }

    internal void NotSaved(string label, Exception ex) =>
        _logger.LogInformation("Could not save the details of {Channel} for Jellyfin ({Error}); it examines the stream itself", label, ex.Message);

    private static void Remove(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Jellyfin clears out its cache folder by itself.
        }
    }
}

/// <summary>One channel being opened.</summary>
public sealed class ChannelOpening
{
    private readonly FirstOpen _owner;
    private readonly Task<string?> _missing;
    private readonly string _label;
    private readonly bool _ahead;

    internal ChannelOpening(FirstOpen owner, Task<string?> missing, string label, bool ahead)
    {
        _owner = owner;
        _missing = missing;
        _label = label;
        _ahead = ahead;
    }

    /// <summary>Gets or sets what is called with a message and the channel's name, for the plugin's own activity log.</summary>
    public Action<string, string>? Report { get; set; }

    /// <summary>
    /// Sends the start of a stream. When Jellyfin doesn't know the channel yet, its first seconds are held back until they
    /// have been examined. They come all at once, so when no more follows for a moment, what there is has to do.
    /// </summary>
    /// <param name="source">What ffmpeg writes.</param>
    /// <param name="buffer">What to read with.</param>
    /// <param name="took">Told of everything read, as soon as it is.</param>
    /// <param name="send">Sends on what was read.</param>
    /// <param name="ct">Stops it when the viewer leaves.</param>
    /// <returns>A task that ends when the rest of the stream can be copied as usual.</returns>
    public async Task SendStartAsync(
        Stream source, byte[] buffer, Action<ReadOnlyMemory<byte>> took, Func<ReadOnlyMemory<byte>, CancellationToken, Task> send, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(took);
        ArgumentNullException.ThrowIfNull(send);
        var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
        if (read == 0)
        {
            return;
        }

        took(buffer.AsMemory(0, read));
        if (!await WantedAsync().ConfigureAwait(false))
        {
            await send(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            return;
        }

        var tracker = new TsPtsTracker();
        tracker.Feed(buffer.AsSpan(0, read));
        using var start = new MemoryStream();
        await start.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        Task<int>? next = null;
        while (tracker.Duration < FirstOpen.Sample.TotalSeconds && start.Length < FirstOpen.MostHeld)
        {
            next = source.ReadAsync(buffer, ct).AsTask();
            if (await Task.WhenAny(next, Task.Delay(500, ct)).ConfigureAwait(false) != next)
            {
                break;
            }

            read = await next.ConfigureAwait(false);
            next = null;
            if (read == 0)
            {
                break;
            }

            took(buffer.AsMemory(0, read));
            tracker.Feed(buffer.AsSpan(0, read));
            await start.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        var held = start.GetBuffer().AsMemory(0, (int)start.Length);
        await SaveAsync(held[..(held.Length - (held.Length % 188))], ct).ConfigureAwait(false);
        await send(held, ct).ConfigureAwait(false);

        // A read that was still waiting has the next piece.
        if (next != null && (read = await next.ConfigureAwait(false)) > 0)
        {
            took(buffer.AsMemory(0, read));
            await send(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tells that Jellyfin gets the "channel unavailable" message before anything of the channel itself. When it has no
    /// details of the channel yet it saves the message's, and keeps them for 30 days, so those have to go again.
    /// </summary>
    /// <returns>A task that ends when that is noted.</returns>
    internal async Task MessageFirstAsync()
    {
        if (await _missing.ConfigureAwait(false) is { } file)
        {
            FirstOpen.MarkFromMessage(file);
        }
    }

    /// <summary>Removes the details saved from the message, when the stream has ended.</summary>
    /// <returns>A task that ends when they are gone.</returns>
    internal async Task ForgetMessageAsync()
    {
        if (await _missing.ConfigureAwait(false) is { } file)
        {
            FirstOpen.RemoveFromMessage(file);
        }
    }

    /// <summary>Whether Jellyfin lacks the channel's details. Hardly ever waits: the stream takes longer to open.</summary>
    /// <returns>True when the start of the stream is wanted.</returns>
    internal async Task<bool> WantedAsync()
    {
        try
        {
            return await _missing.WaitAsync(TimeSpan.FromSeconds(_ahead ? 30 : 1)).ConfigureAwait(false) != null;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Saves the channel's details from the start of its stream. Never throws because of a problem with them.</summary>
    /// <param name="start">The start of the stream, in whole packets.</param>
    /// <param name="ct">Stops it when the viewer leaves.</param>
    /// <returns>A task that ends when the stream may go on.</returns>
    private async Task SaveAsync(ReadOnlyMemory<byte> start, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_ahead ? TimeSpan.FromSeconds(20) : FirstOpen.Limit);
        try
        {
            await _owner.SaveAsync((await _missing.ConfigureAwait(false))!, start, _label, Report, _ahead, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _owner.NotSaved(_label, ex);
        }
    }
}

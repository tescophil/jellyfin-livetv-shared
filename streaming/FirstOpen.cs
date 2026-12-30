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
/// same details from the same stream, without the wait. A file that is there is never touched, and when anything goes
/// wrong here Jellyfin does it all itself, as before.
/// </remarks>
public sealed class FirstOpen
{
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

    /// <summary>Starts looking up whether Jellyfin has a channel's details, while the plugin opens the stream.</summary>
    /// <param name="playlistPath">Part of the address of the plugin's tuner, such as /PlutoTV/playlist.m3u.</param>
    /// <param name="addresses">The channel's stream address, as the playlist may have it.</param>
    /// <param name="label">The channel's name, for the log.</param>
    /// <returns>What to give to <see cref="StreamRemuxer.CopyToAsync"/>.</returns>
    public Opening Begin(string playlistPath, IReadOnlyList<string> addresses, string label) =>
        new(this, Task.Run(() => FindMissingAsync(playlistPath, addresses, label)), label);

    /// <summary>The file Jellyfin will look for, or null when it is there already or can't be worked out.</summary>
    private async Task<string?> FindMissingAsync(string playlistPath, IReadOnlyList<string> addresses, string label)
    {
        try
        {
            // An M3U channel's id is made from its tuner's address and its own.
            var options = (LiveTvOptions)_config.GetConfiguration("livetv");
            var ids = (options.TunerHosts ?? [])
                .Where(t => (t.Url ?? string.Empty).Contains(playlistPath, StringComparison.OrdinalIgnoreCase))
                .SelectMany(t => addresses.Distinct(StringComparer.Ordinal).Select(a => "m3u_" + Md5(t.Url) + Md5(a)));
            foreach (var id in ids)
            {
                var channel = _library.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.LiveTvChannel],
                    ExternalId = id,
                    DtoOptions = new DtoOptions(false) { EnableImages = false }
                }).FirstOrDefault();
                if (channel == null)
                {
                    continue;
                }

                // Jellyfin names the file after the token it opens the stream with.
                var sources = await _sources.GetPlaybackMediaSources(channel, null!, false, false, CancellationToken.None).ConfigureAwait(false);
                var token = sources.FirstOrDefault(s => !string.IsNullOrEmpty(s.OpenToken))?.OpenToken;
                if (token == null)
                {
                    break;
                }

                var file = Path.Join(_paths.CachePath, "mediainfo", Md5(token) + ".json");
                return File.Exists(file) ? null : file;
            }

            _logger.LogDebug("No Live TV channel found for {Channel}; Jellyfin examines the stream itself", label);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not look up the saved details of {Channel}; Jellyfin examines the stream itself", label);
        }

        return null;
    }

    private static string Md5(string text) => text.GetMD5().ToString("N", CultureInfo.InvariantCulture);

    private async Task SaveAsync(string file, ReadOnlyMemory<byte> start, string label, CancellationToken ct)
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

            File.Move(made, file, false);
            _logger.LogInformation(
                "First time {Channel} is opened: saved its details for Jellyfin in {Seconds:0.0}s, which saves its three-second wait", label, clock.Elapsed.TotalSeconds);
            Activity.Add(
                ActivityKind.Stream,
                FormattableString.Invariant($"First time open: {video.Codec} {video.Width}x{video.Height} found in {clock.Elapsed.TotalSeconds:0.0}s, so Jellyfin skips its 3-second wait"),
                label);
        }
        finally
        {
            Remove(sample);
            Remove(made);
        }
    }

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

    /// <summary>One channel being opened.</summary>
    public sealed class Opening
    {
        private readonly FirstOpen _owner;
        private readonly Task<string?> _missing;
        private readonly string _label;

        internal Opening(FirstOpen owner, Task<string?> missing, string label)
        {
            _owner = owner;
            _missing = missing;
            _label = label;
        }

        /// <summary>Whether Jellyfin lacks the channel's details. Hardly ever waits: the stream takes longer to open.</summary>
        /// <returns>True when the start of the stream is wanted.</returns>
        public async Task<bool> WantedAsync()
        {
            try
            {
                return await _missing.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false) != null;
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
        public async Task SaveAsync(ReadOnlyMemory<byte> start, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            try
            {
                await _owner.SaveAsync((await _missing.ConfigureAwait(false))!, start, _label, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _owner._logger.LogInformation("Could not save the details of {Channel} for Jellyfin ({Error}); it examines the stream itself", _label, ex.Message);
            }
        }
    }
}

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>
/// Follows a channel's subtitles next to its picture and puts them on the clock of the stream the plugin sends.
/// <see cref="SubtitleFollower"/> does that for WebVTT in the HLS playlist; a service that sends them another way brings its own.
/// </summary>
public interface ISubtitleFollower
{
    /// <summary>Says which track of the HLS playlist to follow, if it has one.</summary>
    /// <param name="playlist">The track's playlist, or null when there is none.</param>
    /// <param name="language">Its language, if the service says.</param>
    void Follow(string? playlist, string? language = null);

    /// <summary>Notes a picture segment that was sent on.</summary>
    /// <param name="segment">The segment.</param>
    /// <param name="raw">Its first picture's timestamp as the service sent it (90 kHz).</param>
    /// <param name="output">The same picture's timestamp as the feeder wrote it.</param>
    void Sent(HlsFeeder.Segment segment, long raw, long output);

    /// <summary>Follows the subtitles until cancelled.</summary>
    /// <param name="ct">Stops it.</param>
    /// <returns>A task.</returns>
    Task RunAsync(CancellationToken ct);
}

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>
/// What the streaming engine has to know about the service it streams from. Each plugin registers one; everything else
/// in this folder is the same for all of them.
/// </summary>
public sealed class StreamSource
{
    /// <summary>The service's name in the logs, such as "Pluto".</summary>
    public required string Name { get; init; }

    /// <summary>The User-Agent sent with every request; read for each one, as it can be a setting.</summary>
    public required Func<string> UserAgent { get; init; }

    /// <summary>The folder in Jellyfin's cache for streams saved for troubleshooting.</summary>
    public required string CaptureFolder { get; init; }

    /// <summary>Removes tokens and other secrets from a message before it is logged or shown.</summary>
    public required Func<string, string> Sanitize { get; init; }

    /// <summary>The video mode set in the plugin's settings (see <see cref="VideoPlan"/>); read for each stream.</summary>
    public Func<string?> VideoMode { get; init; } = () => null;

    /// <summary>Whether streams are saved for troubleshooting; read for each stream.</summary>
    public Func<bool> CaptureStreams { get; init; } = () => false;

    /// <summary>Adds anything else the service wants on a request, such as a header for the channel's region.</summary>
    public Action<HttpRequestMessage>? PrepareRequest { get; init; }

    /// <summary>Told when the service refuses a playlist because there were too many requests (HTTP 429).</summary>
    public Action? TooManyRequests { get; init; }

    /// <summary>A GET request the way the service wants it.</summary>
    internal HttpRequestMessage Request(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        PrepareRequest?.Invoke(request);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent());
        return request;
    }
}

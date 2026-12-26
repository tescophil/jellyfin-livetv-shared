// OwnTuner.cs - shared by tescophil's Live TV plugins (BBC, Pluto TV, Plex TV).
//
// Tells the plugin's own Live TV channels from every other tuner's. Names can't: two services often have a channel of the
// same name. Jellyfin starts the id of an M3U channel with "m3u_" and the MD5 of its tuner's address, so the id can.

using System.Globalization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Model.LiveTv;

namespace Jellyfin.Plugin.Shared.Guide;

/// <summary>The plugin's own tuner in Jellyfin's Live TV settings.</summary>
public sealed class OwnTuner
{
    private readonly List<string> _prefixes;

    private OwnTuner(List<string> prefixes) => _prefixes = prefixes;

    /// <summary>Gets a value indicating whether Live TV has the plugin's tuner.</summary>
    public bool Exists => _prefixes.Count > 0;

    /// <summary>Finds the plugin's tuner in the Live TV settings.</summary>
    /// <param name="config">Jellyfin's configuration manager.</param>
    /// <param name="playlistPath">Part of the address of the plugin's tuner, such as /PlutoTV/playlist.m3u.</param>
    /// <returns>The tuner, also when it isn't there: it then has no channels.</returns>
    public static OwnTuner Find(IConfigurationManager config, string playlistPath)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrEmpty(playlistPath);
        var options = (LiveTvOptions)config.GetConfiguration("livetv");
        return new OwnTuner((options.TunerHosts ?? [])
            .Where(t => (t.Url ?? string.Empty).Contains(playlistPath, StringComparison.OrdinalIgnoreCase))
            .Select(t => "m3u_" + t.Url.GetMD5().ToString("N", CultureInfo.InvariantCulture))
            .ToList());
    }

    /// <summary>Whether a channel comes from this tuner.</summary>
    /// <param name="externalChannelId">The channel's ExternalId, or a recording timer's ExternalChannelId.</param>
    /// <returns><c>true</c> if it does.</returns>
    public bool Has(string? externalChannelId) =>
        !string.IsNullOrEmpty(externalChannelId)
        && _prefixes.Any(p => externalChannelId.StartsWith(p, StringComparison.OrdinalIgnoreCase));
}

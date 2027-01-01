using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>
/// How far one of Jellyfin's own ffmpegs is, from the log Jellyfin keeps of it. Jellyfin knows a transcode's position too, but
/// only for something with a length, so never for a live channel.
/// </summary>
internal sealed partial class FfmpegLog
{
    private const int Tail = 4096;

    private readonly string _file;

    private FfmpegLog(string file) => _file = file;

    /// <summary>Finds the log of the ffmpeg that writes a playlist; its command line is at the top.</summary>
    /// <param name="folder">Jellyfin's log folder.</param>
    /// <param name="playlist">The playlist ffmpeg writes, which has a name of its own.</param>
    /// <param name="since">When ffmpeg was started (UTC), or a little before.</param>
    /// <returns>The log, or null when it isn't there (yet).</returns>
    public static FfmpegLog? Find(string folder, string? playlist, DateTime since)
    {
        var name = Path.GetFileNameWithoutExtension(playlist);
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("FFmpeg.*.log").Where(f => f.LastWriteTimeUtc >= since).OrderByDescending(f => f.LastWriteTimeUtc))
        {
            try
            {
                using var reader = new StreamReader(Open(file.FullName));
                var top = new char[64 * 1024];
                if (new string(top, 0, reader.ReadBlock(top)).Contains(name, StringComparison.OrdinalIgnoreCase))
                {
                    return new FfmpegLog(file.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not ours to worry about: another ffmpeg's.
            }
        }

        return null;
    }

    /// <summary>The position in ffmpeg's last progress line, in seconds; null when nothing has come out yet.</summary>
    public double? Position()
    {
        using var file = Open(_file);
        file.Seek(-Math.Min(Tail, file.Length), SeekOrigin.End);
        var buffer = new byte[Tail];
        return Last(Encoding.UTF8.GetString(buffer, 0, file.ReadAtLeast(buffer, Tail, false)));
    }

    /// <summary>The last position in a piece of the log.</summary>
    internal static double? Last(string text) =>
        Progress().Matches(text) is { Count: > 0 } all && TimeSpan.TryParse(all[^1].Groups[1].Value, CultureInfo.InvariantCulture, out var time) ? time.TotalSeconds : null;

    private static FileStream Open(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    // With a space after it, so never one that is only half written.
    [GeneratedRegex(@"\btime=(-?[0-9:.]+|N/A)\s", RegexOptions.CultureInvariant)]
    private static partial Regex Progress();
}

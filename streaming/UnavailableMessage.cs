using System.Diagnostics;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.Shared.Streaming;

/// <summary>
/// The "Sorry, this channel is temporarily unavailable" picture, with the channel's logo above it, as a short video.
/// </summary>
/// <remarks>
/// When a channel's stream just ends, Jellyfin's web player shows a playback error, and after that it plays other channels
/// with sound but no picture until the player is closed. So a channel that can't be played shows this instead.
/// The video is made once for each logo and then repeated without encoding it again, which costs next to nothing.
/// The words are in a picture drawn ahead (tools/make_unavailable.py), as a server may have no fonts.
/// </remarks>
internal static class UnavailableMessage
{
    private const int Seconds = 4;

    private static readonly SemaphoreSlim Lock = new(1, 1);

    /// <summary>The words for a channel that can't be played now.</summary>
    public const string Unavailable = "Shared.unavailable.png";

    /// <summary>The words for a channel the server can't re-encode fast enough (see <see cref="TooHeavyFilter"/>).</summary>
    public const string TooHeavy = "Shared.tooheavy.png";

    /// <summary>The video's length in seconds.</summary>
    public const int Length = Seconds;

    /// <summary>The video's file, made when it isn't there yet.</summary>
    /// <param name="ffmpeg">Jellyfin's ffmpeg.</param>
    /// <param name="folder">Where to keep it.</param>
    /// <param name="logo">The channel's logo, or null for a message without one.</param>
    /// <param name="ct">Stops it.</param>
    /// <param name="picture">Which words: <see cref="Unavailable"/> or <see cref="TooHeavy"/>.</param>
    /// <returns>The file, an MPEG-TS stream.</returns>
    public static async Task<string> FileAsync(string ffmpeg, string folder, byte[]? logo, CancellationToken ct, string picture = Unavailable)
    {
        var words = await WordsAsync(picture, ct).ConfigureAwait(false);
        await Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (logo is { Length: > 0 })
            {
                try
                {
                    return await MakeAsync(ffmpeg, folder, words, logo, ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // A logo ffmpeg can't read: the message is what matters.
                }
            }

            return await MakeAsync(ffmpeg, folder, words, null, ct).ConfigureAwait(false);
        }
        finally
        {
            Lock.Release();
        }
    }

    /// <summary>Where the videos are kept: in Jellyfin's cache folder, which it clears of what is older than 30 days.</summary>
    public static string Folder(string? cachePath) => Path.Join(string.IsNullOrEmpty(cachePath) ? Path.GetTempPath() : cachePath, "livetv-unavailable");

    private static async Task<byte[]> WordsAsync(string picture, CancellationToken ct)
    {
        await using var resource = typeof(UnavailableMessage).Assembly.GetManifestResourceStream(picture)
            ?? throw new InvalidOperationException("The message's picture is missing from the plugin");
        using var copy = new MemoryStream();
        await resource.CopyToAsync(copy, ct).ConfigureAwait(false);
        return copy.ToArray();
    }

    private static async Task<string> MakeAsync(string ffmpeg, string folder, byte[] words, byte[]? logo, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var name = Convert.ToHexString(SHA256.HashData([.. SHA256.HashData(words), .. logo ?? []]), 0, 10).ToLowerInvariant();
        var file = Path.Join(folder, name + ".ts");
        if (File.Exists(file))
        {
            return file;
        }

        var work = Path.Join(folder, name + "." + Guid.NewGuid().ToString("N"));
        string wordsFile = work + ".png", logoFile = work + ".logo", made = work + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(wordsFile, words, ct).ConfigureAwait(false);
            List<string> args = ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-loop", "1", "-framerate", "30", "-i", wordsFile,
                "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo"];
            var layout = "[0:v]";
            if (logo != null)
            {
                await File.WriteAllBytesAsync(logoFile, logo, ct).ConfigureAwait(false);
                args.AddRange(["-i", logoFile]);
                layout = "[2:v]scale=640:360:force_original_aspect_ratio=decrease[logo];[0:v][logo]overlay=(W-w)/2:50+(360-h)/2,";
            }

            args.AddRange(["-filter_complex", layout + "format=yuv420p[v]", "-map", "[v]", "-map", "1:a",
                "-c:v", "libx264", "-preset", "veryfast", "-tune", "stillimage", "-profile:v", "high", "-level", "4.0", "-bf", "0", "-g", "30", "-sc_threshold", "0",
                "-c:a", "aac", "-b:a", "64k", "-t", Seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "-f", "mpegts", made]);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            using var proc = Process.Start(new ProcessStartInfo(ffmpeg, args) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
            string errors;
            try
            {
                errors = await proc.StandardError.ReadToEndAsync(limit.Token).ConfigureAwait(false);
                await proc.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                proc.Kill(true);
                await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("ffmpeg took too long to make the message");
            }

            if (proc.ExitCode != 0 || !File.Exists(made) || new FileInfo(made).Length == 0)
            {
                throw new InvalidOperationException("ffmpeg could not make the message: " + errors.Trim());
            }

            File.Move(made, file, true);
            return file;
        }
        finally
        {
            foreach (var temp in new[] { wordsFile, logoFile, made })
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Jellyfin clears out its cache folder by itself.
                }
            }
        }
    }
}

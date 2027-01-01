using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Shared.Streaming;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>What the viewer gets while a channel can't be played.</summary>
[Collection("ffmpeg")]
public sealed class UnavailableMessageTests : IDisposable
{
    private readonly TimeSpan _every = StreamRemuxer.RetryEvery;

    public void Dispose() => StreamRemuxer.RetryEvery = _every;

    /// <summary>Dead at first, by a missing playlist and by a session that can't be opened; then the channel comes back.</summary>
    [FfmpegFact]
    public async Task ADeadChannelShowsTheMessage_AndCarriesOnWhenItIsBack()
    {
        StreamRemuxer.RetryEvery = TimeSpan.FromSeconds(4);
        var piece = await StreamRemuxerTests.MakeAsync("640x360", 6, ["-f", "lavfi", "-i", "sine=440:r=48000", "-c:a", "aac", "-shortest"]);
        var alive = false;
        var web = new FakeWeb().On("http://tv/1.ts", piece).On("http://tv/a.m3u8", _ =>
            alive ? "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\n1.ts\n#EXT-X-ENDLIST\n" : HttpStatusCode.NotFound);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var output = new MemoryStream();
        var opened = 0;
        await Engine.Remuxer(FfmpegFactAttribute.Path!, web).Run(
            (_, _) =>
            {
                opened++;
                if (alive)
                {
                    stop.Cancel(); // asked for a new session after the channel has played
                }

                alive |= opened == 4; // the second try behind the message
                return opened == 2 ? throw new HttpRequestException("no session") : Task.FromResult("http://tv/a.m3u8");
            },
            output, null, null, stop.Token);

        Assert.Equal(5, opened);
        Assert.Equal(2, web.Asked("http://tv/1.ts")); // to see whether it is back, and to play it
        var file = Path.GetTempFileName();
        await File.WriteAllBytesAsync(file, output.ToArray());
        try
        {
            // Not a single broken picture or piece of sound, also where the message was cut off.
            using var decode = Process.Start(new ProcessStartInfo(FfmpegFactAttribute.Path!, ["-v", "error", "-i", file, "-f", "null", "-"]) { RedirectStandardError = true })!;
            Assert.Empty(await decode.StandardError.ReadToEndAsync());
        }
        finally
        {
            File.Delete(file);
        }

        var frames = Ts.Read(output.ToArray());
        foreach (var pid in new[] { Ts.Video, Ts.Audio })
        {
            var pts = frames.Where(f => f.Pid == pid).Select(f => f.Pts).ToList();
            // The message has no sound to hear, and it comes in pieces of a third of a second: the last one or two can be cut off.
            var most = pid == Ts.Video ? 55_000 : 110_000;
            Assert.All(Enumerable.Range(1, pts.Count - 1), i => Assert.InRange(pts[i] - pts[i - 1], 1, most));

            // About 8 seconds of message, at most 10 ahead of the clock, and then the 6 of the channel.
            Assert.InRange((pts[^1] - pts[0]) / (double)Ts.Second, 20, 31);
        }
    }

    /// <summary>With a logo of any shape, without one, and with one that can't be read.</summary>
    [FfmpegFact]
    public async Task TheMessageIsMadeOncePerLogo()
    {
        var folder = Directory.CreateTempSubdirectory("message").FullName;
        try
        {
            var logo = Path.Join(folder, "logo.png");
            using (var p = Process.Start(FfmpegFactAttribute.Path!, ["-v", "error", "-f", "lavfi", "-i", "testsrc=s=501x333", "-frames:v", "1", logo]))
            {
                await p.WaitForExitAsync();
            }

            var bytes = await File.ReadAllBytesAsync(logo);
            var with = await UnavailableMessage.FileAsync(FfmpegFactAttribute.Path!, folder, bytes, CancellationToken.None);
            var made = File.GetLastWriteTimeUtc(with);
            Assert.Equal(with, await UnavailableMessage.FileAsync(FfmpegFactAttribute.Path!, folder, bytes, CancellationToken.None));
            Assert.Equal(made, File.GetLastWriteTimeUtc(with));
            var without = await UnavailableMessage.FileAsync(FfmpegFactAttribute.Path!, folder, null, CancellationToken.None);
            Assert.NotEqual(with, without);
            Assert.Equal(without, await UnavailableMessage.FileAsync(FfmpegFactAttribute.Path!, folder, [1, 2, 3], CancellationToken.None));
            Assert.Equal(3, Directory.GetFiles(folder).Length); // the logo and two messages, nothing left over
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}

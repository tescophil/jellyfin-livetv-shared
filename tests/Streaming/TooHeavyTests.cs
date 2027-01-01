using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using Jellyfin.Plugin.Shared.Streaming;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>When a re-encode is too much for the server, and what the player gets then.</summary>
[Collection("ffmpeg")]
public sealed class TooHeavyTests
{
    /// <summary>Looks once a second. Returns the second it was found too slow in, or null.</summary>
    private static int? Run(int seconds, Func<int, double?> position, Func<int, double> own, Func<int, double?> machine)
    {
        var check = new RealTimeCheck();
        for (var t = 0; t <= seconds; t++)
        {
            if (check.TooSlow(t, position(t), own(t), machine(t)))
            {
                return t;
            }
        }

        return null;
    }

    [Theory]
    [InlineData(0.2, 9)]
    [InlineData(0.5, 11)]
    [InlineData(0.8, 20)]
    public void AReencodeThatCantKeepUp_IsFoundInSeconds(double speed, int within)
    {
        var found = Run(60, t => t < 3 ? null : (t - 3) * speed, _ => 0.86, _ => 0.99);
        Assert.InRange(found ?? 999, 4, within);
    }

    [Fact]
    public void AReencodeThatNeverSendsAnything_IsFound() =>
        Assert.InRange(Run(60, _ => null, _ => 0.9, _ => 1) ?? 999, 4, 10);

    [Fact]
    public void ABigPictureWithNothingOutYet_IsFoundSooner()
    {
        var check = new RealTimeCheck(true);
        Assert.Equal(4, Enumerable.Range(0, 20).First(t => check.TooSlow(t, null, 0.9, 1)));
    }

    [Fact]
    public void ABusyReencodeThatKeepsUp_IsLeftAlone() =>
        Assert.Null(Run(600, t => t < 3 ? null : t - 2, _ => 0.9, _ => 0.98));

    [Fact]
    public void AChannelThatPausesOrArrivesSlowly_IsNotTheServersFault()
    {
        // Nothing arrives for 20 seconds.
        Assert.Null(Run(120, t => t < 20 ? t : t < 40 ? 20 : t - 20, t => t is >= 20 and < 40 ? 0.01 : 0.5, t => t is >= 20 and < 40 ? 0.05 : 0.55));

        // At 0.8 times real time, all the time.
        Assert.Null(Run(120, t => t * 0.8, _ => 0.5, _ => 0.55));
    }

    [Fact]
    public void SomethingElseUsingTheCpu_IsNotTheReencode() =>
        Assert.Null(Run(120, t => t * 0.5, _ => 0.15, _ => 1));

    [Fact]
    public void AReencodeThatSometimesGetsLessOfTheCpu_IsStillFound() =>
        Assert.InRange(Run(60, t => t * 0.3, t => t % 3 == 0 ? 0.2 : 0.35, _ => 1) ?? 999, 4, 12);

    [Fact]
    public void WhereTheMachinesUseIsNotKnown_FfmpegsOwnCounts()
    {
        Assert.NotNull(Run(60, t => t * 0.3, _ => 0.95, _ => null));
        Assert.Null(Run(60, t => t * 0.3, _ => 0.3, _ => null));
    }

    [Fact]
    public void TheMessagesPlaylist_CarriesOnAfterThePlayersLastSegment()
    {
        var next = TooHeavyFilter.NextSegment("#EXTM3U\n#EXT-X-TARGETDURATION:3\n#EXT-X-MEDIA-SEQUENCE:7\n#EXTINF:3,\na7.ts\n#EXTINF:3,\na8.ts\n");
        Assert.Equal(9, next);

        static long Number(string list, string tag) => long.Parse(list.Split('\n').First(l => l.StartsWith(tag, StringComparison.Ordinal)).Split(':')[1]);
        var early = TooHeavyFilter.Playlist(next, TimeSpan.Zero, "x.ts");
        var later = TooHeavyFilter.Playlist(next, TimeSpan.FromSeconds(41), "x.ts");
        Assert.Equal(9, Number(early, "#EXT-X-MEDIA-SEQUENCE"));
        Assert.Equal(19, Number(later, "#EXT-X-MEDIA-SEQUENCE"));
        Assert.Equal(10, Number(later, "#EXT-X-DISCONTINUITY-SEQUENCE"));
        Assert.DoesNotContain("ENDLIST", later, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("frame=    0 fps=0.0 q=0.0 size=N/A time=N/A bitrate=N/A speed=N/A    \n", null)]
    [InlineData("time=00:00:01.00 x\nframe=  256 fps=249 q=28.0 size=N/A time=00:01:06.32 bitrate=N/A dup=6 drop=0 speed=6.16x    \n", 66.32)]
    [InlineData("frame= 2 time=00:00:05.00 bitrate=N/A\nframe= 3 time=00:00:0", 5.0)]
    [InlineData("no progress yet", null)]
    public void ThePositionComesFromFfmpegsLastProgressLine(string text, double? seconds) => Assert.Equal(seconds, FfmpegLog.Last(text));

    [Fact]
    public void TheLogIsFoundByThePlaylistItWrites()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Join(folder, "FFmpeg.Transcode-1.log"), "ffmpeg -i x -y \"/cache/aaa.m3u8\"\ntime=00:00:01.00 \n");
            File.WriteAllText(Path.Join(folder, "FFmpeg.Transcode-2.log"), "ffmpeg -i x -y \"/cache/bbb.m3u8\"\ntime=00:00:02.00 \n");
            var since = DateTime.UtcNow.AddMinutes(-1);
            Assert.Equal(1, FfmpegLog.Find(folder, "/cache/aaa.m3u8", since)?.Position());
            Assert.Null(FfmpegLog.Find(folder, "/cache/ccc.m3u8", since));
            Assert.Null(FfmpegLog.Find(folder, null, since));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [FfmpegFact]
    public async Task EachMessageHasItsOwnVideo()
    {
        var folder = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var down = await UnavailableMessage.FileAsync(FfmpegFactAttribute.Path!, folder, null, CancellationToken.None);
            var heavy = await UnavailableMessage.FileAsync(FfmpegFactAttribute.Path!, folder, null, CancellationToken.None, UnavailableMessage.TooHeavy);
            Assert.NotEqual(down, heavy);
            Assert.True(new FileInfo(heavy).Length > 10_000);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}

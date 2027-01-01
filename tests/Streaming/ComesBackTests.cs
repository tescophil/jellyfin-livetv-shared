using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Shared.Streaming;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>A live channel, whose playlist never ends, that was down for a while.</summary>
[Collection("ffmpeg")]
public sealed class ComesBackTests : IDisposable
{
    private readonly TimeSpan _every = StreamRemuxer.RetryEvery;

    public void Dispose() => StreamRemuxer.RetryEvery = _every;

    [FfmpegFact]
    public async Task ALiveChannelIsPlayedAgain_AsSoonAsAPieceOfItArrives()
    {
        StreamRemuxer.RetryEvery = TimeSpan.FromSeconds(2);
        var piece = await StreamRemuxerTests.MakeAsync("640x360", 4, ["-f", "lavfi", "-i", "sine=440:r=48000", "-c:a", "aac", "-shortest"]);
        var started = DateTime.UtcNow;
        DateTime? back = null;
        var web = new FakeWeb().On("http://tv/1.ts", piece).On("http://tv/a.m3u8", _ =>
        {
            if (DateTime.UtcNow - started < TimeSpan.FromSeconds(8))
            {
                return HttpStatusCode.NotFound;
            }

            back ??= DateTime.UtcNow;
            return "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:1\n#EXTINF:4,\n1.ts\n";
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var output = new MemoryStream();
        var opened = 0;
        TimeSpan? took = null;
        var last = Activity.Since(0).LastOrDefault()?.Id ?? 0;
        var run = Engine.Remuxer(FfmpegFactAttribute.Path!, web).Run((_, _) => { opened++; return Task.FromResult("http://tv/a.m3u8"); }, output, stop.Token);
        while (!run.IsCompleted && took == null)
        {
            await Task.Delay(200, CancellationToken.None);
            if (Activity.Since(last).Any(e => e.Message.StartsWith("Channel is back", StringComparison.Ordinal)))
            {
                took = DateTime.UtcNow - back;
            }
        }

        await stop.CancelAsync();
        await run;
        Assert.InRange(took ?? TimeSpan.MaxValue, TimeSpan.Zero, TimeSpan.FromSeconds(6));
    }
}

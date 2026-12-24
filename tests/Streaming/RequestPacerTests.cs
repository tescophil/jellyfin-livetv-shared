using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>Bulk requests giving way to someone watching, and to a service that says there were too many.</summary>
public class RequestPacerTests
{
    // 6000 a minute is one every 10 ms; 600 is one every 100 ms.
    private static async Task<double> TimeAsync(RequestPacer pacer, int turns, int requests, bool check)
    {
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < turns; i++)
        {
            await pacer.WaitAsync(requests, check, CancellationToken.None);
        }

        return watch.Elapsed.TotalMilliseconds;
    }

    [Fact]
    public async Task ACheckWaitsForAsManyRequestsAsTheOneBeforeItMakes()
    {
        var pacer = new RequestPacer(() => 600, () => false, 60);
        Assert.InRange(await TimeAsync(pacer, 3, 2, true), 380, 900);
    }

    [Fact]
    public async Task OnlyChecksSlowDownWhileSomeoneWatches()
    {
        var watching = true;
        RequestPacer New() => new(() => 6000, () => watching, 600);
        Assert.InRange(await TimeAsync(New(), 4, 1, true), 280, 900);
        Assert.InRange(await TimeAsync(New(), 4, 1, false), 0, 200);
        watching = false;
        Assert.InRange(await TimeAsync(New(), 4, 1, true), 0, 200);
    }

    [Fact]
    public async Task WatchingNeverMakesChecksFasterThanTheSetting()
    {
        Assert.InRange(await TimeAsync(new RequestPacer(() => 600, () => true, 6000), 4, 1, true), 280, 900);
    }

    [Fact]
    public async Task EverythingStopsAfterTooManyRequestsAndThenCarriesOn()
    {
        var pacer = new RequestPacer(() => 6000, () => false, 60) { Pause = TimeSpan.FromMilliseconds(400) };
        Assert.False(pacer.Paused);
        Assert.True(pacer.TooMany());
        Assert.True(pacer.Paused);
        Assert.False(pacer.TooMany()); // the same pause: one line in the log is enough
        Assert.InRange(await TimeAsync(pacer, 1, 1, false), 350, 900);
        Assert.False(pacer.Paused);
        Assert.InRange(await TimeAsync(pacer, 3, 1, true), 0, 200);
    }

    [Fact]
    public async Task APauseAlsoHoldsBackThoseAlreadyWaiting()
    {
        var pacer = new RequestPacer(() => 600, () => false, 60) { Pause = TimeSpan.FromMilliseconds(600) };
        await pacer.WaitAsync(1, true, CancellationToken.None);
        var watch = Stopwatch.StartNew();
        var waiting = pacer.WaitAsync(1, true, CancellationToken.None); // due in 100 ms
        pacer.TooMany();
        await waiting;
        Assert.InRange(watch.ElapsedMilliseconds, 550, 1300);
    }

    [Fact]
    public async Task StoppingARefreshEndsThePause()
    {
        var pacer = new RequestPacer(() => 600, () => false, 60);
        pacer.TooMany();
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pacer.WaitAsync(1, true, cts.Token));
    }

    [Fact]
    public async Task ChecksAndStreamsBothReportTooManyRequests()
    {
        var told = 0;
        var source = new StreamSource { Name = "S", UserAgent = () => "u", CaptureFolder = "c", Sanitize = m => m, TooManyRequests = () => told++ };
        var web = new FakeWeb().On("http://tv/m.m3u8", HttpStatusCode.TooManyRequests).On("http://tv/gone.m3u8", HttpStatusCode.NotFound);
        var checker = new HealthChecker(web, null!, source, NullLogger<HealthChecker>.Instance);
        Assert.Equal((false, "HTTP 429 fetching master playlist"), await checker.CheckAsync("http://tv/m.m3u8", true, false, CancellationToken.None));
        Assert.Equal(1, told);
        await checker.CheckAsync("http://tv/gone.m3u8", true, false, CancellationToken.None);
        await new HlsFeeder(web.Client(), source, NullLogger.Instance, "Gone").RunAsync("http://tv/gone.m3u8", Stream.Null, CancellationToken.None);
        Assert.Equal(1, told);
        await new HlsFeeder(web.Client(), source, NullLogger.Instance, "TooMany").RunAsync("http://tv/m.m3u8", Stream.Null, CancellationToken.None);
        Assert.Equal(web.Asked("http://tv/m.m3u8"), told); // each refusal, the check's one included
    }

    [FfmpegFact]
    public async Task TheDecodeCheckOpensOneQualityLevelOnly()
    {
        using var server = new HttpListener();
        var address = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}/";
        server.Prefixes.Add(address);
        server.Start();
        var master = "#EXTM3U\n" + string.Concat(Enumerable.Range(1, 6).Select(i => $"#EXT-X-STREAM-INF:BANDWIDTH={i}000\n{i}.m3u8\n"));
        const string Level = "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\n1.ts\n#EXT-X-ENDLIST\n";
        var asked = new List<string>();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                var context = await server.GetContextAsync();
                var path = context.Request.Url!.AbsolutePath;
                lock (asked)
                {
                    asked.Add(path);
                }

                var body = path == "/m.m3u8" ? System.Text.Encoding.UTF8.GetBytes(master)
                    : path.EndsWith(".m3u8", StringComparison.Ordinal) ? System.Text.Encoding.UTF8.GetBytes(Level) : Ts.Segment(1, 0);
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        });
        var web = new FakeWeb().On(address + "m.m3u8", master).On(address + "1.m3u8", Level).On(address + "1.ts", Ts.Segment(1, 0));
        await Engine.CheckAsync(web, address + "m.m3u8", false, true, null);
        lock (asked)
        {
            Assert.Equal(["/1.m3u8"], asked.Where(a => a.EndsWith(".m3u8", StringComparison.Ordinal)));
        }
    }
}

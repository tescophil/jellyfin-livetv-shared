using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>What each plugin tells the engine about its service.</summary>
public class StreamSourceTests
{
    [Fact]
    public async Task EveryKindOfRequestGetsTheServicesHeaders()
    {
        var web = new FakeWeb()
            .On("http://tv/m.m3u8", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nv.m3u8\n")
            .On("http://tv/v.m3u8", "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:2,\n1.ts\n#EXT-X-ENDLIST\n")
            .On("http://tv/1.ts", new byte[32]).On("http://tv/key", new byte[16]);
        await Engine.Feeder(web.Client(), "Headers").RunAsync("http://tv/m.m3u8", Stream.Null, CancellationToken.None);
        Assert.Equal(["http://tv/m.m3u8", "http://tv/v.m3u8", "http://tv/1.ts", "http://tv/key"], web.Requests.Select(r => r.Url).Distinct());
        Assert.All(web.Requests, r => Assert.Equal((Engine.UserAgent, "yes"), (r.Agent, r.Extra)));
    }

    [Fact]
    public async Task ANewUserAgentIsUsedStraightAway()
    {
        var agent = "old";
        var source = new StreamSource { Name = "S", UserAgent = () => agent, CaptureFolder = "c", Sanitize = m => m };
        var web = new FakeWeb().On("http://tv/m.m3u8", n =>
        {
            agent = "new";
            return n == 0 ? HttpStatusCode.BadGateway : "#EXTM3U\n#EXTINF:2,\n1.ts\n#EXT-X-ENDLIST\n";
        }).On("http://tv/1.ts", new byte[188]);
        await new HlsFeeder(web.Client(), source, NullLogger.Instance, "Agent").RunAsync("http://tv/m.m3u8", Stream.Null, CancellationToken.None);
        Assert.Equal(["old", "new", "new"], web.Requests.Select(r => r.Agent));
    }

    [Fact]
    public async Task SecretsAreKeptOutOfTheActivityLog()
    {
        var source = new StreamSource { Name = "S", UserAgent = () => "u", CaptureFolder = "c", Sanitize = _ => "(hidden)" };
        var web = new FakeWeb().On("http://tv/m.m3u8", HttpStatusCode.Forbidden);
        await new HlsFeeder(web.Client(), source, NullLogger.Instance, "Secrets").RunAsync("http://tv/m.m3u8", Stream.Null, CancellationToken.None);
        var log = Activity.Since(0).Where(a => a.Channel == "Secrets").Select(a => a.Message).ToList();
        Assert.Contains("Playlist unreadable: (hidden)", log);
        Assert.DoesNotContain(log, m => m.Contains("403", StringComparison.Ordinal));
    }

    [Fact]
    public void StreamCountsAreKeptInTheGivenFile()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Join(folder.FullName, "new", "stream-stats.json");
            StreamStats.Location = () => file;
            StreamStats.Opened("one");
            StreamStats.Opened("one");
            StreamStats.Closed("one");
            Assert.Equal(2, StreamStats.All()["ONE"].Count);
            Assert.Contains("\"Count\":2", File.ReadAllText(file), StringComparison.Ordinal);
        }
        finally
        {
            folder.Delete(true);
        }
    }
}

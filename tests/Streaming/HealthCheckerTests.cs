using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>Deciding whether a channel really plays.</summary>
public class HealthCheckerTests
{
    private const string Master = "http://tv/m.m3u8";
    private static readonly byte[] _good = Ts.Segment(1, 0);
    private readonly FakeWeb _web = new FakeWeb()
        .On(Master, "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=9000\nhigh.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=100\nlow.m3u8\n")
        .On("http://tv/low.m3u8", "#EXTM3U\n#EXTINF:2,\n1.ts\n#EXTINF:2,\n2.ts\n")
        .On("http://tv/2.ts", _good);

    private Task<(bool Ok, string? Error)> CheckAsync(bool finishedFails = true, bool decode = false, StringBuilder? trace = null) =>
        Engine.CheckAsync(_web, Master, finishedFails, decode, trace);

    [Fact]
    public async Task AWorkingChannelPassesOnItsLowestQualityAndNewestSegment()
    {
        var trace = new StringBuilder();
        Assert.Equal((true, null), await CheckAsync(trace: trace));
        Assert.Equal([Master, "http://tv/low.m3u8", "http://tv/2.ts"], _web.Requests.Select(r => r.Url));
        Assert.All(_web.Requests, r => Assert.Equal(Engine.UserAgent, r.Agent));
        Assert.Contains("video streams=1", trace.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaysWhatIsWrongWithThePlaylists()
    {
        _web.On("http://tv/low.m3u8", "#EXTM3U\n");
        Assert.Equal((false, "playlist has no segments"), await CheckAsync());
        _web.On("http://tv/low.m3u8", HttpStatusCode.Forbidden);
        Assert.Equal((false, "HTTP 403 fetching media playlist"), await CheckAsync());
        _web.On(Master, "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\n");
        Assert.Equal((false, "no variants in master playlist"), await CheckAsync());
        _web.On(Master, "<html>");
        Assert.Equal((false, "master playlist is not HLS"), await CheckAsync());
        _web.On(Master, HttpStatusCode.NotFound);
        Assert.Equal((false, "HTTP 404 fetching master playlist"), await CheckAsync());
    }

    [Fact]
    public async Task AFinishedPlaylistFailsOnlyWhenTheSettingSaysSo()
    {
        _web.On("http://tv/low.m3u8", "#EXTM3U\n#EXTINF:2,\n2.ts\n#EXT-X-ENDLIST\n");
        Assert.Equal((false, "playlist is finished (slate / not live)"), await CheckAsync());
        Assert.Equal((true, null), await CheckAsync(finishedFails: false));
    }

    [Fact]
    public async Task SaysWhatIsWrongWithTheSegment()
    {
        _web.On("http://tv/2.ts", Ts.Segment(1, 0, video: false));
        Assert.Equal((false, "stream has no video (audio/data only)"), await CheckAsync());
        _web.On("http://tv/2.ts", new byte[100]);
        Assert.Equal((false, "segment is empty or too small"), await CheckAsync());
        _web.On("http://tv/2.ts", new byte[5000]);
        Assert.Equal((false, "segment is not MPEG-TS/fMP4 media"), await CheckAsync());
        _web.On("http://tv/2.ts", HttpStatusCode.Gone);
        Assert.Equal((false, "HTTP 410 fetching segment"), await CheckAsync());
    }

    [Fact]
    public async Task EncryptedChannelsAreDecryptedToCheckThem()
    {
        var key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        using var aes = Aes.Create();
        aes.Key = key;
        var iv = new byte[16];
        iv[15] = 8; // the segment's number: 7 is first, the newest is 8
        _web.On("http://tv/low.m3u8", "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:7\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:2,\n1.ts\n#EXTINF:2,\n2.ts\n")
            .On("http://tv/2.ts", aes.EncryptCbc(_good, iv)).On("http://tv/key", key);
        Assert.Equal((true, null), await CheckAsync());
        Assert.All(_web.Requests, r => Assert.Equal(Engine.UserAgent, r.Agent));
        _web.On("http://tv/key", Enumerable.Repeat((byte)9, 16).ToArray());
        Assert.Equal((false, "segment did not decrypt to valid media"), await CheckAsync());
        _web.On("http://tv/key", new byte[3]);
        Assert.Equal((false, "encryption key is 3 bytes"), await CheckAsync());
        _web.On("http://tv/key", HttpStatusCode.Unauthorized);
        Assert.Equal((false, "HTTP 401 fetching encryption key"), await CheckAsync());
    }

    [Fact]
    public async Task NotesTheSubtitlesOnTheWay()
    {
        _web.On(Master, "#EXTM3U\n#EXT-X-MEDIA:TYPE=SUBTITLES,LANGUAGE=\"en\",URI=\"s\"\n#EXT-X-STREAM-INF:BANDWIDTH=1\nlow.m3u8\n");
        var scan = new Jellyfin.Plugin.Shared.Subtitles.SubtitleScan();
        Assert.Equal((true, null), await Engine.CheckAsync(_web, Master, true, false, null, scan));
        Assert.Equal("WebVTT", Assert.Single(scan.Tracks).Format);
        Assert.Equal(3, _web.Requests.Count); // nothing extra is fetched for it
    }

    private const string WithSubtitles = "#EXTM3U\n#EXT-X-MEDIA:TYPE=SUBTITLES,LANGUAGE=\"en\",URI=\"subs/en.m3u8\"\n#EXT-X-STREAM-INF:BANDWIDTH=1\nlow.m3u8\n";
    private const string Quiet = "WEBVTT\n\n";
    private const string Talking = "WEBVTT\n\n0:01.000 --> 0:02.000\nHello\n";

    [Fact]
    public async Task LooksForWordsInAFewPiecesOfTheWebVttTrack()
    {
        var waits = 0;
        Jellyfin.Plugin.Shared.Subtitles.SubtitleScan New() => new() { ReadText = true, BeforeRequest = _ => { waits++; return Task.CompletedTask; } };
        _web.On(Master, WithSubtitles)
            .On("http://tv/subs/en.m3u8", "#EXTM3U\n#EXTINF:6,\n1.vtt\n#EXTINF:6,\n2.vtt\n#EXTINF:6,\n3.vtt\n#EXTINF:6,\n4.vtt\n")
            .On("http://tv/subs/4.vtt", Quiet).On("http://tv/subs/1.vtt", Talking);
        var scan = New();
        Assert.Equal((true, null), await Engine.CheckAsync(_web, Master, true, false, null, scan));
        Assert.Equal(["http://tv/subs/en.m3u8", "http://tv/subs/4.vtt", "http://tv/subs/1.vtt"], _web.Requests.Skip(3).Select(r => r.Url));
        Assert.All(_web.Requests, r => Assert.Equal((Engine.UserAgent, "yes"), (r.Agent, r.Extra)));
        Assert.Equal((3, true, "Hello", true), (waits, scan.TextOpened, scan.Words, scan.Tracks[0].Seen));

        _web.On("http://tv/subs/1.vtt", Quiet).On("http://tv/subs/3.vtt", Quiet);
        scan = New();
        Assert.Equal((true, null), await Engine.CheckAsync(_web, Master, true, false, null, scan));
        Assert.Equal((true, null, null, false), (scan.TextOpened, scan.Words, scan.TextProblem, scan.Tracks[0].Seen));
    }

    [Fact]
    public async Task ReadsEncryptedSubtitlesToo()
    {
        var key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        using var aes = Aes.Create();
        aes.Key = key;
        var iv = new byte[16];
        iv[15] = 6; // 5 is first, the newest is 6
        _web.On(Master, WithSubtitles).On("http://tv/subs/key", key)
            .On("http://tv/subs/en.m3u8", "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:5\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:6,\n1.vtt\n#EXTINF:6,\n2.vtt\n")
            .On("http://tv/subs/2.vtt", aes.EncryptCbc(Encoding.UTF8.GetBytes(Talking), iv));
        var scan = new Jellyfin.Plugin.Shared.Subtitles.SubtitleScan { ReadText = true };
        await Engine.CheckAsync(_web, Master, true, false, null, scan);
        Assert.Equal("Hello", scan.Words);
    }

    [Fact]
    public async Task ABrokenSubtitleTrackDoesNotFailTheChannel()
    {
        async Task<string?> ProblemAsync()
        {
            var scan = new Jellyfin.Plugin.Shared.Subtitles.SubtitleScan { ReadText = true };
            Assert.Equal((true, null), await Engine.CheckAsync(_web, Master, true, false, null, scan));
            Assert.Null(scan.Words);
            return scan.TextProblem;
        }

        _web.On(Master, WithSubtitles);
        Assert.Equal("HTTP 404 fetching subtitle playlist", await ProblemAsync());
        _web.On("http://tv/subs/en.m3u8", "#EXTM3U\n");
        Assert.Equal("no pieces in its playlist", await ProblemAsync());
        _web.On("http://tv/subs/en.m3u8", "#EXTM3U\n#EXTINF:6,\n1.vtt\n");
        Assert.Equal("HTTP 404 fetching a piece of it", await ProblemAsync());
        _web.On("http://tv/subs/1.vtt", "<html>");
        Assert.Equal("its pieces are not WebVTT text", await ProblemAsync());
        _web.On("http://tv/subs/en.m3u8", "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:6,\n1.vtt\n").On("http://tv/subs/key", new byte[16]);
        Assert.NotNull(await ProblemAsync());
    }

    [FfmpegFact]
    public async Task TheDecodeCheckNeedsRealFrames()
    {
        // ffmpeg fetches the stream itself, and there is nothing at this address.
        var (ok, error) = await Engine.CheckAsync(_web, Master, true, true, null);
        Assert.False(ok);
        Assert.StartsWith("no decodable video (exit ", error, StringComparison.Ordinal);
    }
}

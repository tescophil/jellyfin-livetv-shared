using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>Following a channel's playlist.</summary>
public class HlsFeederTests
{
    private const string Base = "http://tv/ch/";
    private const string Master = Base + "master.m3u8";
    private readonly FakeWeb _web = new();

    private static string Media(int first, bool ended, params string[] segments) =>
        $"#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:{first}\n"
        + string.Concat(segments.Select(s => s.StartsWith('#') ? s + "\n" : "#EXTINF:2.0,\n" + s + "\n"))
        + (ended ? "#EXT-X-ENDLIST\n" : string.Empty);

    private void Segments(int from, int to)
    {
        for (var i = from; i <= to; i++)
        {
            _web.On($"{Base}{i}.ts", Ts.Segment((byte)i, i * 2 * Ts.Second));
        }
    }

    private async Task<(byte[] Data, List<int> Tags)> RunAsync(string url)
    {
        using var output = new MemoryStream();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await Engine.Feeder(_web.Client(), "Test").RunAsync(url, output, limit.Token);
        var data = output.ToArray();
        return (data, Ts.Read(data).Where(f => f.Pid == Ts.Video).Select(f => (int)f.Tag).Distinct().ToList());
    }

    [Fact]
    public async Task FollowsTheBestQualityFromTheMaster()
    {
        Segments(1, 2);
        _web.On(Master, "#EXTM3U\n#EXT-X-STREAM-INF:AVERAGE-BANDWIDTH=9000,BANDWIDTH=100\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=5000\nhigh.m3u8\n")
            .On(Base + "high.m3u8", Media(1, true, "1.ts", "2.ts"));
        Assert.Equal([1, 2], (await RunAsync(Master)).Tags);
        Assert.Equal(0, _web.Asked(Base + "low.m3u8"));
        Assert.All(_web.Requests, r => Assert.Equal(Engine.UserAgent, r.Agent));
    }

    [Fact]
    public async Task StartsThreeSegmentsFromTheLiveEdgeAndTakesEachSegmentOnce()
    {
        Segments(1, 7);
        _web.On(Master, n => n == 0
            ? Media(1, false, "1.ts", "2.ts", "3.ts", "4.ts", "5.ts")
            : Media(3, true, "3.ts", "4.ts", "5.ts", "6.ts", "7.ts"));
        Assert.Equal([3, 4, 5, 6, 7], (await RunAsync(Master)).Tags);
        Assert.Equal(1, _web.Asked(Base + "5.ts"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DecryptsSegmentsWithOrWithoutAGivenIv(bool given)
    {
        var key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var iv = new byte[16];
        iv[15] = given ? (byte)0xAB : (byte)7; // without one it is the segment's number
        using var aes = Aes.Create();
        aes.Key = key;
        _web.On(Base + "7.ts", aes.EncryptCbc(Ts.Segment(7, 0), iv)).On(Base + "key", key)
            .On(Master, Media(7, true, "#EXT-X-KEY:METHOD=AES-128,URI=\"key\"" + (given ? ",IV=0xAB" : string.Empty), "7.ts"));
        Assert.Equal([7], (await RunAsync(Master)).Tags);
    }

    [Fact]
    public async Task AHiccupWhilePlayingIsWaitedOut()
    {
        Segments(1, 4);
        _web.On(Master, n => n switch
        {
            0 => Media(1, false, "1.ts", "2.ts", "3.ts"),
            <= 5 => HttpStatusCode.ServiceUnavailable, // five in a row, more than the usual three tries
            _ => Media(1, true, "1.ts", "2.ts", "3.ts", "4.ts")
        });
        Assert.Equal([1, 2, 3, 4], (await RunAsync(Master)).Tags);
        Assert.Contains(Activity.Since(0), a => a.Message == Engine.Name + "'s playlist is readable again");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, true)]           // the session is gone
    [InlineData(HttpStatusCode.ServiceUnavailable, false)] // nothing has played yet, so nothing is lost by starting over
    public async Task OtherwiseItGivesUpAfterThreeTries(HttpStatusCode code, bool playing)
    {
        Segments(1, 1);
        _web.On(Master, n => playing && n == 0 ? Media(1, false, "1.ts") : code);
        await RunAsync(Master);
        Assert.Equal(playing ? 4 : 3, _web.Asked(Master));
    }

    [Fact]
    public async Task SegmentsThatAreGoneOrBrokenAreSkippedAndTheTimestampsStaySteady()
    {
        Segments(1, 9);
        _web.On(Base + "7.ts", HttpStatusCode.InternalServerError);
        _web.On(Master, n => n == 0 ? Media(1, false, "1.ts") : Media(6, true, "6.ts", "7.ts", "8.ts"));
        var (data, tags) = await RunAsync(Master);
        Assert.Equal([1, 6, 8], tags);
        Assert.Equal(2, _web.Asked(Base + "7.ts"));
        var pts = Ts.Read(data).Where(f => f.Pid == Ts.Video).Select(f => f.Pts).ToList();
        Assert.All(Enumerable.Range(1, pts.Count - 1), i => Assert.InRange(pts[i] - pts[i - 1], 1, Ts.VideoStep + Ts.AudioStep));
    }

    [Fact]
    public async Task SoundInAPlaylistOfItsOwnIsMergedIn()
    {
        _web.On(Master, "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",DEFAULT=YES,URI=\"sound.m3u8\"\n#EXT-X-STREAM-INF:BANDWIDTH=1,AUDIO=\"a\"\nv.m3u8\n")
            .On(Base + "v.m3u8", Media(1, true, "1.ts", "2.ts"))
            .On(Base + "sound.m3u8", Media(1, true, "a1.ts", "a2.ts"));
        for (var i = 1; i <= 2; i++)
        {
            _web.On($"{Base}{i}.ts", Ts.Segment((byte)i, i * 2 * Ts.Second, audio: false, declareAudio: false))
                .On($"{Base}a{i}.ts", Ts.Segment((byte)(i + 10), i * 2 * Ts.Second, video: false));
        }

        var frames = Ts.Read((await RunAsync(Master)).Data);
        Assert.Equal([11, 12], frames.Where(f => f.Pid == Ts.Audio).Select(f => (int)f.Tag).Distinct());
    }

    [Fact]
    public async Task AnAdWithoutSoundTakesItFromAnotherQuality()
    {
        Segments(1, 1);
        _web.On(Master, "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=9\nhigh.m3u8\n")
            .On(Base + "high.m3u8", Media(1, true, "1.ts", "#EXT-X-DISCONTINUITY", "x_ad/2.ts"))
            .On(Base + "low.m3u8", Media(1, true, "1.ts", "#EXT-X-DISCONTINUITY", "x_ad/2low.ts"))
            .On(Base + "x_ad/2.ts", Ts.Segment(2, 0, audio: false))
            .On(Base + "x_ad/2low.ts", Ts.Segment(22, 0));
        var frames = Ts.Read((await RunAsync(Master)).Data);
        Assert.Contains(frames, f => f is { Pid: Ts.Audio, Tag: 22 });
        Assert.DoesNotContain(frames, f => f is { Pid: Ts.Video, Tag: 22 });
    }

    [Fact]
    public async Task AClikAdTakesItsSoundFromTheDashVersion()
    {
        const string Ad = "0123456789abcdef01234567";
        const string Hls = "http://tv/stitch/hls/channel/c/master.m3u8?sid=1";
        const string Dash = "http://tv/stitch/dash/channel/c/";
        var clik = $"http://tv/id3(p=clik,id={Ad})/0.ts";
        _web.On(Hls, "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\n/v.m3u8\n")
            .On("http://tv/v.m3u8", Media(1, true, "1.ts", "#EXT-X-DISCONTINUITY", clik))
            .On("http://tv/1.ts", Ts.Segment(1, 0))
            .On(clik, Ts.Segment(2, 0, audio: false, declareAudio: false))
            .On(Dash + "main.mpd?sid=1", $"""
                <MPD xmlns="urn:mpeg:dash:schema:mpd:2011"><Period id="{Ad}-1"><AdaptationSet contentType="audio">
                <SegmentTemplate timescale="48000" startNumber="1" initialization="i.mp4" media="$Number$.m4s">
                <SegmentTimeline><S t="0" d="96256"/></SegmentTimeline></SegmentTemplate><Representation id="r"/></AdaptationSet></Period></MPD>
                """)
            .On(Dash + "i.mp4", Mp4.Init)
            .On(Dash + "1.m4s", Mp4.Fragment(94, 77));
        var frames = Ts.Read((await RunAsync(Hls)).Data);
        var sound = frames.Where(f => f is { Pid: Ts.Audio, Tag: 77 }).ToList();
        Assert.InRange(sound.Count, 93, 94);
        var picture = frames.First(f => f is { Pid: Ts.Video, Tag: 2 }).Pts;
        Assert.InRange(sound[0].Pts - picture, -Ts.AudioStep, Ts.AudioStep);
        Assert.All(_web.Requests, r => Assert.Equal(Engine.UserAgent, r.Agent));
    }

    [Fact]
    public void ReadsAPlaylistsDetails()
    {
        var list = HlsFeeder.Parse(
            "#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXT-X-MEDIA-SEQUENCE:40\n#EXT-X-DISCONTINUITY-SEQUENCE:3\n#EXT-X-PROGRAM-DATE-TIME:2026-12-24T20:00:00Z\n#EXTINF:5.5,\na.ts\n#EXTINF:4,\nb.ts\n#EXT-X-DISCONTINUITY\n#EXTINF:3,\n/c_ad/c.ts\n",
            new Uri(Base));
        Assert.Equal([40, 41, 42], list.Segments.Select(s => (int)s.Sequence));
        Assert.Equal([3, 3, 4], list.Segments.Select(s => (int)s.Piece));
        Assert.Equal(5.5, (list.Segments[1].Start - list.Segments[0].Start)!.Value.TotalSeconds);
        Assert.Equal([false, false, true], list.Segments.Select(s => HlsFeeder.IsAd(s.Uri)));
        Assert.True(list.Segments[2].Discontinuity);
        Assert.False(list.Ended);
        Assert.Equal(5, list.TargetDuration);
    }

    /// <summary>Just enough fragmented MP4 to carry AAC frames.</summary>
    private static class Mp4
    {
        // esds: version, then a DecoderSpecificInfo (tag 5) for AAC-LC, 48 kHz, stereo.
        public static byte[] Init => Box("moov", Box("esds", [0, 0, 0, 0, 0x05, 0x02, 0x11, 0x90, 0, 0, 0, 0]));

        public static byte[] Fragment(int frames, byte tag)
        {
            byte[] Moof(int offset) => Box("moof", Box("traf", [
                .. Box("tfhd", [0, 2, 0, 0x18, 0, 0, 0, 1, .. Int(1024), .. Int(8)]),
                .. Box("tfdt", [0, 0, 0, 0, 0, 0, 0, 0]),
                .. Box("trun", [0, 0, 0, 1, .. Int(frames), .. Int(offset)])]));
            var data = Enumerable.Range(0, frames).SelectMany(_ => new byte[] { 0, 0, 0, 0, 0, 0, 0, tag }).ToArray();
            return [.. Moof(Moof(0).Length + 8), .. Box("mdat", data)];
        }

        private static byte[] Int(int v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];

        private static byte[] Box(string type, byte[] body) => [.. Int(body.Length + 8), .. Encoding.ASCII.GetBytes(type), .. body];
    }
}

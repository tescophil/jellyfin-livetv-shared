using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>Subtitles of a running stream: read, timed on the clock of what Jellyfin gets, and shared.</summary>
[Collection("ffmpeg")]
public class LiveSubtitlesTests
{
    private static List<(double Start, double End, string Text)> Cues(LiveSubtitles live, long since = 0)
    {
        using var json = JsonDocument.Parse(live.Answer(since));
        return json.RootElement.GetProperty("cues").EnumerateArray()
            .Select(c => (c.GetProperty("s").GetDouble(), c.GetProperty("e").GetDouble(), c.GetProperty("t").GetString()!)).ToList();
    }

    [Fact]
    public void ReadsAPiece()
    {
        var vtt = WebVtt.Parse("\uFEFFWEBVTT\r\nX-TIMESTAMP-MAP=LOCAL:00:00:01.500,MPEGTS:900000\r\n\r\nNOTE hello\r\n\r\n1\r\n01:00:02.000 --> 01:00:04.500 align:middle\r\n<c.white>Fish &amp; <i>chips</i></c>\r\n&nbsp;\r\n- Yes\r\n\r\n00:05.000 --> 00:06.000\r\n&nbsp;\r\n")!;
        Assert.Equal((900000L, 1.5), (vtt.MpegTs, vtt.Local));
        Assert.Equal([(3602, 3604.5, "Fish & chips\n- Yes")], vtt.Cues);
        Assert.Null(WebVtt.Parse("<html>"));
        Assert.Null(WebVtt.Parse("WEBVTT\n\n00:01.000 --> 00:02.000\nHi")!.MpegTs);
    }

    [Fact]
    public void SharesOnlyWhatIsNewAndJoinsWordsThatCarryOn()
    {
        var told = 0;
        using var live = new LiveSubtitles("Pluto TV", () => told++);
        Assert.StartsWith("livetv-plutotv-", live.Id, StringComparison.Ordinal);
        Assert.False(live.Wanted);
        var ask = LiveSubtitles.Shared()[live.Id];
        Assert.Equal("""{"rev":0,"track":null,"edge":0,"cues":[]}""", ask(0));
        Assert.True(live.Wanted);
        live.SetTrack(true);
        live.SetEdge(12.5);
        live.Add(10, 12, "One");
        live.Add(12, 13, "One"); // cut in two where the pieces meet
        live.Add(20, 21, "One"); // said again
        Assert.Equal([(10, 13, "One"), (20, 21, "One")], Cues(live));
        Assert.Equal([(20, 21, "One")], Cues(live, 2));
        live.Add(400, 401, "Later");
        Assert.Equal([(400, 401, "Later")], Cues(live));
        live.Add(402, 403, "Hi\nyou", [("Hi", "#ffff00"), ("\nyou", null)]);
        Assert.Contains("""{"i":5,"s":402,"e":403,"t":"Hi\nyou","p":[["Hi","#ffff00"],["\nyou",null]]}""", live.Answer(4), StringComparison.Ordinal);
        Assert.Equal(1, told);
        live.Dispose();
        Assert.False(LiveSubtitles.Shared().ContainsKey(live.Id));
    }

    /// <summary>The ways services time their pieces, wrong maps included. The picture's piece starts at 5000 s, written at 40 s.</summary>
    [Theory]
    [InlineData("X-TIMESTAMP-MAP=MPEGTS:450000000,LOCAL:00:00:00.000\n\n00:01.000 --> 00:02.000", 41.0, "Mapped")]
    [InlineData("X-TIMESTAMP-MAP=MPEGTS:0,LOCAL:00:00:00.000\n\n01:23:21.000 --> 01:23:22.000", 41.0, "Mapped")]
    [InlineData("X-TIMESTAMP-MAP=MPEGTS:450000000,LOCAL:00:10:00.000\n\n10:01.000 --> 10:02.000", 41.0, "Mapped")]
    [InlineData("\n01:23:21.000 --> 01:23:22.000", 41.0, "SameClock")]
    [InlineData("X-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000\n\n01:23:21.000 --> 01:23:22.000", 41.0, "SameClock")]
    [InlineData("\n00:01.000 --> 00:02.000", 41.0, "FromPieceStart")]
    [InlineData("X-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000\n\n00:01.000 --> 00:02.000", 41.0, "FromPieceStart")]
    [InlineData("\n10:00.000 --> 10:01.000", null, null)]
    public async Task FindsOutHowAPieceIsTimed(string piece, double? start, string? way)
    {
        var (cues, timing) = await FollowAsync(piece + "\nHello\n", new HlsFeeder.Segment { Sequence = 7, Duration = 6 }, 5000);
        Assert.Equal(way, timing);
        Assert.Equal(start is { } s ? [(s + 0.5, s + 1.5, "Hello")] : [], cues);
    }

    [Fact]
    public async Task ATimestampThatWrapsIsFine()
    {
        // The picture's piece starts a second before the 33-bit clock starts again.
        var (cues, _) = await FollowAsync("X-TIMESTAMP-MAP=MPEGTS:90000,LOCAL:00:00:00.000\n\n00:01.000 --> 00:02.000\nHello\n", new HlsFeeder.Segment { Sequence = 7, Duration = 6 }, ((1L << 33) / 90000.0) - 1);
        Assert.Equal(43.5, Assert.Single(cues).Start, 2);
    }

    private static async Task<(List<(double Start, double End, string Text)> Cues, string? Timing)> FollowAsync(string piece, HlsFeeder.Segment segment, double raw)
    {
        using var live = new LiveSubtitles("Test");
        live.Answer(0);
        var web = new FakeWeb().On("http://tv/s.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:7\n#EXTINF:6,\n7.vtt\n#EXTINF:6,\n8.vtt\n").On("http://tv/7.vtt", "WEBVTT\n" + piece);
        var follower = new SubtitleFollower(web.Client(), Engine.Source, live, () => 0.5, "Test");
        follower.Follow("http://tv/s.m3u8");
        follower.Sent(segment, (long)Math.Round(raw * 90000), 40 * 90000);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follower.RunAsync(stop.Token));
        Assert.Equal((1, 0), (web.Asked("http://tv/7.vtt"), web.Asked("http://tv/8.vtt"))); // 8's picture isn't sent yet
        return (Cues(live), follower.Timing);
    }

    [Fact]
    public async Task FetchesNothingUntilSomeoneWantsSubtitles()
    {
        using var live = new LiveSubtitles("Test");
        var web = new FakeWeb();
        var follower = new SubtitleFollower(web.Client(), Engine.Source, live, () => 0, "Test");
        follower.Follow("http://tv/s.m3u8");
        follower.Sent(new HlsFeeder.Segment { Sequence = 7, Duration = 6 }, 0, 0);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1.2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follower.RunAsync(stop.Token));
        Assert.Empty(web.Requests);
    }

    /// <summary>With the real ffmpeg: words land on the very pictures they were written for, through an ad with its own clock.</summary>
    [FfmpegFact]
    public async Task WordsLandOnTheirPictures()
    {
        string[] sound = ["-f", "lavfi", "-i", "sine=440:r=48000", "-c:a", "aac", "-shortest"];
        var web = new FakeWeb();
        web.On("http://tv/m.m3u8", "#EXTM3U\n#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"subs\",LANGUAGE=\"en\",URI=\"s.m3u8\"\n#EXT-X-STREAM-INF:BANDWIDTH=1,SUBTITLES=\"subs\"\nv.m3u8\n");
        string List(string kind, bool ended) => "#EXTM3U\n#EXT-X-TARGETDURATION:3\n" + string.Join("#EXT-X-DISCONTINUITY\n", Enumerable.Range(1, 3).Select(i => $"#EXTINF:3,\n{i}.{kind}\n")) + (ended ? "#EXT-X-ENDLIST\n" : string.Empty);
        web.On("http://tv/v.m3u8", List("ts", false)).On("http://tv/s.m3u8", List("vtt", false));
        double[] clocks = [1000, 20, 1003];
        for (var i = 1; i <= 3; i++)
        {
            var ts = await StreamRemuxerTests.MakeAsync("640x360", 3, [.. i == 2 ? Array.Empty<string>() : sound, "-output_ts_offset", $"{clocks[i - 1]}"]);
            var first = TsRemapper.FirstVideoPts(ts)!.Value;
            web.On($"http://tv/{i}.ts", ts).On($"http://tv/{i}.vtt", $"WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:{first},LOCAL:00:00:00.000\n\n00:01.000 --> 00:02.000\nPiece {i}\n");
        }

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var output = new MemoryStream();
        var run = Engine.Remuxer(FfmpegFactAttribute.Path!, web).Run((_, _) => Task.FromResult("http://tv/m.m3u8"), output, stop.Token);
        string? id = null;
        var answer = "{}";
        while (!run.IsCompleted)
        {
            await Task.Delay(300);
            id ??= LiveSubtitles.Shared().Keys.SingleOrDefault(k => k.StartsWith("livetv-testtv-", StringComparison.Ordinal));
            answer = id != null && LiveSubtitles.Shared().TryGetValue(id, out var ask) ? ask(0) : answer;
        }

        await run;
        using var json = JsonDocument.Parse(answer);
        var cues = json.RootElement.GetProperty("cues").EnumerateArray().Select(c => (c.GetProperty("s").GetDouble(), c.GetProperty("t").GetString())).ToList();
        Assert.Equal(["Piece 1", "Piece 2", "Piece 3"], cues.Select(c => c.Item2));
        var pictures = Ts.Read(output.ToArray()).Where(f => f.Pid == Ts.Video).Select(f => f.Pts / (double)Ts.Second).ToList();
        for (var i = 0; i < 3; i++)
        {
            Assert.InRange(cues[i].Item1 - pictures[(i * 90) + 30], -0.02, 0.02); // 30 pictures a second, 3 s a piece, 1 s in
        }

        Assert.Contains(id!, Encoding.ASCII.GetString(output.ToArray()), StringComparison.Ordinal); // the stream carries its id
        Assert.False(LiveSubtitles.Shared().ContainsKey(id!));
    }
}

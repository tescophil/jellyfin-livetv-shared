using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.Shared.Subtitles;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests;

/// <summary>Finding out which channels have subtitles.</summary>
public class SubtitlesTests
{
    private static readonly DateTime _now = new(2026, 12, 24, 22, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ReadsWhatAMasterPlaylistLists()
    {
        var scan = new SubtitleScan();
        scan.AddHlsMaster("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",LANGUAGE=\"fr\"\n"
            + "#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"subs\",NAME=\"English\",LANGUAGE=\"en\",URI=\"s/en.m3u8?jwt=secret\"\n"
            + "#EXT-X-MEDIA:TYPE=CLOSED-CAPTIONS,GROUP-ID=\"cc\",LANGUAGE=\"eng\",INSTREAM-ID=\"CC1\"\n#EXT-X-STREAM-INF:BANDWIDTH=1\nv.m3u8\n");
        Assert.Equal([("WebVTT", "en"), ("Captions in the video", "eng")], scan.Tracks.Select(t => (t.Format, t.Language)));
        Assert.All(scan.Tracks, t => Assert.False(t.Seen));
        Assert.DoesNotContain("secret", scan.Example, StringComparison.Ordinal);
        Assert.Contains("NAME=\"English\"", scan.Example, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1,CLOSED-CAPTIONS=NONE\nv.m3u8\n", true)]
    [InlineData("<html>not found</html>", false)]
    public void NothingFoundCountsOnlyWhenThereWasAPlaylist(string playlist, bool looked)
    {
        var scan = new SubtitleScan();
        scan.AddHlsMaster(playlist);
        Assert.Empty(scan.Tracks);
        Assert.Equal(looked, scan.Looked);
    }

    [Fact]
    public void ReadsWhatADashManifestLists()
    {
        var scan = new SubtitleScan();
        scan.AddDash("""
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011"><Period>
            <AdaptationSet contentType="video" mimeType="video/mp4"><Representation codecs="avc3.4d4015"/></AdaptationSet>
            <AdaptationSet lang="en-GB" contentType="text" mimeType="application/mp4"><Representation codecs="stpp.ttml.etd1|im1t"/></AdaptationSet>
            </Period></MPD>
            """);
        var track = Assert.Single(scan.Tracks);
        Assert.Equal(("TTML", "en-GB", "DASH"), (track.Format, track.Language, track.Source));
    }

    [Theory]
    [InlineData(0xFC, 0x94, 0x2C, true)]  // 608 with a command in it
    [InlineData(0xFC, 0x80, 0x80, false)] // 608 padding
    [InlineData(0xFE, 0x41, 0x00, true)]  // 708 text; the zeros also need H.264's emulation prevention
    [InlineData(0xFA, 0x00, 0x00, false)] // marked as not valid
    public void FindsCaptionsInsideThePicture(byte type, byte one, byte two, bool expected)
    {
        foreach (var padding in new[] { 0, 150, 160, 165 }) // also split over two packets
        {
            Assert.Equal(expected, SubtitleScan.HasCaptions(Segment(type, one, two, padding)));
        }
    }

    [Fact]
    public void CaptionsSeenAreTheOnesThatWereListed()
    {
        var scan = new SubtitleScan();
        scan.AddHlsMaster("#EXTM3U\n#EXT-X-MEDIA:TYPE=CLOSED-CAPTIONS,LANGUAGE=\"eng\",INSTREAM-ID=\"CC1\"\n");
        scan.AddVideo(Segment(0xFC, 0x94, 0x2C, 0));
        var track = Assert.Single(scan.Tracks);
        Assert.Equal(("eng", true), (track.Language, track.Seen));
    }

    [Fact]
    public void RemembersWhatWasFoundButNotForEver()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Join(folder.FullName, "x", "subtitles.json");
            var found = new SubtitleScan();
            found.AddHlsMaster("#EXTM3U\n#EXT-X-MEDIA:TYPE=SUBTITLES,LANGUAGE=\"en\",URI=\"a\"\n");
            var nothing = new SubtitleScan();
            nothing.AddHlsMaster("#EXTM3U\n");
            var store = new SubtitleStore(() => path);
            store.Update(new Dictionary<string, SubtitleScan> { ["one"] = found, ["two"] = nothing, ["three"] = new() }, _now);

            store = new SubtitleStore(() => path); // as after a restart
            store.Update(new Dictionary<string, SubtitleScan> { ["one"] = nothing }, _now.AddDays(5));
            Assert.Equal(["one", "two"], store.All().Keys.Order());
            Assert.Single(store.All()["ONE"]);
            Assert.Equal("Subtitles: 1 of 2 channels checked: 1 WebVTT in HLS (0 seen)", store.Summary(["one", "two", "three"]));

            store.Update(new Dictionary<string, SubtitleScan> { ["one"] = nothing }, _now.AddDays(31));
            Assert.Empty(store.All()["one"]);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Theory]
    [InlineData("WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000\n\n1\n00:01.000 --> 00:03.000 line:80%\n<c.white>Hello <i>there</i></c>\n", "Hello there")]
    [InlineData("WEBVTT\r\n\r\n00:01.000 --> 00:03.000\r\n&nbsp;\r\n\r\n00:03.000 --> 00:04.000\r\n- Yes.\r\n", "- Yes.")]
    [InlineData("WEBVTT\n\nNOTE nothing to say here\n", null)]
    [InlineData("WEBVTT\n\n00:01.000 --> 00:03.000\n\n", null)]
    [InlineData("WEBVTT\n\n00:01.000 --> 00:03.000\n<c> </c>&nbsp;\n", null)]
    [InlineData("", null)]
    public void WordsAreWhatIsShownOnScreen(string vtt, string? words)
    {
        var scan = Listed("en");
        Assert.Equal(words != null, scan.AddText(vtt));
        Assert.Equal(words, scan.Words);
        var track = Assert.Single(scan.Tracks);
        Assert.Equal(("en", words != null), (track.Language, track.Seen));
    }

    [Fact]
    public void TakesTheServicesWordForIt()
    {
        var scan = new SubtitleScan();
        scan.AddListed(SubtitleTrack.Ttml, "DASH", "captions application/ttml+xml");
        Assert.Equal(("TTML", "DASH", false), (scan.Tracks[0].Format, scan.Tracks[0].Source, scan.Tracks[0].Seen));
        Assert.Equal((true, "captions application/ttml+xml"), (scan.Looked, scan.Example));
        scan.AddWords(SubtitleTrack.Ttml, "DASH", "Hello");
        Assert.Equal(("TTML", true, "Hello"), (Assert.Single(scan.Tracks).Format, scan.Tracks[0].Seen, scan.Words));
    }

    [Fact]
    public void OpensTheEnglishTrackIfThereIsOne()
    {
        Assert.Equal(("en-GB.m3u8", "en-GB"), Listed("fr", "en-GB", "en").TextTrack);
        Assert.Equal(("fr.m3u8", "fr"), Listed("fr", "de").TextTrack);
        Assert.Null(Listed().TextTrack);
    }

    [Fact]
    public void WordsSeenWhilePlayingCountToo()
    {
        var store = new SubtitleStore(() => null);
        store.Update(new Dictionary<string, SubtitleScan> { ["one"] = Listed("en") }, _now);
        store.Saw("one", SubtitleTrack.WebVtt, "HLS", _now);
        store.Saw("new", SubtitleTrack.Ttml, "DASH", _now);
        Assert.Equal("en", Assert.Single(store.All()["one"]).Language);
        Assert.Equal(["new", "one"], store.Showable().Order());
        Assert.Empty(store.Listed());
    }

    [Fact]
    public void ATrackWithWordsIsLeftAloneForAWeek()
    {
        var store = new SubtitleStore(() => null);
        void Check(double day, string? words)
        {
            var scan = Listed("en");
            if (words != null)
            {
                scan.AddText("WEBVTT\n\n0:01.000 --> 0:02.000\n" + words);
            }

            store.Update(new Dictionary<string, SubtitleScan> { ["one"] = scan }, _now.AddDays(day));
        }

        Assert.True(store.NeedsText("one", _now));
        Check(0, null);
        Assert.True(store.NeedsText("one", _now));
        Assert.Empty(store.Showable()); // listed, but no words yet
        Assert.Equal(["one"], store.Listed());
        Check(1, "Hi");
        Assert.Equal("Subtitles: 1 of 1 channels checked: 1 WebVTT in HLS (1 seen)", store.Summary(["one"]));
        Assert.Equal(["one"], store.Showable());
        Assert.Empty(store.Listed());
        Assert.False(store.NeedsText("one", _now.AddDays(7)));
        Assert.True(store.NeedsText("one", _now.AddDays(9)));
        Check(20, null);
        Assert.True(store.All()["one"][0].Seen); // still counts after a check in a quiet moment
        Check(32, null);
        Assert.False(store.All()["one"][0].Seen); // but not when a month went by
    }

    [Fact]
    public void TheLogSaysHowTheTracksTurnedOut()
    {
        Assert.Empty(SubtitleScan.TextReport([("Untouched", Listed("en"))]));
        var words = Listed("en");
        words.TextOpened = true;
        words.AddText("WEBVTT\n\n0:01.000 --> 0:02.000\nHi");
        var quiet = Listed("en");
        quiet.TextOpened = true;
        SubtitleScan Broken() => new() { TextProblem = "HTTP 404 fetching subtitle playlist" };
        Assert.Equal(
            [
                (null, "WebVTT tracks looked into: 4; words in 1, none just then in 1, couldn't open 2"),
                ("A", "Subtitles say: Hi"),
                ("C", "Couldn't open the WebVTT track: HTTP 404 fetching subtitle playlist (2 channels)")
            ],
            SubtitleScan.TextReport([("A", words), ("B", quiet), ("C", Broken()), ("D", Broken())]));
    }

    private static SubtitleScan Listed(params string[] languages)
    {
        var scan = new SubtitleScan();
        scan.AddHlsMaster("#EXTM3U\n" + string.Concat(languages.Select(l => $"#EXT-X-MEDIA:TYPE=SUBTITLES,LANGUAGE=\"{l}\",URI=\"{l}.m3u8\"\n")));
        return scan;
    }

    /// <summary>MPEG-TS packets with one H.264 picture that carries one caption, <paramref name="padding"/> bytes in.</summary>
    private static byte[] Segment(byte type, byte one, byte two, int padding)
    {
        byte[] sei = [0xB5, 0x00, 0x31, .. Encoding.ASCII.GetBytes("GA94"), 0x03, 0x41, 0xFF, type, one, two, 0xFF, 0x80];
        var escaped = new List<byte>();
        foreach (var b in sei)
        {
            if (escaped.Count >= 2 && escaped[^1] == 0 && escaped[^2] == 0 && b <= 3)
            {
                escaped.Add(3);
            }

            escaped.Add(b);
        }

        byte[] pes = [0, 0, 1, 0xE0, 0, 0, 0x80, 0, 0, .. Enumerable.Repeat((byte)0x55, padding), 0, 0, 0, 1, 6, 4, (byte)sei.Length, .. escaped];
        using var ms = new MemoryStream();
        var first = true;
        foreach (var part in pes.Chunk(183))
        {
            ms.Write([0x47, (byte)(first ? 0x41 : 0x01), 0x00, 0x30, (byte)(183 - part.Length)]);
            ms.Write(Enumerable.Repeat((byte)0, 183 - part.Length).ToArray());
            ms.Write(part);
            first = false;
        }

        return ms.ToArray();
    }
}

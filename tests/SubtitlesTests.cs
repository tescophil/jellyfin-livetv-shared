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
            Assert.Equal("Subtitles: 1 of 2 channels checked: 1 WebVTT in HLS", store.Summary(["one", "two", "three"]));

            store.Update(new Dictionary<string, SubtitleScan> { ["one"] = nothing }, _now.AddDays(31));
            Assert.Empty(store.All()["one"]);
        }
        finally
        {
            folder.Delete(true);
        }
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

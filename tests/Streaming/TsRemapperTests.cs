using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests.Streaming;

/// <summary>Joining programmes and ads, which come with their own track ids and clocks, into one steady stream.</summary>
public class TsRemapperTests
{
    private static byte[] Run(TsRemapper remapper, params (byte[] Data, bool Marked)[] segments)
    {
        using var output = new MemoryStream();
        foreach (var (data, marked) in segments)
        {
            remapper.BeginSegment(marked);
            remapper.Process(data, output);
        }

        return output.ToArray();
    }

    private static void AssertSteady(byte[] output, int pid, long step, long slack = 0)
    {
        var pts = Ts.Read(output).Where(p => p.Pid == pid).Select(p => p.Pts).ToList();
        Assert.NotEmpty(pts);
        for (var i = 1; i < pts.Count; i++)
        {
            Assert.InRange(pts[i] - pts[i - 1], 1, step + slack);
        }
    }

    [Theory]
    [InlineData(5_000_000, true)]  // jumps ahead
    [InlineData(90_000, true)]     // jumps back
    [InlineData(5_000_000, false)] // the playlist forgot to mark it
    [InlineData(90_000, false)]
    public void AnAdWithItsOwnTracksAndClockJoinsWithoutAGap(long adClock, bool marked)
    {
        var remapper = new TsRemapper();
        var output = Run(
            remapper,
            (Ts.Segment(1, 900_000), false),
            (Ts.Segment(2, adClock, videoPid: 0x1E1, audioPid: 0x1E2, pmtPid: 0x1E0), marked),
            (Ts.Segment(3, 900_000 + (4 * Ts.Second)), marked));

        var frames = Ts.Read(output);
        Assert.Equal([Ts.Video, Ts.Audio], frames.Select(f => f.Pid).Distinct().Order());
        Assert.Equal([1, 2, 3], frames.Where(f => f.Pid == Ts.Video).Select(f => (int)f.Tag).Distinct());
        Assert.Equal(180, frames.Count(f => f.Pid == Ts.Video));
        AssertSteady(output, Ts.Video, Ts.VideoStep, Ts.AudioStep);
        AssertSteady(output, Ts.Audio, Ts.AudioStep, Ts.AudioStep);
        Assert.Equal(2, remapper.Joins);
        Assert.Equal(0, remapper.SilenceFilled);
        foreach (var pid in new[] { Ts.Video, Ts.Audio })
        {
            var counters = Ts.Counters(output, pid);
            Assert.All(Enumerable.Range(1, counters.Count - 1), i => Assert.Equal((counters[i - 1] + 1) & 15, counters[i]));
        }
    }

    [Fact]
    public void SegmentsThatFollowOnAreNotAJoin()
    {
        var remapper = new TsRemapper();
        var output = Run(remapper, (Ts.Segment(1, 0), false), (Ts.Segment(1, 2 * Ts.Second), false));
        Assert.Equal(0, remapper.Joins);
        Assert.Null(remapper.LastJoin);
        AssertSteady(output, Ts.Video, Ts.VideoStep);
    }

    [Theory]
    [InlineData(-45_000)]
    [InlineData(60_000)]
    public void AMarkedJoinCountsHoweverLittleTheClockMoves(long moved)
    {
        var remapper = new TsRemapper();
        var output = Run(remapper, (Ts.Segment(1, 900_000), false), (Ts.Segment(2, 900_000 + (2 * Ts.Second) + moved), true));
        Assert.Equal(1, remapper.Joins);
        AssertSteady(output, Ts.Video, Ts.VideoStep, Ts.AudioStep);
        AssertSteady(output, Ts.Audio, Ts.AudioStep, Ts.AudioStep);
    }

    [Fact]
    public void TheClockCanWrapRound()
    {
        var remapper = new TsRemapper();
        var output = Run(remapper, (Ts.Segment(1, (1L << 33) - Ts.Second, 4), false));
        AssertSteady(output, Ts.Video, Ts.VideoStep);
        Assert.Equal(0, remapper.Realignments);
    }

    [Theory]
    [InlineData(true)]  // a sound track with nothing in it
    [InlineData(false)] // no sound track
    public void AnAdWithoutSoundGetsSilenceForAsLongAsItsPicture(bool declared)
    {
        var remapper = new TsRemapper();
        var output = Run(
            remapper,
            (Ts.Segment(1, 0), false),
            (Ts.Segment(2, 7_000_000, 4, audio: false, declareAudio: declared), true),
            (Ts.Segment(3, 180_000), true));
        Assert.InRange(remapper.SilenceFilled, 3.9, 4.1);
        AssertSteady(output, Ts.Video, Ts.VideoStep, Ts.AudioStep);
        AssertSteady(output, Ts.Audio, Ts.AudioStep, Ts.AudioStep);
    }

    [Fact]
    public void SoundThatStartsBeforeThePictureIsDroppedNotWaitedFor()
    {
        var remapper = new TsRemapper();
        const long Ad = 9_000_000;
        var output = Run(remapper, (Ts.Segment(1, 0), false), (Ts.Segment(2, Ad, audioStart: Ad - 45_000), true));
        AssertSteady(output, Ts.Video, Ts.VideoStep, Ts.AudioStep);
        var ad = Ts.Read(output).Where(f => f.Tag == 2).ToList();
        var picture = ad.First(f => f.Pid == Ts.Video).Pts;
        Assert.InRange(ad.First(f => f.Pid == Ts.Audio).Pts - picture, 0, Ts.AudioStep);
    }

    [Fact]
    public void AnOffsetBetweenSoundAndPictureIsKept()
    {
        const long Ad = 9_000_000;
        var output = Run(new TsRemapper(), (Ts.Segment(1, 0), false), (Ts.Segment(2, Ad, audioStart: Ad + 20_000), true));
        var ad = Ts.Read(output).Where(f => f.Tag == 2).ToList();
        Assert.Equal(20_000, ad.First(f => f.Pid == Ts.Audio).Pts - ad.First(f => f.Pid == Ts.Video).Pts);
    }

    [Fact]
    public void ASeparateSoundSegmentIsMergedIn()
    {
        var remapper = new TsRemapper();
        using var output = new MemoryStream();
        for (var i = 0; i < 2; i++)
        {
            remapper.BeginSegment();
            remapper.Process(
                Ts.Segment(1, i * 2 * Ts.Second, audio: false, declareAudio: false),
                Ts.Segment(2, i * 2 * Ts.Second, video: false, audioPid: 0x222, pmtPid: 0x220),
                output);
        }

        var data = output.ToArray();
        Assert.Contains(Ts.Read(data), f => f is { Pid: Ts.Audio, Tag: 2 });
        AssertSteady(data, Ts.Video, Ts.VideoStep);
        AssertSteady(data, Ts.Audio, Ts.AudioStep);
        Assert.Equal(0, remapper.SilenceFilled);
    }

    [Fact]
    public void KnowsWhetherASegmentReallyHasSound()
    {
        Assert.True(TsRemapper.HasAudioTrack(Ts.Segment(1, 0)));
        Assert.False(TsRemapper.HasAudioTrack(Ts.Segment(1, 0, audio: false, declareAudio: false)));
        Assert.False(TsRemapper.HasAudioTrack(Ts.Segment(1, 0, audio: false)));
        Assert.Equal(12345, TsRemapper.FirstVideoPts(Ts.Segment(1, 12345)));
    }

    [Fact]
    public void RubbishBetweenPacketsIsSkipped()
    {
        byte[] segment = Ts.Segment(1, 0);
        byte[] dirty = [1, 2, 3, .. segment[..1880], 9, 9, .. segment[1880..]];
        Assert.Equal(Ts.Read(Run(new TsRemapper(), (segment, false))), Ts.Read(Run(new TsRemapper(), (dirty, false))));
    }

    [Fact]
    public void TheTrackerMeasuresHowMuchWasSent()
    {
        var tracker = new TsPtsTracker();
        foreach (var piece in Ts.Segment(1, 900_000).Chunk(100))
        {
            tracker.Feed(piece);
        }

        Assert.Equal(10, tracker.FirstSeconds);
        Assert.Equal(59 / 30.0, tracker.Duration, 3);
    }
}

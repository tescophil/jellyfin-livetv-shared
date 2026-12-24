using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Shared.LiveTvDedupe;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests;

/// <summary>The schedule part of the duplicate check shared with the Pluto TV and Plex TV plugins.</summary>
public class ScheduleCompareTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 6, 0, 0, TimeSpan.Zero);

    private static List<DedupeProgramme> Guide(Func<int, (string Title, string? Episode)> show, int offsetMinutes = 0, int count = 20) =>
        Enumerable.Range(0, count).Select(i => new DedupeProgramme
        {
            Start = Now.AddMinutes((i * 60) + offsetMinutes),
            Stop = Now.AddMinutes(((i + 1) * 60) + offsetMinutes),
            Title = show(i).Title,
            SubTitle = show(i).Episode
        }).ToList();

    private static int? Percent(List<DedupeProgramme> a, List<DedupeProgramme> b, string name = "X", string other = "X") =>
        ScheduleCompare.Percent(a, b, name, other, Now);

    [Fact]
    public void SameSchedule_IsFullMatch_EvenAFewMinutesApart()
        => Assert.Equal(100, Percent(Guide(i => ("Show " + (char)('A' + i), null)), Guide(i => ("Show " + (char)('A' + i), null), 4)));

    [Fact]
    public void SameProgrammes_AtDifferentTimes_Match()
        => Assert.Equal(100, Percent(Guide(i => ("Show", "Story " + i + "x")), Guide(i => ("Show", "Story " + ((i + 7) % 20) + "x"), 25)));

    [Fact]
    public void NumberedEpisodes_WithoutTheSeries_SayNothing()
        => Assert.Null(Percent(Guide(i => ("Show", "Episode " + i)), Guide(i => ("Show", "Episode " + ((i + 3) % 20)))));

    [Fact]
    public void DifferentShows_DoNotMatch()
        => Assert.Equal(0, Percent(Guide(i => ("Alpha " + i, null)), Guide(i => ("Beta " + i, null))));

    [Fact]
    public void OneShowChannels_AreComparedByEpisode()
    {
        var ours = Guide(i => ("Homes Under the Hammer", "Series 3 Episode " + i));
        var theirs = Guide(i => ("Homes Under the Hammer", "Series 3 Episode " + (i + 100)));
        Assert.Equal(0, Percent(ours, theirs, "Homes Under the Hammer", "Homes Under Hammer"));
        Assert.Equal(100, Percent(ours, ours, "Homes Under the Hammer", "Homes Under Hammer"));
    }

    [Fact]
    public void OneShowChannels_WithoutEpisodes_SayNothing()
    {
        var guide = Guide(_ => ("World Poker Tour", null));
        Assert.Null(Percent(guide, guide, "The World Poker Tour", "World Poker Tour"));
    }

    [Fact]
    public void PartOne_IsNotPartTen()
        => Assert.Equal(0, Percent(Guide(_ => ("Drama", "Part 1")), Guide(_ => ("Drama", "Part 10"))));

    [Fact]
    public void TooLittleGuide_SaysNothing()
        => Assert.Null(Percent(Guide(i => ("A" + i, null), 0, 3), Guide(i => ("A" + i, null), 0, 3)));
}

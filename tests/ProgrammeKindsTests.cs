using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Shared.Guide;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests;

public class ProgrammeKindsTests
{
    [Theory]
    // Films on film channels, whatever else they are about
    [InlineData("24 Hour Movies", "Movies", "Rocky", "Drama,Sport", 125, true, false, 1976, "Movie")]
    [InlineData("Pluto TV Horror Films", "Movies", "Carnival of Souls", "Horror", 90, true, false, null, "Movie")]
    [InlineData("Film Hub", "Movies", "Some Western", "Western", 55, true, false, 1950, "Movie")]
    [InlineData("Film Hub", "Movies", "Making Of", "Drama", 15, true, false, 2020, "")]
    // Films elsewhere need a film's length and genre
    [InlineData("Classic Drama", "Entertainment", "Jane Eyre", "Drama", 110, true, false, 1970, "Movie")]
    [InlineData("Classic Drama", "Entertainment", "Jane Eyre", "", 110, true, false, 1970, "Movie")]
    [InlineData("Classic Drama", "Entertainment", "Short", "Drama", 30, true, false, 1970, "")]
    // One-offs that Plex calls "movie"
    [InlineData("5-Minute Crafts", "Lifestyle", "31 Clever Hacks", "", 120, true, false, 2021, "")]
    [InlineData("5-Minute Crafts", "Entertainment", "5-Minute Crafts: Best of", "Comedy", 120, true, false, 2021, "")]
    [InlineData("Tennis Channel", "Sports", "Final: Smith v Jones", "", 180, true, false, 2026, "Sports")]
    [InlineData("Tennis+", "Movies", "Final: Smith v Jones", "Drama", 180, true, false, 2026, "Sports")]
    [InlineData("Real Madrid TV", "Football", "Classic Match", "", 110, true, false, 2020, "Sports")]
    [InlineData("Mixed", "Entertainment", "Cup Final", "Soccer", 120, true, false, 2020, "Sports")]
    [InlineData("Comedy Hub", "Comedy", "Live at the Club", "Comedy,Stand-Up", 80, true, false, 2020, "")]
    // Placeholders that run for days aren't films, but long films are
    [InlineData("Afroland TV", "Entertainment", "Keeping Secrets", "Drama", 1410, true, false, 2020, "")]
    [InlineData("Film Hub", "Movies", "Keeping Secrets", "Drama", 7170, true, false, 2020, "")]
    [InlineData("Afroland TV", "Entertainment", "Keeping Secrets", "Drama", 120, true, false, 2020, "Movie")]
    [InlineData("Film Hub", "Movies", "Gone with the Wind", "Drama", 290, true, false, 1939, "Movie")]
    // Channels that run one maker's videos all day, and clips strung together
    [InlineData("Mythical 24/7", "Comedy", "Throwback Three", "Comedy", 205, true, false, 2023, "")]
    [InlineData("Mythical 24/7", "Comedy", "Another Special", "Comedy", 205, true, false, 2023, "")]
    [InlineData("Mythical", "Comedy", "Throwback Three", "Comedy", 205, true, false, 2023, "")]
    [InlineData("Movies 24/7", "Movies", "Rocky", "Drama", 125, true, false, 1976, "Movie")]
    // Documentaries and family shows aren't news or children's programmes
    [InlineData("Hoarders", "Reality", "Hoarders", "Documentary", 60, false, false, null, "")]
    [InlineData("Real Life", "Documentaries", "Hoarders", "Documentary,News", 60, false, true, null, "")]
    [InlineData("Family Hub", "Entertainment", "The Waltons", "Family,Drama", 60, false, true, null, "")]
    [InlineData("Hardcore Pawn", "Reality", "Hardcore Pawn", "Family", 30, false, true, null, "")]
    [InlineData("Hardcore Pawn", "Entertainment", "Hardcore Pawn", "Children", 30, false, true, null, "")]
    [InlineData("Mixed", "Entertainment", "Puppet Show", "Children", 30, false, true, null, "Kids")]
    // Talk shows filed under "News & Information" aren't news, but a news channel's programmes are
    [InlineData("Best of Dr. Phil", "Entertainment", "Dr. Phil", "News & Information", 49, false, true, null, "")]
    [InlineData("Best of Dr. Phil", "Entertainment", "Dr. Phil", "News and Information,News", 49, false, true, null, "")]
    [InlineData("Dr. Phil", "Daytime TV & Games", "Dr. Phil", "News", 49, false, true, null, "")]
    [InlineData("Sky News", "News", "The World", "News & Information", 60, false, false, null, "News")]
    [InlineData("Sky News", "News", "Paper Review", "", 30, false, false, null, "News")]
    [InlineData("Mixed", "Entertainment", "Evening News", "News", 30, false, false, null, "News")]
    [InlineData("Sky Sports News", "Sports", "Good Morning Sports Fans", "", 60, false, false, null, "Sports")]
    [InlineData("Toon Time", "Kids", "Cartoon", "Animation", 20, false, true, null, "Kids")]
    [InlineData("Kids Movies", "Kids", "Big Cartoon", "Animation", 85, true, false, 2001, "Movie,Kids")]
    public void PutsProgrammesInTheRightSection(
        string channel, string group, string title, string genres, double minutes, bool saysFilm, bool episode, int? year, string expected)
    {
        var facts = new ProgrammeFacts(title, genres.Split(',', StringSplitOptions.RemoveEmptyEntries), minutes, saysFilm, episode, year);
        var got = ProgrammeKinds.Categorise(channel, group, [facts])[0].Intersect(["Movie", "Sports", "News", "Kids"]);
        Assert.Equal(expected, string.Join(",", got));
    }

    [Fact]
    public void AChannelOfShortFilmsHasNoFilms()
    {
        var facts = Enumerable.Range(1, 6).Select(i => new ProgrammeFacts("Video " + i, ["Comedy"], i == 1 ? 120 : 20, true, false, 2020)).ToList();
        Assert.All(ProgrammeKinds.Categorise("Hacks", "Entertainment", facts), c => Assert.DoesNotContain("Movie", c));
    }

    [Theory]
    [InlineData("Films", 105, "Film")]
    [InlineData("Sport", 105, "Sports")]
    [InlineData("Documentaries", 60, "Documentaries")]
    public void UsesTheBbcsLabels(string label, double minutes, string expected)
    {
        var facts = new ProgrammeFacts("Something", [label], minutes, false, false);
        Assert.Equal([expected], ProgrammeKinds.Categorise("BBC Two", "Entertainment", [facts], new SectionWords("Film", "Sports", "News", "Children"), true)[0]);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Shared.LiveTvDedupe;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests;

/// <summary>One service listing the same channel twice, under two names.</summary>
public class OwnCopiesTests
{
    private readonly List<DedupeChannel> _channels = [];
    private readonly Dictionary<string, List<DedupeProgramme>> _guide = [];
    private readonly DedupeSettings _settings = new() { OwnCopies = true };

    [Theory]
    [InlineData("Pluto TV Action", "Pluto TV Action+")]
    [InlineData("Pluto TV Action 2", "Pluto TV Action+")]
    [InlineData("Pluto TV Action 2", "Pluto TV Action Plus")]
    [InlineData("Pluto TV Action", "Pluto TV Action")]
    public async Task TheSameScheduleTwice_IsListedOnce(string first, string second)
    {
        Add("a", first, "Film");
        Add("b", second, "Film");
        var skip = Assert.Single(await SkippedAsync());
        Assert.Equal(("b", first, "Pluto", "same schedule"), (skip.Key, skip.OtherName, skip.OtherSource, skip.MatchedBy));
    }

    [Theory]
    [InlineData("Pluto TV Action", "Pluto TV Drama")] // Nothing in common but the service's name.
    [InlineData("Real Crime", "Real Crime en Español")]
    [InlineData("Real Crime", "Real Crime (Español)")]
    [InlineData("ITV News London", "ITV News Wales")]
    public async Task OtherChannelsAndVersions_AreKept(string first, string second)
    {
        Add("a", first, "Film");
        Add("b", second, "Film");
        Assert.Empty(await SkippedAsync());
    }

    [Fact]
    public async Task OtherProgrammes_OrTheSameAnHourLater_AreKept()
    {
        Add("a", "Pluto TV Action", "Film");
        Add("b", "Pluto TV Action 2", "Other");
        Add("c", "Pluto TV Action +1", "Film", 60);
        Assert.Empty(await SkippedAsync());
    }

    [Fact]
    public async Task ChannelsWithoutAGuide_OrOneTitleAllDay_AreKept()
    {
        Add("a", "Poker", "Film");
        Add("b", "Poker 2", "Film");
        _guide["a"].Clear();
        Add("c", "News 1", "x");
        Add("d", "News 2", "x");
        _guide["c"].Concat(_guide["d"]).ToList().ForEach(p => p.Title = "Rolling Coverage");
        Assert.Empty(await SkippedAsync());
    }

    [Fact]
    public async Task TheCopyThatWorks_IsKept()
    {
        Add("a", "Pluto TV Action", "Film").Working = false;
        Add("b", "Pluto TV Action+", "Film");
        Assert.Equal("a", Assert.Single(await SkippedAsync()).Key);

        _channels[1].Working = false;
        Assert.Empty(await SkippedAsync());

        // Hidden from Jellyfin, so it can't stand in for the other one.
        _channels[0].Working = true;
        _channels[0].Published = false;
        Assert.Empty(await SkippedAsync());
    }

    [Fact]
    public async Task TheLists_Win()
    {
        Add("a", "Pluto TV Action", "Film");
        Add("b", "Pluto TV Action+", "Film");
        _settings.AlwaysKeep = "Pluto TV Action+";
        Assert.Equal("a", Assert.Single(await SkippedAsync()).Key);
        _settings.AlwaysKeep = "Pluto TV Action+\nPluto TV Action";
        Assert.Empty(await SkippedAsync());
        _settings.AlwaysKeep = string.Empty;
        _settings.AlwaysSkip = "Pluto TV Action";
        Assert.Equal("a", Assert.Single(await SkippedAsync()).Key);
    }

    [Fact]
    public async Task ThreeCopies_LeaveOne_AndItIsOffUnlessAskedFor()
    {
        Add("a", "Action", "Film");
        Add("b", "Action 2", "Film");
        Add("c", "Action+", "Film");
        Assert.Equal(["b", "c"], (await SkippedAsync()).Select(s => s.Key));
        _settings.OwnCopies = false;
        Assert.Empty(await SkippedAsync());
    }

    private DedupeChannel Add(string key, string name, string show, int offsetMinutes = 0)
    {
        var start = DateTimeOffset.UtcNow.AddHours(-2).AddMinutes(offsetMinutes);
        _guide[key] = Enumerable.Range(0, 14).Select(i => new DedupeProgramme
        {
            Start = start.AddMinutes(i * 100), Stop = start.AddMinutes((i + 1) * 100), Title = show + " " + (char)('A' + i) + " story"
        }).ToList();
        _channels.Add(new DedupeChannel { Key = key, Name = name, GuideIds = [key + "-id"], Working = true });
        return _channels[^1];
    }

    private async Task<List<DedupeSkip>> SkippedAsync()
    {
        var dedupe = new ChannelDedupe(
            "Pluto",
            Fake<IConfigurationManager>(m => m.Name == "GetConfiguration" ? new LiveTvOptions() : null),
            Fake<IApplicationPaths>(m => m.ReturnType == typeof(string) ? Path.GetTempPath() : null),
            Fake<IServiceProvider>(_ => null),
            Fake<IHttpClientFactory>(_ => null),
            NullLogger.Instance);
        var result = await dedupe.FindSkipsAsync(
            _channels, _settings, "own", (c, _) => Task.FromResult<IReadOnlyList<DedupeProgramme>>(_guide[c.Key]), CancellationToken.None);
        return result.Skipped;
    }

    private static T Fake<T>(Func<MethodInfo, object?> answer)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, DedupeOrderTests.Proxy>();
        ((DedupeOrderTests.Proxy)(object)proxy).Answer = (m, _) => answer(m);
        return proxy;
    }
}

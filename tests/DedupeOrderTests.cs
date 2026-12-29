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
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests;

/// <summary>Several plugins checking for duplicates against each other, with Jellyfin's channel lists always one step behind.</summary>
public sealed class DedupeOrderTests : IDisposable
{
    private const string PlutoFirst = "BBC\nPluto\nPlex";
    private const string PlexFirst = "BBC\nPlex\nPluto";

    private readonly string _data = Directory.CreateTempSubdirectory("dedupe").FullName;
    private readonly List<Side> _sides = [];
    private readonly Side _pluto;
    private readonly Side _plex;

    public DedupeOrderTests()
    {
        _pluto = Add("Pluto", "COPS", "Haunt TV", "Pluto Only");
        _plex = Add("Plex", "COPS", "HauntTV", "Plex Only");
    }

    public void Dispose() => Directory.Delete(_data, true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwappingThePriority_MovesTheDuplicates_WhicheverRefreshesFirst(bool plutoFirst)
    {
        await SettleAsync(PlutoFirst);
        Assert.Equal(["COPS", "Haunt TV", "Pluto Only"], _pluto.Listed);
        Assert.Equal(["Plex Only"], _plex.Listed);

        // Both settings pages saved, then one refresh each, Jellyfin's lists still being the old ones.
        Save(_pluto, PlexFirst);
        Save(_plex, PlexFirst);
        foreach (var side in plutoFirst ? new[] { _pluto, _plex } : new[] { _plex, _pluto })
        {
            await CheckAsync(side);
        }

        Assert.Equal(["Pluto Only"], _pluto.Listed);
        Assert.Equal(["COPS", "HauntTV", "Plex Only"], _plex.Listed);
    }

    [Fact]
    public async Task ListsThatDisagree_NeverLoseAChannel_AndSaySo()
    {
        await SettleAsync(PlutoFirst);
        Save(_pluto, PlexFirst);
        for (var i = 0; i < 4; i++)
        {
            await CheckAsync(i % 2 == 0 ? _pluto : _plex);
            Assert.Contains("COPS", _pluto.Listed.Concat(_plex.Listed));
        }

        Assert.Contains((await CheckAsync(_pluto)).Notes, n => n.Contains("same order", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewPluginTheOthersListsDontName_GivesWay_AndNothingIsLost(bool newOneFirst)
    {
        // Pluto and Plex were saved before the Samsung plugin existed; only Samsung's own list names all of them.
        await SettleAsync(PlutoFirst);
        var samsung = Add("Samsung", "COPS", "Plex Only", "Samsung Only");
        for (var i = 0; i < 3; i++)
        {
            foreach (var side in newOneFirst ? new[] { samsung, _pluto, _plex } : new[] { samsung, _plex, _pluto })
            {
                await CheckAsync(side);
                _sides.ForEach(s => s.InJellyfin = s.Listed.ToList());
            }
        }

        Assert.Equal(["COPS", "Haunt TV", "Pluto Only"], _pluto.Listed);
        Assert.Equal(["Plex Only"], _plex.Listed);
        Assert.Equal(["Samsung Only"], samsung.Listed);
        foreach (var side in _sides)
        {
            Assert.Empty((await CheckAsync(side)).Notes);
        }
    }

    [Fact]
    public async Task ACopyThatFailsOrIsOnTheAlwaysSkipList_DoesNotCount()
    {
        _plex.Channels[0].Working = false;
        _plex.Settings.AlwaysSkip = "HauntTV";
        await SettleAsync(PlexFirst);
        Assert.Equal(["COPS", "Haunt TV", "Pluto Only"], _pluto.Listed);
    }

    [Fact]
    public async Task AVersionThatDoesNotShareItsPriority_IsReadFromJellyfin()
    {
        await SettleAsync(PlexFirst);
        var file = Path.Combine(_data, "livetv-dedupe", "plex.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsObject();
        json.Remove("Priority");
        await File.WriteAllTextAsync(file, json.ToJsonString());
        await CheckAsync(_pluto);
        Assert.Equal(["Pluto Only"], _pluto.Listed);
    }

    private static void Save(Side side, string priority)
    {
        side.Settings.Priority = priority;
        side.Dedupe.PublishSettings(side.Settings);
    }

    private async Task SettleAsync(string priority)
    {
        _sides.ForEach(s => Save(s, priority));
        for (var i = 0; i < 3; i++)
        {
            foreach (var s in _sides)
            {
                await CheckAsync(s);
            }

            _sides.ForEach(s => s.InJellyfin = s.Listed.ToList());
        }
    }

    private static async Task<DedupeResult> CheckAsync(Side side)
    {
        side.Channels.ForEach(c => (c.Published, c.LeftOut) = (true, false));
        var result = await side.Dedupe.FindSkipsAsync(side.Channels, side.Settings, side.Name, null, CancellationToken.None);
        ChannelDedupe.Mark(side.Channels, result.Skipped);
        side.Dedupe.Publish(side.Channels, side.Name, side.Settings);
        return result;
    }

    private Side Add(string name, params string[] channels)
    {
        var side = new Side
        {
            Name = name,
            Channels = channels.Select(c => new DedupeChannel { Key = name + c, Name = c, GuideIds = [name + "-" + c], Working = true }).ToList(),
            InJellyfin = [.. channels],
        };
        var config = Fake<IConfigurationManager>((m, _) => m.Name == "GetConfiguration"
            ? new LiveTvOptions
            {
                TunerHosts = _sides.Select(s => new TunerHostInfo { Id = s.Name, Type = "m3u", FriendlyName = s.Name + " TV (plugin)", Url = "http://x/" + s.Name }).ToArray()
            }
            : null);
        var host = Fake<ITunerHost>((m, _) => m.Name switch
        {
            "get_Type" => "m3u",
            "get_Name" => "M3U",
            "GetChannels" => Task.FromResult(_sides.SelectMany(s => s.InJellyfin.Select(c => new ChannelInfo { Name = c, TunerHostId = s.Name, TunerChannelId = s.Name + "-" + c })).ToList()),
            _ => null
        });
        side.Dedupe = new ChannelDedupe(
            name,
            config,
            Fake<IApplicationPaths>((m, _) => m.ReturnType == typeof(string) ? _data : null),
            Fake<IServiceProvider>((_, _) => new[] { host }),
            Fake<IHttpClientFactory>((_, _) => null),
            NullLogger.Instance);
        _sides.Add(side);
        return side;
    }

    private static T Fake<T>(Func<MethodInfo, object?[]?, object?> answer)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, Proxy>();
        ((Proxy)(object)proxy).Answer = answer;
        return proxy;
    }

    private sealed class Side
    {
        public string Name { get; init; } = string.Empty;

        public List<DedupeChannel> Channels { get; init; } = [];

        public List<string> InJellyfin { get; set; } = [];

        public DedupeSettings Settings { get; } = new();

        public ChannelDedupe Dedupe { get; set; } = null!;

        public IEnumerable<string> Listed => Channels.Where(c => c.Published).Select(c => c.Name);
    }

    public class Proxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Answer { get; set; } = (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Answer(targetMethod!, args);
    }
}

#if !JELLYFIN_10_11
using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Shared.Guide;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests;

public class EndedProgrammesTests
{
    [Fact]
    public async Task Deletes_ended_programmes_in_batches_and_keeps_the_rest()
    {
        var (library, fake) = Fake.Create();
        fake.Items.AddRange(Enumerable.Range(0, 1200).Select(i => Programme(TimeSpan.FromMinutes(-61 - i))));
        var keep = new[] { Programme(TimeSpan.FromMinutes(-55)), Programme(TimeSpan.FromMinutes(10)), Programme(null) };
        fake.Items.AddRange(keep);
        string? said = null;

        var removed = await EndedProgrammes.ClearAsync(library, fake.Config, Fake.Path, NullLogger.Instance, m => said = m, CancellationToken.None);

        Assert.Equal(1200, removed);
        Assert.Equal(new[] { 500, 500, 200 }, fake.Batches);
        Assert.Equal(keep, fake.Items);
        Assert.StartsWith("Cleared 1200 ended programmes", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Leaves_other_tuners_programmes_alone()
    {
        var (library, fake) = Fake.Create();
        fake.Items.Add(Programme(TimeSpan.FromHours(-5)));
        var other = Programme(TimeSpan.FromHours(-5), Fake.OtherChannel);
        fake.Items.Add(other);

        Assert.Equal(1, await EndedProgrammes.ClearAsync(library, fake.Config, Fake.Path, NullLogger.Instance, null, CancellationToken.None));
        Assert.Equal([other], fake.Items);
    }

    [Theory]
    [InlineData("/NoSuchTuner/playlist.m3u")] // the plugin's tuner isn't in Live TV
    [InlineData("/Empty/playlist.m3u")] // its tuner has no channels yet
    public async Task Deletes_nothing_without_channels_of_its_own(string path)
    {
        var (library, fake) = Fake.Create();
        fake.Items.Add(Programme(TimeSpan.FromHours(-5)));
        Assert.Equal(0, await EndedProgrammes.ClearAsync(library, fake.Config, path, NullLogger.Instance, null, CancellationToken.None));
        Assert.Single(fake.Items);
        Assert.Empty(fake.Batches);
    }

    [Fact]
    public async Task Says_nothing_when_there_is_nothing_to_delete()
    {
        var (library, fake) = Fake.Create();
        Assert.Equal(0, await EndedProgrammes.ClearAsync(library, fake.Config, Fake.Path, NullLogger.Instance, _ => Assert.Fail("reported"), CancellationToken.None));
        Assert.Empty(fake.Batches);
    }

    [Fact]
    public async Task Stops_when_programmes_will_not_go()
    {
        var (library, fake) = Fake.Create();
        fake.Stuck = true;
        fake.Items.Add(Programme(TimeSpan.FromHours(-5)));
        await EndedProgrammes.ClearAsync(library, fake.Config, Fake.Path, NullLogger.Instance, null, CancellationToken.None);
        Assert.Single(fake.Batches);
    }

    [Fact]
    public async Task A_failed_delete_does_not_fail_the_refresh()
    {
        var (library, fake) = Fake.Create();
        fake.Fails = true;
        fake.Items.Add(Programme(TimeSpan.FromHours(-5)));
        Assert.Equal(0, await EndedProgrammes.ClearAsync(library, fake.Config, Fake.Path, NullLogger.Instance, null, CancellationToken.None));
    }

    [Fact]
    public async Task Can_be_cancelled()
    {
        var (library, fake) = Fake.Create();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => EndedProgrammes.ClearAsync(library, fake.Config, Fake.Path, NullLogger.Instance, null, new CancellationToken(true)));
    }

    private static LiveTvProgram Programme(TimeSpan? end, Guid? channel = null)
        => new() { Id = Guid.NewGuid(), ChannelId = channel ?? Fake.OwnChannel, EndDate = end is { } e ? DateTime.UtcNow + e : null };

    /// <summary>A library that only knows the two calls the clear-out makes.</summary>
    public class Fake : DispatchProxy
    {
        public const string Path = "/PlutoTV/playlist.m3u";

        public static readonly Guid OwnChannel = Guid.NewGuid();

        public static readonly Guid OtherChannel = Guid.NewGuid();

        // Real ids: what Jellyfin makes of these two tuner addresses.
        private static readonly BaseItem[] Channels =
        [
            new LiveTvChannel { Id = OwnChannel, ExternalId = "m3u_65a88277225d3d79c18dbb558c58bdc09e3ad4eb854311a09013a3d3b3035d67" },
            new LiveTvChannel { Id = OtherChannel, ExternalId = "m3u_91ad33cee40ed2f23e601afc5ee074a99e3ad4eb854311a09013a3d3b3035d67" }
        ];

        public List<BaseItem> Items { get; } = [];

        public IConfigurationManager Config { get; } = Settings.Create();

        public List<int> Batches { get; } = [];

        public bool Stuck { get; set; }

        public bool Fails { get; set; }

        public static (ILibraryManager Library, Fake Fake) Create()
        {
            var library = Create<ILibraryManager, Fake>();
            return (library, (Fake)(object)library);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(ILibraryManager.GetItemList):
                    var query = (InternalItemsQuery)args![0]!;
                    if (query.IncludeItemTypes[0] == BaseItemKind.LiveTvChannel)
                    {
                        return Channels;
                    }

                    Assert.NotEmpty(query.ChannelIds);
                    return Items.Where(i => i.EndDate <= query.MaxEndDate && query.ChannelIds.Contains(i.ChannelId)).Take(query.Limit!.Value).ToList();
                case nameof(ILibraryManager.DeleteItemsUnsafeFast):
                    Assert.False((bool)args![1]!);
                    if (Fails)
                    {
                        throw new InvalidOperationException("database is locked");
                    }

                    var gone = (IReadOnlyCollection<BaseItem>)args[0]!;
                    Batches.Add(gone.Count);
                    if (!Stuck)
                    {
                        Items.RemoveAll(gone.Contains);
                    }

                    return null;
                default:
                    throw new NotSupportedException(targetMethod.Name);
            }
        }
    }

    /// <summary>Live TV settings with three tuners.</summary>
    public class Settings : DispatchProxy
    {
        public static IConfigurationManager Create() => Create<IConfigurationManager, Settings>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => new LiveTvOptions
        {
            TunerHosts =
            [
                new TunerHostInfo { Type = "m3u", Url = "http://192.168.1.2:8096/PlutoTV/playlist.m3u?key=abc" },
                new TunerHostInfo { Type = "m3u", Url = "http://192.168.1.2:8096/PlexTV/playlist.m3u?key=abc" },
                new TunerHostInfo { Type = "m3u", Url = "http://192.168.1.2:8096/Empty/playlist.m3u?key=abc" }
            ]
        };
    }
}
#endif

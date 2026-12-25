#if !JELLYFIN_10_11
using System.Reflection;
using Jellyfin.Plugin.Shared.Guide;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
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

        var removed = await EndedProgrammes.ClearAsync(library, NullLogger.Instance, m => said = m, CancellationToken.None);

        Assert.Equal(1200, removed);
        Assert.Equal(new[] { 500, 500, 200 }, fake.Batches);
        Assert.Equal(keep, fake.Items);
        Assert.StartsWith("Cleared 1200 ended programmes", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Says_nothing_when_there_is_nothing_to_delete()
    {
        var (library, fake) = Fake.Create();
        Assert.Equal(0, await EndedProgrammes.ClearAsync(library, NullLogger.Instance, _ => Assert.Fail("reported"), CancellationToken.None));
        Assert.Empty(fake.Batches);
    }

    [Fact]
    public async Task Stops_when_programmes_will_not_go()
    {
        var (library, fake) = Fake.Create();
        fake.Stuck = true;
        fake.Items.Add(Programme(TimeSpan.FromHours(-5)));
        await EndedProgrammes.ClearAsync(library, NullLogger.Instance, null, CancellationToken.None);
        Assert.Single(fake.Batches);
    }

    [Fact]
    public async Task A_failed_delete_does_not_fail_the_refresh()
    {
        var (library, fake) = Fake.Create();
        fake.Fails = true;
        fake.Items.Add(Programme(TimeSpan.FromHours(-5)));
        Assert.Equal(0, await EndedProgrammes.ClearAsync(library, NullLogger.Instance, null, CancellationToken.None));
    }

    [Fact]
    public async Task Can_be_cancelled()
    {
        var (library, _) = Fake.Create();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => EndedProgrammes.ClearAsync(library, NullLogger.Instance, null, new CancellationToken(true)));
    }

    private static LiveTvProgram Programme(TimeSpan? end)
        => new() { Id = Guid.NewGuid(), EndDate = end is { } e ? DateTime.UtcNow + e : null };

    /// <summary>A library that only knows the two calls the clear-out makes.</summary>
    public class Fake : DispatchProxy
    {
        public List<BaseItem> Items { get; } = [];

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
                    return Items.Where(i => i.EndDate <= query.MaxEndDate).Take(query.Limit!.Value).ToList();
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
}
#endif

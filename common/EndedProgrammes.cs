// EndedProgrammes.cs - shared by tescophil's Live TV plugins (Pluto TV, Plex TV).
//
// Why it exists
// - At the end of a guide refresh Jellyfin deletes the programmes that are no longer in the guide, one at a time, each in
//   a database transaction of its own. With a few hundred channels that is thousands of programmes a day, and over an
//   hour of work on a Raspberry Pi 4.
// - Jellyfin can also delete items in bulk, which does the same work once for a whole batch. Clearing out the ended
//   programmes that way before the guide refresh leaves Jellyfin next to nothing to delete.
//
// What it removes: guide entries that ended more than an hour ago, from every tuner. Jellyfin's own refresh asks for the
// guide from an hour ago onwards, so it would delete the same ones. Recordings are separate items and are not touched.
//
// Jellyfin 12 only: on 10.11 the bulk delete also deletes the items' files, so there it is left to Jellyfin.

using System.Diagnostics;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Shared.Guide;

/// <summary>Clears ended programmes out of Jellyfin's guide in bulk.</summary>
public static class EndedProgrammes
{
    /// <summary>How many programmes are deleted at a time, so the database is never busy for long.</summary>
    public const int BatchSize = 500;

    /// <summary>How long after its end a programme is kept, the same as in Jellyfin's guide refresh.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromHours(1);

    /// <summary>Deletes the programmes that ended over an hour ago. A problem is logged, never thrown: Jellyfin's guide
    /// refresh deletes whatever is left.</summary>
    /// <param name="library">Jellyfin's library manager.</param>
    /// <param name="logger">Where to log.</param>
    /// <param name="report">Called with a message for the plugin's own activity log.</param>
    /// <param name="cancellationToken">Stops it between batches.</param>
    /// <returns>How many were deleted.</returns>
    public static async Task<int> ClearAsync(ILibraryManager library, ILogger logger, Action<string>? report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(library);
        var removed = 0;
#if !JELLYFIN_10_11
        var clock = Stopwatch.StartNew();
        var before = DateTime.UtcNow - Keep;
        var seen = new HashSet<Guid>();
#pragma warning disable CA1031 // Whatever goes wrong here, the channel refresh must finish.
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batch = library.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = [BaseItemKind.LiveTvProgram],
                        MaxEndDate = before,
                        Limit = BatchSize,
                        GroupByPresentationUniqueKey = false,
                        DtoOptions = new DtoOptions(false) { EnableImages = false }
                    })
                    .OfType<LiveTvProgram>()
                    .Where(p => p.EndDate <= before && seen.Add(p.Id)) // seen: never loop over ones that won't go
                    .ToList<BaseItem>();
                if (batch.Count == 0)
                {
                    break;
                }

                library.DeleteItemsUnsafeFast(batch);
                removed += batch.Count;
                // Lets anything waiting for the database in.
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not clear all ended programmes out of the guide; Jellyfin's guide refresh will do it");
        }
#pragma warning restore CA1031

        if (removed > 0)
        {
            logger.LogInformation("Cleared {Count} ended programmes out of the guide in {Seconds:0.0} seconds", removed, clock.Elapsed.TotalSeconds);
            report?.Invoke(FormattableString.Invariant($"Cleared {removed} ended programmes out of the guide in {clock.Elapsed.TotalSeconds:0.0} seconds"));
        }
#else
        await Task.CompletedTask.ConfigureAwait(false);
#endif
        return removed;
    }
}

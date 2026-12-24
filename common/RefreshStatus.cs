// RefreshStatus.cs - shared by tescophil's Live TV plugins (BBC, Pluto TV, Plex TV).
//
// What a plugin's settings page shows about its Refresh Channels task. It asks Jellyfin about the task rather than
// keeping track itself, so the page and Jellyfin's dashboard always agree on whether it runs and how far it is.

using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Shared.Tasks;

/// <summary>A refresh that is running.</summary>
/// <param name="Phase">What it is doing, in a few words.</param>
/// <param name="Progress">How far it is, 0 to 100, the same figure as on Jellyfin's dashboard.</param>
public sealed record RefreshStatus(string Phase, double Progress)
{
    /// <summary>The state of a scheduled task.</summary>
    /// <param name="tasks">Jellyfin's task manager.</param>
    /// <param name="key">The task's key.</param>
    /// <param name="phase">What the plugin is doing now, if it says.</param>
    /// <returns>The status, or null when the task isn't running.</returns>
    public static RefreshStatus? Of(ITaskManager tasks, string key, string? phase)
    {
        var worker = tasks.ScheduledTasks.FirstOrDefault(t => string.Equals(t.ScheduledTask.Key, key, StringComparison.Ordinal));
        if (worker == null || worker.State == TaskState.Idle)
        {
            return null;
        }

        var progress = Math.Clamp(worker.CurrentProgress ?? 0, 0, 100);
        return new RefreshStatus(
            worker.State == TaskState.Cancelling ? "Stopping" : !string.IsNullOrEmpty(phase) ? phase : progress > 0 ? "Finishing" : "Starting",
            progress);
    }
}

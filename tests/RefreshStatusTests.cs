using System;
using System.Reflection;
using Jellyfin.Plugin.Shared.Tasks;
using MediaBrowser.Model.Tasks;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests;

/// <summary>What the settings pages show about a refresh.</summary>
public class RefreshStatusTests
{
    [Theory]
    [InlineData(TaskState.Running, null, null, "Starting", 0)]
    [InlineData(TaskState.Running, 42.5, "Checking streams", "Checking streams", 42.5)]
    [InlineData(TaskState.Running, 100.0, "", "Finishing", 100)]
    [InlineData(TaskState.Cancelling, 42.5, "Checking streams", "Stopping", 42.5)]
    public void FollowsJellyfinsOwnTask(TaskState state, double? progress, string? phase, string shown, double percent) =>
        Assert.Equal(new RefreshStatus(shown, percent), RefreshStatus.Of(Tasks(state, progress), "Mine", phase));

    [Fact]
    public void NothingIsShownWhenTheTaskIsIdleOrUnknown()
    {
        // Even if the plugin still names a phase: what Jellyfin says counts.
        Assert.Null(RefreshStatus.Of(Tasks(TaskState.Idle, null), "Mine", "Checking streams"));
        Assert.Null(RefreshStatus.Of(Tasks(TaskState.Running, 5), "Other", null));
    }

    private static ITaskManager Tasks(TaskState state, double? progress)
    {
        var task = Fake<IScheduledTask>(m => m.Name == "get_Key" ? "Mine" : null);
        var worker = Fake<IScheduledTaskWorker>(m => m.Name switch
        {
            "get_ScheduledTask" => task,
            "get_State" => state,
            "get_CurrentProgress" => progress,
            _ => null
        });
        return Fake<ITaskManager>(m => m.Name == "get_ScheduledTasks" ? new[] { worker } : null);
    }

    private static T Fake<T>(Func<MethodInfo, object?> answer)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, Proxy>();
        ((Proxy)(object)proxy).Answer = answer;
        return proxy;
    }

    public class Proxy : DispatchProxy
    {
        public Func<MethodInfo, object?> Answer { get; set; } = _ => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Answer(targetMethod!);
    }
}

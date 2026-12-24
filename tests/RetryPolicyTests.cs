using System;
using Jellyfin.Plugin.Shared.LiveTvRetry;
using Xunit;

namespace Jellyfin.LiveTv.Shared.Tests;

public class RetryPolicyTests
{
    private static readonly DateTime _start = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FirstRetryIsCopiedAndTheAnswerNeverChanges()
    {
        var policy = new RetryPolicy();
        Assert.True(policy.Copy("a", "tv", false, _start, out var first));
        Assert.True(first);
        Assert.True(policy.Copy("a", "tv", false, _start.AddHours(5), out first));
        Assert.False(first);
    }

    [Fact]
    public void FailingAgainAtOnceIsReEncodedAndStaysSo()
    {
        var policy = new RetryPolicy();
        policy.Copy("a", "tv", false, _start, out _);
        Assert.False(policy.Copy("b", "tv", true, _start.AddSeconds(20), out _));
        Assert.False(policy.Copy("b", "tv", true, _start.AddMinutes(10), out _));
    }

    [Fact]
    public void FailingAgainAfterPlayingIsCopied()
    {
        var policy = new RetryPolicy();
        policy.Copy("a", "tv", false, _start, out _);
        policy.Copy("a", "tv", false, _start.AddMinutes(30), out _);
        Assert.True(policy.Copy("b", "tv", true, _start.AddMinutes(30), out _));
    }

    [Fact]
    public void BothOffWithoutARetryBeforeIsLeftAlone()
    {
        var policy = new RetryPolicy();
        policy.Copy("a", "tv", false, _start, out _);
        Assert.False(policy.Copy("b", "other", true, _start.AddMinutes(30), out _));
    }
}

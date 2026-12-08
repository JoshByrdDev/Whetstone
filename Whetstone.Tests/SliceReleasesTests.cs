using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>A slice's release outlives the request that asked for it, and a page can ask after it.</summary>
public class SliceReleasesTests
{
    [Fact]
    public async Task A_caller_that_stops_waiting_does_not_stop_the_release()
    {
        var gate = new TaskCompletionSource();
        var releases = new SliceReleases(async (_, _, _) => { await gate.Task; return new StewardReply("released"); });
        using var gone = new CancellationTokenSource();
        var asked = releases.ReleaseAsync("alpha", 3, null, gone.Token);
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);

        var s = Assert.Single(releases.For("alpha"));
        Assert.True(s.Running);
        Assert.Null(s.Answer);

        gate.SetResult();
        await releases.ReleaseAsync("alpha", 3, null).WaitAsync(TimeSpan.FromSeconds(5));
        s = Assert.Single(releases.For("alpha"));
        Assert.False(s.Running);
        Assert.Equal("released", s.Answer);
    }

    [Fact]
    public async Task A_second_press_joins_the_release_under_way()
    {
        var gate = new TaskCompletionSource();
        var started = 0;
        var releases = new SliceReleases(async (_, _, _) =>
        {
            Interlocked.Increment(ref started);
            await gate.Task;
            return new StewardReply("check-failed", "'tests' fails");
        });
        var one = releases.ReleaseAsync("alpha", 3, null);
        var two = releases.ReleaseAsync("alpha", 3, null);
        gate.SetResult();
        Assert.Equal("check-failed", (await one).Answer);
        Assert.Equal("check-failed", (await two).Answer);
        Assert.Equal(1, started);
        Assert.Empty(releases.For("bravo"));
        Assert.Equal("'tests' fails", Assert.Single(releases.For("alpha")).Why);
    }

    [Fact]
    public async Task An_error_is_an_answer_not_a_lost_release()
    {
        var releases = new SliceReleases((_, _, _) => throw new InvalidOperationException("boom"));
        var r = await releases.ReleaseAsync("alpha", 1, null);
        Assert.Equal("refused", r.Answer);
        Assert.Contains("boom", r.Why);
    }
}

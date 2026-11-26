using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// A bug a run found on another open ticket of the same base waits for that ticket to merge
/// (<see cref="TicketDependencyService.HoldForFinderAsync"/>), and a person putting the bug first
/// switches the hold off rather than leaving the two waiting on each other.
/// </summary>
public class FoundBugHoldTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<DashboardDbContext> _options;

    public FoundBugHoldTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        _options = new DbContextOptionsBuilder<DashboardDbContext>().UseSqlite(_conn).Options;
        using var ctx = new DashboardDbContext(_options);
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private DashboardDbContext NewCtx() => new(_options);

    private static async Task<Ticket> Seed(DashboardDbContext ctx, TicketPhase phase,
        string project = "alpha", TicketTrack track = TicketTrack.Delivery, int? foundOn = null)
    {
        var t = new Ticket
        {
            ProjectKey = project, Title = "t", Phase = phase, Track = track, FoundOn = foundOn,
            UpdatedAt = DateTime.UtcNow,
        };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t;
    }

    [Fact]
    public async Task A_bug_found_on_an_open_ticket_of_the_same_base_waits_for_it()
    {
        using var ctx = NewCtx();
        var finder = await Seed(ctx, TicketPhase.QaTesting);
        var bug = await Seed(ctx, TicketPhase.NeedsSpeculation, foundOn: finder.Id);
        var deps = new TicketDependencyService(ctx);

        var hold = await deps.HoldForFinderAsync(bug, finder, "slice/07-x", "slice/07-x");

        Assert.NotNull(hold);
        Assert.Equal(DependencyOrigin.FoundOn, hold!.Origin);
        Assert.Contains(bug.Id, await deps.BlockedTicketIdsAsync(new[] { bug.Id }));
        Assert.Contains(finder.Id, await deps.WaitedOnTicketIdsAsync(new[] { finder, bug }));
    }

    [Fact]
    public async Task The_hold_lifts_when_the_finder_is_done()
    {
        using var ctx = NewCtx();
        var finder = await Seed(ctx, TicketPhase.QaTesting);
        var bug = await Seed(ctx, TicketPhase.NeedsSpeculation, foundOn: finder.Id);
        var deps = new TicketDependencyService(ctx);
        await deps.HoldForFinderAsync(bug, finder, null, null);

        finder.Phase = TicketPhase.Done;
        await ctx.SaveChangesAsync();

        Assert.Empty(await deps.BlockedTicketIdsAsync(new[] { bug.Id }));
    }

    [Theory]
    [InlineData("slice/07-x", null)]          // the bug went to the project's base: the finder never rebases onto it
    [InlineData(null, "slice/07-x")]
    [InlineData("slice/07-x", "slice/08-y")]
    public void A_bug_on_another_base_does_not_wait(string? bugBase, string? finderBase)
    {
        var finder = new Ticket { Id = 1, ProjectKey = "alpha", Phase = TicketPhase.QaTesting };
        var bug = new Ticket { Id = 2, ProjectKey = "alpha", Phase = TicketPhase.NeedsSpeculation, FoundOn = 1 };
        Assert.False(TicketDependencyService.HoldsForFinder(bug, finder, bugBase, finderBase));
    }

    [Fact]
    public void A_bug_found_on_a_done_ticket_or_off_the_delivery_track_does_not_wait()
    {
        var bug = new Ticket { Id = 2, ProjectKey = "alpha", Phase = TicketPhase.NeedsSpeculation, FoundOn = 1 };
        Assert.False(TicketDependencyService.HoldsForFinder(bug,
            new Ticket { Id = 1, ProjectKey = "alpha", Phase = TicketPhase.Done }, null, null));
        Assert.False(TicketDependencyService.HoldsForFinder(bug,
            new Ticket { Id = 1, ProjectKey = "alpha", Phase = TicketPhase.QaTesting, Track = TicketTrack.Discovery }, null, null));
        Assert.True(TicketDependencyService.HoldsForFinder(bug,
            new Ticket { Id = 1, ProjectKey = "alpha", Phase = TicketPhase.QaTesting }, null, null));
    }

    [Fact]
    public async Task Putting_the_bug_first_switches_the_hold_off_instead_of_deadlocking()
    {
        using var ctx = NewCtx();
        var finder = await Seed(ctx, TicketPhase.Blocked);
        var bug = await Seed(ctx, TicketPhase.NeedsSpeculation, foundOn: finder.Id);
        var deps = new TicketDependencyService(ctx);
        var hold = await deps.HoldForFinderAsync(bug, finder, null, null);

        // The owner decides the finder needs the bug's fix first.
        await deps.AddLocalAsync(finder.Id, null, bug.Id, "needs this fix");

        using var read = NewCtx();
        Assert.False((await read.TicketDependencies.SingleAsync(d => d.Id == hold!.Id)).Override);
        var reader = new TicketDependencyService(read);
        Assert.Empty(await reader.BlockedTicketIdsAsync(new[] { bug.Id }));
        Assert.Contains(finder.Id, await reader.BlockedTicketIdsAsync(new[] { finder.Id }));
    }

    [Fact]
    public async Task Holding_twice_records_one_row()
    {
        using var ctx = NewCtx();
        var finder = await Seed(ctx, TicketPhase.QaTesting);
        var bug = await Seed(ctx, TicketPhase.NeedsSpeculation, foundOn: finder.Id);
        var deps = new TicketDependencyService(ctx);
        await deps.HoldForFinderAsync(bug, finder, null, null);
        await deps.HoldForFinderAsync(bug, finder, null, null);
        Assert.Equal(1, await ctx.TicketDependencies.CountAsync());
    }
}

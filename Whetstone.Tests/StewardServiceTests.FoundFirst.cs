using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// A ticket found on another waits for its finder to merge. When the finder's merge is held for the
/// very thing the found ticket fixes, the two wait on each other; the steward may lift the board's
/// own hold, and nothing else - not a wait a person added, not while the finder could merge alone.
/// </summary>
public partial class StewardServiceTests
{
    private const string WhyFirst =
        "#1's merge check fails in a test it does not touch, and this ticket is the fix for that test.";

    /// <summary>A finder at review and a ticket found on it, held for it the way the board files one; returns (finder, found, hold).</summary>
    private async Task<(int Finder, int Found, int Hold)> FoundOnAFinder(bool checkFailed = true)
    {
        var finder = await AtReview();
        await using var ctx = NewCtx();
        var found = new Ticket { ProjectKey = "alpha", Title = "A test fails", Phase = TicketPhase.NeedsSpeculation, FoundOn = finder };
        ctx.Tickets.Add(found);
        await ctx.SaveChangesAsync();
        var f = await ctx.Tickets.FirstAsync(t => t.Id == finder);
        var hold = await new TicketDependencyService(ctx).HoldForFinderAsync(found, f, "main", "main");
        if (checkFailed)
            ctx.StewardEntries.Add(new StewardEntry
            {
                ProjectKey = "alpha", Kind = StewardEntryKind.Call, TicketId = finder,
                Text = "Merge check failed at abc123: 'test' on: promo.test.ts > AC2",
            });
        await ctx.SaveChangesAsync();
        return (finder, found.Id, hold!.Id);
    }

    private TicketDependency Dep(int id) { using var ctx = NewCtx(); return ctx.TicketDependencies.AsNoTracking().First(d => d.Id == id); }

    [Fact]
    public async Task A_found_ticket_whose_finder_needs_it_first_is_put_ahead()
    {
        var (finder, found, hold) = await FoundOnAFinder();
        await Begin();
        var r = await In(s => s.PutFoundFirstAsync("alpha", found, WhyFirst));
        Assert.Equal("put-first", r.Answer);
        // Switched off, not deleted: it reads as overruled, as a person putting it first does.
        Assert.False(Dep(hold).Override);
        Assert.Contains(Entries(), e => e.Kind == StewardEntryKind.Call && e.TicketId == found && e.Text.Contains($"ahead of #{finder}"));
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(finder)).Phase);
    }

    [Fact]
    public async Task A_finder_whose_merge_has_not_failed_keeps_its_found_ticket_waiting()
    {
        var (_, found, hold) = await FoundOnAFinder(checkFailed: false);
        await Begin();
        Assert.Equal("refused", (await In(s => s.PutFoundFirstAsync("alpha", found, WhyFirst))).Answer);
        Assert.NotEqual(false, Dep(hold).Override);
    }

    [Fact]
    public async Task Only_the_boards_own_found_on_hold_is_lifted()
    {
        var (finder, found, hold) = await FoundOnAFinder();
        await using (var ctx = NewCtx())
        {
            var d = await ctx.TicketDependencies.FirstAsync(x => x.Id == hold);
            d.Origin = DependencyOrigin.Local;   // a person's wait
            await ctx.SaveChangesAsync();
        }
        await Begin();
        Assert.Equal("not-waiting", (await In(s => s.PutFoundFirstAsync("alpha", found, WhyFirst))).Answer);
        Assert.NotEqual(false, Dep(hold).Override);
        // And the finder itself was found on nothing.
        Assert.Equal("refused", (await In(s => s.PutFoundFirstAsync("alpha", finder, WhyFirst))).Answer);
    }

    [Fact]
    public async Task Putting_a_found_ticket_first_needs_a_run_a_reason_and_changes_nothing_in_propose()
    {
        var (_, found, hold) = await FoundOnAFinder();
        Assert.Equal("no-run", (await In(s => s.PutFoundFirstAsync("alpha", found, WhyFirst))).Answer);
        await Begin();
        Assert.Equal("bad-request", (await In(s => s.PutFoundFirstAsync("alpha", found, "flaky"))).Answer);
        Configure("propose");
        Assert.Equal("proposed", (await In(s => s.PutFoundFirstAsync("alpha", found, WhyFirst))).Answer);
        Assert.NotEqual(false, Dep(hold).Override);
    }
}

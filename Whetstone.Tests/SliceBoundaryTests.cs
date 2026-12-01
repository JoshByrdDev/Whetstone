using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// docs/slice-branches.md, section 8: nothing of another project is in a slice, waits on one of its
/// tickets or is waited on by one - and two tickets of no slice are left as they always were.
/// </summary>
public class SliceBoundaryTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<DashboardDbContext> _options;

    public SliceBoundaryTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        _options = new DbContextOptionsBuilder<DashboardDbContext>().UseSqlite(_conn).Options;
        using var ctx = new DashboardDbContext(_options);
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private DashboardDbContext NewCtx() => new(_options);

    private async Task<int> Seed(string project, int? unit = null, string? issueKey = null)
    {
        await using var ctx = NewCtx();
        var t = new Ticket
        {
            ProjectKey = project, Title = issueKey is null ? "A ticket" : null, IssueKey = issueKey,
            Phase = TicketPhase.NeedsImplementation, PlanUnit = unit,
        };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t.Id;
    }

    private async Task Over(string project, int unit, bool released)
    {
        await using var ctx = NewCtx();
        ctx.StewardUnits.Add(new StewardUnit
        {
            ProjectKey = project, Unit = unit,
            ReleasedAt = released ? DateTime.UtcNow : null, AbandonedAt = released ? null : DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task<TicketDependency?> Add(int waiting, int? blocker, string? key = null)
    {
        await using var ctx = NewCtx();
        return await new TicketDependencyService(ctx).AddLocalAsync(waiting, key, blocker, null);
    }

    private async Task<string> Refused(int waiting, int? blocker, string? key = null)
    {
        var e = await Assert.ThrowsAsync<ArgumentException>(() => Add(waiting, blocker, key));
        await using var ctx = NewCtx();
        Assert.Empty(ctx.TicketDependencies);
        return e.Message;
    }

    [Fact]
    public async Task A_ticket_of_a_slice_does_not_wait_on_another_projects_ticket_or_the_other_way_round()
    {
        var inSlice = await Seed("alpha", unit: 1);
        var other = await Seed("bravo");
        Assert.Contains("alpha's slice 1", await Refused(inSlice, other));
        Assert.Contains("alpha's slice 1", await Refused(other, inSlice));
    }

    [Fact]
    public async Task A_blocker_named_by_issue_key_is_held_to_it_when_the_key_is_another_projects_ticket()
    {
        var inSlice = await Seed("alpha", unit: 1);
        await Seed("bravo", issueKey: "PROJ-123");
        Assert.Contains("is bravo's", await Refused(inSlice, null, "proj-123"));
        // An issue nobody has a ticket for is the tracker's to say, not another project's here.
        Assert.NotNull(await Add(inSlice, null, "PROJ-999"));
    }

    [Fact]
    public async Task Tickets_of_one_project_and_tickets_of_no_open_slice_wait_on_each_other_as_before()
    {
        var one = await Seed("alpha", unit: 1);
        Assert.NotNull(await Add(one, await Seed("alpha", unit: 2)));
        Assert.NotNull(await Add(one, await Seed("alpha")));

        Assert.NotNull(await Add(await Seed("alpha"), await Seed("bravo")));

        await Over("alpha", 8, released: true);
        await Over("alpha", 9, released: false);
        Assert.NotNull(await Add(await Seed("bravo"), await Seed("alpha", unit: 8)));
        Assert.NotNull(await Add(await Seed("bravo"), await Seed("alpha", unit: 9)));
        // Another project's slice of the same number being over says nothing about this one.
        await Over("bravo", 1, released: true);
        var theirs = await Seed("bravo");
        await Assert.ThrowsAsync<ArgumentException>(() => Add(one, theirs));
    }

    [Fact]
    public async Task One_already_recorded_is_switched_off_but_not_back_on_and_names_the_other_project()
    {
        var inSlice = await Seed("alpha", unit: 1);
        var other = await Seed("bravo");
        int depId;
        await using (var ctx = NewCtx())
        {
            var d = new TicketDependency { TicketId = inSlice, BlockerTicketId = other, Origin = DependencyOrigin.Local };
            ctx.TicketDependencies.Add(d);
            await ctx.SaveChangesAsync();
            depId = d.Id;
        }

        await using var db = NewCtx();
        var deps = new TicketDependencyService(db);
        Assert.Equal("bravo", (await deps.ResolveAsync(new[] { inSlice }))[inSlice].Single().OtherProject);
        Assert.True(await deps.SetOverrideAsync(depId, false, "not this slice's"));
        await Assert.ThrowsAsync<ArgumentException>(() => deps.SetOverrideAsync(depId, true, null));
        await Assert.ThrowsAsync<ArgumentException>(() => deps.SetOverrideAsync(depId, null, null));
        Assert.Empty(await deps.BlockedTicketIdsAsync(new[] { inSlice }));
    }

    [Fact]
    public async Task A_tracker_link_follows_the_tracker_whatever_project_it_names()
    {
        var inSlice = await Seed("alpha", unit: 1);
        await Seed("bravo", issueKey: "PROJ-123");
        await using var db = NewCtx();
        var d = new TicketDependency { TicketId = inSlice, BlockerIssueKey = "PROJ-123", Origin = DependencyOrigin.Tracker, Override = false };
        db.TicketDependencies.Add(d);
        await db.SaveChangesAsync();
        var deps = new TicketDependencyService(db);
        Assert.True(await deps.SetOverrideAsync(d.Id, null, null));
        await Assert.ThrowsAsync<ArgumentException>(() => deps.SetOverrideAsync(d.Id, true, null));
    }

    private async Task<Ticket?> Move(int id, string to)
    {
        await using var ctx = NewCtx();
        return await new TicketService(ctx).UpdateAsync(id, null, null, null, null, null, to);
    }

    [Fact]
    public async Task A_ticket_of_a_slice_is_not_moved_to_another_project()
    {
        var id = await Seed("alpha", unit: 1);
        Assert.Contains("slice 1", (await Assert.ThrowsAsync<ArgumentException>(() => Move(id, "bravo"))).Message);
        Assert.Equal("alpha", (await Move(id, "alpha"))!.ProjectKey);
        Assert.Equal("bravo", (await Move(await Seed("alpha"), "bravo"))!.ProjectKey);
    }

    [Fact]
    public async Task A_ticket_a_slice_waits_on_is_not_moved_out_from_under_it()
    {
        var inSlice = await Seed("alpha", unit: 1);
        var blocker = await Seed("alpha");
        var dep = (await Add(inSlice, blocker))!;
        Assert.Contains("Switch that dependency off", (await Assert.ThrowsAsync<ArgumentException>(() => Move(blocker, "bravo"))).Message);

        await using (var ctx = NewCtx()) await new TicketDependencyService(ctx).SetOverrideAsync(dep.Id, false, null);
        Assert.Equal("bravo", (await Move(blocker, "bravo"))!.ProjectKey);
    }
}

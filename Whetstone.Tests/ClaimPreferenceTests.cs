using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// The claim's two soft preferences (ClaimPreferences): a machine takes another machine's fresh
/// ticket last, and a slice ticket whose plan collides with an unmerged sibling is started last.
/// Both reorder and never refuse: with nothing else workable, the ticket put last is still taken.
/// </summary>
public class ClaimPreferenceTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<DashboardDbContext> _options;
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    public ClaimPreferenceTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        _options = new DbContextOptionsBuilder<DashboardDbContext>().UseSqlite(_conn).Options;
        using var ctx = new DashboardDbContext(_options);
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private DashboardDbContext NewCtx() => new(_options);

    private static bool AllSkillsExist(string project, string skill) => true;

    private async Task<int> Ticket(TicketPhase phase, DateTime updated, int? unit = null, string title = "t")
    {
        await using var ctx = NewCtx();
        var t = new Ticket
        {
            ProjectKey = "alpha", Title = title, Phase = phase, PlanUnit = unit,
            CreatedAt = updated, UpdatedAt = updated,
        };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t.Id;
    }

    private async Task Run(int ticketId, string? host, DateTime ended, TicketPhase phase = TicketPhase.Implementing,
        string? changedFilesJson = null)
    {
        await using var ctx = NewCtx();
        ctx.CycleRuns.Add(new CycleRun
        {
            TicketId = ticketId, ProjectKey = "alpha", Phase = phase, Skill = "implement",
            StartedAt = ended.AddMinutes(-10), EndedAt = ended, DurationSeconds = 600,
            Host = host, ChangedFilesJson = changedFilesJson,
        });
        await ctx.SaveChangesAsync();
    }

    private async Task Plan(int ticketId, string text)
    {
        await using var ctx = NewCtx();
        ctx.WorkItems.Add(new WorkItem { TicketId = ticketId, Text = text, CreatedAt = Now });
        await ctx.SaveChangesAsync();
    }

    private async Task<int?> Claim(string place, TimeSpan? grace = null, bool deferOverlap = true)
    {
        await using var ctx = NewCtx();
        var r = await new TicketService(ctx).ClaimNextAsync(null, AllSkillsExist,
            prefer: new ClaimPreferences(place, grace ?? TimeSpan.FromMinutes(15), deferOverlap, Now));
        return r?.Ticket.Id;
    }

    // ---- the rules themselves ----

    [Fact]
    public void A_ticket_that_ran_only_elsewhere_and_recently_is_left_for_that_machine()
    {
        var h = new ClaimAffinity.History(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bravo-host" }, Now.AddMinutes(-5));
        Assert.True(ClaimAffinity.Elsewhere(h, "@board", TimeSpan.FromMinutes(15), Now));
        Assert.False(ClaimAffinity.Elsewhere(h, "BRAVO-HOST", TimeSpan.FromMinutes(15), Now));   // names are matched without case
        Assert.False(ClaimAffinity.Elsewhere(h, "@board", TimeSpan.FromMinutes(15), Now.AddMinutes(11)));   // past the grace: anybody's
        Assert.False(ClaimAffinity.Elsewhere(h, "@board", TimeSpan.Zero, Now));   // switched off
        Assert.False(ClaimAffinity.Elsewhere(null, "@board", TimeSpan.FromMinutes(15), Now));   // never ran
    }

    [Fact]
    public void Plan_paths_leave_out_tests_lockfiles_barrels_and_migration_metadata()
    {
        var text = "Change `packages/core/src/billing.ts` and its test `packages/core/src/billing.test.ts`; "
                 + "re-export from packages/core/src/index.ts, regenerate db/migrations/meta/0012_snapshot.json, "
                 + "touch package.json and pnpm-lock.yaml, and update apps/web/app/page.tsx. Also notes.md.";
        var paths = SliceOverlap.PathsIn(text).ToHashSet();
        Assert.Equal(new HashSet<string> { "packages/core/src/billing.ts", "apps/web/app/page.tsx" }, paths);
    }

    [Fact]
    public void Changed_files_json_is_read_and_a_bad_one_is_empty()
    {
        Assert.Equal(new[] { "src/a.ts" }, SliceOverlap.PathsInChangedJson("[\"src/a.ts\",\"src/a.test.ts\"]"));
        Assert.Empty(SliceOverlap.PathsInChangedJson("not json"));
        Assert.Empty(SliceOverlap.PathsInChangedJson(null));
    }

    // ---- affinity, through the claim ----

    [Fact]
    public async Task A_machine_takes_its_own_ticket_before_another_machines_fresh_one()
    {
        // The other machine's ticket is further along, so the old order would take it first.
        var theirs = await Ticket(TicketPhase.NeedsQa, Now.AddHours(-2));
        var mine = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-1));
        await Run(theirs, "bravo-host", Now.AddMinutes(-3));
        await Run(mine, "@board", Now.AddMinutes(-3));

        Assert.Equal(mine, await Claim("@board"));
        Assert.Equal(theirs, await Claim("bravo-host"));
    }

    [Fact]
    public async Task Another_machines_ticket_is_still_taken_when_nothing_else_is_workable()
    {
        var theirs = await Ticket(TicketPhase.NeedsQa, Now.AddHours(-2));
        await Run(theirs, "bravo-host", Now.AddMinutes(-3));

        Assert.Equal(theirs, await Claim("@board"));
    }

    [Fact]
    public async Task Past_the_grace_a_ticket_is_anybodys_and_progress_decides_again()
    {
        var theirs = await Ticket(TicketPhase.NeedsQa, Now.AddHours(-2));
        var fresh = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-1));
        await Run(theirs, "bravo-host", Now.AddMinutes(-40));

        Assert.Equal(theirs, await Claim("@board"));
        _ = fresh;
    }

    [Fact]
    public async Task A_ticket_that_has_run_here_before_is_not_held_back_by_runs_elsewhere()
    {
        var shared = await Ticket(TicketPhase.NeedsQa, Now.AddHours(-2));
        var fresh = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-1));
        await Run(shared, "@board", Now.AddHours(-3));
        await Run(shared, "bravo-host", Now.AddMinutes(-2));

        Assert.Equal(shared, await Claim("@board"));
        _ = fresh;
    }

    [Fact]
    public async Task Priority_still_outranks_affinity()
    {
        var theirs = await Ticket(TicketPhase.NeedsQa, Now.AddHours(-2));
        await using (var ctx = NewCtx())
        {
            var t = await ctx.Tickets.FindAsync(theirs);
            t!.Priority = TicketPriority.High;
            await ctx.SaveChangesAsync();
        }
        await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-1));
        await Run(theirs, "bravo-host", Now.AddMinutes(-3));

        Assert.Equal(theirs, await Claim("@board"));
    }

    // ---- slice overlap, through the claim ----

    [Fact]
    public async Task A_slice_ticket_whose_plan_collides_with_an_unmerged_sibling_starts_last()
    {
        // In review: unmerged, and not workable, so every claim below is between the other two.
        var sibling = await Ticket(TicketPhase.NeedsReview, Now.AddHours(-5), unit: 7);
        await Run(sibling, "@board", Now.AddHours(-4), changedFilesJson: "[\"packages/core/src/billing.ts\"]");

        // Older, so it would be first between the two that need implementing.
        var colliding = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-3), unit: 7);
        await Plan(colliding, "Add the refund rule to `packages/core/src/billing.ts`.");
        var clear = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-2), unit: 7);
        await Plan(clear, "New screen in `apps/web/app/refunds/page.tsx`.");

        // The colliding one is older, so it would have been first; the clear one goes instead. (That
        // the colliding one is still taken once it is alone is the "nothing else workable" test.)
        Assert.Equal(clear, await Claim("@board"));
        _ = colliding;
    }

    [Fact]
    public async Task A_siblings_plan_counts_as_well_as_what_it_has_changed()
    {
        var sibling = await Ticket(TicketPhase.Blocked, Now.AddHours(-5), unit: 7);
        await Run(sibling, "@board", Now.AddHours(-4));
        await Plan(sibling, "Rework `packages/core/src/billing.ts`.");

        var colliding = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-3), unit: 7);
        await Plan(colliding, "Touch packages/core/src/billing.ts too.");
        var clear = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-2), unit: 7);

        Assert.Equal(clear, await Claim("@board"));
    }

    [Fact]
    public async Task Overlap_in_another_slice_a_merged_sibling_or_only_tests_holds_nothing()
    {
        var otherSlice = await Ticket(TicketPhase.Blocked, Now.AddHours(-5), unit: 8);
        await Run(otherSlice, "@board", Now.AddHours(-4), changedFilesJson: "[\"packages/core/src/billing.ts\"]");
        var merged = await Ticket(TicketPhase.Done, Now.AddHours(-5), unit: 7);
        await Run(merged, "@board", Now.AddHours(-4), changedFilesJson: "[\"packages/core/src/billing.ts\"]");
        var testsOnly = await Ticket(TicketPhase.Blocked, Now.AddHours(-5), unit: 7);
        await Run(testsOnly, "@board", Now.AddHours(-4), changedFilesJson: "[\"packages/core/src/billing.test.ts\"]");

        var first = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-3), unit: 7);
        await Plan(first, "Change packages/core/src/billing.ts and packages/core/src/billing.test.ts.");
        await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-2), unit: 7);

        Assert.Equal(first, await Claim("@board"));
    }

    [Fact]
    public async Task A_ticket_that_has_already_implemented_is_not_held()
    {
        var sibling = await Ticket(TicketPhase.NeedsReview, Now.AddHours(-5), unit: 7);
        await Run(sibling, "@board", Now.AddHours(-4), changedFilesJson: "[\"packages/core/src/billing.ts\"]");

        // Sent back: it already has code on its branch, so holding it only delays it.
        var sentBack = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-3), unit: 7);
        await Run(sentBack, "@board", Now.AddHours(-3), changedFilesJson: "[\"packages/core/src/billing.ts\"]");
        await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-2), unit: 7);

        Assert.Equal(sentBack, await Claim("@board"));
    }

    [Fact]
    public async Task A_colliding_ticket_is_still_started_when_nothing_else_is_workable_and_off_means_off()
    {
        var sibling = await Ticket(TicketPhase.Blocked, Now.AddHours(-5), unit: 7);
        await Run(sibling, "@board", Now.AddHours(-4), changedFilesJson: "[\"packages/core/src/billing.ts\"]");
        var colliding = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-3), unit: 7);
        await Plan(colliding, "packages/core/src/billing.ts");

        Assert.Equal(colliding, await Claim("@board"));
    }

    [Fact]
    public async Task With_overlap_deferral_switched_off_the_old_order_stands()
    {
        var sibling = await Ticket(TicketPhase.Blocked, Now.AddHours(-5), unit: 7);
        await Run(sibling, "@board", Now.AddHours(-4), changedFilesJson: "[\"packages/core/src/billing.ts\"]");
        var colliding = await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-3), unit: 7);
        await Plan(colliding, "packages/core/src/billing.ts");
        await Ticket(TicketPhase.NeedsImplementation, Now.AddHours(-2), unit: 7);

        Assert.Equal(colliding, await Claim("@board", deferOverlap: false));
    }
}

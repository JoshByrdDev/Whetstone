using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// The limits on a project's steward, which are the whole reason it is code and not a prompt.
/// <para>
/// Everything pinned here is a thing the steward is refused, or a thing it is only allowed inside
/// a boundary: the mode its owner set, a run it has opened, a slice its owner agreed,
/// the counts it may not pass, and what a merge has to prove first. The judgment about WHAT to
/// file or merge is the agent's and is not tested here; that it cannot do either outside these
/// lines is.
/// </para>
/// </summary>
public partial class StewardServiceTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<DashboardDbContext> _options;
    private readonly string _dataRoot;
    private readonly FakeGit _git = new();
    private TimeSpan _minGap = TimeSpan.Zero;

    public StewardServiceTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        _options = new DbContextOptionsBuilder<DashboardDbContext>().UseSqlite(_conn).Options;
        using var ctx = new DashboardDbContext(_options);
        ctx.Database.EnsureCreated();

        _dataRoot = Path.Combine(Path.GetTempPath(), "whetstone-stw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_dataRoot, "projects", "alpha"));
        Configure("full");
    }

    public void Dispose()
    {
        _conn.Dispose();
        try { Directory.Delete(_dataRoot, recursive: true); } catch { /* temp dir */ }
    }

    private void Configure(string mode, string steward = """
        "limits": { "createdPerDay": 2, "openAtOnce": 3, "sendBacksPerTicket": 1 },
        "slices": "docs/units",
        "neverMerge": ["infra/"]
        """)
    {
        var paths = new DashboardPaths(_dataRoot);
        File.WriteAllText(paths.ProjectConfigDefaults("alpha"),
            $$"""{ "displayName": "Alpha", "projectPath": "C:/Repos/Alpha", "mergeInsteadOfPr": true, "steward": { {{steward}} } }""");
        File.WriteAllText(paths.ProjectConfig("alpha"), $$"""{ "stewardMode": "{{mode}}" }""");
    }

    private DashboardDbContext NewCtx() => new(_options);

    private StewardService Steward(DashboardDbContext ctx, IStewardProjectFlags? flags = null)
    {
        var registry = new ProjectRegistry(new DashboardPaths(_dataRoot));
        var leases = new ResourceLeaseService(ctx, registry);
        var deps = new TicketDependencyService(ctx);
        // No gap between runs here: these tests are about what a run may do, and one that had to
        // wait five minutes for its second run would be testing the clock.
        return new StewardService(ctx, new TicketService(ctx, dependencies: deps, leases: leases), registry, _git, leases, deps, flags)
        {
            MinGapBetweenRuns = _minGap,
        };
    }

    private async Task<StewardReply> In(Func<StewardService, Task<StewardReply>> act, IStewardProjectFlags? flags = null)
    {
        await using var ctx = NewCtx();
        return await act(Steward(ctx, flags));
    }

    private List<StewardEntry> Entries() { using var ctx = NewCtx(); return ctx.StewardEntries.AsNoTracking().ToList(); }

    private Task<StewardReply> Begin() => In(s => s.BeginAsync("alpha"));

    private static readonly string Whole =
        "What is wanted and why: a customer can save an address so a visit knows where to go. " +
        "Acceptance criteria: an address can be added, edited and removed; a second address can be made the default. " +
        "Out of scope: looking the address up on a map, and anything a business sees.";

    private static StewardTicketDraft Draft(string title = "A customer can save an address", int unit = 1, params string[] outcomes) =>
        new(unit, outcomes.Length > 0 ? outcomes : new[] { "A1" }, title, Whole);

    private async Task<int> AtReview(string branch = "ticket-1")
    {
        await using var ctx = NewCtx();
        var t = new Ticket { ProjectKey = "alpha", Title = "Finished work", Phase = TicketPhase.NeedsReview, Branch = branch, WorktreePath = _dataRoot };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t.Id;
    }

    private async Task<Ticket> Reload(int id)
    {
        await using var ctx = NewCtx();
        return (await new TicketService(ctx).GetAsync(id))!;
    }

    // ---- the mode and the run --------------------------------------------------

    [Fact]
    public async Task With_the_mode_off_there_is_no_steward_at_all()
    {
        Configure("off");
        Assert.Equal("off", (await Begin()).Answer);
        Assert.Equal("off", (await In(s => s.StatusAsync("alpha"))).Answer);
        Assert.False((await In0(s => s.DueAsync("alpha"))).Due);
    }

    private async Task<T> In0<T>(Func<StewardService, Task<T>> act)
    {
        await using var ctx = NewCtx();
        return await act(Steward(ctx));
    }

    [Fact]
    public async Task Nothing_is_changed_outside_a_run()
    {
        Assert.Equal("no-run", (await In(s => s.CreateAsync("alpha", Draft()))).Answer);
        Assert.Equal("no-run", (await In(s => s.NoteTicketAsync("alpha", 1, "x"))).Answer);
    }

    [Fact]
    public async Task A_second_run_is_locked_out_until_the_first_ends()
    {
        Assert.Equal("started", (await Begin()).Answer);
        Assert.Equal("locked", (await Begin()).Answer);
        Assert.Equal("ended", (await In(s => s.EndAsync("alpha", "did nothing", false))).Answer);
        Assert.Equal("started", (await Begin()).Answer);
    }

    [Fact]
    public async Task Propose_mode_checks_everything_and_changes_nothing()
    {
        Configure("propose");
        await Begin();
        var r = await In(s => s.CreateAsync("alpha", Draft()));
        Assert.Equal("proposed", r.Answer);
        await using var ctx = NewCtx();
        Assert.Empty(ctx.Tickets);
    }

    // ---- filing tickets ------------------------------------------------------------

    private void WithEmulatorByPath()
    {
        var paths = new DashboardPaths(_dataRoot);
        File.WriteAllText(paths.ProjectConfigDefaults("alpha"), """
            { "displayName": "Alpha", "projectPath": "C:/Repos/Alpha", "mergeInsteadOfPr": true,
              "phaseResources": { "qa-test": ["app-stack", "device:emulator"] },
              "resourcePaths": { "device:emulator": ["apps/mobile/"] },
              "steward": { "limits": { "createdPerDay": 5, "openAtOnce": 5 }, "slices": "docs/units" } }
            """);
    }

    [Fact]
    public async Task A_ticket_proved_on_a_device_its_branch_does_not_touch_is_filed_needing_it()
    {
        WithEmulatorByPath();
        await Begin();
        Assert.Equal("bad-request", (await In(s => s.CreateAsync("alpha", Draft() with { Needs = new[] { "app-stack" } }))).Answer);
        Assert.Equal("created", (await In(s => s.CreateAsync("alpha", Draft() with { Needs = new[] { "device:emulator" } }))).Answer);

        int id;
        await using (var ctx = NewCtx())
        {
            var t = ctx.Tickets.Single();
            Assert.Equal("device:emulator", t.NeedsResources);
            id = t.Id;
        }

        // And a ticket already filed without it - one whose tester blocked for want of it - is amended.
        Assert.Equal("amended", (await In(s => s.AmendAsync("alpha", id, null, null, null, Array.Empty<string>()))).Answer);
        await using (var ctx = NewCtx()) Assert.Null(ctx.Tickets.Single().NeedsResources);
        Assert.Equal("amended", (await In(s => s.AmendAsync("alpha", id, null, null, null, new[] { "device:emulator" }))).Answer);
        await using (var ctx = NewCtx())
        {
            Assert.Equal("device:emulator", ctx.Tickets.Single().NeedsResources);
            Assert.Contains(ctx.Comments, c => c.TicketId == id && c.Body.Contains("device:emulator"));
        }
    }

    [Fact]
    public async Task A_ticket_is_filed_against_an_agreed_unit_and_carries_its_outcomes()
    {
        await Begin();
        var r = await In(s => s.CreateAsync("alpha", Draft(outcomes: new[] { "A1", "A2" })));
        Assert.Equal("created", r.Answer);

        await using var ctx = NewCtx();
        var t = await ctx.Tickets.SingleAsync();
        Assert.Equal(TicketPhase.NeedsSpeculation, t.Phase);
        Assert.Equal(TransitionActor.Steward, t.CreatedBy);
        Assert.Equal(TicketOriginKind.Steward, t.Origin);
        Assert.Equal(1, t.PlanUnit);
        Assert.Equal("A1, A2", t.PlanOutcomes);
        Assert.Equal(TransitionActor.Steward, (await ctx.PhaseTransitions.SingleAsync()).Actor);
    }

    [Fact]
    public async Task A_unit_nobody_agreed_is_never_ticketed()
    {
        await Begin();
        Assert.Equal("unit-not-agreed", (await In(s => s.CreateAsync("alpha", Draft(unit: 2, outcomes: "A1")))).Answer);
    }

    [Fact]
    public async Task An_outcome_the_unit_does_not_have_is_refused()
    {
        await Begin();
        Assert.Equal("bad-request", (await In(s => s.CreateAsync("alpha", Draft(outcomes: "Q9")))).Answer);
    }

    [Fact]
    public async Task A_thin_ticket_is_refused()
    {
        await Begin();
        var thin = Draft() with { Description = "Add addresses." };
        Assert.Equal("bad-request", (await In(s => s.CreateAsync("alpha", thin))).Answer);
    }

    [Fact]
    public async Task The_daily_limit_stops_the_filing()
    {
        await Begin();
        Assert.Equal("created", (await In(s => s.CreateAsync("alpha", Draft("The first ticket of the day")))).Answer);
        Assert.Equal("created", (await In(s => s.CreateAsync("alpha", Draft("The second ticket of the day")))).Answer);
        Assert.Equal("limit", (await In(s => s.CreateAsync("alpha", Draft("The third ticket of the day")))).Answer);
    }

    private async Task<int> OpenTicket(string title, TicketPhase phase, int? waitsOn = null)
    {
        await using var ctx = NewCtx();
        var t = new Ticket { ProjectKey = "alpha", Title = title, Phase = phase };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        if (waitsOn is { } blocker) await new TicketDependencyService(ctx).AddLocalAsync(t.Id, null, blocker, null);
        return t.Id;
    }

    /// <summary>
    /// A chain of dependents cannot be worked until its head is done, so it does not use up the
    /// open limit: counting it was how a board with free berths stopped filing the independent work
    /// that would have filled them. Parked Backlog tickets are not being worked either.
    /// </summary>
    [Fact]
    public async Task Tickets_waiting_on_another_or_parked_in_backlog_do_not_fill_the_open_limit()
    {
        var head = await OpenTicket("The head of a chain", TicketPhase.NeedsImplementation);
        await OpenTicket("Waits on the head", TicketPhase.NeedsSpeculation, waitsOn: head);
        await OpenTicket("Also waits on the head", TicketPhase.NeedsSpeculation, waitsOn: head);
        await OpenTicket("Later: an idea parked for now", TicketPhase.Backlog);

        await Begin();
        // Four open, openAtOnce 3 - but only the head can be worked.
        Assert.Equal("created", (await In(s => s.CreateAsync("alpha", Draft("Independent work")))).Answer);
    }

    [Fact]
    public async Task Workable_tickets_still_fill_the_open_limit()
    {
        for (var i = 0; i < 3; i++) await OpenTicket($"Workable {i}", TicketPhase.NeedsImplementation);

        await Begin();
        var r = await In(s => s.CreateAsync("alpha", Draft("One too many")));
        Assert.Equal("limit", r.Answer);
        Assert.Contains("workable", r.Why);
    }

    /// <summary>Waiting tickets are not free: the whole board stays under twice the limit.</summary>
    [Fact]
    public async Task Every_open_ticket_counts_against_twice_the_open_limit()
    {
        var head = await OpenTicket("The head of a chain", TicketPhase.NeedsImplementation);
        for (var i = 0; i < 5; i++) await OpenTicket($"Waits {i}", TicketPhase.NeedsSpeculation, waitsOn: head);

        await Begin();
        var r = await In(s => s.CreateAsync("alpha", Draft("The seventh")));
        Assert.Equal("limit", r.Answer);
        Assert.Contains("twice the open limit", r.Why);
    }

    /// <summary>
    /// The steward files to keep the fleet fed, so its status says what the queue can start: a
    /// ticket waiting on another is not ready, one at review is the steward's own, and one being
    /// worked is neither.
    /// </summary>
    [Fact]
    public async Task The_status_says_how_much_of_the_queue_a_worker_could_start()
    {
        var head = await OpenTicket("Ready to plan", TicketPhase.NeedsSpeculation);
        await OpenTicket("Ready to build", TicketPhase.NeedsImplementation);
        await OpenTicket("Waits on the first", TicketPhase.NeedsSpeculation, waitsOn: head);
        await OpenTicket("Being built", TicketPhase.Implementing);
        await OpenTicket("Finished", TicketPhase.NeedsReview);
        await OpenTicket("Later", TicketPhase.Backlog);

        using var doc = System.Text.Json.JsonDocument.Parse(Json(await In(s => s.StatusAsync("alpha"))));
        var c = doc.RootElement.GetProperty("capacity");
        Assert.Equal(2, c.GetProperty("readyToStart").GetInt32());
        Assert.Equal(1, c.GetProperty("waitingOnAnother").GetInt32());
        Assert.Equal(1, c.GetProperty("working").GetInt32());
        Assert.Equal(1, c.GetProperty("atReviewOrGate").GetInt32());
        // No meter in a test: it says so rather than guessing a number.
        Assert.Equal(System.Text.Json.JsonValueKind.Null, c.GetProperty("freeBerths").ValueKind);
    }

    [Fact]
    public async Task The_same_title_is_not_filed_twice()
    {
        await Begin();
        await In(s => s.CreateAsync("alpha", Draft()));
        Assert.Equal("duplicate", (await In(s => s.CreateAsync("alpha", Draft()))).Answer);
    }

    // ---- merging -------------------------------------------------------------------

    [Fact]
    public async Task A_clean_ticket_at_review_is_merged_and_closed_in_the_stewards_name()
    {
        var id = await AtReview();
        await Begin();
        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);

        var t = await Reload(id);
        Assert.Equal(TicketPhase.Done, t.Phase);
        // The commit it landed at is kept on the ticket: a unit report's range is counted off it.
        Assert.Equal("0123456789", t.MergeSha);
        Assert.NotNull(t.MergedAt);
        await using var ctx = NewCtx();
        Assert.Equal(TransitionActor.Steward, (await ctx.PhaseTransitions.SingleAsync(p => p.To == TicketPhase.Done)).Actor);
    }

    [Fact]
    public async Task Manage_mode_never_merges()
    {
        Configure("manage");
        var id = await AtReview();
        await Begin();
        Assert.Equal("not-in-this-mode", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Empty(_git.Merged);
    }

    [Fact]
    public async Task A_change_to_a_never_merged_path_is_the_owners()
    {
        _git.Files = new[] { "src/app.ts", "infra/stack.ts" };
        var id = await AtReview();
        await Begin();
        Assert.Equal("owner", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Empty(_git.Merged);
    }

    [Fact]
    public async Task A_projects_own_flag_can_stop_a_merge_the_shared_rules_would_allow()
    {
        var id = await AtReview();
        await Begin();
        var flags = new FakeFlags(new StewardFlag("no-phone-screenshot", Owner: false, Blocks: true));
        Assert.Equal("not-proved", (await In(s => s.MergeAsync("alpha", id), flags)).Answer);
        Assert.Empty(_git.Merged);
    }

    [Fact]
    public async Task A_flag_the_owner_cleared_no_longer_stops_the_merge()
    {
        var id = await AtReview();
        await Begin();
        var flags = new FakeFlags(new StewardFlag("migration-changes-existing-data", Owner: true, Blocks: false));
        Assert.Equal("owner", (await In(s => s.MergeAsync("alpha", id), flags)).Answer);

        Assert.Equal("cleared", (await In(s => s.OwnerClearsFlagAsync("alpha", id, "migration-changes-existing-data"), flags)).Answer);
        Assert.Contains(Entries(), e => e.Kind == StewardEntryKind.OwnerSaid && e.TicketId == id);
        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id), flags)).Answer);
    }

    [Fact]
    public async Task A_clearance_lapses_when_the_ticket_is_reworked()
    {
        var id = await AtReview();
        await Begin();
        var flags = new FakeFlags(new StewardFlag("migration-changes-existing-data", Owner: true, Blocks: false));
        await In(s => s.OwnerClearsFlagAsync("alpha", id, "migration-changes-existing-data"), flags);

        _git.ChangeId = "change-2";
        Assert.Equal("owner", (await In(s => s.MergeAsync("alpha", id), flags)).Answer);
        Assert.Empty(_git.Merged);
    }

    [Fact]
    public async Task A_clearance_of_a_flag_about_files_holds_while_those_files_change_is_the_same()
    {
        // A rebase whose conflicts in other files were resolved by hand: the whole change moved,
        // the change to the never-merged file the owner cleared did not.
        _git.Files = new[] { "src/app.ts", "infra/stack.ts" };
        _git.PathsChangeIds["infra/stack.ts"] = "stack-change";
        var id = await AtReview();
        await Begin();
        Assert.Equal("owner", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Equal("cleared", (await In(s => s.OwnerClearsFlagAsync("alpha", id, "never-merged-here"))).Answer);

        _git.ChangeId = "change-2";
        _git.Tip = "tip-after-rebase";
        var flags = await In(s => s.OwnerFlagsAsync("alpha", id));
        Assert.Contains("\"cleared\":true", System.Text.Json.JsonSerializer.Serialize(flags.Data));
        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Contains(Entries(), e => e.Kind == StewardEntryKind.Call && e.TicketId == id
            && e.Text.Contains("still holds") && e.Text.Contains("infra/stack.ts"));
    }

    [Fact]
    public async Task A_clearance_of_a_flag_about_files_lapses_when_those_files_are_reworked()
    {
        _git.Files = new[] { "src/app.ts", "infra/stack.ts" };
        _git.PathsChangeIds["infra/stack.ts"] = "stack-change";
        var id = await AtReview();
        await Begin();
        await In(s => s.OwnerClearsFlagAsync("alpha", id, "never-merged-here"));

        _git.ChangeId = "change-2";
        _git.PathsChangeIds["infra/stack.ts"] = "stack-change-reworked";
        Assert.Equal("owner", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Empty(_git.Merged);
    }

    [Fact]
    public async Task A_clearance_of_a_flag_about_files_lapses_when_it_names_another_file()
    {
        _git.Files = new[] { "src/app.ts", "infra/stack.ts" };
        _git.PathsChangeIds["infra/stack.ts"] = "stack-change";
        var id = await AtReview();
        await Begin();
        await In(s => s.OwnerClearsFlagAsync("alpha", id, "never-merged-here"));

        // The rework added a second never-merged file the owner has not seen.
        _git.ChangeId = "change-2";
        _git.Files = new[] { "src/app.ts", "infra/stack.ts", "infra/dns.ts" };
        Assert.Equal("owner", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Empty(_git.Merged);
    }

    [Fact]
    public async Task A_clearance_of_a_flag_that_says_what_it_is_about_holds_while_that_is_the_same()
    {
        // A new package, cleared; a rebase resolved a conflict by hand in a test file.
        var flag = new StewardFlag("new-package-no-spec-names", Owner: true, Blocks: false, Detail: new[] { "qrcode" },
            About: "packages/core/package.json dependencies qrcode@1.5.4");
        var id = await AtReview();
        await Begin();
        Assert.Equal("cleared", (await In(s => s.OwnerClearsFlagAsync("alpha", id, flag.Flag), new FakeFlags(flag))).Answer);

        _git.ChangeId = "change-2";
        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id), new FakeFlags(flag))).Answer);
        Assert.Contains(Entries(), e => e.Kind == StewardEntryKind.Call && e.TicketId == id
            && e.Text.Contains("still holds") && e.Text.Contains("qrcode@1.5.4"));
    }

    [Fact]
    public async Task A_clearance_of_a_flag_that_says_what_it_is_about_lapses_when_that_changes()
    {
        var flag = new StewardFlag("new-package-no-spec-names", Owner: true, Blocks: false, Detail: new[] { "qrcode" },
            About: "packages/core/package.json dependencies qrcode@1.5.4");
        var id = await AtReview();
        await Begin();
        await In(s => s.OwnerClearsFlagAsync("alpha", id, flag.Flag), new FakeFlags(flag));

        _git.ChangeId = "change-2";
        var bumped = flag with { About = "packages/core/package.json dependencies qrcode@2.0.0" };
        Assert.Equal("owner", (await In(s => s.MergeAsync("alpha", id), new FakeFlags(bumped))).Answer);
        Assert.Empty(_git.Merged);
    }

    [Fact]
    public async Task A_flag_that_says_nothing_about_what_it_is_about_still_lapses_with_the_change()
    {
        // Details that are not files, and no About: the whole change is what was cleared.
        var flag = new StewardFlag("new-package-no-spec-names", Owner: true, Blocks: false, Detail: new[] { "qrcode" });
        var id = await AtReview();
        await Begin();
        await In(s => s.OwnerClearsFlagAsync("alpha", id, flag.Flag), new FakeFlags(flag));

        _git.ChangeId = "change-2";
        Assert.Equal("owner", (await In(s => s.MergeAsync("alpha", id), new FakeFlags(flag))).Answer);
    }

    [Fact]
    public void Only_a_flag_whose_every_detail_is_a_changed_file_is_about_files()
    {
        var change = new BranchChange(new[] { "infra/stack.ts", "src/a.ts" }, 0, 1, "", "main", "tip", "c");
        Assert.Equal(new[] { "infra/stack.ts" }, StewardService.PathsOf(new StewardFlag("x", true, false, null, new[] { "infra/stack.ts" }), change));
        Assert.Null(StewardService.PathsOf(new StewardFlag("x", true, false, null, new[] { "infra/stack.ts", "a plan item" }), change));
        Assert.Null(StewardService.PathsOf(new StewardFlag("x", true, false), change));
    }

    [Fact]
    public async Task A_clearance_is_for_one_flag_and_only_one_that_is_raised()
    {
        var id = await AtReview();
        await Begin();
        var flags = new FakeFlags(
            new StewardFlag("migration-changes-existing-data", Owner: true, Blocks: false),
            new StewardFlag("new-package-no-spec-names", Owner: true, Blocks: false),
            new StewardFlag("no-phone-screenshot", Owner: false, Blocks: true));

        Assert.Equal("not-raised", (await In(s => s.OwnerClearsFlagAsync("alpha", id, "env-file"), flags)).Answer);
        // A flag that sends work back is not the owner's to wave through either.
        Assert.Equal("not-raised", (await In(s => s.OwnerClearsFlagAsync("alpha", id, "no-phone-screenshot"), flags)).Answer);

        await In(s => s.OwnerClearsFlagAsync("alpha", id, "migration-changes-existing-data"), flags);
        var refused = await In(s => s.MergeAsync("alpha", id), flags);
        Assert.Equal("owner", refused.Answer);
        Assert.DoesNotContain("migration-changes-existing-data", System.Text.Json.JsonSerializer.Serialize(refused.Data));
    }

    [Fact]
    public async Task A_flag_that_says_nothing_was_checked_cannot_be_cleared()
    {
        var id = await AtReview();
        await Begin();
        var flags = new FakeFlags(new StewardFlag("project-flags-did-not-run", Owner: true, Blocks: false));
        Assert.Equal("refused", (await In(s => s.OwnerClearsFlagAsync("alpha", id, "project-flags-did-not-run"), flags)).Answer);
        Assert.Equal("owner", (await In(s => s.MergeAsync("alpha", id), flags)).Answer);
    }

    [Fact]
    public void A_change_keeps_its_id_through_a_rebase_and_not_through_rework()
    {
        const string before = "diff --git a/x.sql b/x.sql\nindex 111..222 100644\n@@ -1,2 +1,3 @@ table\n a\n+b\n";
        const string rebased = "diff --git a/x.sql b/x.sql\nindex 333..444 100644\n@@ -9,2 +9,3 @@ table\n a\n+b\n";
        const string reworked = "diff --git a/x.sql b/x.sql\nindex 333..555 100644\n@@ -9,2 +9,3 @@ table\n a\n+c\n";
        Assert.Equal(TicketGitService.ChangeIdOf(before), TicketGitService.ChangeIdOf(rebased));
        Assert.NotEqual(TicketGitService.ChangeIdOf(before), TicketGitService.ChangeIdOf(reworked));
    }

    [Fact]
    public async Task A_branch_behind_its_base_is_rebased_first()
    {
        _git.Behind = 2;
        var id = await AtReview();
        await Begin();
        Assert.Equal("behind", (await In(s => s.MergeAsync("alpha", id))).Answer);
    }

    [Fact]
    public async Task A_branch_behind_is_rebased_before_the_owner_is_asked_about_a_flag()
    {
        _git.Behind = 2;
        var id = await AtReview();
        await Begin();
        var flags = new FakeFlags(new StewardFlag("migration-changes-existing-data", Owner: true, Blocks: false));
        Assert.Equal("behind", (await In(s => s.MergeAsync("alpha", id), flags)).Answer);
    }

    [Fact]
    public async Task A_clearance_carries_over_a_rebase_only_the_resolver_settled()
    {
        var id = await AtReview();
        await Begin();
        var flags = new FakeFlags(new StewardFlag("migration-changes-existing-data", Owner: true, Blocks: false));
        await In(s => s.OwnerClearsFlagAsync("alpha", id, "migration-changes-existing-data"), flags);

        // Another ticket's migration took this one's number; the resolver renumbered it.
        _git.Behind = 1;
        _git.RebaseResolves = new[] { "packages/db/migrations/meta/_journal.json" };
        _git.ChangeIdAfterRebase = "change-renumbered";
        var rebased = await In(s => s.RebaseAsync("alpha", id), flags);
        Assert.Equal("rebased", rebased.Answer);
        Assert.Contains("carried over", rebased.Why);
        Assert.Contains(Entries(), e => e.Kind == StewardEntryKind.Call && e.TicketId == id && e.Text.Contains("carried over"));

        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id), flags)).Answer);
    }

    [Fact]
    public async Task A_rebase_a_killed_run_left_stopped_is_cleared_before_the_steward_rebases_and_said()
    {
        var id = await AtReview();
        await Begin();
        _git.Behind = 1;
        _git.StoppedAnswer = (new[] { new StoppedRebaseKept("wt/ticket", "refs/whetstone/stopped/ticket/abcdef12", "abcdef1234567890") }, null);
        Assert.Equal("rebased", (await In(s => s.RebaseAsync("alpha", id))).Answer);
        await using var ctx = NewCtx();
        Assert.Contains(ctx.Comments.Where(c => c.TicketId == id), c => c.Body.Contains("refs/whetstone/stopped/ticket/abcdef12"));
    }

    [Fact]
    public async Task A_stopped_rebase_that_cannot_be_cleared_refuses_the_rebase()
    {
        var id = await AtReview();
        await Begin();
        _git.Behind = 1;
        _git.StoppedAnswer = (Array.Empty<StoppedRebaseKept>(), "it may be a person's");
        var r = await In(s => s.RebaseAsync("alpha", id));
        Assert.Equal("refused", r.Answer);
        Assert.Contains("a person's", r.Why);
    }

    [Fact]
    public async Task A_clearance_does_not_carry_over_a_change_the_resolver_did_not_make()
    {
        var id = await AtReview();
        await Begin();
        var flags = new FakeFlags(new StewardFlag("migration-changes-existing-data", Owner: true, Blocks: false));
        await In(s => s.OwnerClearsFlagAsync("alpha", id, "migration-changes-existing-data"), flags);

        _git.Behind = 1;
        _git.ChangeIdAfterRebase = "change-moved";
        Assert.Equal("rebased", (await In(s => s.RebaseAsync("alpha", id), flags)).Answer);
        Assert.Equal("owner", (await In(s => s.MergeAsync("alpha", id), flags)).Answer);
    }

    private void WithACheck() => Configure("full", """
        "slices": "docs/units",
        "mergeChecks": [ { "name": "tests", "run": "run-tests" } ]
        """);

    [Fact]
    public async Task A_ticket_with_no_worktree_here_is_checked_in_one_the_board_makes_and_gives_back()
    {
        // A worker host's ticket: the board is told its branch and never a worktree.
        WithACheck();
        int id;
        await using (var ctx = NewCtx())
        {
            var t = new Ticket { ProjectKey = "alpha", Title = "Built elsewhere", Phase = TicketPhase.NeedsReview, Branch = "ticket-9" };
            ctx.Tickets.Add(t);
            await ctx.SaveChangesAsync();
            id = t.Id;
        }
        await Begin();

        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Equal(new[] { "check-tree-ticket-9" }, _git.CheckTreesMade);
        Assert.Equal(new[] { "check-tree-ticket-9" }, _git.CheckedIn);
        Assert.Equal(1, _git.CheckTreesReleased);
    }

    [Fact]
    public async Task A_check_tree_is_given_back_when_its_check_fails_too()
    {
        WithACheck();
        int id;
        await using (var ctx = NewCtx())
        {
            var t = new Ticket { ProjectKey = "alpha", Title = "Built elsewhere", Phase = TicketPhase.NeedsReview, Branch = "ticket-9", WorktreePath = Path.Combine(_dataRoot, "gone") };
            ctx.Tickets.Add(t);
            await ctx.SaveChangesAsync();
            id = t.Id;
        }
        await Begin();

        _git.Check = new CheckRun(false, false, "2 tests failed");
        Assert.Equal("check-failed", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Equal(1, _git.CheckTreesReleased);
    }

    [Fact]
    public async Task A_worktree_off_the_tip_is_left_alone_and_the_tip_is_checked_elsewhere()
    {
        WithACheck();
        var id = await AtReview();
        await Begin();

        _git.AtTip = false;
        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.DoesNotContain(_dataRoot, _git.CheckedIn);
        Assert.Single(_git.CheckTreesMade);
    }

    [Fact]
    public async Task A_ticket_whose_own_worktree_is_on_the_tip_is_checked_there()
    {
        WithACheck();
        var id = await AtReview();
        await Begin();

        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Equal(new[] { _dataRoot }, _git.CheckedIn);
        Assert.Empty(_git.CheckTreesMade);
    }

    [Fact]
    public async Task A_check_tree_that_cannot_be_made_is_the_machines_not_the_tickets()
    {
        WithACheck();
        int id;
        await using (var ctx = NewCtx())
        {
            var t = new Ticket { ProjectKey = "alpha", Title = "Built elsewhere", Phase = TicketPhase.NeedsReview, Branch = "ticket-9" };
            ctx.Tickets.Add(t);
            await ctx.SaveChangesAsync();
            id = t.Id;
        }
        await Begin();

        _git.CheckTreeRefusal = "'pnpm install' failed";
        Assert.Equal("check-could-not-run", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Empty(_git.CheckedIn);
        Assert.Empty(_git.Merged);
    }

    [Fact]
    public async Task A_failing_check_stops_the_merge_and_a_machine_fault_is_not_the_tickets()
    {
        Configure("full", """
            "slices": "docs/units",
            "mergeChecks": [ { "name": "tests", "run": "run-tests", "machineFault": "database is not running" } ]
            """);
        var id = await AtReview();
        await Begin();

        _git.Check = new CheckRun(false, false, "2 tests failed");
        Assert.Equal("check-failed", (await In(s => s.MergeAsync("alpha", id))).Answer);

        _git.Check = new CheckRun(false, false, "the database is not running");
        Assert.Equal("check-could-not-run", (await In(s => s.MergeAsync("alpha", id))).Answer);

        _git.Check = new CheckRun(true, false, "");
        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
    }

    [Fact]
    public async Task A_check_that_runs_out_of_time_with_no_failures_is_retried_not_sent_back()
    {
        Configure("full", """
            "slices": "docs/units",
            "mergeChecks": [ { "name": "tests", "run": "run-tests", "timeoutMinutes": 45 } ]
            """);
        var id = await AtReview();
        await Begin();

        _git.Check = new CheckRun(false, true, "did not finish within 2700s.", Array.Empty<string>());
        var first = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("check-timed-out", first.Answer);
        Assert.Contains("Do not send it back", first.Why);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);
        // A later run is owed, so the retry happens without anything else changing on the board.
        Assert.Contains($"#{id}", (await State())?.DueReason);

        // The retry passes: merged as any other.
        _git.Check = new CheckRun(true, false, "");
        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
    }

    [Fact]
    public async Task A_check_that_runs_out_of_time_twice_on_the_same_tip_is_the_owners()
    {
        Configure("full", """
            "slices": "docs/units",
            "mergeChecks": [ { "name": "tests", "run": "run-tests", "timeoutMinutes": 45 } ]
            """);
        var id = await AtReview();
        await Begin();
        _git.Check = new CheckRun(false, true, "did not finish within 2700s.", Array.Empty<string>());

        Assert.Equal("check-timed-out", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Equal("check-could-not-run", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);

        // A new tip - the branch rebased onto a moved base - starts the count again.
        _git.Tip = "tip9876543";
        Assert.Equal("check-timed-out", (await In(s => s.MergeAsync("alpha", id))).Answer);
    }

    [Fact]
    public async Task A_check_that_runs_out_of_time_after_printing_failures_is_sent_back()
    {
        Configure("full", """
            "slices": "docs/units",
            "mergeChecks": [ { "name": "tests", "run": "run-tests", "timeoutMinutes": 45 } ]
            """);
        var id = await AtReview();
        await Begin();

        _git.Check = new CheckRun(false, true, "did not finish within 2700s.", new[] { "FAIL src/app.test.ts", "  Expected: 1" });
        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("check-failed", r.Answer);
        Assert.Contains("FAIL src/app.test.ts", System.Text.Json.JsonSerializer.Serialize(r.Data));
    }

    private const string Slow = @"Test timed out in \d+ms|Hook timed out in \d+ms";

    private static readonly string[] OnlyTimeouts =
    {
        " FAIL  src/orders.db.test.ts > keeps every record",
        "Error: Test timed out in 20000ms.",
        " FAIL  src/setup.db.test.ts [ src/setup.db.test.ts ]",
        "Error: Hook timed out in 300000ms.",
    };

    [Fact]
    public async Task A_check_failing_only_on_tests_out_of_their_own_time_is_retried_then_the_owners()
    {
        Configure("full", $$"""
            "slices": "docs/units",
            "mergeChecks": [ { "name": "db tests", "run": "run-db-tests", "slowFault": "{{Slow.Replace("\\", "\\\\")}}" } ]
            """);
        var id = await AtReview();
        await Begin();
        _git.Check = new CheckRun(false, false, "Test Files  2 failed | 375 passed", OnlyTimeouts);

        var first = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("check-timed-out", first.Answer);
        Assert.Contains("ran out of their own time", first.Why);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);
        Assert.Contains($"#{id}", (await State())?.DueReason);

        // The same again on the same tip: the machine is too busy, and that is the owner's.
        Assert.Equal("check-could-not-run", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);
    }

    private void ConfigureRerunSlow() => Configure("full", $$"""
        "slices": "docs/units",
        "mergeChecks": [ { "name": "db tests", "run": "run-db-tests", "slowFault": "{{Slow.Replace("\\", "\\\\")}}", "rerunSlow": "rerun-slow" } ]
        """);

    [Fact]
    public async Task Slow_tests_that_pass_when_run_again_on_their_own_let_the_merge_through_and_say_so()
    {
        ConfigureRerunSlow();
        var id = await AtReview();
        await Begin();
        _git.Check = new CheckRun(false, false, "Test Files  2 failed | 375 passed", OnlyTimeouts);
        _git.ChecksByCommand["rerun-slow"] = (new CheckRun(true, false, "Test Files  2 passed"), TimeSpan.Zero);

        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
        var (_, env) = Assert.Single(_git.Ran, r => r.Command == "rerun-slow");
        Assert.Equal("src/orders.db.test.ts src/setup.db.test.ts", env![MergeCheckRuns.SlowTestsVariable]);
        Assert.Equal("main", env[StewardService.BaseRefVariable]);
        // Both the check and its re-run say they are a merge's, so a project's queue can let them go next.
        Assert.All(_git.Ran, r => Assert.Equal("1", r.Env![MergeCheckRuns.MergeCheckVariable]));
        Assert.Contains(Entries(), e => e.Kind == StewardEntryKind.Call && e.Text.Contains("run again on their own, they passed")
                                        && e.Text.Contains("src/orders.db.test.ts"));
    }

    [Fact]
    public async Task Slow_tests_run_again_on_their_own_are_the_tickets_when_they_fail_and_the_machines_when_slow_again()
    {
        ConfigureRerunSlow();
        var id = await AtReview();
        await Begin();
        _git.Check = new CheckRun(false, false, "Test Files  2 failed", OnlyTimeouts);

        _git.ChecksByCommand["rerun-slow"] = (new CheckRun(false, false, "Test Files  1 failed",
            new[] { " FAIL  src/orders.db.test.ts > keeps every record", "AssertionError: expected 3 to be 4" }), TimeSpan.Zero);
        Assert.Equal("check-failed", (await In(s => s.MergeAsync("alpha", id))).Answer);

        _git.ChecksByCommand["rerun-slow"] = (new CheckRun(false, false, "Test Files  1 failed", OnlyTimeouts.Take(2).ToArray()), TimeSpan.Zero);
        Assert.Equal("check-timed-out", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);
    }

    [Fact]
    public async Task A_rerun_that_names_nothing_failing_proves_nothing_and_slow_tests_with_no_file_are_not_rerun()
    {
        ConfigureRerunSlow();
        var id = await AtReview();
        await Begin();
        _git.Check = new CheckRun(false, false, "Test Files  2 failed", OnlyTimeouts);
        _git.ChecksByCommand["rerun-slow"] = (new CheckRun(false, false, "rerun-slow: command not found"), TimeSpan.Zero);
        Assert.Equal("check-timed-out", (await In(s => s.MergeAsync("alpha", id))).Answer);

        Assert.Equal(new[] { "src/orders.db.test.ts", "src/setup.db.test.ts" }, CheckFailures.TestFiles(OnlyTimeouts));
        Assert.Empty(CheckFailures.TestFiles(new[] { " FAIL  keeps every record", "Error: Test timed out in 20000ms." }));
    }

    [Fact]
    public async Task A_check_that_ran_out_of_time_and_then_failed_only_slowly_on_the_same_tip_is_the_owners()
    {
        Configure("full", $$"""
            "slices": "docs/units",
            "mergeChecks": [ { "name": "db tests", "run": "run-db-tests", "slowFault": "{{Slow.Replace("\\", "\\\\")}}" } ]
            """);
        var id = await AtReview();
        await Begin();

        _git.Check = new CheckRun(false, true, "did not finish within 900s.", Array.Empty<string>());
        Assert.Equal("check-timed-out", (await In(s => s.MergeAsync("alpha", id))).Answer);
        _git.Check = new CheckRun(false, false, "Test Files  2 failed", OnlyTimeouts);
        Assert.Equal("check-could-not-run", (await In(s => s.MergeAsync("alpha", id))).Answer);
    }

    [Fact]
    public async Task A_real_failure_beside_slow_tests_is_sent_back_and_so_is_one_with_no_slow_pattern()
    {
        Configure("full", $$"""
            "slices": "docs/units",
            "mergeChecks": [ { "name": "db tests", "run": "run-db-tests", "slowFault": "{{Slow.Replace("\\", "\\\\")}}" } ]
            """);
        var id = await AtReview();
        await Begin();
        _git.Check = new CheckRun(false, false, "Test Files  2 failed",
            OnlyTimeouts.Concat(new[] { " FAIL  src/prices.db.test.ts > quotes an item", "AssertionError: expected 1200 to be 1250" }).ToArray());
        Assert.Equal("check-failed", (await In(s => s.MergeAsync("alpha", id))).Answer);

        Configure("full", """
            "slices": "docs/units",
            "mergeChecks": [ { "name": "db tests", "run": "run-db-tests" } ]
            """);
        _git.Check = new CheckRun(false, false, "Test Files  2 failed", OnlyTimeouts);
        Assert.Equal("check-failed", (await In(s => s.MergeAsync("alpha", id))).Answer);
    }

    [Fact]
    public async Task A_merge_check_is_told_the_base_it_checks_against()
    {
        Configure("full", """
            "slices": "docs/units",
            "mergeChecks": [ { "name": "tests", "run": "run-tests" } ]
            """);
        var id = await AtReview();
        await Begin();

        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
        var (command, env) = Assert.Single(_git.Ran);
        Assert.Equal("run-tests", command);
        Assert.Equal("main", env![StewardService.BaseRefVariable]);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task Checks_run_one_after_another_unless_the_project_says_they_may_run_together(bool together, int mostAtOnce)
    {
        Configure("full", $$"""
            "slices": "docs/units",
            "parallelChecks": {{(together ? "true" : "false")}},
            "mergeChecks": [ { "name": "lint", "run": "lint" }, { "name": "db", "run": "db" } ]
            """);
        _git.ChecksByCommand["lint"] = (new CheckRun(true, false, ""), TimeSpan.FromMilliseconds(150));
        _git.ChecksByCommand["db"] = (new CheckRun(true, false, ""), TimeSpan.FromMilliseconds(150));
        var id = await AtReview();
        await Begin();

        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Equal(mostAtOnce, _git.MostAtOnce);
        Assert.Equal(2, _git.Ran.Count);
    }

    [Fact]
    public async Task Checks_run_together_stop_at_the_first_failure_and_answer_with_it()
    {
        Configure("full", """
            "slices": "docs/units",
            "parallelChecks": true,
            "mergeChecks": [ { "name": "db", "run": "db" }, { "name": "lint", "run": "lint" } ]
            """);
        // The slow one is first in the list: the fast failure still answers, and the slow one is stopped.
        _git.ChecksByCommand["db"] = (new CheckRun(true, false, ""), TimeSpan.FromSeconds(30));
        _git.ChecksByCommand["lint"] = (new CheckRun(false, false, "1 failed", new[] { "FAIL lint" }), TimeSpan.FromMilliseconds(50));
        var id = await AtReview();
        await Begin();

        var started = DateTime.UtcNow;
        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("check-failed", r.Answer);
        Assert.Contains("'lint'", r.Why);
        Assert.Contains("db", _git.Stopped);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Equal(0, _git.Running);
        Assert.Empty(_git.Merged);
    }

    [Fact]
    public void A_merge_call_waits_longer_for_a_client_that_listens_longer()
    {
        Assert.Equal(TimeSpan.FromMinutes(4), StewardMerges.WaitFor("claude"));
        Assert.Equal(TimeSpan.FromSeconds(45), StewardMerges.WaitFor("codex"));
        Assert.Equal(TimeSpan.FromSeconds(45), StewardMerges.WaitFor("gemini"));
    }

    [Fact]
    public async Task Only_a_ticket_at_review_is_merged()
    {
        await using (var ctx = NewCtx())
        {
            ctx.Tickets.Add(new Ticket { ProjectKey = "alpha", Title = "Still being built", Phase = TicketPhase.Implementing, Branch = "b" });
            await ctx.SaveChangesAsync();
        }
        await Begin();
        Assert.Equal("not-ready", (await In(s => s.MergeAsync("alpha", 1))).Answer);
    }

    // ---- sending back, answering ------------------------------------------------------

    private const string WhatIsWrong =
        "The empty state still says 'No results' where the ticket asked for a way to clear the filter; done is a Clear button.";

    [Fact]
    public async Task A_send_back_leaves_a_note_the_worker_must_answer_and_is_counted()
    {
        var id = await AtReview();
        await Begin();
        Assert.Equal("sent-back", (await In(s => s.SendBackAsync("alpha", id, "NeedsImplementation", WhatIsWrong))).Answer);

        var t = await Reload(id);
        Assert.Equal(TicketPhase.NeedsImplementation, t.Phase);
        Assert.Single(HandoffRequirements.UnansweredOwnerNotes(t));
        Assert.Equal(AuthorKind.Steward, HandoffRequirements.UnansweredOwnerNotes(t)[0].Author);

        // Back at review a second time, the limit (one, here) makes the next send-back the owner's.
        await using (var ctx = NewCtx())
        {
            (await ctx.Tickets.FindAsync(id))!.Phase = TicketPhase.NeedsReview;
            await ctx.SaveChangesAsync();
        }
        Assert.Equal("limit", (await In(s => s.SendBackAsync("alpha", id, "NeedsImplementation", WhatIsWrong))).Answer);
    }

    [Fact]
    public async Task A_rebase_only_send_back_goes_as_a_conflict_and_is_logged_as_a_rebase_return()
    {
        var id = await AtReview();
        await Begin();
        Assert.Equal("sent-back", (await In(s => s.SendBackAsync("alpha", id, "NeedsImplementation",
            "The review holds. Rebasing onto main conflicts in core/index.ts; keep both sides' exports.", StewardService.SendBackKind.Rebase))).Answer);

        Assert.Equal(TicketPhase.NeedsImplementation, (await Reload(id)).Phase);
        await using var ctx = NewCtx();
        var move = await ctx.PhaseTransitions.Where(p => p.TicketId == id && p.To == TicketPhase.NeedsImplementation).SingleAsync();
        Assert.Equal(RunEntryReasons.Conflict, RunEntryReasons.Of(move));
        Assert.Equal(TransitionActor.Steward, (await ctx.RebaseReturns.SingleAsync(r => r.TicketId == id)).Actor);
    }

    [Fact]
    public async Task A_rebase_send_back_is_only_to_implementation()
    {
        var id = await AtReview();
        await Begin();
        Assert.Equal("refused", (await In(s => s.SendBackAsync("alpha", id, "NeedsRefinement",
            "The review holds. Rebasing onto main conflicts in core/index.ts; keep both sides' exports.", StewardService.SendBackKind.Rebase))).Answer);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);
    }

    [Fact]
    public async Task A_rerun_holds_the_ticket_at_review_once_per_tip_and_sends_nothing_back()
    {
        const string Flake = "test:db failed only on orders.db.test.ts:595, an ordering flake in a file this ticket does not touch.";
        var id = await AtReview();
        await Begin();

        var held = await In(s => s.SendBackAsync("alpha", id, "NeedsImplementation", Flake, StewardService.SendBackKind.Rerun));
        Assert.Equal("held", held.Answer);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);
        await using (var ctx = NewCtx())
        {
            Assert.False(await ctx.PhaseTransitions.AnyAsync(p => p.TicketId == id && p.Actor == TransitionActor.Steward));
            Assert.Single(await ctx.StewardEntries.Where(e => e.TicketId == id && e.Text.StartsWith(StewardService.RerunMark)).ToListAsync());
        }

        // The same tip again, with no merge failure on the record to say which test failed, is the owner's; a new tip is held again.
        Assert.Equal("owner", (await In(s => s.SendBackAsync("alpha", id, "NeedsImplementation", Flake, StewardService.SendBackKind.Rerun))).Answer);
        _git.Tip = "tip-after-rebase";
        Assert.Equal("held", (await In(s => s.SendBackAsync("alpha", id, "NeedsImplementation", Flake, StewardService.SendBackKind.Rerun))).Answer);
    }

    [Fact]
    public async Task A_different_test_failing_at_the_same_tip_is_held_again_and_the_same_test_twice_is_the_owners()
    {
        Configure("full", """
            "slices": "docs/units",
            "mergeChecks": [ { "name": "tests", "run": "run-tests", "timeoutMinutes": 45 } ]
            """);
        const string Flake = "test:db failed only on a file this ticket does not touch: an audit-order flake under load.";
        var id = await AtReview();
        await Begin();
        CheckRun Fails(string file) => new(false, false, "1 failed", new[] { $" FAIL  {file} > audit rows > come back in order", "AssertionError: expected [ 'b', 'a' ] to deeply equal [ 'a', 'b' ]" });
        async Task<string> MergeThenHold(string file)
        {
            _git.Check = Fails(file);
            Assert.Equal("check-failed", (await In(s => s.MergeAsync("alpha", id))).Answer);
            return (await In(s => s.SendBackAsync("alpha", id, "NeedsImplementation", Flake, StewardService.SendBackKind.Rerun))).Answer;
        }

        Assert.Equal("held", await MergeThenHold("src/orders.db.test.ts"));
        // A different test at the same tip is a new flake, not a repeat.
        Assert.Equal("held", await MergeThenHold("src/notices/protections.db.test.ts:77"));
        // The first test again at the same tip is a repeat: the owner's, and it says which.
        var again = await MergeThenHold("src/orders.db.test.ts");
        Assert.Equal("owner", again);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);

        // A new tip starts again, and however different each failure, a tip held three times is the owner's.
        _git.Tip = "tip-after-rebase";
        Assert.Equal("held", await MergeThenHold("src/a.db.test.ts"));
        Assert.Equal("held", await MergeThenHold("src/b.db.test.ts"));
        Assert.Equal("held", await MergeThenHold("src/c.db.test.ts"));
        Assert.Equal("owner", await MergeThenHold("src/d.db.test.ts"));
    }

    [Fact]
    public void A_failure_printed_in_colour_under_a_task_runner_is_read_as_the_runner_wrote_it()
    {
        // What a vitest timeout looks like by the time a merge check has it: turbo's task prefix,
        // then the colour turbo forces even into a pipe. Read raw it named no test and was never
        // only slow, so a busy machine's flake went to the owner as if it were the ticket's.
        const string E = "\u001B";
        var output = new[]
        {
            "$ turbo run test",
            $"@alpha/core:test: {E}[31m{E}[1m FAIL {E}[22m{E}[39m |db| src/alpha-money.db.test.ts > every share > 99 cents",
            $"@alpha/core:test: {E}[31mError: Test timed out in 20000ms.{E}[39m",
            $"@alpha/core:test: {E}[31m FAIL {E}[39m |db| src/alpha-money.db.test.ts > every share > 99999 cents",
            $"@alpha/core:test: {E}[31mError: Test timed out in 20000ms.{E}[39m",
            $"@alpha/core:test: {E}[2m      Tests {E}[22m {E}[1m{E}[31m2 failed{E}[39m{E}[22m | 900 passed (902)",
        };

        var picked = CheckFailures.Pick(output);
        Assert.DoesNotContain(picked, l => l.Contains(E));
        Assert.Contains(picked, l => l.StartsWith("@alpha/core:test:"));   // which package, for a person
        Assert.Equal(new[] { "src/alpha-money.db.test.ts" }, CheckFailures.Tests(picked));
        Assert.True(CheckFailures.OnlySlow(picked, Slow));

        // An assertion beside them, coloured the same way, is still a real failure.
        var withAssertion = output.Append($"@alpha/core:test: {E}[31mAssertionError{E}[39m: expected 1 to be 2").ToList();
        Assert.False(CheckFailures.OnlySlow(CheckFailures.Pick(withAssertion), Slow));

        // A compiler's file:line:col is not a task prefix.
        Assert.Equal("src/x.ts:12:5: error TS2304: Cannot find name 'y'.", CheckFailures.Bare("src/x.ts:12:5: error TS2304: Cannot find name 'y'."));
        Assert.Equal(" FAIL  src/a.test.ts", CheckFailures.Bare("web:test:  FAIL  src/a.test.ts"));
    }

    [Fact]
    public void A_failing_test_is_named_by_its_file()
    {
        var tests = CheckFailures.Tests(new[]
        {
            " FAIL  |core| src/alpha-privacy.db.test.ts > privacy > the reason is nowhere a customer can read",
            "AssertionError: expected [ 'a', 'b' ] to deeply equal [ 'b', 'a' ]",
            " FAIL  |core| src/alpha-privacy.db.test.ts > privacy > another",
            "  × src\\bravo-calls.db.test.ts:91:5",
            "not ok 3 - the board starts",
        });
        Assert.Equal(new[] { "src/alpha-privacy.db.test.ts", "src/bravo-calls.db.test.ts", "3 - the board starts" }, tests);
    }

    [Fact]
    public async Task A_blocked_ticket_is_answered_back_to_the_queue_it_stopped_in()
    {
        int id;
        await using (var ctx = NewCtx())
        {
            var t = new Ticket { ProjectKey = "alpha", Title = "Asked a question", Phase = TicketPhase.Implementing };
            ctx.Tickets.Add(t);
            await ctx.SaveChangesAsync();
            id = t.Id;
            await new TicketService(ctx).TransitionAsync(id, TicketPhase.Blocked, "Which of the two date formats does the spec mean?");
        }
        await Begin();
        Assert.Equal("answered", (await In(s => s.AnswerBlockAsync("alpha", id, "ISO dates: unit 1, section 3."))).Answer);
        Assert.Equal(TicketPhase.NeedsImplementation, (await Reload(id)).Phase);
    }

    // ---- the owner ------------------------------------------------------------------

    private static StewardAsk Question(string key = "sms-provider") => new(key,
        "Which provider sends our texts?", "The first notice ticket cannot be written without one.",
        new[] { new BlockOption("The one we already pay for", "No new bill", true), new BlockOption("A new one", "Costs money") },
        "Every ticket that sends a text.", Touches: Array.Empty<int>(), Convention: true);

    [Fact]
    public async Task A_question_is_asked_once_for_good()
    {
        await Begin();
        Assert.Equal("asked", (await In(s => s.AskAsync("alpha", Question()))).Answer);
        Assert.Equal("already-asked", (await In(s => s.AskAsync("alpha", Question()))).Answer);

        await In(s => s.OwnerAnswersAsync("alpha", "sms-provider", "The one we already pay for."));
        Assert.Equal("already-asked", (await In(s => s.AskAsync("alpha", Question()))).Answer);
    }

    [Fact]
    public async Task A_question_nothing_hangs_on_is_withdrawn_off_the_owners_list_and_decides_nothing()
    {
        await Begin();
        await In(s => s.AskAsync("alpha", Question()));
        Assert.Equal("bad-request", (await In(s => s.WithdrawQuestionAsync("alpha", "sms-provider", "  "))).Answer);
        Assert.Equal("not-waiting", (await In(s => s.WithdrawQuestionAsync("alpha", "no-such-question", "Fixed by #12."))).Answer);
        Assert.Equal("withdrawn", (await In(s => s.WithdrawQuestionAsync("alpha", "sms-provider", "Fixed by #12."))).Answer);
        Assert.Equal("not-waiting", (await In(s => s.WithdrawQuestionAsync("alpha", "sms-provider", "Fixed by #12."))).Answer);

        Assert.Contains("\"waitingOnOwner\":[]", Json(await In(s => s.StatusAsync("alpha"))));
        await In(s => s.EndAsync("alpha", "withdrew a moot question", true));
        Assert.False((await In0(s => s.DueAsync("alpha"))).Due);   // a withdrawal is no answer, and wakes nothing
        await using (var ctx = NewCtx())
        {
            Assert.Empty(ctx.StewardDecisions.Where(d => d.ProjectKey == "alpha"));
            var q = ctx.StewardQuestions.Single(x => x.Key == "sms-provider");
            Assert.Null(q.Answer);
            Assert.Equal("Fixed by #12.", q.WithdrawnBecause);
        }
        // Withdrawn is not forgotten: the key stays taken.
        await Begin();
        Assert.Equal("already-asked", (await In(s => s.AskAsync("alpha", Question()))).Answer);
    }

    [Fact]
    public async Task Only_the_owner_puts_a_withdrawn_question_back_and_their_answer_stands_over_the_withdrawal()
    {
        await Begin();
        await In(s => s.AskAsync("alpha", Question()));
        Assert.Equal("not-withdrawn", (await In(s => s.OwnerReopensQuestionAsync("alpha", "sms-provider"))).Answer);
        await In(s => s.WithdrawQuestionAsync("alpha", "sms-provider", "Fixed by #12."));

        Assert.Equal("reopened", (await In(s => s.OwnerReopensQuestionAsync("alpha", "sms-provider"))).Answer);
        Assert.Contains("sms-provider", Json(await In(s => s.StatusAsync("alpha"))));

        // Withdrawn again, then answered anyway: the answer is recorded and the withdrawal is gone.
        await In(s => s.WithdrawQuestionAsync("alpha", "sms-provider", "Fixed by #12."));
        Assert.Equal("recorded", (await In(s => s.OwnerAnswersAsync("alpha", "sms-provider", "The one we already pay for."))).Answer);
        await using (var ctx = NewCtx())
        {
            var q = ctx.StewardQuestions.Single(x => x.Key == "sms-provider");
            Assert.Null(q.WithdrawnAt);
            Assert.NotNull(q.Answer);
        }
        Assert.Equal("not-waiting", (await In(s => s.WithdrawQuestionAsync("alpha", "sms-provider", "Fixed by #12."))).Answer);
        Assert.Equal("not-waiting", (await In(s => s.OwnerReopensQuestionAsync("alpha", "sms-provider"))).Answer);
    }

    [Fact]
    public async Task A_question_is_withdrawn_only_inside_a_run()
    {
        await Begin();
        await In(s => s.AskAsync("alpha", Question()));
        await In(s => s.EndAsync("alpha", "asked", true));
        Assert.Equal("no-run", (await In(s => s.WithdrawQuestionAsync("alpha", "sms-provider", "Fixed by #12."))).Answer);
    }

    [Fact]
    public async Task A_question_must_carry_a_pick()
    {
        await Begin();
        var noPick = Question() with { Options = new[] { new BlockOption("One"), new BlockOption("Two") } };
        Assert.Equal("bad-request", (await In(s => s.AskAsync("alpha", noPick))).Answer);
    }

    [Fact]
    public async Task The_owners_answer_is_a_reason_to_run_and_reaches_the_next_run_once()
    {
        await Begin();
        await In(s => s.AskAsync("alpha", Question()));
        await In(s => s.EndAsync("alpha", "asked one question", true));
        Assert.False((await In0(s => s.DueAsync("alpha"))).Due);   // resting: nothing has changed

        Assert.Equal("recorded", (await In(s => s.OwnerAnswersAsync("alpha", "sms-provider", "The one we already pay for."))).Answer);
        var due = await In0(s => s.DueAsync("alpha"));
        Assert.True(due.Due);
        Assert.Contains("sms-provider", due.Reason);

        await Begin();
        await In(s => s.EndAsync("alpha", "applied the answer", true));
        Assert.False((await In0(s => s.DueAsync("alpha"))).Due);
        Assert.Equal("decisions", (await In(s => s.DecisionsAsync("alpha", "provider"))).Answer);
    }

    [Fact]
    public async Task What_the_owner_did_is_put_in_front_of_the_next_run_once()
    {
        // A line the board writes for the owner - a flag cleared, a slice's decisions made.
        await using (var ctx = NewCtx())
        {
            ctx.StewardEntries.Add(new StewardEntry { ProjectKey = "alpha", Kind = StewardEntryKind.OwnerSaid, Text = "Ticket 1: the deps flag is cleared for its change as it stands." });
            await ctx.SaveChangesAsync();
        }

        var first = System.Text.Json.JsonSerializer.Serialize((await Begin()).Data);
        Assert.Contains("the deps flag is cleared", first);
        await In(s => s.EndAsync("alpha", "applied it", true));

        var second = System.Text.Json.JsonSerializer.Serialize((await Begin()).Data);
        Assert.Contains("\"newInstructions\":[]", second);
    }

    [Fact]
    public async Task The_owners_decisions_are_written_out_to_the_repo_when_it_names_a_file_for_them()
    {
        Configure("full", """ "slices": "docs/units", "decisionsFile": "docs/decisions.md" """);
        await Begin();
        await In(s => s.AskAsync("alpha", Question()));
        await In(s => s.EndAsync("alpha", "asked", true));
        Assert.Empty(_git.Committed);   // nothing decided yet, so nothing to write

        await In(s => s.OwnerAnswersAsync("alpha", "sms-provider", "The one we already pay for."));
        await In(s => s.OwnerRecordsDecisionAsync("alpha", new StewardNewDecision("A ticket carries one whole outcome.", Convention: true)));

        var last = _git.Committed[^1];
        Assert.Equal("docs/decisions.md", last.Path);
        Assert.Contains("- **#1** The one we already pay for. (", last.Content);
        Assert.Contains("answering `sms-provider`: Which provider sends our texts?", last.Content);
        Assert.Contains("- **#2** A ticket carries one whole outcome.", last.Content);
    }

    [Fact]
    public async Task Every_call_is_read_at_once_and_nothing_else_is_ticked()
    {
        var id = await AtReview();
        await Begin();
        await In(s => s.RecordAsync("alpha", StewardEntryKind.Call, id, "Kept the wording."));
        await In(s => s.RecordAsync("alpha", StewardEntryKind.Call, id, "Took the shorter label."));
        await using (var ctx = NewCtx())
        {
            ctx.StewardEntries.Add(new StewardEntry { ProjectKey = "alpha", Kind = StewardEntryKind.BeforeRelease, TicketId = id, Text = "Run the migration." });
            await ctx.SaveChangesAsync();
        }

        Assert.Equal("recorded", (await In(s => s.OwnerReadsAllCallsAsync("alpha"))).Answer);
        Assert.All(Entries().Where(e => e.Kind == StewardEntryKind.Call), e => Assert.NotNull(e.HandledAt));
        Assert.Null(Entries().Single(e => e.Kind == StewardEntryKind.BeforeRelease).HandledAt);
    }

    [Fact]
    public async Task The_steward_cannot_write_what_the_owner_said()
    {
        var id = await AtReview();
        await Begin();
        Assert.Equal("refused", (await In(s => s.RecordAsync("alpha", StewardEntryKind.OwnerSaid, id, "Ship it."))).Answer);
        Assert.Equal("noted", (await In(s => s.RecordAsync("alpha", StewardEntryKind.Call, id, "Kept the wording: unit 1, A2."))).Answer);
    }

    [Fact]
    public async Task A_note_for_a_release_says_what_kind_it_is()
    {
        var id = await AtReview();
        await Begin();
        Assert.Equal("bad-request", (await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "Adds a table."))).Answer);
        Assert.Equal("bad-request", (await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "Adds a table.", "0"))).Answer);
        Assert.Equal("noted", (await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "Adds a table.", "Migration"))).Answer);

        var note = Entries().Single(e => e.Kind == StewardEntryKind.BeforeRelease);
        Assert.Equal(StewardReleaseKind.Migration, note.Release);
        Assert.Null(note.HandledAt);
    }

    [Fact]
    public async Task Ticking_a_note_off_and_sorting_it_are_the_owners()
    {
        var id = await AtReview();
        await Begin();
        await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "Words to check.", "note"));
        await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "It rounds down.", "note"));
        await In(s => s.RecordAsync("alpha", StewardEntryKind.Call, id, "Kept the wording."));
        var notes = Entries().Where(e => e.Kind == StewardEntryKind.BeforeRelease).OrderBy(e => e.Id).Select(e => e.Id).ToList();
        var (note, other) = (notes[0], notes[1]);
        var call = Entries().Single(e => e.Kind == StewardEntryKind.Call).Id;

        Assert.Equal("recorded", (await In(s => s.OwnerMarksEntryAsync("alpha", note, true, "migration"))).Answer);
        var row = Entries().Single(e => e.Id == note);
        Assert.Equal(StewardReleaseKind.Migration, row.Release);
        Assert.NotNull(row.HandledAt);

        Assert.Equal("recorded", (await In(s => s.OwnerMarksEntryAsync("alpha", note, false, null))).Answer);
        Assert.Null(Entries().Single(e => e.Id == note).HandledAt);

        // A call has no kind, and another project's line is not this one's to mark.
        Assert.Equal("bad-request", (await In(s => s.OwnerMarksEntryAsync("alpha", call, null, "migration"))).Answer);
        Assert.Equal("no-entry", (await In(s => s.OwnerMarksEntryAsync("bravo", note, true, null))).Answer);

        // Sorted into a job, a note is the to-do list's: the row goes and an item holding the release takes its place.
        await In(s => s.OwnerSortsReleaseNotesAsync("alpha", new Dictionary<int, string> { [other] = "config", [call] = "config", [9999] = "note" }));
        Assert.DoesNotContain(Entries(), e => e.Id == other);
        Assert.Null(Entries().Single(e => e.Id == call).Release);
        await using var ctx = NewCtx();
        var task = await ctx.OwnerTasks.SingleAsync();
        Assert.True(task.HoldsRelease);
        Assert.Equal(OwnerTaskKind.Config, task.Kind);
        Assert.Equal(OwnerTaskStatus.Open, task.Status);
        Assert.Equal(id, task.TicketId);
    }

    [Fact]
    public async Task A_config_note_for_a_release_goes_on_the_owners_list_and_holds_the_release()
    {
        var id = await Built(1, "A1, A2");
        await Begin();
        await In(s => s.SetOutcomeAsync("alpha", 1, "A1", "Done", false, null));
        await In(s => s.SetOutcomeAsync("alpha", 1, "A2", "Done", false, null));
        Assert.Equal("noted", (await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id,
            "Set PAYMENTS_WEBHOOK_SECRET in the stack's .env before this goes out.", "config", default, "before"))).Answer);
        Assert.DoesNotContain(Entries(), e => e.Kind == StewardEntryKind.BeforeRelease);

        var refused = await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true));
        Assert.Equal("notes-outstanding", refused.Answer);
        Assert.Contains("OT-", refused.Why);

        // The list names the slice the release is refused for: the ticket's, placed as the gate places it.
        var slices = await In0(s => s.ReleaseSliceOfTodosAsync("alpha"));
        Assert.Equal(1, Assert.Single(slices).Value.Unit);

        int taskId;
        await using (var ctx = NewCtx()) taskId = (await ctx.OwnerTasks.SingleAsync()).Id;
        await using (var ctx = NewCtx())
            Assert.Equal("recorded", (await new OwnerTaskService(ctx).DoneAsync(taskId, "Set it in the stack's .env.")).Answer);
        Assert.Equal("released", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true))).Answer);
    }

    [Fact]
    public async Task A_job_for_a_release_says_which_side_of_the_deploy_it_is_on()
    {
        var id = await Built(1, "A1, A2");
        await Begin();
        // Not said: refused, saying how to choose. Said for a kind that is read, not done: refused too.
        var unsaid = await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "Give the loader its role on the bucket.", "config"));
        Assert.Equal("bad-request", unsaid.Answer);
        Assert.Contains("'after'", unsaid.Why);
        Assert.Equal("bad-request", (await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "Words to check.", "words", default, "after"))).Answer);
        await using var ctx = NewCtx();
        Assert.False(await ctx.OwnerTasks.AnyAsync());
    }

    [Fact]
    public async Task A_job_for_after_the_deploy_is_linked_to_the_slice_and_never_holds_its_release()
    {
        var id = await Built(1, "A1, A2");
        await Begin();
        await In(s => s.SetOutcomeAsync("alpha", 1, "A1", "Done", false, null));
        await In(s => s.SetOutcomeAsync("alpha", 1, "A2", "Done", false, null));
        var r = await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id,
            "Give the warehouse loader a role on the bucket the deploy creates.", "config", default, "after"));
        Assert.Equal("noted", r.Answer);
        Assert.Contains("does not hold", r.Why);
        Assert.Equal("noted", (await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id,
            "Run the warehouse's load steps from the new bucket once it exists.", "action", default, "after"))).Answer);

        int[] after;
        await using (var ctx = NewCtx())
        {
            var tasks = await ctx.OwnerTasks.ToListAsync();
            Assert.Equal(2, tasks.Count);
            Assert.All(tasks, t => { Assert.True(t.AfterRelease); Assert.False(t.HoldsRelease); Assert.Equal(id, t.TicketId); Assert.Equal(1, t.Unit); });
            after = tasks.Select(t => t.Id).ToArray();
        }

        // Shown with its slice - the list and the plan both name it - but counted against nothing.
        var slices = await In0(s => s.ReleaseSliceOfTodosAsync("alpha"));
        Assert.All(after, a => Assert.Equal(1, slices[a].Unit));
        var plan = System.Text.Json.JsonSerializer.Serialize((await In(s => s.PlanViewAsync("alpha"))).Data);
        Assert.Contains("\"afterDeploy\":[{", plan);
        Assert.Contains("\"outstanding\":0", plan);

        // Both open, and the release goes out; each item is told its deploy is out.
        Assert.Equal("released", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true))).Answer);
        await using (var ctx = NewCtx())
        {
            var tasks = await ctx.OwnerTasks.Include(t => t.Notes).ToListAsync();
            Assert.All(tasks, t => Assert.Equal(OwnerTaskStatus.Open, t.Status));
            Assert.All(tasks, t => Assert.Contains(t.Notes, n => n.Text.Contains("is released")));
        }
    }

    [Fact]
    public async Task A_before_and_an_after_job_on_one_slice_hold_it_only_for_the_before()
    {
        var id = await Built(1, "A1, A2");
        await Begin();
        await In(s => s.SetOutcomeAsync("alpha", 1, "A1", "Done", false, null));
        await In(s => s.SetOutcomeAsync("alpha", 1, "A2", "Done", false, null));
        await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "Put the loader's key in the deploy's secrets.", "config", default, "before"));
        await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "Grant the loader a role on the new bucket.", "config", default, "after"));

        var refused = await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true));
        Assert.Equal("notes-outstanding", refused.Answer);
        int before, after;
        await using (var ctx = NewCtx())
        {
            before = (await ctx.OwnerTasks.SingleAsync(t => t.HoldsRelease)).Id;
            after = (await ctx.OwnerTasks.SingleAsync(t => t.AfterRelease)).Id;
        }
        Assert.Contains($"OT-{before}", refused.Why);
        Assert.DoesNotContain($"OT-{after}", refused.Why);

        await using (var ctx = NewCtx()) await new OwnerTaskService(ctx).DoneAsync(before, "Set.");
        Assert.Equal("released", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true))).Answer);
    }

    [Fact]
    public async Task The_owner_reads_the_plan_with_its_words()
    {
        var id = await AtReview();
        await using (var ctx = NewCtx())
        {
            var t = await ctx.Tickets.SingleAsync(x => x.Id == id);
            (t.PlanUnit, t.PlanOutcomes) = (1, "A1");
            await ctx.SaveChangesAsync();
        }
        var r = await In(s => s.PlanViewAsync("alpha"));
        Assert.Equal("plan", r.Answer);
        var json = System.Text.Json.JsonSerializer.Serialize(r.Data);
        // Each outcome carries its sentence, and the ticket that delivers it is named on it.
        Assert.Contains("\"Text\":\"One.\"", json);
        Assert.Contains($"\"Id\":{id}", json);
    }

    [Fact]
    public void A_spec_gives_each_outcome_its_sentence_and_its_heading()
    {
        var p = new StewardPlan("docs/units", StewardPlan.DefaultUnitFile, StewardPlan.DefaultAgreed,
            StewardPlan.DefaultDraft, StewardPlan.DefaultOutcome);
        var unit = TicketGitService.ReadUnit(p, 1, "docs/units/01-first.md", string.Join("\n",
            "# Unit 1: the first thing", "", "> **Status: agreed 2026-01-01.**", "",
            "## Outcomes", "", "### A. Signing in", "",
            "- **A1.** A person can sign in,", "  and lands on a home of their own.", "- **A2.** They can sign out.", "",
            "A paragraph that belongs to no outcome.", "",
            "### B. Paying", "", "- **B1.** They can save a card.", "- not an outcome", "",
            "## Decided", "", "- **A1.** mentioned again, and not a second outcome."));

        Assert.Equal("Unit 1: the first thing", TicketGitService.UnitTitle(unit));
        var groups = TicketGitService.UnitGroups(p, unit);
        Assert.Equal(new[] { "A. Signing in", "B. Paying" }, groups.Select(g => g.Heading));
        Assert.Equal("A person can sign in, and lands on a home of their own.", groups[0].Outcomes[0].Text);
        Assert.Equal(new[] { "A1", "A2" }, groups[0].Outcomes.Select(o => o.Outcome));
        Assert.Equal("They can save a card.", groups[1].Outcomes.Single().Text);
    }

    // ---- a unit, from a draft to released ---------------------------------------------

    private async Task<int> Built(int unit, string outcomes, TicketPhase phase = TicketPhase.Done)
    {
        await using var ctx = NewCtx();
        var t = new Ticket { ProjectKey = "alpha", Title = $"Work for {outcomes}", Phase = phase, PlanUnit = unit, PlanOutcomes = outcomes };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t.Id;
    }

    [Fact]
    public async Task The_owner_agrees_a_draft_from_the_board_and_it_is_the_same_commit()
    {
        Assert.Equal("already-agreed", (await In(s => s.OwnerAgreesUnitAsync("alpha", 1))).Answer);
        Assert.Equal("bad-request", (await In(s => s.OwnerAgreesUnitAsync("alpha", 9))).Answer);
        Assert.Empty(_git.Committed);

        Assert.Equal("agreed", (await In(s => s.OwnerAgreesUnitAsync("alpha", 2))).Answer);
        var (path, content) = _git.Committed.Single();
        Assert.Equal("docs/units/02-second.md", path);
        Assert.Contains($"**Status: agreed {DateTime.Now:yyyy-MM-dd}.**", content);
        Assert.DoesNotContain("draft", content);
        // Agreeing is news for the steward: there is now something to file against.
        await using var ctx = NewCtx();
        Assert.Contains("agreed slice 2", ctx.StewardStates.Single().DueReason);
        Assert.NotNull(ctx.StewardUnits.Single(u => u.Unit == 2).AgreedAt);
    }

    // ---- a unit's open decisions -------------------------------------------------------

    private const string WithDecisions = """
        # Unit 2: the second thing

        > **Status: draft, awaiting the owner.**

        - **A1.** One.

        ## To decide

        Each is open until the owner answers.

        - **Decide (#4) How long an invite lasts.** Options: (a) 14 days; (b) 30 days, or (c) never. **Pick: (b),** long enough for a slow reader.
        - **Decide (#5) The reminder.** A reminder a few days before it lapses, or none. **Pick: one reminder 3 days before.**
        - **(#6) Who sends it.** Options: (a) we do; (b) the business copies a link (the business is the sender).
          It is mail we start ourselves.

        ## Decided

        Nothing yet.

        ## Done means

        It works.
        """;

    [Fact]
    public void A_spec_lists_its_open_decisions_with_their_options_and_pick()
    {
        var open = UnitDecisions.Open(WithDecisions);
        Assert.Equal(new[] { 4, 5, 6 }, open.Select(d => d.Number));

        Assert.Equal("How long an invite lasts", open[0].Title);
        Assert.Equal(new[] { "a", "b", "c" }, open[0].Options.Select(o => o.Letter));
        Assert.Equal(new[] { "14 days", "30 days", "never" }, open[0].Options.Select(o => o.Text));
        Assert.Equal(new[] { "b" }, open[0].PickLetters);
        Assert.Equal("(b)", open[0].Pick);
        Assert.Equal("long enough for a slow reader.", open[0].PickWhy);

        // A pick that is not one of the letters is a pick all the same.
        Assert.Empty(open[1].Options);
        Assert.Empty(open[1].PickLetters);
        Assert.Equal("one reminder 3 days before", open[1].Pick);

        // A decision that asks two things picks two letters.
        var two = UnitDecisions.Open("## To decide\n\n- **(#8) Two things.** Options: (a) one; (b) two. And later: (c) three; (d) four. **Pick: (a) and (c):** both cheap.\n").Single();
        Assert.Equal(new[] { "a", "c" }, two.PickLetters);
        Assert.Equal("two", two.Options[1].Text);

        // "(the business)" is not an option, and a bullet runs on over its indented line.
        Assert.Equal(new[] { "we do", "the business copies a link (the business is the sender)" }, open[2].Options.Select(o => o.Text));
        Assert.Null(open[2].Pick);
        Assert.Contains("mail we start ourselves", open[2].Text);

        // The template's heading and the older one are read alike; a decided one is not open.
        Assert.Single(UnitDecisions.Open("## Decide\n\n- **Decide (#9) X.** Options: (a) one; (b) two.\n"));
        Assert.Empty(UnitDecisions.Open("## Decided\n\n- **(#9) X.** Decided by the owner 2026-01-01: (a) one.\n"));
    }

    [Fact]
    public void Settling_a_decision_moves_it_under_decided_in_the_owners_words()
    {
        var day = new DateTime(2026, 3, 4);
        var (text, said, no) = UnitDecisions.Settle(WithDecisions,
            new[] { new UnitDecisionChoice(4), new UnitDecisionChoice(6, "a", "Copying the link stays possible.") }, day);
        Assert.Null(no);
        Assert.Equal(new[] { "#4 (b), as picked", "#6 (a): Copying the link stays possible." }, said);
        Assert.Equal(new[] { 5 }, UnitDecisions.Open(text!).Select(d => d.Number));
        Assert.Contains("- **(#4) How long an invite lasts.** Decided by the owner 2026-03-04: (b) 30 days.", text);
        Assert.Contains("- **(#6) Who sends it.** Decided by the owner 2026-03-04: (a) we do. Copying the link stays possible.", text);
        // Under "Decided", after what it already said, and before the next section.
        Assert.True(text!.IndexOf("Nothing yet.") < text.IndexOf("(#4)") && text.IndexOf("(#6)") < text.IndexOf("## Done means"));

        // The last one settled takes the open section with it.
        var (all, _, _) = UnitDecisions.Settle(text, new[] { new UnitDecisionChoice(5) }, day);
        Assert.DoesNotContain("## To decide", all);
        Assert.Contains("Decided by the owner 2026-03-04: one reminder 3 days before.", all);

        // Nothing is written for a sheet that is half wrong.
        Assert.NotNull(UnitDecisions.Settle(WithDecisions, new[] { new UnitDecisionChoice(4), new UnitDecisionChoice(7) }, day).Refusal);
        Assert.NotNull(UnitDecisions.Settle(WithDecisions, new[] { new UnitDecisionChoice(4, "d") }, day).Refusal);
        // No pick to take and nothing said is no answer; something said is.
        Assert.NotNull(UnitDecisions.Settle(WithDecisions, new[] { new UnitDecisionChoice(6) }, day).Refusal);
        Assert.Null(UnitDecisions.Settle(WithDecisions, new[] { new UnitDecisionChoice(6, null, "Neither: we send it by hand.") }, day).Refusal);
    }

    [Fact]
    public async Task The_owner_agrees_a_unit_and_settles_its_decisions_in_one_commit()
    {
        _git.Second = WithDecisions;
        var r = await In(s => s.OwnerDecidesAsync("alpha", 2, new[] { new UnitDecisionChoice(4), new UnitDecisionChoice(5) }, true, null));
        Assert.Equal("agreed", r.Answer);
        var (path, content) = _git.Committed.Single();
        Assert.Equal("docs/units/02-second.md", path);
        Assert.Contains("**Status: agreed", content);
        Assert.Contains("(#4) How long an invite lasts.** Decided by the owner", content);
        // What was left open stays open for the steward to ask about.
        Assert.Equal(new[] { 6 }, UnitDecisions.Open(content).Select(d => d.Number));

        await using var ctx = NewCtx();
        Assert.Contains("agreed slice 2", ctx.StewardStates.Single().DueReason);
        Assert.Contains("#4 (b), as picked", ctx.StewardEntries.Single(e => e.Kind == StewardEntryKind.OwnerSaid).Text);
    }

    [Fact]
    public async Task A_question_can_ask_for_a_units_decisions_and_settling_them_answers_it()
    {
        _git.Second = WithDecisions;
        await Begin();
        var ask = Question("invite-picks") with { Convention = false, Options = null, Unit = 2, Decisions = new[] { 4, 5 } };
        // It names decisions the spec really leaves open, and a unit with them.
        Assert.Equal("bad-request", (await In(s => s.AskAsync("alpha", ask with { Decisions = new[] { 4, 9 } }))).Answer);
        Assert.Equal("bad-request", (await In(s => s.AskAsync("alpha", ask with { Unit = null }))).Answer);
        // Without options of its own: the decisions are its options.
        Assert.Equal("asked", (await In(s => s.AskAsync("alpha", ask))).Answer);

        Assert.Equal("decided", (await In(s => s.OwnerDecidesAsync("alpha", 2,
            new[] { new UnitDecisionChoice(4, "a"), new UnitDecisionChoice(5) }, false, "invite-picks"))).Answer);
        await using var ctx = NewCtx();
        var q = ctx.StewardQuestions.Single();
        Assert.Equal(2, q.PlanUnit);
        Assert.Equal("4,5", q.Decisions);
        Assert.Contains("#4 (a)", q.Answer);
        Assert.Contains("invite-picks", ctx.StewardStates.Single().DueReason);
        // Said once: as the answer, not again as an instruction beside it.
        Assert.DoesNotContain(ctx.StewardEntries, e => e.Kind == StewardEntryKind.OwnerSaid);
        Assert.Equal("not-waiting", (await In(s => s.OwnerDecidesAsync("alpha", 2, new[] { new UnitDecisionChoice(6, "a") }, false, "invite-picks"))).Answer);
    }

    [Fact]
    public void A_status_line_is_rewritten_only_when_the_result_reads_as_agreed()
    {
        var p = new StewardPlan("docs/units", StewardPlan.DefaultUnitFile, StewardPlan.DefaultAgreed,
            StewardPlan.DefaultDraft, StewardPlan.DefaultOutcome);
        var day = new DateTime(2026, 3, 4);

        var marked = TicketGitService.MarkAgreed(p, "# One\n\n> **Status: draft, awaiting the owner.** Written last week.\n\n- **A1.** One.\n", day);
        Assert.Equal("# One\n\n> **Status: agreed 2026-03-04.** Written last week.\n\n- **A1.** One.\n", marked);

        // No status, an agreed one, and a bold run that never closes on its line are all left alone.
        Assert.Null(TicketGitService.MarkAgreed(p, "# One\n\n- **A1.** One.\n", day));
        Assert.Null(TicketGitService.MarkAgreed(p, "> **Status: agreed 2026-01-01.**\n", day));
        Assert.Null(TicketGitService.MarkAgreed(p, "> **Status: draft\n\n**later**\n", day));
        // A project whose agreed line does not satisfy its own pattern gets nothing written.
        Assert.Null(TicketGitService.MarkAgreed(p with { AgreedLine = "**Status: ready.**" }, "> **Status: draft.**\n", day));
    }

    [Fact]
    public async Task A_unit_is_released_only_when_it_is_built_and_its_notes_are_dealt_with()
    {
        var id = await Built(1, "A1, A2");
        Assert.Equal("unit-not-agreed", (await In(s => s.OwnerReleasesUnitAsync("alpha", 2, true))).Answer);
        Assert.Equal("not-built", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true))).Answer);

        await Begin();
        await In(s => s.SetOutcomeAsync("alpha", 1, "A1", "Done", false, null));
        await In(s => s.SetOutcomeAsync("alpha", 1, "A2", "Done", false, null));
        await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "Adds a table.", "migration"));
        await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "It rounds down.", "note"));

        Assert.Equal("notes-outstanding", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true))).Answer);
        var migration = Entries().Single(e => e.Release == StewardReleaseKind.Migration).Id;
        await In(s => s.OwnerMarksEntryAsync("alpha", migration, true, null));

        Assert.Equal("released", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true))).Answer);
        // What was only to know went out with it.
        Assert.All(Entries().Where(e => e.Kind == StewardEntryKind.BeforeRelease), e => Assert.NotNull(e.HandledAt));
        await using (var ctx = NewCtx())
        {
            var row = ctx.StewardUnits.Single(u => u.Unit == 1);
            Assert.NotNull(row.ReleasedAt);
            Assert.Equal("abc", row.ReleasedSha);
        }
        Assert.Contains("\"stage\":\"released\"", System.Text.Json.JsonSerializer.Serialize((await In(s => s.PlanViewAsync("alpha"))).Data));

        Assert.Equal("already-released", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true))).Answer);
        Assert.Equal("recorded", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, false))).Answer);
        await using var after = NewCtx();
        Assert.Null(after.StewardUnits.Single(u => u.Unit == 1).ReleasedAt);
    }

    [Fact]
    public async Task Terms_hold_a_release_and_words_and_docs_do_not()
    {
        var id = await Built(1, "A1, A2");
        await Begin();
        await In(s => s.SetOutcomeAsync("alpha", 1, "A1", "Done", false, null));
        await In(s => s.SetOutcomeAsync("alpha", 1, "A2", "Done", false, null));
        Assert.Equal("noted", (await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "New hint under the short link box.", "words"))).Answer);
        Assert.Equal("noted", (await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "A line for CLAUDE.md.", "docs"))).Answer);
        Assert.Equal("noted", (await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "The charge-terms box now says who charges.", "terms"))).Answer);

        Assert.Equal("notes-outstanding", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true))).Answer);
        var terms = Entries().Single(e => e.Release == StewardReleaseKind.Terms).Id;
        await In(s => s.OwnerMarksEntryAsync("alpha", terms, true, null));
        Assert.Equal("released", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true))).Answer);
    }

    [Fact]
    public async Task Wording_sent_as_an_action_is_refused_as_not_a_job()
    {
        var id = await AtReview();
        await Begin();
        var r = await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, id, "Read the new words on the invite phone.", "action", default, "before"));
        Assert.Equal("not-a-job", r.Answer);
        Assert.DoesNotContain(Entries(), e => e.Kind == StewardEntryKind.BeforeRelease);
    }

    [Fact]
    public async Task A_note_with_no_unit_goes_out_with_the_next_release()
    {
        var loose = await AtReview();   // a ticket filed outside the plan
        await Built(1, "A1, A2");
        await Begin();
        await In(s => s.SetOutcomeAsync("alpha", 1, "A1", "Done", false, null));
        await In(s => s.SetOutcomeAsync("alpha", 1, "A2", "Done", false, null));
        await In(s => s.RecordAsync("alpha", StewardEntryKind.BeforeRelease, loose, "Set the variable.", "config", default, "before"));

        Assert.Equal("notes-outstanding", (await In(s => s.OwnerReleasesUnitAsync("alpha", 1, true))).Answer);
    }

    // ---- when a run is owed -----------------------------------------------------------

    [Fact]
    public async Task A_ticket_arriving_for_review_or_blocking_makes_a_run_due()
    {
        await Begin();
        await In(s => s.EndAsync("alpha", "nothing to do", true));
        Assert.False((await In0(s => s.DueAsync("alpha"))).Due);

        await using (var ctx = NewCtx())
        {
            var t = new Ticket { ProjectKey = "alpha", Title = "Nearly there", Phase = TicketPhase.Refining };
            ctx.Tickets.Add(t);
            await ctx.SaveChangesAsync();
            await new TicketService(ctx).TransitionAsync(t.Id, TicketPhase.NeedsReview, null, TransitionActor.Human);
        }
        var due = await In0(s => s.DueAsync("alpha"));
        Assert.True(due.Due);
        Assert.Contains("ready for review", due.Reason);
    }

    [Fact]
    public async Task A_resting_steward_runs_again_when_the_base_moves()
    {
        await Begin();
        await In(s => s.EndAsync("alpha", "nothing to do", true));
        _git.Head = "moved";
        Assert.True((await In0(s => s.DueAsync("alpha"))).Due);
    }

    [Fact]
    public async Task A_run_is_not_started_again_moments_after_the_last_one_began()
    {
        _minGap = TimeSpan.FromMinutes(5);
        Assert.True((await In0(s => s.DueAsync("alpha"))).Due);            // never run: due at once
        Assert.Equal("launching", (await In(s => s.LaunchingAsync("alpha"))).Answer);
        // The agent died before it could open the run. It is still an attempt, and not retried at once.
        Assert.False((await In0(s => s.DueAsync("alpha"))).Due);
    }

    [Fact]
    public async Task Only_the_next_unit_can_be_drafted_and_never_as_agreed()
    {
        await Begin();
        const string draft = "> **Status: draft, awaiting the owner.**\n\n## The walk-through this unit makes possible\n\nA person does something new (A1).\n\n## Outcomes\n\n- **A1.** Something new.\n";
        Assert.Equal("not-next", (await In(s => s.DraftUnitAsync("alpha", "04-later.md", draft))).Answer);
        Assert.Equal("bad-request", (await In(s => s.DraftUnitAsync("alpha", "02-second.md", draft.Replace("draft, awaiting the owner", "agreed")))).Answer);
        Assert.Equal("exists", (await In(s => s.DraftUnitAsync("alpha", "02-other-name.md", draft))).Answer);
        Assert.Equal("revised", (await In(s => s.DraftUnitAsync("alpha", "02-second.md", draft))).Answer);
    }

    // ---- a merge that outlasts the call --------------------------------------------------

    [Fact]
    public async Task A_merge_slower_than_a_call_answers_checking_and_the_next_call_joins_it()
    {
        var started = 0;
        var checks = new TaskCompletionSource<StewardReply>();
        var merges = new StewardMerges((_, _) => { started++; return checks.Task; }) { Wait = TimeSpan.FromMilliseconds(50) };

        Assert.Equal("checking", (await merges.MergeAsync("alpha", 1)).Answer);
        Assert.Equal("checking", (await merges.MergeAsync("alpha", 1)).Answer);

        checks.SetResult(new StewardReply("merged"));
        Assert.Equal("merged", (await merges.MergeAsync("alpha", 1)).Answer);
        Assert.Equal(1, started);

        // The answer was collected, so the next call is a new merge and not that one again.
        checks = new TaskCompletionSource<StewardReply>();
        checks.SetResult(new StewardReply("not-ready"));
        Assert.Equal("not-ready", (await merges.MergeAsync("alpha", 1)).Answer);
        Assert.Equal(2, started);
    }

    [Fact]
    public async Task A_kept_answer_is_not_handed_out_once_the_ticket_has_changed_since()
    {
        var started = 0;
        var checks = new TaskCompletionSource<StewardReply>();
        var stamp = "NeedsReview|tip-a|2|1";
        var merges = new StewardMerges((_, _) => { started++; return checks.Task; }, (_, _) => Task.FromResult<string?>(stamp))
            { Wait = TimeSpan.FromMilliseconds(50) };

        // The call that asked gave up before the answer came; the answer is kept.
        Assert.Equal("checking", (await merges.MergeAsync("alpha", 1)).Answer);
        checks.SetResult(new StewardReply("behind"));
        await Task.Delay(20);

        // The steward rebased in between: the kept 'behind' is about a branch that is gone.
        stamp = "NeedsReview|tip-b|0|1";
        checks = new TaskCompletionSource<StewardReply>();
        checks.SetResult(new StewardReply("merged"));
        Assert.Equal("merged", (await merges.MergeAsync("alpha", 1)).Answer);
        Assert.Equal(2, started);
    }

    [Fact]
    public async Task A_kept_answer_is_handed_out_while_the_ticket_is_as_it_was()
    {
        var started = 0;
        var checks = new TaskCompletionSource<StewardReply>();
        var stamp = "NeedsReview|tip-a|0|1";
        var merges = new StewardMerges((_, _) => { started++; return checks.Task; }, (_, _) => Task.FromResult<string?>(stamp))
            { Wait = TimeSpan.FromMilliseconds(50) };

        Assert.Equal("checking", (await merges.MergeAsync("alpha", 1)).Answer);
        checks.SetResult(new StewardReply("check-failed"));
        await Task.Delay(20);
        Assert.Equal("check-failed", (await merges.MergeAsync("alpha", 1)).Answer);
        Assert.Equal(1, started);

        // A merge that succeeded moved the ticket to Done, and its answer still reaches the steward.
        checks = new TaskCompletionSource<StewardReply>();
        Assert.Equal("checking", (await merges.MergeAsync("alpha", 1)).Answer);
        checks.SetResult(new StewardReply("merged"));
        await Task.Delay(20);
        stamp = "Done|tip-a|0|0";
        Assert.Equal("merged", (await merges.MergeAsync("alpha", 1)).Answer);
        Assert.Equal(2, started);
    }

    [Fact]
    public async Task A_call_that_drops_does_not_take_the_merge_with_it()
    {
        var started = 0;
        var checks = new TaskCompletionSource<StewardReply>();
        var merges = new StewardMerges((_, _) => { started++; return checks.Task; }) { Wait = TimeSpan.FromMinutes(5) };

        using var dropped = new CancellationTokenSource();
        var call = merges.MergeAsync("alpha", 1, dropped.Token);
        dropped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        checks.SetResult(new StewardReply("merged"));
        Assert.Equal("merged", (await merges.MergeAsync("alpha", 1)).Answer);
        Assert.Equal(1, started);
    }

    [Fact]
    public async Task A_base_that_moved_while_the_checks_ran_gets_no_merge()
    {
        Configure("full", """
            "slices": "docs/units",
            "mergeChecks": [ { "name": "tests", "run": "run-tests" } ]
            """);
        var id = await AtReview();
        await Begin();
        // Another ticket merged while this one was being checked.
        _git.DuringCheck = () => { _git.Behind = 1; return Task.CompletedTask; };

        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("behind", r.Answer);
        Assert.Contains("while ticket", r.Why);
        Assert.Empty(_git.Merged);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);
    }

    [Fact]
    public async Task A_branch_that_moved_while_the_checks_ran_gets_no_merge()
    {
        Configure("full", """
            "slices": "docs/units",
            "mergeChecks": [ { "name": "tests", "run": "run-tests" } ]
            """);
        var id = await AtReview();
        await Begin();
        _git.DuringCheck = () => { _git.Tip = "reworked1234"; return Task.CompletedTask; };

        Assert.Equal("behind", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Empty(_git.Merged);
    }

    [Fact]
    public async Task A_run_that_ended_during_the_checks_gets_no_merge()
    {
        Configure("full", """
            "slices": "docs/units",
            "mergeChecks": [ { "name": "tests", "run": "run-tests" } ]
            """);
        var id = await AtReview();
        await Begin();
        _git.DuringCheck = () => In(s => s.EndAsync("alpha", "ended early", false));

        Assert.Equal("no-run", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Empty(_git.Merged);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);
    }

    // ---- fakes ------------------------------------------------------------------------

    private sealed class FakeFlags(params StewardFlag[] flags) : IStewardProjectFlags
    {
        public Task<IReadOnlyList<StewardFlag>> RunAsync(string projectKey, StewardFlagInput input, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StewardFlag>>(flags);
    }

    // ---- a run that dies part-way ----------------------------------------------------

    private async Task<string> BeginJson() => System.Text.Json.JsonSerializer.Serialize((await Begin()).Data);

    [Fact]
    public async Task A_run_that_dies_part_way_leaves_its_answers_and_reasons_for_the_next()
    {
        await Begin();
        await In(s => s.AskAsync("alpha", Question()));
        await In(s => s.EndAsync("alpha", "asked one question", false));
        await In(s => s.OwnerAnswersAsync("alpha", "sms-provider", "The one we already pay for."));

        // Handed the answer, then killed before steward_end.
        Assert.Contains("The one we already pay for.", await BeginJson());
        await using (var c = NewCtx()) Assert.True(await Steward(c).AbandonRunAsync("alpha", "the process ended"));
        await using (var ctx = NewCtx())
        {
            var st = await ctx.StewardStates.FindAsync("alpha");
            Assert.Contains("the owner answered sms-provider", st!.DueReason);
            Assert.Contains("the last run did not finish", st.DueReason);
            Assert.Null((await ctx.StewardQuestions.SingleAsync()).AnswerDeliveredAt);
        }

        // The next run is handed the same answer, and why it is due.
        var again = await BeginJson();
        Assert.Contains("The one we already pay for.", again);
        Assert.Contains("the last run did not finish", again);
    }

    [Fact]
    public async Task A_run_that_ends_settles_what_it_was_handed_and_keeps_what_came_in_meanwhile()
    {
        await Begin();
        await In(s => s.AskAsync("alpha", Question()));
        await In(s => s.AskAsync("alpha", Question("map-provider")));
        await In(s => s.EndAsync("alpha", "asked two questions", false));
        await In(s => s.OwnerAnswersAsync("alpha", "sms-provider", "The one we already pay for."));

        await Begin();
        // While it runs: the owner answers the other, and a ticket comes for review.
        await Task.Delay(20);
        await In(s => s.OwnerAnswersAsync("alpha", "map-provider", "None."));
        await using (var c = NewCtx()) await Steward(c).MarkDueAsync("alpha", "#9 is ready for review");
        Assert.Equal("ended", (await In(s => s.EndAsync("alpha", "applied an answer", false))).Answer);

        await using var ctx = NewCtx();
        var st = (await ctx.StewardStates.FindAsync("alpha"))!;
        Assert.DoesNotContain("sms-provider", st.DueReason);
        Assert.Contains("map-provider", st.DueReason);
        Assert.Contains("#9 is ready for review", st.DueReason);
        Assert.Null(st.RunDueReason);
        var qs = await ctx.StewardQuestions.ToListAsync();
        Assert.NotNull(qs.Single(q => q.Key == "sms-provider").AnswerDeliveredAt);
        Assert.Null(qs.Single(q => q.Key == "map-provider").AnswerDeliveredAt);
    }

    // ---- ticket notes ----------------------------------------------------------------

    private static string Json(StewardReply r) => System.Text.Json.JsonSerializer.Serialize(r.Data);

    [Fact]
    public async Task A_ticket_note_is_shown_by_review_and_status_until_it_is_closed()
    {
        var id = await AtReview();
        Assert.Equal("no-run", (await In(s => s.NoteTicketAsync("alpha", id, "Merge it once rebased."))).Answer);

        await Begin();
        var noted = await In(s => s.NoteTicketAsync("alpha", id, "When it merges, set A1 Done."));
        Assert.Equal("noted", noted.Answer);
        var noteId = (int)noted.Data!.GetType().GetProperty("id")!.GetValue(noted.Data)!;

        Assert.Contains("When it merges, set A1 Done.", Json(await In(s => s.ReviewAsync("alpha", id))));
        var status = Json(await In(s => s.StatusAsync("alpha")));
        Assert.Contains("ticketNotes", status);
        Assert.Contains("When it merges, set A1 Done.", status);

        // A run that dies keeps it: the next run is still shown it.
        await using (var c = NewCtx()) await Steward(c).AbandonRunAsync("alpha", "killed");
        Assert.Contains("When it merges, set A1 Done.", await BeginJson());

        Assert.Equal("done", (await In(s => s.DoneWithAsync("alpha", noteId))).Answer);
        Assert.Equal("already-done", (await In(s => s.DoneWithAsync("alpha", noteId))).Answer);
        Assert.DoesNotContain("set A1 Done", Json(await In(s => s.ReviewAsync("alpha", id))));
        Assert.DoesNotContain("set A1 Done", Json(await In(s => s.StatusAsync("alpha"))));
    }

    [Fact]
    public async Task A_ticket_note_is_one_thing_on_a_ticket_of_this_project()
    {
        var id = await AtReview();
        await Begin();
        Assert.Equal("bad-request", (await In(s => s.NoteTicketAsync("alpha", id, "  "))).Answer);
        Assert.Equal("bad-request", (await In(s => s.NoteTicketAsync("alpha", id, new string('x', StewardService.TicketNoteMaxChars + 1)))).Answer);
        Assert.NotEqual("noted", (await In(s => s.NoteTicketAsync("alpha", id + 50, "No such ticket."))).Answer);
        Assert.Equal("not-found", (await In(s => s.DoneWithAsync("alpha", 9999))).Answer);
        // Only a ticket note can be closed this way, not a call or a release note.
        await In(s => s.RecordAsync("alpha", StewardEntryKind.Call, id, "Kept the wording."));
        var call = Entries().Single(e => e.Kind == StewardEntryKind.Call).Id;
        Assert.Equal("not-found", (await In(s => s.DoneWithAsync("alpha", call))).Answer);
    }

    [Fact]
    public async Task Propose_mode_only_says_it_would_note_a_ticket()
    {
        Configure("propose");
        var id = await AtReview();
        await Begin();
        Assert.Equal("proposed", (await In(s => s.NoteTicketAsync("alpha", id, "When it merges, set A1 Done."))).Answer);
        Assert.DoesNotContain(Entries(), e => e.Kind == StewardEntryKind.TicketNote);
    }

    [Fact]
    public async Task Taking_a_ticket_out_of_the_plan_closes_its_notes()
    {
        var id = await Loose();
        Assert.Equal("linked", (await In(s => s.LinkTicketAsync(id, 1, new[] { "A1" }))).Answer);
        await Begin();
        await In(s => s.NoteTicketAsync("alpha", id, "When it merges, set A1 Done."));
        await In(s => s.LinkTicketAsync(id, null, null));
        Assert.NotNull(Entries().Single(e => e.Kind == StewardEntryKind.TicketNote).HandledAt);
    }

    // ---- rulings ----------------------------------------------------------------------

    private const string InfraRule = "A by-inspection pass on an infra/ change is fine when a test asserts the config.";

    private async Task<int> Ruled()
    {
        var r = await In(s => s.RuleAsync("alpha", InfraRule, "the owner's answer infra-checks"));
        Assert.Equal("ruled", r.Answer);
        return Entries().Single(e => e.Kind == StewardEntryKind.Ruling).Id;
    }

    [Fact]
    public async Task A_ruling_applies_at_once_and_every_run_is_handed_it()
    {
        Assert.Equal("no-run", (await In(s => s.RuleAsync("alpha", InfraRule, "x"))).Answer);
        await Begin();
        var id = await Ruled();
        Assert.Equal("already-ruled", (await In(s => s.RuleAsync("alpha", InfraRule.ToUpperInvariant(), "again"))).Answer);
        Assert.Contains("infra-checks", Json(await In(s => s.StatusAsync("alpha"))));
        await In(s => s.EndAsync("alpha", "ruled once", false));
        Assert.Contains(InfraRule, await BeginJson());

        // Keeping it changes nothing for the steward but the owner's mark.
        Assert.Equal("kept", (await In(s => s.OwnerKeepsRulingAsync("alpha", id))).Answer);
        Assert.Contains("\"keptByOwner\":true", Json(await In(s => s.StatusAsync("alpha"))));
    }

    [Fact]
    public async Task A_ruling_must_say_what_it_rests_on()
    {
        await Begin();
        Assert.Equal("bad-request", (await In(s => s.RuleAsync("alpha", InfraRule, " "))).Answer);
        Assert.Equal("bad-request", (await In(s => s.RuleAsync("alpha", "", "the spec"))).Answer);
        Assert.Equal("bad-request", (await In(s => s.RuleAsync("alpha", new string('x', StewardService.RulingMaxChars + 1), "the spec"))).Answer);
        Assert.Equal("not-found", (await In(s => s.RuleAsync("alpha", InfraRule, "the spec", 999))).Answer);
    }

    [Fact]
    public async Task A_reversed_ruling_stops_being_handed_over_and_its_reversal_reaches_the_next_run_once()
    {
        await Begin();
        var id = await Ruled();
        await In(s => s.EndAsync("alpha", "ruled once", false));

        Assert.Equal("bad-request", (await In(s => s.OwnerReversesRulingAsync("alpha", id, "  "))).Answer);
        Assert.Equal("reversed", (await In(s => s.OwnerReversesRulingAsync("alpha", id, "Every infra/ change is run on the stack."))).Answer);
        Assert.Equal("bad-request", (await In(s => s.OwnerKeepsRulingAsync("alpha", id))).Answer);
        await using (var c = NewCtx()) Assert.Contains($"the owner reversed ruling {id}", (await c.StewardStates.FindAsync("alpha"))!.DueReason);

        // Handed to the next run, which dies: handed again.
        var first = await BeginJson();
        Assert.Contains("Every infra/ change is run on the stack.", first);
        Assert.DoesNotContain($"\"restsOn\"", first);
        await using (var c = NewCtx()) await Steward(c).AbandonRunAsync("alpha", "killed");
        Assert.Contains("Every infra/ change is run on the stack.", await BeginJson());

        // Once a run ends properly, it is delivered and not handed over again.
        await In(s => s.EndAsync("alpha", "applied the reversal", false));
        Assert.DoesNotContain("Every infra/ change is run on the stack.", await BeginJson());
    }

    [Fact]
    public async Task The_owners_tick_box_does_not_reach_rulings_or_ticket_notes()
    {
        var t = await AtReview();
        await Begin();
        var id = await Ruled();
        await In(s => s.NoteTicketAsync("alpha", t, "When it merges, set A1 Done."));
        var note = Entries().Single(e => e.Kind == StewardEntryKind.TicketNote).Id;
        Assert.Equal("bad-request", (await In(s => s.OwnerMarksEntryAsync("alpha", id, true, null))).Answer);
        Assert.Equal("bad-request", (await In(s => s.OwnerMarksEntryAsync("alpha", note, true, null))).Answer);
    }

    // ---- what it learned about the repo --------------------------------------------------

    [Fact]
    public async Task A_learned_fact_is_queued_at_once_and_survives_a_run_that_dies()
    {
        Assert.Equal("no-run", (await In(s => s.LearnedAsync("alpha", "The day read is loadDay in core/day.ts."))).Answer);
        await Begin();
        Assert.Equal("queued", (await In(s => s.LearnedAsync("alpha", "The day read is  loadDay in core/day.ts.", "Day Read!"))).Answer);
        Assert.Equal("already-queued", (await In(s => s.LearnedAsync("alpha", "the day read is loadDay in core/day.ts."))).Answer);
        Assert.Contains("loadDay", Json(await In(s => s.StatusAsync("alpha"))));

        await using (var c = NewCtx()) await Steward(c).AbandonRunAsync("alpha", "killed");
        await using (var c = NewCtx())
        {
            var q = await Steward(c).UnplacedAsync("alpha");
            Assert.Equal("The day read is loadDay in core/day.ts.", Assert.Single(q).Text);
            Assert.Equal("day-read", q[0].Placed);   // its suggested key, as the store spells keys
        }
    }

    [Fact]
    public async Task A_placed_fact_leaves_the_queue_and_says_where_it_went()
    {
        await Begin();
        await In(s => s.LearnedAsync("alpha", "Port 52547 is free for the emulator."));
        int id;
        await using (var c = NewCtx()) id = (await Steward(c).UnplacedAsync("alpha")).Single().Id;

        Assert.Equal("placed", (await In(s => s.PlacedAsync("alpha", id, "new note emulator-port"))).Answer);
        Assert.Equal("already-placed", (await In(s => s.PlacedAsync("alpha", id, "folded into x"))).Answer);
        Assert.Equal("not-found", (await In(s => s.PlacedAsync("alpha", id + 99, "x"))).Answer);
        var e = Entries().Single(x => x.Kind == StewardEntryKind.Learned);
        Assert.Equal("new note emulator-port", e.Placed);
        Assert.NotNull(e.HandledAt);
        Assert.DoesNotContain("52547", Json(await In(s => s.StatusAsync("alpha"))));
        Assert.Equal("bad-request", (await In(s => s.OwnerMarksEntryAsync("alpha", id, false, null))).Answer);
    }

    [Fact]
    public async Task A_learned_fact_is_one_fact_and_propose_only_says_so()
    {
        await Begin();
        Assert.Equal("bad-request", (await In(s => s.LearnedAsync("alpha", "  "))).Answer);
        Assert.Equal("bad-request", (await In(s => s.LearnedAsync("alpha", new string('x', StewardService.LearnedMaxChars + 1)))).Answer);
        Configure("propose");
        Assert.Equal("proposed", (await In(s => s.LearnedAsync("alpha", "The seed has two businesses."))).Answer);
        Assert.DoesNotContain(Entries(), e => e.Kind == StewardEntryKind.Learned);
    }

    // ---- the briefing, without a memo -------------------------------------------------

    [Fact]
    public async Task Every_run_is_handed_what_the_last_three_runs_did_newest_first_and_no_memo()
    {
        foreach (var n in new[] { "one", "two", "three", "four" })
        {
            await Begin();
            await In(s => s.EndAsync("alpha", $"Run {n}.", false));
        }
        await Begin();
        await using (var c = NewCtx()) await Steward(c).AbandonRunAsync("alpha", "the process ended");

        var status = Json(await In(s => s.StatusAsync("alpha")));
        Assert.Contains("recentRuns", status);
        Assert.Contains("Did not finish: the process ended.", status);
        Assert.Contains("Run four.", status);
        Assert.Contains("Run three.", status);
        Assert.DoesNotContain("Run two.", status);
        Assert.True(status.IndexOf("Did not finish", StringComparison.Ordinal) < status.IndexOf("Run four.", StringComparison.Ordinal));
        Assert.DoesNotContain("\"memo", status);
    }

    [Fact]
    public async Task The_briefing_lists_every_open_outcome_in_every_agreed_unit_not_only_the_earliest()
    {
        _git.Second = "> **Status: agreed 2026-01-02.**\n\n- **A1.** One.\n- **A2.** Two.\n";
        await using (var ctx = NewCtx())
        {
            ctx.StewardOutcomes.AddRange(
                new StewardOutcome { ProjectKey = "alpha", Unit = 1, Outcome = "A1", State = StewardOutcomeState.Done },
                new StewardOutcome { ProjectKey = "alpha", Unit = 1, Outcome = "A2", State = StewardOutcomeState.InProgress, Note = "Waits on the owner for weeks." },
                new StewardOutcome { ProjectKey = "alpha", Unit = 2, Outcome = "A1", State = StewardOutcomeState.NotStarted, MoreToFile = true, Note = "File after #9 merges." },
                new StewardOutcome { ProjectKey = "alpha", Unit = 2, Outcome = "A2", State = StewardOutcomeState.Done });
            await ctx.SaveChangesAsync();
        }

        var status = Json(await In(s => s.StatusAsync("alpha")));
        Assert.Contains("Waits on the owner for weeks.", status);   // unit 1, the earliest with work left
        Assert.Contains("File after #9 merges.", status);           // unit 2, which used to be hidden behind it
        Assert.Contains("\"unit\":2,\"outcome\":\"A1\"", status);
        Assert.DoesNotContain("\"unit\":1,\"outcome\":\"A1\"", status);   // Done: nothing for a run to do
        Assert.DoesNotContain("\"unit\":2,\"outcome\":\"A2\"", status);
    }

    [Fact]
    public async Task A_decision_comes_back_with_every_option_it_was_picked_from()
    {
        await Begin();
        await In(s => s.AskAsync("alpha", Question()));
        await In(s => s.OwnerAnswersAsync("alpha", "sms-provider", "A new one (Costs money). Only for texts."));

        var d = Json(await In(s => s.DecisionsAsync("alpha", null)));
        Assert.Contains("\"Label\":\"A new one\",\"Detail\":\"Costs money\",\"Picked\":true,\"StewardsPick\":false", d);
        Assert.Contains("\"Label\":\"The one we already pay for\",\"Detail\":\"No new bill\",\"Picked\":false,\"StewardsPick\":true", d);
        // A search finds it by an option it turned down, too.
        Assert.Contains("sms-provider", Json(await In(s => s.DecisionsAsync("alpha", "no new bill"))));
    }

    // ---- the gaps its own tools left --------------------------------------------------

    [Fact]
    public async Task A_review_that_fits_comes_whole_and_one_part_comes_alone()
    {
        var id = await AtReview();
        var whole = Json(await In(s => s.ReviewAsync("alpha", id)));
        Assert.Contains("\"description\"", whole);
        Assert.Contains("\"qaItems\"", whole);
        Assert.Contains("\"flags\"", whole);

        var checks = Json(await In(s => s.ReviewAsync("alpha", id, "checks")));
        Assert.Contains("\"qaItems\"", checks);
        Assert.Contains("\"title\"", checks);
        Assert.DoesNotContain("\"description\"", checks);
        Assert.Equal("bad-request", (await In(s => s.ReviewAsync("alpha", id, "everything"))).Answer);
    }

    [Fact]
    public async Task A_review_too_long_to_send_whole_comes_as_its_head_and_flags_with_each_parts_size()
    {
        var id = await AtReview();
        await using (var c = NewCtx())
        {
            var t = await c.Tickets.FindAsync(id);
            t!.Description = new string('d', StewardService.ReviewMaxChars + 100);
            await c.SaveChangesAsync();
        }
        var r = await In(s => s.ReviewAsync("alpha", id));
        Assert.Contains("part", r.Why);
        var head = Json(r);
        Assert.Contains("\"flags\"", head);
        Assert.Contains("\"parts\"", head);
        Assert.DoesNotContain("dddddddddd", head);
        Assert.Contains("dddddddddd", Json(await In(s => s.ReviewAsync("alpha", id, "record"))));
    }

    [Fact]
    public async Task A_run_is_told_which_of_its_reasons_the_board_has_moved_past()
    {
        var atReview = await AtReview();
        await using (var c = NewCtx())
        {
            var st = Steward(c);
            await st.MarkDueAsync("alpha", $"#{atReview} is blocked");        // answered since: now at review
            await st.MarkDueAsync("alpha", $"#{atReview} is ready for review");
            await st.MarkDueAsync("alpha", "the owner answered sms-provider");
        }
        var begin = (await Begin()).Data!;
        var because = (string)begin.GetType().GetProperty("because")!.GetValue(begin)!;
        var gone = (List<string>)begin.GetType().GetProperty("noLongerSo")!.GetValue(begin)!;
        Assert.Contains($"#{atReview} is ready for review", because);
        Assert.Contains("the owner answered sms-provider", because);
        Assert.DoesNotContain("is blocked", because);
        Assert.Equal($"#{atReview} is blocked (now NeedsReview)", Assert.Single(gone));
    }

    [Fact]
    public void The_lines_that_name_a_failure_are_picked_out_of_the_whole_output()
    {
        var output = new[]
        {
            "> vitest run", " RUN  v2.1.0",
            " FAIL  src/day.test.ts > the day read > lists a missed visit",
            "AssertionError: expected 2 to be 3",
            "   at src/day.test.ts:41:17",
        }.Concat(Enumerable.Range(1, 80).Select(i => $"  ok line {i}"))
         .Concat(new[] { " Test Files  1 failed | 40 passed (41)", "      Tests  1 failed | 900 passed (901)" }).ToList();

        var picked = CheckFailures.Pick(output);
        Assert.Contains(picked, l => l.Contains("FAIL  src/day.test.ts"));
        Assert.Contains(picked, l => l.Contains("AssertionError: expected 2 to be 3"));
        Assert.Contains(picked, l => l.Contains("src/day.test.ts:41:17"));   // the line after, for where
        Assert.Contains(picked, l => l.Contains("1 failed | 900 passed"));
        Assert.DoesNotContain(picked, l => l.Contains("ok line 40"));
        Assert.Empty(CheckFailures.Pick(new[] { "all good", "0 failed" }));
    }

    [Fact]
    public void Only_slow_is_every_failing_test_out_of_its_own_time_and_nothing_else()
    {
        Assert.True(CheckFailures.OnlySlow(OnlyTimeouts, Slow));
        // The run list's own spelling: a cross, then the reason on the next line.
        Assert.True(CheckFailures.OnlySlow(new[] { "   × src/a.db.test.ts > makes an order 20012ms", "     → Test timed out in 20000ms." }, Slow));

        // A failing test that names no timeout, an assertion, a crashed worker: not only slow.
        Assert.False(CheckFailures.OnlySlow(OnlyTimeouts.Append(" FAIL  src/b.test.ts > adds").Append("  at b.test.ts:4").ToArray(), Slow));
        Assert.False(CheckFailures.OnlySlow(OnlyTimeouts.Append("AssertionError: expected 1 to be 2").ToArray(), Slow));
        Assert.False(CheckFailures.OnlySlow(OnlyTimeouts.Append("Error: [vitest-pool]: Worker forks emitted error.").ToArray(), Slow));
        Assert.False(CheckFailures.OnlySlow(OnlyTimeouts.Append("src/x.ts(3,1): error TS2304: Cannot find name 'y'.").ToArray(), Slow));

        // Nothing named, or nothing to match by.
        Assert.False(CheckFailures.OnlySlow(new[] { "Error: Test timed out in 20000ms." }, Slow));
        Assert.False(CheckFailures.OnlySlow(Array.Empty<string>(), Slow));
        Assert.False(CheckFailures.OnlySlow(OnlyTimeouts, ""));
    }

    /// <summary>vitest 5's own shape: the run list names each test with no reason, the summary names it again with one.</summary>
    private static readonly IReadOnlyList<string> ListedThenSummed = CheckFailures.Pick(new[]
    {
        " \u276F src/orders.db.test.ts (14 tests | 2 failed) 95000ms",
        "     \u00D7 AC6: no order names a customer 20022ms",
        "     \u00D7 AC8: a cancel sends one notice 20007ms",
        "\u23AF\u23AF\u23AF Failed Tests 2 \u23AF\u23AF\u23AF",
        " FAIL  |db| src/orders.db.test.ts > one day off (C1) > AC6: no order names a customer",
        "Error: Test timed out in 20000ms.",
        "If this is a long-running test, pass a timeout value as the last argument or configure it globally with \"testTimeout\".",
        " FAIL  |db| src/orders.db.test.ts > one day off (C1) > AC8: a cancel sends one notice",
        "Error: Test timed out in 20000ms.",
        " Test Files  1 failed | 300 passed (301)",
    });

    [Fact]
    public void A_run_list_line_with_no_reason_is_slow_when_its_summary_line_says_so()
    {
        Assert.True(CheckFailures.OnlySlow(ListedThenSummed, Slow));
        Assert.Equal(new[] { "src/orders.db.test.ts" }, CheckFailures.TestFiles(ListedThenSummed));

        // A listed test the summary does not call slow is not only slow, and cannot be run on its own.
        var unpaired = ListedThenSummed.Append("     \u00D7 AC9: one row per channel 312ms").ToArray();
        Assert.False(CheckFailures.OnlySlow(unpaired, Slow));
        Assert.Empty(CheckFailures.TestFiles(unpaired));
    }

    [Fact]
    public async Task A_merge_refused_as_not_ready_says_where_the_ticket_went_and_why()
    {
        var id = await AtReview();
        await using (var c = NewCtx())
            await new TicketService(c).TransitionAsync(id, TicketPhase.NeedsImplementation, "Rebase conflict in src/day.ts");
        await Begin();
        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("not-ready", r.Answer);
        Assert.Contains("left NeedsReview for NeedsImplementation", r.Why);
        Assert.Contains("Rebase conflict in src/day.ts", r.Why);
    }

    [Fact]
    public async Task A_ticket_with_nothing_to_merge_is_closed_in_full_mode_with_its_reason_on_the_record()
    {
        _git.Ahead = 0;
        var id = await AtReview();
        await Begin();
        var merge = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("nothing-to-merge", merge.Answer);
        Assert.Contains("steward_close_unchanged", merge.Why);

        Assert.Equal("bad-request", (await In(s => s.CloseUnchangedAsync("alpha", id, " "))).Answer);
        Assert.Equal("closed", (await In(s => s.CloseUnchangedAsync("alpha", id, "The day read already lists missed visits (#280)."))).Answer);
        Assert.Equal(TicketPhase.Done, (await Reload(id)).Phase);
        Assert.Contains("nothing to merge", Entries().Single(e => e.Kind == StewardEntryKind.Call).Text);
    }

    [Fact]
    public async Task Closing_unchanged_is_refused_with_commits_to_merge_or_outside_full_mode()
    {
        var id = await AtReview();
        await Begin();
        Assert.Equal("has-commits", (await In(s => s.CloseUnchangedAsync("alpha", id, "Already there."))).Answer);
        _git.Ahead = 0;
        Configure("manage");
        Assert.Equal("not-in-this-mode", (await In(s => s.CloseUnchangedAsync("alpha", id, "Already there."))).Answer);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);
    }

    // ---- tickets that need no work: closed with a resolution, never deleted -----------

    private async Task<int> BlockedBug(TicketOriginKind origin = TicketOriginKind.FoundInRun, string? branch = null,
        TicketPhase before = TicketPhase.Speculating)
    {
        await using var ctx = NewCtx();
        var t = new Ticket { ProjectKey = "alpha", Title = "Day view drops a visit", Phase = before, IsBug = true, Origin = origin, Branch = branch };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        await new TicketService(ctx).TransitionAsync(t.Id, TicketPhase.Blocked, "The owner decided in #12 this is intended. I cannot close a ticket.");
        return t.Id;
    }

    [Fact]
    public async Task A_blocked_bug_that_is_not_one_is_closed_with_its_resolution_and_stays_on_the_record()
    {
        var id = await BlockedBug();
        await Begin();
        Assert.Equal("bad-request", (await In(s => s.CloseNotNeededAsync("alpha", id, "NotABug", " "))).Answer);
        Assert.Equal("bad-request", (await In(s => s.CloseNotNeededAsync("alpha", id, "Spam", "No."))).Answer);

        var r = await In(s => s.CloseNotNeededAsync("alpha", id, "notabug", "Decision #12: a cancelled visit is meant to leave the day view."));
        Assert.Equal("closed", r.Answer);

        var t = await Reload(id);
        Assert.Equal(TicketPhase.Done, t.Phase);
        Assert.Equal(TicketResolution.NotABug, t.Resolution);
        Assert.Null(t.BlockedReason);
        Assert.Contains("not a bug", Entries().Single(e => e.Kind == StewardEntryKind.Call && e.TicketId == id).Text);
        await using var ctx = NewCtx();
        var close = ctx.PhaseTransitions.AsNoTracking().Where(p => p.TicketId == id).OrderBy(p => p.Id).ToList().Last();
        Assert.Equal((TicketPhase.Blocked, TicketPhase.Done, TransitionActor.Steward), (close.From, close.To, close.Actor));
        Assert.StartsWith("Closed as not a bug", close.Reason);
    }

    [Fact]
    public async Task Closing_as_not_needed_is_refused_for_the_owners_tickets_work_on_a_branch_a_running_ticket_and_outside_full_mode()
    {
        var owners = await BlockedBug(TicketOriginKind.Owner);
        var withWork = await BlockedBug(branch: "ticket-9");
        int running;
        await using (var ctx = NewCtx())
        {
            var t = new Ticket { ProjectKey = "alpha", Title = "Being built", Phase = TicketPhase.Implementing, Origin = TicketOriginKind.Steward };
            ctx.Tickets.Add(t);
            await ctx.SaveChangesAsync();
            running = t.Id;
        }
        await Begin();
        Assert.Equal("owner", (await In(s => s.CloseNotNeededAsync("alpha", owners, "NotABug", "Intended."))).Answer);
        Assert.Equal("has-commits", (await In(s => s.CloseNotNeededAsync("alpha", withWork, "AlreadyFixed", "Fixed by #3."))).Answer);
        Assert.Equal("not-ready", (await In(s => s.CloseNotNeededAsync("alpha", running, "NotNeeded", "Moot since #4."))).Answer);
        Configure("manage");
        _git.Ahead = 0;
        Assert.Equal("not-in-this-mode", (await In(s => s.CloseNotNeededAsync("alpha", withWork, "AlreadyFixed", "Fixed by #3."))).Answer);
        Assert.All(new[] { owners, withWork }, i => Assert.Equal(TicketPhase.Blocked, Reload(i).Result.Phase));
    }

    [Fact]
    public async Task A_duplicate_names_another_ticket_of_the_project_and_propose_mode_changes_nothing()
    {
        var id = await BlockedBug();
        var other = await BlockedBug();
        await Begin();
        Assert.Equal("bad-request", (await In(s => s.CloseNotNeededAsync("alpha", id, "Duplicate", "Same as the other."))).Answer);
        Assert.Equal("bad-request", (await In(s => s.CloseNotNeededAsync("alpha", id, "Duplicate", "Itself.", id))).Answer);
        Assert.Equal("no-ticket", (await In(s => s.CloseNotNeededAsync("alpha", id, "Duplicate", "Gone.", 99999))).Answer);

        Configure("propose");
        Assert.Equal("proposed", (await In(s => s.CloseNotNeededAsync("alpha", id, "Duplicate", "Same report as the other.", other))).Answer);
        Assert.Equal(TicketPhase.Blocked, (await Reload(id)).Phase);

        Configure("full");
        Assert.Equal("closed", (await In(s => s.CloseNotNeededAsync("alpha", id, "Duplicate", "Same report as the other.", other))).Answer);
        var t = await Reload(id);
        Assert.Equal((TicketResolution.Duplicate, other), (t.Resolution!.Value, t.DuplicateOf!.Value));
    }

    [Fact]
    public async Task The_steward_closes_no_more_than_its_daily_limit_as_not_needed()
    {
        Configure("full", """
            "limits": { "closedPerDay": 1 },
            "slices": "docs/units"
            """);
        var first = await BlockedBug();
        var second = await BlockedBug();
        await Begin();
        Assert.Equal("closed", (await In(s => s.CloseNotNeededAsync("alpha", first, "AlreadyFixed", "Fixed by #3, on the base since."))).Answer);
        Assert.Equal("limit", (await In(s => s.CloseNotNeededAsync("alpha", second, "AlreadyFixed", "Fixed by #3, on the base since."))).Answer);
    }

    [Fact]
    public async Task A_reopened_ticket_loses_its_resolution_and_a_worker_cannot_close_one()
    {
        var id = await BlockedBug();
        await using var ctx = NewCtx();
        var svc = new TicketService(ctx);
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.CloseUnneededAsync(id, TicketResolution.NotABug, "No.", TransitionActor.Worker));
        await svc.CloseUnneededAsync(id, TicketResolution.NotABug, "Intended, per #12.", TransitionActor.Human);
        await Assert.ThrowsAsync<InvalidTransitionException>(() => svc.CloseUnneededAsync(id, TicketResolution.NotABug, "Again.", TransitionActor.Human));
        await svc.TransitionAsync(id, TicketPhase.NeedsImplementation, "It is a bug after all", TransitionActor.Human);
        var t = await Reload(id);
        Assert.Null(t.Resolution);
        Assert.Equal(TicketPhase.NeedsImplementation, t.Phase);
    }

    // ---- the owner's link from a ticket to the plan --------------------------------

    private async Task<int> Loose(string? description = null)
    {
        await using var ctx = NewCtx();
        var t = new Ticket { ProjectKey = "alpha", Title = "Made by hand", Description = description, Phase = TicketPhase.Backlog };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t.Id;
    }

    private async Task<StewardState?> State() { await using var ctx = NewCtx(); return await ctx.StewardStates.FindAsync("alpha"); }

    [Fact]
    public async Task The_owner_links_a_hand_made_ticket_to_a_unit_and_the_steward_is_owed_a_run()
    {
        var id = await Loose();
        var r = await In(s => s.LinkTicketAsync(id, 1, new[] { "A2", "A1", "A1" }));
        Assert.Equal("linked", r.Answer);

        var t = await Reload(id);
        Assert.Equal(1, t.PlanUnit);
        Assert.Equal("A1, A2", t.PlanOutcomes); // the spec's order, once each
        Assert.Contains($"linked #{id} to slice 1", (await State())!.DueReason);
    }

    [Fact]
    public async Task A_unit_can_be_linked_without_naming_an_outcome_and_a_draft_unit_counts()
    {
        var id = await Loose();
        Assert.Equal("linked", (await In(s => s.LinkTicketAsync(id, 2, null))).Answer);
        var t = await Reload(id);
        Assert.Equal(2, t.PlanUnit);
        Assert.Equal("", t.PlanOutcomes);
    }

    [Fact]
    public async Task A_unit_or_outcome_the_plan_does_not_have_is_refused_and_nothing_changes()
    {
        var id = await Loose();
        Assert.Equal("bad-request", (await In(s => s.LinkTicketAsync(id, 9, null))).Answer);
        Assert.Equal("bad-request", (await In(s => s.LinkTicketAsync(id, 1, new[] { "Q9" }))).Answer);
        Assert.Equal("not-found", (await In(s => s.LinkTicketAsync(id + 100, 1, null))).Answer);
        Assert.Null((await Reload(id)).PlanUnit);
    }

    [Fact]
    public async Task Taking_a_filed_ticket_out_of_the_plan_clears_the_link_and_its_line_in_the_description()
    {
        await Begin();
        Assert.Equal("created", (await In(s => s.CreateAsync("alpha", Draft(outcomes: new[] { "A1" })))).Answer);
        int id;
        await using (var ctx = NewCtx()) id = (await ctx.Tickets.SingleAsync()).Id;
        Assert.Contains("Slice 1: A1.", (await Reload(id)).Description);

        Assert.Equal("linked", (await In(s => s.LinkTicketAsync(id, 1, new[] { "A2" }))).Answer);
        var moved = (await Reload(id)).Description!;
        Assert.Contains("Slice 1: A2.", moved);
        Assert.DoesNotContain("Slice 1: A1.", moved);

        Assert.Equal("linked", (await In(s => s.LinkTicketAsync(id, null, null))).Answer);
        var t = await Reload(id);
        Assert.Null(t.PlanUnit);
        Assert.Null(t.PlanOutcomes);
        Assert.DoesNotContain("**Slice**", t.Description);
        Assert.StartsWith(Whole[..20], t.Description);
    }

    [Fact]
    public async Task Linking_works_with_the_steward_off_and_owes_it_nothing()
    {
        Configure("off");
        var id = await Loose("Something to fix.");
        Assert.Equal("linked", (await In(s => s.LinkTicketAsync(id, 1, new[] { "A1" }))).Answer);
        Assert.Equal("Something to fix.", (await Reload(id)).Description); // no line added to one that had none
        Assert.Null((await State())?.DueReason);
        Assert.Equal("unchanged", (await In(s => s.LinkTicketAsync(id, 1, new[] { "A1" }))).Answer);
    }

    /// <summary>A repository with one agreed unit (A1, A2), one draft, and a branch that is ready to merge.</summary>
    private sealed class FakeGit : IStewardGit
    {
        public string Head = "abc";
        public IReadOnlyList<string> Files = new[] { "src/app.ts" };
        public int Behind;
        /// <summary>Commits the branch has that the base lacks; none is a ticket with nothing to merge.</summary>
        public int Ahead = 1;
        /// <summary>The change as the owner would see it; a new value is the ticket reworked.</summary>
        public string ChangeId = "change-1";
        /// <summary>The branch's tip; a new value is the branch rebased or reworked.</summary>
        public string Tip = "tip0123456";
        public CheckRun Check = new(true, false, "");
        public List<string> Merged = new();

        private static readonly StewardPlan P = new("docs/units", StewardPlan.DefaultUnitFile, StewardPlan.DefaultAgreed,
            StewardPlan.DefaultDraft, StewardPlan.DefaultOutcome);

        public Task<string?> BaseHeadAsync(string projectKey, CancellationToken ct = default) => Task.FromResult<string?>(Head);

        /// <summary>Branch heads by name; a test moves one to say that branch has moved.</summary>
        public Dictionary<string, string> Heads = new();
        public Task<IReadOnlyList<string?>> BranchHeadsAsync(string projectKey, IReadOnlyList<string> branches, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string?>>(branches.Select(b => Heads.TryGetValue(b, out var h) ? h : null).ToList());

        /// <summary>The second unit's spec, which a test may give decisions to leave open.</summary>
        public string Second = "> **Status: draft, awaiting the owner.**\n\n- **A1.** One.\n";

        /// <summary>The first unit's spec, agreed.</summary>
        public string First = "> **Status: agreed 2026-01-01.**\n\n- **A1.** One.\n- **A2.** Two.\n";
        /// <summary>The first unit's file: a test renames it to move an agreed slice.</summary>
        public string FirstFile = "docs/units/01-first.md";

        /// <summary>Slices after the second, by number: a test's ideas.</summary>
        public SortedDictionary<int, (string File, string Text)> More = new();

        public Task<IReadOnlyList<PlanUnit>> PlanAsync(string projectKey, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PlanUnit>>(new[]
            {
                TicketGitService.ReadUnit(P, 1, FirstFile, First),
                TicketGitService.ReadUnit(P, 2, "docs/units/02-second.md", Second),
            }.Concat(More.Select(m => TicketGitService.ReadUnit(P, m.Key, m.Value.File, m.Value.Text))).ToList());

        public Task<BranchChange?> BranchChangeAsync(string projectKey, string branch, CancellationToken ct = default) =>
            Task.FromResult<BranchChange?>(new BranchChange(Files, Behind, Ahead, "1 file changed", "main", Tip, ChangeId));

        /// <summary>The change id of the branch's diff to some files alone, by the files joined with a newline; unset follows <see cref="ChangeId"/>.</summary>
        public Dictionary<string, string> PathsChangeIds = new();

        /// <summary>What clearing a stuck rebase answers; a test sets it to have one kept or refused.</summary>
        public (IReadOnlyList<StoppedRebaseKept> Kept, string? Why) StoppedAnswer = (Array.Empty<StoppedRebaseKept>(), null);

        /// <summary>Catch-ups brought up by merging their slice in; <see cref="CatchUpMergeConflicts"/> makes that conflict instead.</summary>
        public List<string> CatchUpMerged = new();
        public IReadOnlyList<string>? CatchUpMergeConflicts;
        public Task<RebaseResult> MergeSliceIntoCatchUpAsync(string projectKey, string branch, CancellationToken ct = default)
        {
            if (CatchUpMergeConflicts is { } files)
                return Task.FromResult(new RebaseResult(false, "conflicts", true, files, branch, "slice", null, null, "", Array.Empty<string>()));
            CatchUpMerged.Add(branch);
            return Task.FromResult(new RebaseResult(true, null, false, Array.Empty<string>(), branch, "slice", Tip, "merged", "", Array.Empty<string>()));
        }

        /// <summary>What a catch-up's own merge decided; null is "cannot be told".</summary>
        public IReadOnlyList<string>? CatchUpOwn;
        public Task<IReadOnlyList<string>?> CatchUpOwnFilesAsync(string projectKey, string branch, string from, CancellationToken ct = default) =>
            Task.FromResult(CatchUpOwn);

        public Task<(string Text, bool Cut, int Length)?> CatchUpDiffAsync(string projectKey, string branch, string? path, int maxChars, CancellationToken ct = default) =>
            Task.FromResult<(string, bool, int)?>(("remerge-diff", false, 12));

        public Task<(IReadOnlyList<StoppedRebaseKept> Kept, string? Why)> ClearStoppedRebasesAsync(string projectKey, string branch, CancellationToken ct = default) =>
            Task.FromResult(StoppedAnswer);

        /// <summary>Slice branches cut, in order; <see cref="CutRefusal"/> refuses every cut instead.</summary>
        public List<string> Cut = new();
        public string? CutRefusal;

        /// <summary>What syncing each slice answers, by branch; unset is up to date.</summary>
        public Dictionary<string, SliceSyncResult> SliceSync = new();
        public List<(string Slice, bool DryRun)> Synced = new();

        /// <summary>What each slice was synced from: its parent's branch, or null for the base.</summary>
        public List<(string Slice, string? From)> SyncedFrom = new();

        public Task<SliceSyncResult> SyncSliceAsync(string projectKey, string slice, bool dryRun, string? from = null, CancellationToken ct = default)
        {
            Synced.Add((slice, dryRun));
            SyncedFrom.Add((slice, from));
            var r = SliceSync.TryGetValue(slice, out var set) ? set : new SliceSyncResult("up-to-date", 0, Array.Empty<string>(), null);
            return Task.FromResult(dryRun && r.Answer is "merged" or "conflict" ? r with { Answer = "proposed" } : r);
        }

        /// <summary>What readying a slice's release answers; null readies it with <see cref="ReleaseFiles"/>.</summary>
        public SliceReleasePrep? ReleasePrep;
        public string[] ReleaseFiles = { "src/cards.ts" };
        /// <summary>Each release merged: the slice, its message, and the lines added to the conventions.</summary>
        public List<(string Slice, string Message, string? Conventions, IReadOnlyList<string> Lines)> Released = new();
        public string? ReleaseRefusal;

        public Task<SliceReleasePrep> PrepareSliceReleaseAsync(string projectKey, string slice, CancellationToken ct = default) =>
            Task.FromResult(ReleasePrep ?? new SliceReleasePrep(null, Array.Empty<string>(), ReleaseFiles, "slice-tip", "main"));

        public Task<(string? Sha, string? Refusal)> ReleaseSliceAsync(string projectKey, string slice, string sliceTip, string message,
            string? conventionsPath, IReadOnlyList<string> conventionLines, CancellationToken ct = default)
        {
            if (ReleaseRefusal is not null) return Task.FromResult<(string?, string?)>((null, ReleaseRefusal));
            Released.Add((slice, message, conventionsPath, conventionLines));
            return Task.FromResult<(string?, string?)>(("release-sha", null));
        }

        /// <summary>Each cut with what it was cut from: a parent's branch, or null for the base.</summary>
        public List<(string Branch, string? From)> CutFrom = new();
        /// <summary>Slices re-cut onto the base; a slice in <see cref="RecutRefusals"/> refuses instead.</summary>
        public List<string> Recut = new();
        public Dictionary<string, string> RecutRefusals = new();

        public Task<(string? Sha, string? Refusal)> RecutSliceAsync(string projectKey, string slice, string parent, CancellationToken ct = default)
        {
            if (RecutRefusals.TryGetValue(slice, out var no)) return Task.FromResult<(string?, string?)>((null, no));
            Recut.Add(slice);
            return Task.FromResult<(string?, string?)>((Head, null));
        }

        /// <summary>Slices moved onto a parent; a slice in <see cref="MoveRefusals"/> refuses instead.</summary>
        public List<(string Slice, string Parent)> MovedOnto = new();
        public Dictionary<string, string> MoveRefusals = new();

        public Task<(string? Sha, string? Refusal)> MoveSliceOntoAsync(string projectKey, string slice, string parent, CancellationToken ct = default)
        {
            if (MoveRefusals.TryGetValue(slice, out var no)) return Task.FromResult<(string?, string?)>((null, no));
            MovedOnto.Add((slice, parent));
            return Task.FromResult<(string?, string?)>((Head, null));
        }

        public Task<(string? Sha, string? Refusal)> CutSliceBranchAsync(string projectKey, string branch, string? from = null, CancellationToken ct = default)
        {
            if (CutRefusal is not null) return Task.FromResult<(string?, string?)>((null, CutRefusal));
            Cut.Add(branch);
            CutFrom.Add((branch, from));
            return Task.FromResult<(string?, string?)>((Head, null));
        }

        public Task<string?> PathsChangeIdAsync(string projectKey, string branch, IReadOnlyList<string> paths, CancellationToken ct = default) =>
            Task.FromResult<string?>(PathsChangeIds.TryGetValue(string.Join("\n", paths), out var id) ? id : $"paths-of-{ChangeId}");

        public Task<(string Text, bool Cut, int Length)?> BranchDiffAsync(string projectKey, string branch, string? path, int maxChars, CancellationToken ct = default) =>
            Task.FromResult<(string, bool, int)?>(("diff", false, 4));

        public List<(string Path, string Content)> Committed = new();

        public Task<(string? Sha, bool Unchanged, string? Refusal)> CommitFileAsync(string projectKey, string relativePath, string content, string message, CancellationToken ct = default)
        {
            Committed.Add((relativePath, content));
            return Task.FromResult<(string?, bool, string?)>(("def", false, null));
        }

        /// <summary>Whether a ticket's own worktree is at its branch's tip.</summary>
        public bool AtTip = true;

        public Task<bool> WorktreeAtTipAsync(string projectKey, string worktree, string branch, CancellationToken ct = default) => Task.FromResult(AtTip);

        /// <summary>Why a check tree cannot be made; null makes one.</summary>
        public string? CheckTreeRefusal;
        public List<string> CheckTreesMade = new();
        public int CheckTreesReleased;
        public List<string> CheckedIn = new();

        public Task<CheckTree> CheckTreeAsync(string projectKey, string branch, CancellationToken ct = default)
        {
            if (CheckTreeRefusal is not null) return Task.FromResult(new CheckTree(null, () => Task.CompletedTask, CheckTreeRefusal));
            var dir = "check-tree-" + branch;
            CheckTreesMade.Add(dir);
            return Task.FromResult(new CheckTree(dir, () => { CheckTreesReleased++; return Task.CompletedTask; }, null));
        }

        public Task<CheckTree> RepoCheckTreeAtAsync(string projectKey, string repoDir, string label, string sha, CancellationToken ct = default)
        {
            if (CheckTreeRefusal is not null) return Task.FromResult(new CheckTree(null, () => Task.CompletedTask, CheckTreeRefusal));
            var dir = $"check-tree-{repoDir}@{sha}";
            CheckTreesMade.Add(dir);
            return Task.FromResult(new CheckTree(dir, () => { CheckTreesReleased++; return Task.CompletedTask; }, null));
        }

        /// <summary>Feature merges pushed, by branch.</summary>
        public List<string> FeatureMerged = new();
        /// <summary>Files a feature merge conflicts in, by repo; null merges cleanly.</summary>
        public Dictionary<string, string[]>? FeatureConflicts;
        /// <summary>Origin's feature moved since it was fetched: the first push is refused.</summary>
        public bool FeaturePushRefused;
        /// <summary>The merge commits each feature merge handed its hook, in order.</summary>
        public List<IReadOnlyList<FeatureMergeCommit>> FeatureCommits = new();

        public async Task<FeatureMergeResult> MergeIntoFeatureAsync(string projectKey, string branch, string? title,
            Func<IReadOnlyList<FeatureMergeCommit>, Task<bool>>? beforePush, CancellationToken ct = default)
        {
            // One merge commit per repo the change touches, named by the folder its files start with.
            var dirs = Files.Select(f => f.Contains('/') ? f[..f.IndexOf('/')] : "").Distinct().ToList();
            FeatureMergeResult Result(bool ok, string? error, Func<string, FeatureMergeRepo> each) =>
                new(ok, error, branch, "feature", dirs.Select(each).ToList(), Array.Empty<string>());
            if (FeatureConflicts is { } clash)
                return Result(false, "conflicts", d => new FeatureMergeRepo(d, clash.ContainsKey(d) ? "conflict" : "ready", null,
                    clash.TryGetValue(d, out var files) ? files : Array.Empty<string>()));
            var commits = dirs.Select(d => new FeatureMergeCommit(d, "C:/Repos/Alpha/" + d, "m-" + d, "origin/feature")).ToList();
            FeatureCommits.Add(commits);
            if (beforePush is not null && !await beforePush(commits))
                return Result(false, "held", d => new FeatureMergeRepo(d, "ready", null, Array.Empty<string>())) with { Held = true };
            if (FeaturePushRefused)
                return Result(false, "origin refused the push", d => new FeatureMergeRepo(d, "not-pushed", null, Array.Empty<string>()));
            FeatureMerged.Add(branch);
            return Result(true, null, d => new FeatureMergeRepo(d, "merged", "m-" + d + "0000000", Array.Empty<string>()));
        }

        /// <summary>Something that happens while a check runs, for what a slow check lets change under it.</summary>
        public Func<Task>? DuringCheck;

        /// <summary>A check's own answer, by its command, and how long it takes to give it; any other command answers <see cref="Check"/> at once.</summary>
        public Dictionary<string, (CheckRun Run, TimeSpan Takes)> ChecksByCommand = new();
        /// <summary>Each command run, with the environment it was handed and whether it was stopped before it finished.</summary>
        public System.Collections.Concurrent.ConcurrentBag<(string Command, IReadOnlyDictionary<string, string>? Env)> Ran = new();
        public System.Collections.Concurrent.ConcurrentBag<string> Stopped = new();
        public int Running, MostAtOnce;

        public async Task<CheckRun> RunCheckAsync(string dir, string command, TimeSpan timeout,
            IReadOnlyDictionary<string, string>? env = null, CancellationToken ct = default)
        {
            lock (CheckedIn) CheckedIn.Add(dir);
            Ran.Add((command, env));
            if (DuringCheck is not null) await DuringCheck();
            if (!ChecksByCommand.TryGetValue(command, out var own)) return Check;
            var now = Interlocked.Increment(ref Running);
            lock (Ran) MostAtOnce = Math.Max(MostAtOnce, now);
            try
            {
                await Task.Delay(own.Takes, ct);
                return own.Run;
            }
            catch (OperationCanceledException)
            {
                Stopped.Add(command);
                return new CheckRun(false, true, "did not finish");
            }
            finally { Interlocked.Decrement(ref Running); }
        }

        public Task<MergeResult> MergeAsync(string projectKey, string branch, string? title, string? description, CancellationToken ct = default)
        {
            Merged.Add(branch);
            return Task.FromResult(new MergeResult(true, null, false, Array.Empty<string>(), branch, "main", "", "0123456789", false, 1, Array.Empty<string>()));
        }

        /// <summary>What the project's resolver settles on the next rebase, and the change's id after it.</summary>
        public string[] RebaseResolves = Array.Empty<string>();
        public string? ChangeIdAfterRebase;

        public List<string> Rebased = new();
        public Task<RebaseResult> RebaseAsync(string projectKey, string branch, CancellationToken ct = default)
        {
            Rebased.Add(branch);
            Behind = 0;
            if (ChangeIdAfterRebase is not null) ChangeId = ChangeIdAfterRebase;
            return Task.FromResult(new RebaseResult(true, null, false, Array.Empty<string>(), branch, "main", "a", "b", "", Array.Empty<string>())
            {
                Resolved = RebaseResolves,
            });
        }
    }
}

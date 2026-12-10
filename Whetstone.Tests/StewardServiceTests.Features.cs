using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// The feature-branch steward: on a project that delivers by pull request and lets a feature's
/// tickets merge into the feature's own branch (mergeIntoFeatureBranches), a steward that works
/// those tickets alone - gates, blocks, send-backs, the review and the merge into the feature. What
/// is pinned is the line around it: a ticket on the base is never its, it files and rebases nothing,
/// its merge checks run on the merge commits before anything is pushed and stop the push when they
/// fail, and in manage it marks a ticket ready for the owner's merge rather than making one. A
/// project of several repos can have one.
/// </summary>
public partial class StewardServiceTests
{
    private const string Feature = "feature/PROJ-7-saved-addresses";

    /// <summary>alpha as a pull-request project of two repos whose feature tickets merge into their feature.</summary>
    private void ConfigureFeatures(string mode, bool featureMerges = true, string steward = "")
    {
        var paths = new DashboardPaths(_dataRoot);
        File.WriteAllText(paths.ProjectConfigDefaults("alpha"),
            $$"""{ "displayName": "Alpha", "projectPath": "C:/Repos/Alpha", "baseBranch": "main", "repos": [ "alpha-web", "alpha-api" ], "mergeIntoFeatureBranches": {{(featureMerges ? "true" : "false")}}, "steward": { {{steward}} } }""");
        File.WriteAllText(paths.ProjectConfig("alpha"), $$"""{ "stewardMode": "{{mode}}" }""");
        // A change across the project's repos names each file's repo first.
        _git.Files = new[] { "alpha-web/src/address.ts" };
    }

    private ProjectConfig AlphaConfig() => new ProjectRegistry(new DashboardPaths(_dataRoot)).GetProjectConfig("alpha");

    private async Task<int> FeatureTicket(TicketPhase phase, string? baseBranch = Feature, string? reviewedOn = null, string title = "A customer can save an address")
    {
        await using var ctx = NewCtx();
        var t = new Ticket
        {
            ProjectKey = "alpha", Title = title, Phase = phase, Branch = "jb/proj-8-save", BaseBranch = baseBranch,
            WorktreePath = _dataRoot, ReviewedOn = reviewedOn,
        };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t.Id;
    }

    [Fact]
    public void A_pull_request_project_with_feature_merges_has_a_steward_in_the_mode_it_is_set()
    {
        ConfigureFeatures("full");
        var cfg = AlphaConfig();
        Assert.True(cfg.IsMultiRepo);
        Assert.True(cfg.StewardOnFeatures);
        Assert.Equal(StewardMode.Full, cfg.StewardMode);

        ConfigureFeatures("propose");
        Assert.Equal(StewardMode.Propose, AlphaConfig().StewardMode);

        // Without feature merges a pull-request project has no steward, whatever it is set to.
        ConfigureFeatures("full", featureMerges: false);
        Assert.Equal(StewardMode.Off, AlphaConfig().StewardMode);
    }

    [Fact]
    public void Only_a_ticket_on_a_feature_branch_and_not_under_review_is_the_stewards()
    {
        ConfigureFeatures("full");
        var cfg = AlphaConfig();
        Assert.Equal(Feature, cfg.FeatureOf(new Ticket { BaseBranch = Feature }));
        Assert.True(cfg.StewardCovers(new Ticket { BaseBranch = Feature }));
        Assert.False(cfg.StewardCovers(new Ticket { BaseBranch = null }));
        Assert.False(cfg.StewardCovers(new Ticket { BaseBranch = "main" }));
        Assert.False(cfg.StewardCovers(new Ticket { BaseBranch = Feature, ReviewedOn = "alpha-web@abc" }));
    }

    [Fact]
    public async Task A_feature_steward_begins_and_says_its_scope()
    {
        ConfigureFeatures("full");
        var r = await Begin();
        Assert.Equal("started", r.Answer);
        Assert.Contains("\"scope\":\"features\"", Json(r));
        Assert.Contains("\"mode\":\"full\"", Json(r));
    }

    [Fact]
    public async Task A_ticket_on_the_base_is_never_the_feature_stewards()
    {
        ConfigureFeatures("full");
        var onBase = await FeatureTicket(TicketPhase.NeedsReview, baseBranch: null, title: "A fix on the base");
        var reviewed = await FeatureTicket(TicketPhase.NeedsReview, reviewedOn: "alpha-web@abc", title: "Under PR review");
        await Begin();

        foreach (var id in new[] { onBase, reviewed })
        {
            Assert.Equal("not-yours", (await In(s => s.ReviewAsync("alpha", id))).Answer);
            Assert.Equal("not-yours", (await In(s => s.MergeAsync("alpha", id))).Answer);
            Assert.Equal("not-yours", (await In(s => s.SendBackAsync("alpha", id, "NeedsImplementation",
                "The address form does not save the second address; done is both addresses listed after a reload."))).Answer);
        }
    }

    [Fact]
    public async Task The_feature_stewards_status_lists_only_its_own_tickets()
    {
        ConfigureFeatures("full");
        var mine = await FeatureTicket(TicketPhase.NeedsReview);
        var owners = await FeatureTicket(TicketPhase.NeedsReview, baseBranch: null, title: "A fix on the base");
        await Begin();

        var json = Json(await In(s => s.StatusAsync("alpha")));
        Assert.Contains($"\"id\":{mine},", json);
        Assert.DoesNotContain($"\"id\":{owners},", json);
        Assert.Contains($"\"feature\":\"{Feature}\"", json);
    }

    [Fact]
    public async Task In_manage_the_feature_stewards_merge_marks_the_ticket_ready_and_pushes_nothing()
    {
        ConfigureFeatures("manage");
        // The feature moving under it is its other tickets landing, never a reason to rebase.
        _git.Behind = 3;
        var id = await FeatureTicket(TicketPhase.NeedsReview);
        await Begin();

        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("ready-for-owner", r.Answer);
        Assert.Empty(_git.Merged);
        Assert.Empty(_git.FeatureMerged);
        var t = await Reload(id);
        Assert.Equal(TicketPhase.NeedsReview, t.Phase);
        Assert.Single(t.Comments, c => c.Author == AuthorKind.Steward && c.Body.Contains($"ready for the merge into `{Feature}`"));
        Assert.Single(Entries(), e => e.Kind == StewardEntryKind.Call && e.TicketId == id && e.Text.StartsWith(StewardService.ReadyMark));

        // Asked again on the same tip, it says so and writes nothing more.
        Assert.Equal("ready-for-owner", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Single((await Reload(id)).Comments, c => c.Author == AuthorKind.Steward);

        // A new tip - the ticket reworked - is marked again.
        _git.Tip = "tip-reworked";
        await In(s => s.MergeAsync("alpha", id));
        Assert.Equal(2, (await Reload(id)).Comments.Count(c => c.Author == AuthorKind.Steward));
    }

    [Fact]
    public async Task A_flag_that_is_the_owners_still_holds_a_feature_ticket()
    {
        ConfigureFeatures("full");
        _git.Files = new[] { "alpha-api/infra/main.tf" };
        File.WriteAllText(new DashboardPaths(_dataRoot).ProjectConfigDefaults("alpha"),
            $$"""{ "displayName": "Alpha", "projectPath": "C:/Repos/Alpha", "baseBranch": "main", "repos": [ "alpha-web", "alpha-api" ], "mergeIntoFeatureBranches": true, "steward": { "neverMerge": ["alpha-api/infra/"] } }""");
        var id = await FeatureTicket(TicketPhase.NeedsReview);
        await Begin();

        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("owner", r.Answer);
        Assert.DoesNotContain((await Reload(id)).Comments, c => c.Author == AuthorKind.Steward);
    }

    [Fact]
    public async Task A_feature_steward_files_nothing_and_rebases_nothing()
    {
        ConfigureFeatures("full");
        var id = await FeatureTicket(TicketPhase.NeedsReview);
        await Begin();

        Assert.Equal("not-in-this-mode", (await In(s => s.RebaseAsync("alpha", id))).Answer);
        Assert.Equal("not-in-this-mode", (await In(s => s.CreateAsync("alpha", Draft()))).Answer);
    }

    [Fact]
    public async Task A_feature_steward_passes_a_feature_tickets_gate()
    {
        ConfigureFeatures("full");
        int id;
        await using (var ctx = NewCtx())
        {
            var t = new Ticket { ProjectKey = "alpha", Title = "A planned change", Phase = TicketPhase.Speculating, BaseBranch = Feature, RequiresSpeculationReview = true };
            t.WorkItems.Add(new WorkItem { Text = "The change itself", Scope = WorkItemScope.Required, Order = 0 });
            ctx.Tickets.Add(t);
            await ctx.SaveChangesAsync();
            id = t.Id;
            await new TicketService(ctx).TransitionAsync(id, TicketPhase.NeedsApproval, null, TransitionActor.Worker);
        }
        await Begin();

        Assert.Equal("approved", (await In(s => s.ApproveAsync("alpha", id, WhyItHolds))).Answer);
        Assert.Equal(TicketPhase.NeedsImplementation, (await Reload(id)).Phase);
    }

    [Fact]
    public async Task A_ticket_on_the_base_arriving_at_review_owes_a_feature_steward_no_run()
    {
        ConfigureFeatures("full");
        var registry = new ProjectRegistry(new DashboardPaths(_dataRoot));
        var onBase = await FeatureTicket(TicketPhase.Refining, baseBranch: null, title: "A fix on the base");
        var mine = await FeatureTicket(TicketPhase.Refining);
        await using (var ctx = NewCtx())
        {
            var tickets = new TicketService(ctx, registry: registry);
            await tickets.TransitionAsync(onBase, TicketPhase.NeedsReview, null, TransitionActor.Human);
            await tickets.TransitionAsync(mine, TicketPhase.NeedsReview, null, TransitionActor.Human);
        }
        var due = (await State())?.DueReason ?? "";
        Assert.DoesNotContain($"#{onBase} ", due);
        Assert.Contains($"#{mine} is ready for review", due);
    }

    // ---- in full: the merge into the feature -------------------------------------------------------

    [Fact]
    public async Task In_full_the_feature_steward_merges_into_the_feature_and_closes_the_ticket()
    {
        ConfigureFeatures("full");
        var id = await FeatureTicket(TicketPhase.NeedsReview);
        await Begin();

        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("merged", r.Answer);
        Assert.Equal(new[] { "jb/proj-8-save" }, _git.FeatureMerged);
        Assert.Empty(_git.Merged);
        var t = await Reload(id);
        Assert.Equal(TicketPhase.Done, t.Phase);
        Assert.NotNull(t.MergeSha);
    }

    [Fact]
    public async Task A_feature_merge_check_runs_in_its_repo_on_the_merge_commit_and_a_failure_pushes_nothing()
    {
        ConfigureFeatures("full", steward: """
            "mergeChecks": [
              { "name": "web tests", "run": "pnpm test", "repo": "alpha-web", "whenChanged": ["alpha-web/"] },
              { "name": "api tests", "run": "dotnet test", "repo": "alpha-api", "whenChanged": ["alpha-api/"] }
            ]
            """);
        _git.Check = new CheckRun(false, false, "FAIL src/address.test.ts", new[] { "FAIL src/address.test.ts" });
        var id = await FeatureTicket(TicketPhase.NeedsReview);
        await Begin();

        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("check-failed", r.Answer);
        Assert.Empty(_git.FeatureMerged);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);
        // Only the web check ran - the change touches no api file - and in a tree at the web repo's merge commit.
        Assert.Equal(new[] { "pnpm test" }, _git.Ran.Select(x => x.Command));
        Assert.Equal(new[] { "check-tree-alpha-web@m-alpha-web" }, _git.CheckTreesMade);
        Assert.Equal("origin/feature", _git.Ran.Single().Env![StewardService.BaseRefVariable]);
        Assert.Equal(1, _git.CheckTreesReleased);

        _git.Check = new CheckRun(true, false, "");
        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
    }

    [Fact]
    public async Task A_merge_check_naming_no_repo_cannot_run_on_a_project_of_several()
    {
        ConfigureFeatures("full", steward: """ "mergeChecks": [ { "name": "everything", "run": "make test" } ] """);
        var id = await FeatureTicket(TicketPhase.NeedsReview);
        await Begin();

        Assert.Equal("check-could-not-run", (await In(s => s.MergeAsync("alpha", id))).Answer);
        Assert.Empty(_git.FeatureMerged);
    }

    [Fact]
    public async Task A_feature_that_moved_while_its_ticket_was_checked_is_behind_and_merged_again()
    {
        ConfigureFeatures("full");
        _git.FeaturePushRefused = true;
        var id = await FeatureTicket(TicketPhase.NeedsReview);
        await Begin();

        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("behind", r.Answer);
        Assert.Contains("Never rebase", r.Why);
        Assert.Equal(TicketPhase.NeedsReview, (await Reload(id)).Phase);

        _git.FeaturePushRefused = false;
        Assert.Equal("merged", (await In(s => s.MergeAsync("alpha", id))).Answer);
    }

    [Fact]
    public async Task A_conflict_with_the_feature_names_each_file_with_its_repo()
    {
        ConfigureFeatures("full");
        _git.FeatureConflicts = new() { ["alpha-web"] = new[] { "src/address.ts" } };
        var id = await FeatureTicket(TicketPhase.NeedsReview);
        await Begin();

        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("conflict", r.Answer);
        Assert.Contains("alpha-web/src/address.ts", Json(r));
        Assert.Empty(_git.FeatureMerged);
    }

    [Fact]
    public async Task In_propose_the_feature_steward_runs_the_checks_and_only_says_the_merge()
    {
        ConfigureFeatures("propose", steward: """ "mergeChecks": [ { "name": "web tests", "run": "pnpm test", "repo": "alpha-web" } ] """);
        var id = await FeatureTicket(TicketPhase.NeedsReview);
        await Begin();

        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("proposed", r.Answer);
        Assert.Single(_git.Ran);
        Assert.Empty(_git.FeatureMerged);
        Assert.DoesNotContain((await Reload(id)).Comments, c => c.Author == AuthorKind.Steward);
    }

    // ---- asking the owner on a project with no slices ------------------------------------

    private static StewardAsk FeatureQuestion(int? ticketId, string key = "address-limit") => new(key,
        "How many addresses can a customer save?", "The ticket blocked in refinement: its criteria need a number.",
        new[] { new BlockOption("Five", "Enough for home, work and family", true), new BlockOption("No limit", "The list needs paging") },
        "Saving addresses, blocked in refinement.", TicketId: ticketId, Touches: Array.Empty<int>());

    [Fact]
    public async Task A_feature_steward_asks_about_a_blocked_feature_ticket_and_the_answer_decides_for_its_feature()
    {
        ConfigureFeatures("full");
        var blocked = await FeatureTicket(TicketPhase.Blocked);
        var sibling = await FeatureTicket(TicketPhase.NeedsImplementation, title: "A customer can delete an address");
        var elsewhere = await FeatureTicket(TicketPhase.NeedsImplementation, baseBranch: "feature/PROJ-9-gift-cards", title: "Gift cards");
        await Begin();

        // No slice and no convention: the ticket's feature is what it decides for.
        Assert.Equal("asked", (await In(s => s.AskAsync("alpha", FeatureQuestion(blocked)))).Answer);
        await using (var ctx = NewCtx())
            Assert.Equal(Feature, (await ctx.StewardQuestions.SingleAsync(q => q.Key == "address-limit")).Feature);
        Assert.Contains($"\"feature\":\"{Feature}\"", Json(await In(s => s.StatusAsync("alpha"))));
        await In(s => s.EndAsync("alpha", "asked", true));

        // The owner's answer, from the board, is a decision for that feature - and a reason to run.
        Assert.Equal("recorded", (await In(s => s.OwnerAnswersAsync("alpha", "address-limit", "Five."))).Answer);
        await using (var ctx = NewCtx())
        {
            var d = await ctx.StewardDecisions.SingleAsync(x => x.QuestionKey == "address-limit");
            Assert.Equal(Feature, d.Feature);
            Assert.Null(d.PlanUnit);
            Assert.False(d.Convention);
        }
        Assert.True((await In0(s => s.DueAsync("alpha"))).Due);

        // A later run on another of the feature's tickets reads it; another feature's does not.
        var begun = Json(await Begin());
        Assert.Contains("address-limit", begun);
        var mine = Json(await In(s => s.DecisionsAsync("alpha", null, feature: Feature)));
        Assert.Contains("Five.", mine);
        Assert.Contains($"\"appliesTo\":\"feature {Feature}\"", mine);
        Assert.DoesNotContain("Five.", Json(await In(s => s.DecisionsAsync("alpha", null, feature: "feature/PROJ-9-gift-cards"))));
        Assert.True(sibling > 0 && elsewhere > 0);
    }

    [Fact]
    public async Task A_feature_question_names_its_ticket_or_says_convention_and_never_a_slice()
    {
        ConfigureFeatures("full");
        var blocked = await FeatureTicket(TicketPhase.Blocked);
        var onBase = await FeatureTicket(TicketPhase.Blocked, baseBranch: null, title: "A fix on the base");
        await Begin();

        var none = await In(s => s.AskAsync("alpha", FeatureQuestion(null)));
        Assert.Equal("bad-request", none.Answer);
        Assert.Contains("ticketId", none.Why);
        Assert.Equal("bad-request", (await In(s => s.AskAsync("alpha", FeatureQuestion(blocked, "with-slice") with { Slice = 1 }))).Answer);
        // A ticket on the base is the owner's, so nothing is asked about it.
        Assert.Equal("not-yours", (await In(s => s.AskAsync("alpha", FeatureQuestion(onBase, "on-base")))).Answer);

        // A rule every feature keeps is a convention, ticket or no.
        Assert.Equal("asked", (await In(s => s.AskAsync("alpha", FeatureQuestion(null, "every-feature") with { Convention = true }))).Answer);
        await In(s => s.OwnerAnswersAsync("alpha", "every-feature", "Five."));
        await using var ctx = NewCtx();
        var d = await ctx.StewardDecisions.SingleAsync(x => x.QuestionKey == "every-feature");
        Assert.True(d.Convention);
        Assert.Null(d.Feature);
    }

    [Fact]
    public async Task A_features_decisions_retire_once_none_of_its_tickets_is_open()
    {
        ConfigureFeatures("full");
        var blocked = await FeatureTicket(TicketPhase.Blocked);
        await Begin();
        await In(s => s.AskAsync("alpha", FeatureQuestion(blocked)));
        await In(s => s.OwnerAnswersAsync("alpha", "address-limit", "Five."));
        Assert.Contains("\"status\":\"inForce\"", Json(await In(s => s.DecisionsAsync("alpha", null, feature: Feature))));

        await using (var ctx = NewCtx())
        {
            (await ctx.Tickets.SingleAsync(t => t.Id == blocked)).Phase = TicketPhase.Done;
            await ctx.SaveChangesAsync();
        }
        Assert.DoesNotContain("Five.", Json(await In(s => s.DecisionsAsync("alpha", null, feature: Feature))));
        Assert.Contains("\"status\":\"retired\"", Json(await In(s => s.DecisionsAsync("alpha", null, feature: Feature, history: true))));
    }
}

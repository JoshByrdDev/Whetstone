using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// The feature-branch steward: on a project that delivers by pull request and lets a feature's
/// tickets merge into the feature's own branch (mergeIntoFeatureBranches), a steward that works
/// those tickets alone - gates, blocks, send-backs and the review - and never merges. What is pinned
/// is the line around it: a ticket on the base is never its, it stops at manage however it is set,
/// it files and rebases nothing, and its sign-off at review marks a ticket ready for the owner's
/// merge rather than making one. A project of several repos can have one.
/// </summary>
public partial class StewardServiceTests
{
    private const string Feature = "feature/PROJ-7-saved-addresses";

    /// <summary>alpha as a pull-request project of two repos whose feature tickets merge into their feature.</summary>
    private void ConfigureFeatures(string mode, bool featureMerges = true)
    {
        var paths = new DashboardPaths(_dataRoot);
        File.WriteAllText(paths.ProjectConfigDefaults("alpha"),
            $$"""{ "displayName": "Alpha", "projectPath": "C:/Repos/Alpha", "baseBranch": "main", "repos": [ "alpha-web", "alpha-api" ], "mergeIntoFeatureBranches": {{(featureMerges ? "true" : "false")}} }""");
        File.WriteAllText(paths.ProjectConfig("alpha"), $$"""{ "stewardMode": "{{mode}}" }""");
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
    public void A_pull_request_project_with_feature_merges_has_a_steward_that_stops_at_manage()
    {
        ConfigureFeatures("full");
        var cfg = AlphaConfig();
        Assert.True(cfg.IsMultiRepo);
        Assert.True(cfg.StewardOnFeatures);
        Assert.Equal(StewardMode.Manage, cfg.StewardMode);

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
        Assert.Contains("\"mode\":\"manage\"", Json(r));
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
    public async Task The_feature_stewards_merge_marks_the_ticket_ready_and_merges_nothing()
    {
        ConfigureFeatures("full");
        // The feature moving under it is its other tickets landing, never a reason to rebase.
        _git.Behind = 3;
        var id = await FeatureTicket(TicketPhase.NeedsReview);
        await Begin();

        var r = await In(s => s.MergeAsync("alpha", id));
        Assert.Equal("ready-for-owner", r.Answer);
        Assert.Empty(_git.Merged);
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
}

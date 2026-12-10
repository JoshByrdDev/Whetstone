using Microsoft.Extensions.Logging.Abstractions;
using Whetstone.Models;
using Whetstone.Services;
using Whetstone.Services.UnitReports;
using Xunit;
using Doc = Whetstone.Services.AnalysisDocument;

namespace Whetstone.Tests;

/// <summary>
/// A feature's report: the unit report's document over the tickets filed on one feature branch, ruled
/// against the story the branch is named for. What is pinned here is what is the feature's own: which
/// story, which analyses still describe a merged ticket, and what the run is told about a range per repo.
/// </summary>
public class FeatureReportTests
{
    private const string Feature = "feature/PROJ-7-saved-addresses";

    private static Ticket T(int id, TicketPhase phase = TicketPhase.Done, string? issue = null) => new()
    {
        Id = id, ProjectKey = "alpha", Title = $"Ticket {id}", Phase = phase, BaseBranch = Feature, IssueKey = issue,
        QaShots = new List<QaShot>(),
    };

    private static TicketAnalysis A(int ticket, DateTime at) => new()
    {
        TicketId = ticket, TreeSha = "t-" + at.Ticks, HeadSha = "h-" + at.Ticks, GeneratedAt = at, Lens = AnalysisLens.Full,
        BlocksJson = Doc.Serialize(new Doc.Doc($"analysis of {ticket} at {at:HH:mm}", Array.Empty<Doc.Section>())),
    };

    [Theory]
    [InlineData("feature/PROJ-7-saved-addresses", "PROJ-7")]
    [InlineData("feature/4333-agreement-signing", "4333")]
    [InlineData("feature/4333", "4333")]
    [InlineData("features/team/PROJ-12_thing", "PROJ-12")]
    [InlineData("feature/saved-addresses", null)]
    [InlineData("feature/v2-addresses", null)]
    public void A_feature_is_named_for_its_tracker_item(string branch, string? key) =>
        Assert.Equal(key, FeatureStory.KeyIn(branch));

    [Fact]
    public async Task Without_a_tracker_the_feature_is_ruled_on_its_own_tickets_and_says_so()
    {
        var story = await FeatureStory.ReadAsync(null, Feature, new[] { T(9), T(4, issue: "PROJ-8") }, NullLogger.Instance);
        Assert.Null(story.Key);
        Assert.Equal(new[] { "Ticket 4", "Ticket 9" }, story.Lines.Select(l => l.Text));
        Assert.Equal(new[] { "S1", "S2" }, story.Lines.Select(l => l.Id));
        Assert.Equal("PROJ-8", story.Lines[0].Origin);
        Assert.Contains("No story could be read", story.Spec);
    }

    [Fact]
    public void A_merged_tickets_analysis_is_current_only_if_written_after_its_code_last_moved()
    {
        // A feature's ticket is merged into the feature by the time it is Done, so its branch has no
        // tip of its own to compare with: when it last left Implementing decides.
        var coded = new DateTime(2026, 12, 1, 12, 0, 0);
        var before = A(1, coded.AddHours(-2));
        var after = A(2, coded.AddHours(1));
        var stale = A(2, coded.AddHours(-3));

        var r = UnitMaterial.BuildFeature(new UnitMaterial.FeatureInput(
            new[] { T(1), T(2) }, FeatureStory.FromTickets(Feature, new[] { T(1), T(2) }).Lines,
            Array.Empty<StewardEntry>(), new[] { before, after, stale },
            new Dictionary<int, UnitMaterial.BranchTip>(), new Dictionary<int, DateTime>(),
            new Dictionary<int, DateTime> { [1] = coded, [2] = coded }));

        Assert.Null(r.Tickets.Single(t => t.Ticket.Id == 1).Analysis);
        Assert.Contains(r.Missing, m => m.TicketId == 1 && m.Kind == UnitMaterial.MissingKind.StaleAnalysis);
        Assert.Same(after, r.Tickets.Single(t => t.Ticket.Id == 2).Analysis);
    }

    [Fact]
    public void A_slice_tickets_missing_tip_still_means_nothing_left_to_be_stale_against()
    {
        // The flag is the feature's alone: a slice's branch that is gone keeps its newest analysis.
        var coded = new DateTime(2026, 12, 1, 12, 0, 0);
        var (chosen, _) = UnitMaterial.Pick(new[] { A(1, coded.AddHours(-2)) }, null, coded);
        Assert.NotNull(chosen);
        var (none, stale) = UnitMaterial.Pick(new[] { A(1, coded.AddHours(-2)) }, null, coded, noTipMeansMoved: true);
        Assert.Null(none);
        Assert.True(stale);
    }

    [Fact]
    public void The_run_is_told_each_repos_range_the_story_and_that_paths_name_their_repo()
    {
        var tickets = new[] { T(1), T(2, TicketPhase.NeedsReview) };
        var story = new FeatureStory.Story("PROJ-7", "Saved addresses", "A customer can save an address.",
            DescriptionSegmenter.Compose(new[] { new DescriptionSegmenter.Source("PROJ-7", "feature", "- A customer can save an address") }).Segments);
        var material = UnitMaterial.BuildFeature(new UnitMaterial.FeatureInput(
            tickets, story.Lines, Array.Empty<StewardEntry>(), Array.Empty<TicketAnalysis>(),
            new Dictionary<int, UnitMaterial.BranchTip>(), new Dictionary<int, DateTime>()));
        var ranges = new[]
        {
            new FeatureRepoRange("alpha-web", "origin/main", $"origin/{Feature}", "aaaaaaaaaaaa", "bbbbbbbbbbbb", 3, 2),
            new FeatureRepoRange("alpha-api", "origin/main", $"origin/{Feature}", "cccccccccccc", "dddddddddddd", 1, 1),
        };

        var prompt = FeatureReportPrompt.Build(new FeatureReportPrompt.Context("Alpha", "", Feature, story, material, ranges,
            true, "C:/scratch/feature", new Dictionary<int, string>(), new Dictionary<int, IReadOnlyList<string>>(),
            new Dictionary<int, string>()));

        Assert.Contains(Feature, prompt);
        Assert.Contains("PROJ-7: Saved addresses", prompt);
        Assert.Contains("[S1]", prompt);
        Assert.Contains("alpha-web/", prompt);
        Assert.Contains("`aaaaaaaaaa..bbbbbbbbbb`", prompt);
        Assert.Contains("`cccccccccc..dddddddddd`", prompt);
        Assert.Contains("the other 1 came in another way", prompt);
        Assert.Contains("starts with its repo's folder", prompt);
        Assert.Contains("pull request into the base", prompt);
        Assert.Contains("#2 is in NeedsReview, not Done", prompt);
        Assert.DoesNotContain("release it", prompt);
    }
}

using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Persistence;

namespace Whetstone.Services;

/// <summary>
/// A review of a whole feature branch before its pull request into the project's base
/// (docs/feature-review-plan.md). Where a project lets a feature's tickets merge straight into the
/// feature branch (<see cref="ProjectConfig.FeatureMergeOn"/>), each ticket is reviewed alone and
/// nobody reads the combined diff until the pull request to the base - which is where the defects
/// that live between two tickets were being found, by a person. This files a peer-review ticket
/// over <c>&lt;base&gt;...feature/&lt;name&gt;</c>: the review track, unchanged, pointed at our own branch.
/// <para>
/// Filed straight into the queue (NeedsPeerReview), not the Backlog: a review parked there waited
/// for the owner to notice it, and the drain that files it is already the owner's sign that the
/// work on the feature has landed. There is at most one open review of a feature; a second press,
/// or a second drain while it is open, finds it rather than filing another - and a drain after it
/// is done files a fresh pass over what has landed since. The review reads origin's feature
/// branch at its own claim, so one filed early is not stale.
/// </para>
/// </summary>
public class FeatureReview
{
    /// <summary>How the ticket is titled, and how the review-pr skill recognises one.</summary>
    public const string TitlePrefix = "Whole-feature review: ";

    private readonly DashboardDbContext _db;
    private readonly TicketService _tickets;
    private readonly TicketGitService _git;
    private readonly ProjectRegistry _registry;
    /// <summary>Where the feature's report is queued beside its review. Null in tests that do not need it.</summary>
    private readonly AnalysisQueue? _classroom;

    public FeatureReview(DashboardDbContext db, TicketService tickets, TicketGitService git, ProjectRegistry registry,
        AnalysisQueue? classroom = null)
    {
        _classroom = classroom;
        _db = db;
        _tickets = tickets;
        _git = git;
        _registry = registry;
    }

    /// <summary>
    /// What a filing did. <paramref name="TicketId"/> is the review ticket - new, or the open one
    /// that was already there - and null when nothing was filed, with <paramref name="Note"/> saying why.
    /// </summary>
    public record Filed(int? TicketId, bool Created, string? Note);

    /// <summary>
    /// After a ticket merged into its feature branch: files the review once no delivery ticket on
    /// that branch is still open. Quiet (no ticket, no note) while some are.
    /// </summary>
    public async Task<Filed> AfterMergeAsync(string projectKey, string feature, CancellationToken ct = default)
    {
        var open = await _db.Tickets.AsNoTracking()
            .CountAsync(t => t.ProjectKey == projectKey && t.Track == TicketTrack.Delivery
                             && t.BaseBranch == feature && t.Phase != TicketPhase.Done, ct);
        return open > 0 ? new Filed(null, false, null) : await FileAsync(projectKey, feature, ct);
    }

    /// <summary>
    /// After ticket <paramref name="ticketId"/> merged into <paramref name="feature"/> and closed - by
    /// the owner's press or by the steward: when it was the feature's last open ticket, files the
    /// review and says so on the ticket. The review's id, or null when nothing was filed.
    /// <para>
    /// The feature's report is queued at the same moment (<c>UnitReports</c>, a feature subject): the
    /// Classroom document over all its tickets, which the owner reads beside the review before raising
    /// the pull request. The review finds what is wrong between the tickets; the report says what the
    /// feature now does, against the story it was for.
    /// </para>
    /// </summary>
    public async Task<int?> AfterTicketMergedAsync(int ticketId, string projectKey, string feature, CancellationToken ct = default)
    {
        var filed = await AfterMergeAsync(projectKey, feature, ct);
        if (filed is not { Created: true, TicketId: { } reviewId }) return null;
        var report = _classroom?.EnqueueUnit(UnitReports.UnitSubject.OfFeature(projectKey, feature), manual: false) is { ok: true };
        await _tickets.AddCommentAsync(ticketId,
            $"Every ticket on `{feature}` is now merged, so #{reviewId} was filed and queued: a review of the whole "
            + "feature branch against the base, to run before its pull request is raised."
            + (report ? " The feature's report - one Classroom document over all its tickets - is queued beside it." : ""),
            AuthorKind.System);
        return reviewId;
    }

    /// <summary>Files the review of <paramref name="feature"/>, or finds the open one.</summary>
    public async Task<Filed> FileAsync(string projectKey, string feature, CancellationToken ct = default)
    {
        feature = feature?.Trim() ?? "";
        var cfg = _registry.GetProjectConfig(projectKey);
        if (cfg.MergeInsteadOfPr || cfg.IsTfvc)
            return new Filed(null, false, $"{cfg.DisplayName} merges every ticket on this machine, so there is no pull request into its base to review ahead of.");

        var projectBase = await _git.TicketBaseBranchAsync(projectKey, null, ct);
        if (feature.Length == 0 || string.Equals(feature, projectBase, StringComparison.Ordinal))
            return new Filed(null, false, "Name a feature branch: the project's own base has no pull request into itself.");

        var mine = await _db.Tickets.AsNoTracking()
            .Where(t => t.ProjectKey == projectKey && t.Track == TicketTrack.Delivery && t.BaseBranch == feature)
            .OrderBy(t => t.Id)
            .ToListAsync(ct);
        if (mine.Count == 0)
            return new Filed(null, false, $"No ticket of {cfg.DisplayName} is based on '{feature}', so the board has nothing of its own to review there. A branch of someone else's is filed as a peer review from the new-ticket form.");

        var existing = await _db.Tickets.AsNoTracking()
            .Where(t => t.ProjectKey == projectKey && t.Track == TicketTrack.Review && t.Phase != TicketPhase.Done
                        && t.ReviewTarget != null && t.ReviewTarget.SourceBranch == feature)
            .Select(t => (int?)t.Id)
            .FirstOrDefaultAsync(ct);
        if (existing is { } id)
            return new Filed(id, false, $"#{id} is already the open review of {feature}.");

        string? repos = null;
        if (cfg.IsMultiRepo)
        {
            var onOrigin = await _git.ReviewReposOnOriginAsync(projectKey, feature, ct);
            if (Api.TicketEndpoints.ReviewReposError(cfg, feature, null, onOrigin, out repos) is { } error)
                return new Filed(null, false, error);
        }

        var t = await _tickets.CreateAsync(projectKey, TitlePrefix + feature, Describe(feature, projectBase, mine),
            null, null, TicketPhase.NeedsPeerReview, track: TicketTrack.Review,
            reviewTarget: new ReviewTarget { SourceBranch = feature, Repos = repos });
        return new Filed(t.Id, true, null);
    }

    /// <summary>
    /// The review ticket's description: what it is for, and the tickets whose work the branch holds,
    /// so the run can read each one's record and look for what lives between them.
    /// </summary>
    public static string Describe(string feature, string projectBase, IReadOnlyList<Ticket> tickets)
    {
        var lines = tickets.Select(t =>
        {
            var name = string.IsNullOrWhiteSpace(t.Title) ? t.IssueKey ?? "(untitled)" : t.Title!.Trim();
            var key = !string.IsNullOrWhiteSpace(t.IssueKey) && !string.IsNullOrWhiteSpace(t.Title) ? $" ({t.IssueKey})" : "";
            var state = t.Phase == TicketPhase.Done ? "merged" : $"still open, {t.Phase}";
            return $"- #{t.Id} {name}{key} - {state}";
        });
        return $"""
            A whole-feature review of `{feature}` before its pull request into `{projectBase}`. Each ticket
            below is reviewed alone and merges straight into the feature branch; nothing has yet read
            them together. Read the combined diff, `{projectBase}...{feature}`, for what lives between
            tickets - a rule one added that another's path does not keep, a key one writes that another
            reads by half - against the stories they were all built for.

            The feature's tickets:

            {string.Join("\n", lines)}

            This is the board's own branch, not another developer's: stage what you find as review
            comments as usual. The owner turns each into a fix ticket on `{feature}` before raising the
            pull request; nothing here is sent anywhere.
            """.ReplaceLineEndings("\n");
    }
}

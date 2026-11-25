using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Persistence;

namespace Whetstone.Services;

/// <summary>
/// Keeps a peer review's idea of where the branch is current between passes, so a push by the author
/// shows on the board without anybody having to suspect it.
/// <para>
/// A review ticket's <see cref="ReviewTarget.HeadSha"/> used to be written only by a pass, which
/// records what it checked out. So once a pass had handed off, the drawer's "the branch has moved"
/// and every staged comment's stale flag compared the pass's commit with itself, and stayed quiet
/// through any number of pushes - the owner found out by reading the pull request, after the
/// feedback they were curating had already gone out of date.
/// </para>
/// <para>
/// This asks origin (<see cref="TicketGitService.ReviewHeadsOnOriginAsync"/>, an <c>ls-remote</c>,
/// so nothing local moves) for every review ticket a person may still act on, and records the
/// answer (<see cref="TicketService.RecordOriginHeadsAsync"/>). It never moves a ticket: whether a
/// push is worth another pass is the owner's call, made from the drawer.
/// </para>
/// <para>Not in a QA copy: origin is past the copy's folder.</para>
/// </summary>
public class ReviewHeadWatcher : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How often the whole board is asked about. A push is rarely urgent to the minute, and the drawer
    /// asks for its own ticket when it opens (<c>POST /api/tickets/{id}/review/check-origin</c>), so
    /// what this interval bounds is how stale a closed drawer's card can be.
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The phases where a person may still act on a review: curating or awaiting the author at the
    /// gate, answering a block, or with a pass running that a push makes out of date. Not a queue
    /// phase - its pass is about to read origin itself - and not Backlog or Done.
    /// </summary>
    public static readonly TicketPhase[] Watched =
        { TicketPhase.NeedsReview, TicketPhase.Blocked, TicketPhase.PeerReviewing };

    private readonly IServiceScopeFactory _scopes;
    private readonly ProjectRegistry _registry;
    private readonly TicketGitService _git;
    private readonly ILogger<ReviewHeadWatcher> _log;

    public ReviewHeadWatcher(IServiceScopeFactory scopes, ProjectRegistry registry, TicketGitService git,
        ILogger<ReviewHeadWatcher> log)
        => (_scopes, _registry, _git, _log) = (scopes, registry, git, log);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(StartDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<DashboardDbContext>();
                var ids = await db.Tickets
                    .Where(t => t.Track == TicketTrack.Review && Watched.Contains(t.Phase) && t.ReviewTarget != null)
                    .Select(t => t.Id)
                    .ToListAsync(stoppingToken);
                var moved = 0;
                foreach (var id in ids)
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    using var one = _scopes.CreateScope();
                    var tickets = one.ServiceProvider.GetRequiredService<TicketService>();
                    if (await CheckAsync(id, tickets, stoppingToken) is { Moved: true }) moved++;
                }
                if (moved > 0) _log.LogInformation("{Count} branch(es) under review moved on origin", moved);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Review head pass failed");
            }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// Ask origin about one review ticket and record the answer. Null when the ticket reviews nothing.
    /// Shared by the pass above and the drawer's route, so the two can never record it differently.
    /// </summary>
    public async Task<(ReviewTarget Target, bool Moved)?> CheckAsync(int ticketId, TicketService tickets,
        CancellationToken ct = default)
    {
        var target = await tickets.GetReviewTargetAsync(ticketId);
        if (target is null) return null;
        var projectKey = await tickets.ProjectOfAsync(ticketId);
        if (projectKey is null) return null;

        var multi = _registry.GetProjectConfig(projectKey).IsMultiRepo;
        var found = await _git.ReviewHeadsOnOriginAsync(projectKey, target, ct);
        return await tickets.RecordOriginHeadsAsync(ticketId, found, multi);
    }
}

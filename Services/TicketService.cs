using System.Security.Cryptography;
using System.Text;
using Whetstone.Models;
using Whetstone.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Whetstone.Services;

/// <summary>Thrown when a phase transition violates the state machine.</summary>
public class InvalidTransitionException : Exception
{
    public TicketPhase From { get; }
    public IReadOnlyList<TicketPhase> Allowed { get; }
    public InvalidTransitionException(string message, TicketPhase from, IEnumerable<TicketPhase> allowed) : base(message)
        => (From, Allowed) = (from, allowed.ToList());
}

/// <summary>
/// Thrown when the move itself is legal but the ticket is not carrying what that hand-off requires
/// (see <see cref="HandoffRequirements"/>) — a refine pass with no learning brief, a QA pass with
/// neither screenshots nor a reason for having none.
/// <para>
/// Deliberately a SUBCLASS of <see cref="InvalidTransitionException"/> so every existing caller
/// still handles it and reports it as a refused move; callers that want to say something more
/// precise catch this first. <see cref="InvalidTransitionException.Allowed"/> still lists the real
/// alternatives, because "go back for rework instead" is a genuine answer to this refusal.
/// </para>
/// </summary>
public class HandoffRequirementException : InvalidTransitionException
{
    /// <summary>The phase that was refused — still reachable, once the requirement is met.</summary>
    public TicketPhase To { get; }

    /// <summary>
    /// Set when the refusal is not "this move, once you have done X" but "a different move": the
    /// requirement can only be met by going there instead. Null for every ordinary refusal.
    /// </summary>
    public TicketPhase? RouteInstead { get; }

    public HandoffRequirementException(string message, TicketPhase from, TicketPhase to, IEnumerable<TicketPhase> allowed,
        TicketPhase? routeInstead = null)
        : base(message, from, allowed) => (To, RouteInstead) = (to, routeInstead);
}

/// <summary>
/// The single implementation of every ticket operation, shared by the REST API
/// and the MCP tools so their behaviour (and the state-machine rules) can never
/// drift apart. Scoped — wraps the scoped DbContext.
/// </summary>
public class TicketService
{
    private readonly DashboardDbContext _db;

    // Optional so the state-machine tests can construct a service with no tracker at all. When it is
    // absent the ticket simply never gets a baseline, and later phases report "nothing to compare".
    private readonly IssueSnapshotService? _snapshots;

    // Also optional: without it the claim simply does not gate on dependencies, which is how the
    // loop behaved before they existed.
    private readonly TicketDependencyService? _dependencies;

    // Same story: absent, the claim takes no leases and nothing is serialised, which is exactly how
    // the loop behaved when only one worker could ever run.
    private readonly ResourceLeaseService? _leases;

    // And again: absent, a ticket in NeedsRefinement is claimed at once, with no analysis to rule on.
    private readonly IClassroomGate? _classroomGate;

    // And once more: absent, work that lands in a queue waits for the heartbeat's own timer, which
    // is how it always was.
    private readonly HeartbeatManager? _heartbeat;

    public TicketService(DashboardDbContext db, IssueSnapshotService? snapshots = null,
        TicketDependencyService? dependencies = null, ResourceLeaseService? leases = null,
        IClassroomGate? classroomGate = null, HeartbeatManager? heartbeat = null, BugTraceQueue? bugTraces = null,
        ProjectRegistry? registry = null)
        => (_db, _snapshots, _dependencies, _leases, _classroomGate, _heartbeat, _bugTraces, _registry)
         = (db, snapshots, dependencies, leases, classroomGate, heartbeat, bugTraces, registry);

    /// <summary>
    /// A project's settings, for the one rule here that reads them: how many recheck rounds a
    /// discovery gets a verdict for. Absent in tests that do not need it, which get the default.
    /// </summary>
    private readonly ProjectRegistry? _registry;

    /// <summary>
    /// Where a ticket that has landed goes to have its delivered commits recorded and, for a bug, its
    /// fix blamed (docs/bugs-and-experiments-plan.md, 1.2). Null in tests that do not need it.
    /// </summary>
    private readonly BugTraceQueue? _bugTraces;

    /// <summary>
    /// A ticket has just become something a worker could pick up, has finished and may have freed
    /// the tickets that were waiting on it, or has arrived where a steward takes over (review, a
    /// block). A worker's own hand-off needs no help - the orchestrator is awake and polling while
    /// anything runs - so this matters for the moves made while it sleeps: a person's, the
    /// dashboard's, a steward's.
    /// </summary>
    private void WakeFor(TicketPhase phase)
    {
        if (PhaseMachine.IsActionable(phase)
            || phase is TicketPhase.Done or TicketPhase.NeedsReview or TicketPhase.Blocked)
            _heartbeat?.Wake();
    }

    // Four collections off one root, so this MUST be a split query. As a single query EF joins them
    // all together and SQLite returns the cartesian product - one row per (comment x work item x qa
    // item x shot) combination, each carrying a full copy of the comment body. A ticket with 50
    // comments, 20 work items and 11 QA items is 11,000 rows on its own, and the board asks for
    // every ticket at once: ~40,000 fat rows, ~10 seconds, to render counts. Split, each collection
    // is its own small SELECT and the same board costs a few hundred rows. The OrderBy on every
    // caller below is what makes splitting safe (EF needs a stable order to stitch the parts back).
    // Note attachments ride along as a fifth split SELECT rather than being loaded only where they
    // are rendered. They are needed on the two calls that matter most (the detail drawer and the
    // claim), an unattached note is the common case so the extra SELECT usually returns nothing, and
    // the alternative - a second loading path for tickets-with-attachments - is how a renderer ends
    // up silently dropping files nobody remembered to Include.
    // The two Review collections ride along on the same reasoning as the note attachments above:
    // they are needed on the calls that matter (the drawer, the claim, the board's gate label), the
    // empty case is the common one and costs a SELECT that returns nothing, and the alternative is a
    // second loading path that some future caller forgets to use.
    private IQueryable<Ticket> WithChildren() =>
        _db.Tickets.Include(t => t.WorkItems).Include(t => t.QaItems).Include(t => t.QaShots)
            .Include(t => t.Comments).ThenInclude(c => c.Attachments)
            .Include(t => t.ReviewTarget)
            .Include(t => t.ReviewComments)
            .Include(t => t.GateFindings)
            .AsSplitQuery();

    // ---- Queries ----

    public async Task<List<Ticket>> ListAsync(string? project, TicketPhase? phase)
    {
        var q = WithChildren();
        if (!string.IsNullOrEmpty(project)) q = q.Where(t => t.ProjectKey == project);
        if (phase is not null) q = q.Where(t => t.Phase == phase);
        return await q.OrderBy(t => t.BoardOrder).ThenByDescending(t => t.UpdatedAt).ToListAsync();
    }

    /// <summary>
    /// Each ticket's place and nothing under it: its phase, its title, and where it sits in a plan.
    /// For the plan's views, which place tickets against slices and outcomes and read no note,
    /// checklist or description - and are opened often enough that loading those cost seconds.
    /// The text fields are left null, so this is not a list to render a ticket from.
    /// </summary>
    public Task<List<Ticket>> ListPlacesAsync(string projectKey) =>
        _db.Tickets.AsNoTracking().Where(t => t.ProjectKey == projectKey)
            .OrderBy(t => t.BoardOrder).ThenByDescending(t => t.UpdatedAt)
            .Select(t => new Ticket
            {
                Id = t.Id, ProjectKey = t.ProjectKey, Title = t.Title, IssueKey = t.IssueKey, Phase = t.Phase,
                PhaseBeforeBlock = t.PhaseBeforeBlock, Track = t.Track, Walkthrough = t.Walkthrough, CatchUpFrom = t.CatchUpFrom,
                PlanUnit = t.PlanUnit, PlanOutcomes = t.PlanOutcomes, Branch = t.Branch,
                MergeSha = t.MergeSha, MergedAt = t.MergedAt, IsBug = t.IsBug, Resolution = t.Resolution, BoardOrder = t.BoardOrder,
                CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt,
            }).ToListAsync();

    /// <summary>A board card's ticket, and the two counts it shows of the notes it was not loaded with.</summary>
    public sealed record BoardRow(Ticket Ticket, int Comments, int UnansweredNotes);

    /// <summary>
    /// The board's list: each ticket with only what its card shows. The board asks for this every
    /// few seconds while the fleet runs, and the whole tickets - every note, description, learning
    /// brief and checklist note - are tens of megabytes, read and thrown away each time, on the
    /// machine the fleet is busiest on. So this is the one second loading path the comment on
    /// <see cref="WithChildren"/> warns about, and it is safe for the reason that warning is not:
    /// what it returns is fit for <see cref="Api.TicketMapper.ToSummary"/> and nothing else -
    /// no description, no notes, no shots, and checklist text only on the item a run has started.
    /// </summary>
    public async Task<List<BoardRow>> ListForBoardAsync(string? project, TicketPhase? phase)
    {
        var q = _db.Tickets.AsNoTracking();
        if (!string.IsNullOrEmpty(project)) q = q.Where(t => t.ProjectKey == project);
        if (phase is not null) q = q.Where(t => t.Phase == phase);
        var ids = q.Select(t => t.Id);

        var tickets = await q.OrderBy(t => t.BoardOrder).ThenByDescending(t => t.UpdatedAt).Select(t => new Ticket
        {
            Id = t.Id, ProjectKey = t.ProjectKey, Title = t.Title, Phase = t.Phase, Track = t.Track,
            IssueKey = t.IssueKey, IssueUrl = t.IssueUrl, Branch = t.Branch, BaseBranch = t.BaseBranch, BoardOrder = t.BoardOrder,
            Priority = t.Priority, RequiresSpeculationReview = t.RequiresSpeculationReview,
            SkipQaTesting = t.SkipQaTesting, Walkthrough = t.Walkthrough, CatchUpFrom = t.CatchUpFrom, SkipClassroomAnalysis = t.SkipClassroomAnalysis,
            GateAnalysisId = t.GateAnalysisId, PlanUnit = t.PlanUnit, IsBug = t.IsBug, Resolution = t.Resolution,
            BlockedReason = t.BlockedReason, PhaseBeforeBlock = t.PhaseBeforeBlock,
            CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt,
        }).ToListAsync();

        // The card's "now working on" is the one started item, so only that text is read.
        var work = await _db.WorkItems.AsNoTracking().Where(w => ids.Contains(w.TicketId)).Select(w => new WorkItem
        {
            Id = w.Id, TicketId = w.TicketId, Done = w.Done, Order = w.Order, Scope = w.Scope, StartedAt = w.StartedAt,
            Text = w.StartedAt != null && !w.Done ? w.Text : "",
        }).ToListAsync();
        var qa = await _db.QaItems.AsNoTracking().Where(x => ids.Contains(x.TicketId)).Select(x => new QaItem
        {
            Id = x.Id, TicketId = x.TicketId, Status = x.Status, Order = x.Order, StartedAt = x.StartedAt, VerifiedAt = x.VerifiedAt,
            Text = x.StartedAt != null && x.Status == QaStatus.Todo ? x.Text : "",
        }).ToListAsync();
        var review = await _db.ReviewComments.AsNoTracking().Where(c => ids.Contains(c.TicketId))
            .Select(c => new ReviewComment { Id = c.Id, TicketId = c.TicketId, Status = c.Status }).ToListAsync();
        var targets = await _db.ReviewTargets.AsNoTracking().Where(r => ids.Contains(r.TicketId))
            .Select(r => new ReviewTarget { TicketId = r.TicketId, SubmittedAt = r.SubmittedAt, SourceBranch = r.SourceBranch, Repos = r.Repos,
                ReviewedAtSha = r.ReviewedAtSha, HeadSha = r.HeadSha })
            .ToDictionaryAsync(r => r.TicketId);
        // Notes are counted where they are kept. Which authors leave a note that wants an answer is
        // HandoffRequirements' rule, applied to the counts rather than said again here in SQL.
        var notes = await _db.Comments.Where(c => ids.Contains(c.TicketId))
            .GroupBy(c => new { c.TicketId, c.Author, Open = c.AcknowledgedAt == null })
            .Select(g => new { g.Key.TicketId, g.Key.Author, g.Key.Open, N = g.Count() }).ToListAsync();

        var workOf = work.ToLookup(w => w.TicketId);
        var qaOf = qa.ToLookup(x => x.TicketId);
        var reviewOf = review.ToLookup(c => c.TicketId);
        var notesOf = notes.ToLookup(n => n.TicketId);
        return tickets.Select(t =>
        {
            t.WorkItems = workOf[t.Id].ToList();
            t.QaItems = qaOf[t.Id].ToList();
            t.ReviewComments = reviewOf[t.Id].ToList();
            t.ReviewTarget = targets.GetValueOrDefault(t.Id);
            var n = notesOf[t.Id].ToList();
            return new BoardRow(t, n.Sum(x => x.N), n.Where(x => x.Open && AuthorKinds.IsDirective(x.Author)).Sum(x => x.N));
        }).ToList();
    }

    /// <summary>Tickets sitting in a "Needs*" queue phase — what the heartbeat pulls from.</summary>
    public async Task<List<Ticket>> ListActionableAsync(string? project)
    {
        var actionable = new[] { TicketPhase.NeedsSpeculation, TicketPhase.NeedsImplementation, TicketPhase.NeedsQa };
        var q = WithChildren().Where(t => actionable.Contains(t.Phase));
        if (!string.IsNullOrEmpty(project)) q = q.Where(t => t.ProjectKey == project);
        return await q.OrderBy(t => t.BoardOrder).ToListAsync();
    }

    public Task<Ticket?> GetAsync(int id) => WithChildren().FirstOrDefaultAsync(t => t.Id == id);

    // ---- Heartbeat claim (the one global, project-agnostic pickup) ----

    /// <summary>
    /// Outcome of a successful claim: the now-locked ticket, its skill, whether it was a resume, and
    /// any shared resources the run holds (which the worker must give back when it finishes).
    /// </summary>
    /// <para>
    /// <c>RunId</c> is the id of the ticket's own lease - "this run", for as long as the lease lives.
    /// A worker host names it when it hands a branch back, so a run the orchestrator has since given
    /// up on cannot overwrite what the next run did. 0 when the claim took no lease (no lease service).
    /// </para>
    /// <para>
    /// <c>StackSlot</c> is which of a resource's capacity slots the run got (0-based) - the first
    /// resource it holds beside the ticket itself. 0 for a run that holds none, and for every run on
    /// a resource whose capacity is one, which is every run unless capacity was raised for it.
    /// </para>
    /// <param name="BaseBranch">
    /// The branch the ticket is based on when it is not the project's: its open slice's branch
    /// (docs/slice-branches.md). Null for the project's base. Filled by the claim route, which knows
    /// the project's config.
    /// </param>
    /// <param name="Held">
    /// Each resource the run holds beside the ticket, with the slot it got and the device that slot
    /// means for the ticket's project (<see cref="ProjectConfig.DeviceFor"/>), or null where it names
    /// none. What lets two runs share a device resource of capacity two: each is told which device
    /// is its own, as <c>StackSlot</c> tells it which copy of the stack.
    /// </param>
    public record ClaimResult(Ticket Ticket, string Skill, bool Resumed, string[] Leases, int RunId = 0, int StackSlot = 0,
        string? BaseBranch = null, IReadOnlyList<HeldResource>? Held = null);

    /// <summary>
    /// A resource a claimed run holds: its key as leased, its slot (0-based), the device that slot
    /// means, if any, and whether it is a device at all - one the project's <c>deviceSlots</c> names,
    /// or a gated one (<see cref="MachineDevices"/>). A device on a slot above 0 that names none has
    /// nothing set up for that slot, and the run is told not to touch it; a stack's slot is not one.
    /// </summary>
    public record HeldResource(string Resource, int Slot, string? Device, bool IsDevice);

    /// <summary>
    /// Claim the single most urgent workable ticket across all projects (or a filtered
    /// subset) for the heartbeat: highest <see cref="Ticket.Priority"/> band first, then within that
    /// band tickets that others are waiting on first, then most-progressed first
    /// (<see cref="PhaseMachine.ProgressRank"/>), then oldest-updated.
    /// <paramref name="projectFilter"/> and <paramref name="priorityFilter"/> narrow what is
    /// eligible at all; null or empty means that axis restricts nothing.
    /// A "Needs*" ticket is locked by transitioning it to its "-ing" phase;
    /// an "-ing" ticket is resumed in place, unless another agent is already on it — every claim
    /// takes an exclusive lease on the ticket, so calling this repeatedly (which is exactly what
    /// filling several agent slots does) hands back a different ticket each time.
    /// Guards that let the loop skip a bad candidate and try the next one instead of wedging:
    /// <list type="bullet">
    /// <item>If the chosen ticket's project has no matching skill file, it is Blocked
    /// (via <paramref name="skillExists"/>).</item>
    /// <item>If an "-ing" ticket has run <paramref name="maxAttempts"/> times without advancing, it
    /// is Blocked (the wedged-ticket circuit breaker) rather than resumed forever. Runs that DID
    /// advance it reset the count — see <see cref="Ticket.HeartbeatProgressMark"/>.</item>
    /// </list>
    /// Returns null when nothing is workable.
    /// </summary>
    public async Task<ClaimResult?> ClaimNextAsync(
        IReadOnlyCollection<string>? projectFilter,
        Func<string, string, bool> skillExists,
        int maxAttempts = 3,
        Func<string, string, string[]>? resourcesFor = null,
        TimeSpan? leaseTtl = null,
        IReadOnlyCollection<TicketPriority>? priorityFilter = null,
        IReadOnlyCollection<string>? skillFilter = null,
        ClaimTrace? trace = null,
        Func<Ticket, string, Task<bool>>? resourceNeeded = null,
        Func<IEnumerable<string>, MachineDevice?>? deviceLacking = null,
        ClaimPreferences? prefer = null)
    {
        if (maxAttempts < 1) maxAttempts = 1;

        var q = _db.Tickets.Where(t => PhaseMachine.WorkablePhases.Contains(t.Phase));
        if (projectFilter is { Count: > 0 })
            q = q.Where(t => projectFilter.Contains(t.ProjectKey));

        // A narrower thing than the ordering just below, and deliberately so. Priority already
        // decides what goes FIRST; this decides what is workable AT ALL, so a ticket in an off-duty
        // band is passed over exactly the way one in a stood-down project is — not claimed, not
        // blocked, not touched, and eligible again the moment the band is switched back on.
        // Empty/absent means every band, so a config nobody has written works the whole board.
        if (priorityFilter is { Count: > 0 })
            q = q.Where(t => priorityFilter.Contains(t.Priority));

        // ProgressRank isn't SQL-translatable and the workable set is small — order in memory.
        //
        // Priority sorts strictly ABOVE progress, and that ordering is the whole feature: the bands
        // are meant to be read as separate queues that happen to share a heartbeat, so anything
        // workable at High is taken before anything at Normal however nearly finished the Normal one
        // is. Progress then decides within the band exactly as it always did, which keeps the older
        // rule ("finish what is most nearly finished") true of every band rather than repealing it.
        //
        // Track sorts BELOW progress and above age: at the same priority and the same rank, our own
        // delivery work goes first. It is a tiebreak rather than a band of its own because the bands
        // are what priority is for - a review the owner marked High is meant to beat a Normal
        // delivery ticket, and a rule that put every delivery ticket above every review would make
        // that impossible to express. The tie it breaks is a real one and not an accident: the Review
        // track's working phases are deliberately ranked alongside implementation's, so this line is
        // reached constantly rather than never (see PhaseMachine.ProgressRank).
        //
        // Within a band, a ticket another ticket is waiting on goes ahead of progress. Its dependents
        // cannot start until it is Done, so every pass it waits is a pass they wait too - and a
        // blocker sent back from review (most often for a mechanical rebase conflict) would otherwise
        // re-enter at the back of each queue it passes through on its way round. It sits below
        // priority for the same reason Track does: a band the owner chose still wins.
        var workable = await q.ToListAsync();

        // Tickets waiting on something else are passed over, not blocked: the wait is a fact about
        // the world, not a fault in the ticket, and it clears on its own when the blocker finishes.
        // Blocking them would need a human to unblock every one of them by hand afterwards.
        var waiting = _dependencies is null
            ? new HashSet<int>()
            : await _dependencies.BlockedTicketIdsAsync(workable.Select(t => t.Id).ToList());
        var waitedOn = _dependencies is null
            ? new HashSet<int>()
            : await _dependencies.WaitedOnTicketIdsAsync(workable);

        // What this machine should take last (ClaimPreferences): a ticket another machine already
        // has a worktree for, while it is fresh, and a slice ticket whose plan collides with an
        // unmerged sibling's files. An order, not a filter - either is still taken when nothing
        // else is workable - and below priority and blockers, which still win.
        var last = prefer is null
            ? new Dictionary<int, string>()
            : await ClaimPreferenceLoader.LastAsync(_db, workable, prefer);

        var candidates = workable
            .OrderByDescending(t => t.Priority)
            .ThenByDescending(t => waitedOn.Contains(t.Id))
            .ThenBy(t => last.ContainsKey(t.Id))
            .ThenByDescending(t => PhaseMachine.ProgressRank(t.Phase))
            .ThenBy(t => t.Track)
            .ThenBy(t => t.UpdatedAt)
            .ToList();
        if (trace is not null) trace.Workable = candidates.Count;

        foreach (var t in candidates)
        {
            if (waiting.Contains(t.Id)) { trace?.Skip(ClaimSkip.Dependency); continue; }

            var target = PhaseMachine.ClaimTarget(t.Phase);
            var skill = PhaseMachine.SkillFor(target);

            // A worker host only runs some phases (docs/worker-hosts-plan.md). Above the skill check
            // on purpose: a claim that is not going to run this ticket must not block it either -
            // that is for a claim that would, and the board host's next one will.
            if (skillFilter is { Count: > 0 } && !skillFilter.Contains(skill)) { trace?.Skip(ClaimSkip.Skill, skill); continue; }

            if (!skillExists(t.ProjectKey, skill))
            {
                await TransitionAsync(t.Id, TicketPhase.Blocked,
                    $"No '{skill}' skill configured for project '{t.ProjectKey}'.");
                trace?.Skip(ClaimSkip.BlockedNow);
                continue;
            }

            var resumed = target == t.Phase;

            // Refinement waits for its independent analysis the way a ticket waits on a dependency:
            // passed over, not blocked, and eligible the moment the analysis lands - unless the run
            // it asked for failed, which blocks it rather than refining unread. Asked here -
            // below the skill check, so a ticket that is about to be Blocked never costs an analysis
            // run - and never on a resume, which already has whatever this pass was handed.
            GateReadiness? gate = null;
            if (!resumed && _classroomGate is not null && t.Phase == TicketPhase.NeedsRefinement)
            {
                gate = await _classroomGate.CheckAsync(t);
                if (gate.Block is { } blockReason)
                {
                    await TransitionAsync(t.Id, TicketPhase.Blocked, blockReason);
                    trace?.Skip(ClaimSkip.BlockedNow);
                    continue;
                }
                if (!gate.Ready) { trace?.Skip(ClaimSkip.Analysis); continue; }
            }

            // Being back here only means the last run did not finish the phase — not that it
            // failed. A ticket bigger than one run ends every run still in its "-ing" phase, so
            // the breaker asks what actually changed instead. A run that ticked off work items
            // or rewrote the summary is not wedged, and counting it would block the ticket for
            // the crime of making progress. A run that changed nothing (a crash, an instant
            // exit, a worker going in circles) is what the cap is for.
            //
            // Read here, applied further down: nothing may be written to the ticket until we know
            // this run can actually go ahead — see the lease below.
            var mark = resumed ? await ProgressMarkAsync(t) : null;
            var advanced = resumed && t.HeartbeatProgressMark is not null && t.HeartbeatProgressMark != mark;

            // A ticket somebody is HOLDING is busy, not wedged. Skipped here, above the attempt cap,
            // because the cap asks "has anything moved since the last claim" and the honest answer
            // in the first minutes of a live run is "not yet" — a QA worker that is still bringing
            // the stack up has no QA item to tick off, and will never get one if the cap blocks the
            // ticket out from under it. That is not hypothetical: it is what happened to #39, which
            // was blocked for making no progress while the run working it was ten minutes from
            // finishing, and it takes a human unblock to undo.
            //
            // The lease acquisition further down would refuse this ticket anyway, so skipping now
            // costs nothing and keeps the cap's own reason for sitting above it intact: a ticket
            // about to be blocked still never briefly holds the QA stack.
            if (_leases is not null && await _leases.HolderOfAsync(ResourceLeaseService.TicketKey(t.Id)) is not null)
            {
                trace?.Skip(ClaimSkip.Running);
                continue;
            }

            if (resumed && !advanced && t.HeartbeatAttempts >= maxAttempts)
            {
                // Nothing moved since the last claim, repeatedly. Give up so a wedged ticket can't
                // be re-run every cycle forever.
                await TransitionAsync(t.Id, TicketPhase.Blocked,
                    $"No progress after {maxAttempts} heartbeat attempts in {t.Phase}. Blocked for review; unblock to retry.");
                trace?.Skip(ClaimSkip.BlockedNow);
                continue;
            }

            // Everything this run needs exclusive use of, taken all-or-nothing BEFORE the ticket is
            // touched. Taken after the attempt check so a ticket about to be blocked never briefly
            // holds the QA stack, and before any write so that losing the race for a busy resource
            // costs the ticket nothing — no consumed attempt, no phase move, nothing to undo. It is
            // simply not this ticket's turn.
            //
            // The ticket itself is always first on that list. With one worker the phase move was
            // lock enough; with several, the very next claim sees this ticket sitting in its "-ing"
            // phase, reads that as a resume, and hands the same branch and worktree to a second
            // worker. The ticket lease is what makes the pickup exclusive rather than merely ordered.
            List<ResourceLease>? leases = null;
            if (_leases is not null)
            {
                var needed = new List<string> { ResourceLeaseService.TicketKey(t.Id) };

                // A code-review-only ticket needs nothing but its own worktree: QA reads the diff and
                // never starts the app, so taking the project's stack would park it in a queue for a
                // resource it will not touch — and hold the stack away from a ticket that would.
                // Decided here rather than in the resourcesFor delegate because only the ticket knows.
                // The ticket's own lease is unaffected: that one is the pickup lock, not a resource.
                // Both testing skills honour it. On a Review ticket the flag means exactly what it
                // means on a Delivery one - read the diff, do not stand the app up - so the same
                // reasoning applies unchanged: a run that will not touch the stack must not queue
                // for it, nor hold it away from a run that would.
                var codeReviewOnly = skill is "qa-test" or "review-pr" && t.SkipQaTesting;
                if (resourcesFor is not null && !codeReviewOnly)
                {
                    // A resource the project takes only for some branches (ProjectConfig.ResourcePaths)
                    // is left out when this branch does not need it - so the run does not queue for
                    // it, and does not hold it away from one that does.
                    foreach (var key in resourcesFor(t.ProjectKey, skill))
                        if (resourceNeeded is null || await resourceNeeded(t, key)) needed.Add(key);
                }

                // A device the machine claiming does not have (an iPhone simulator on Windows) would
                // be waited for forever, so the run is passed over here, before anything is taken,
                // and a machine that has one takes it (MachineDevices). Never claimed and then failed.
                if (deviceLacking?.Invoke(needed.Skip(1)) is { } lacking)
                {
                    trace?.Skip(ClaimSkip.Device);
                    if (trace is not null) trace.DeviceTickets[t.Id] = lacking.Key;
                    continue;
                }

                leases = await _leases.TryAcquireAllAsync(needed, t.Id, skill,
                    leaseTtl ?? TimeSpan.FromMinutes(150));
                if (leases is null)   // someone else holds it — try the next ticket
                {
                    if (trace is not null)
                    {
                        // Which of them, so "the QA stack" and "the emulator" read as the two
                        // separate bottlenecks they are. Read after the refusal, so it costs a claim
                        // that went through nothing.
                        // Full, not merely held: a device of capacity two with one run on it is
                        // not what this one waits for.
                        var full = await _leases.BusyResourcesAsync();
                        var busy = needed.Skip(1).Where(full.Contains).ToList();
                        trace.Skip(ClaimSkip.Resource, busy.Count > 0 ? string.Join(" + ", busy) : null);
                    }
                    continue;
                }
            }

            if (resumed)
            {
                t.HeartbeatProgressMark = mark;

                if (advanced)
                {
                    t.HeartbeatAttempts = 1;
                    await AddCommentAsync(t.Id,
                        $"Resuming in-progress ticket. The last run advanced it, so this is attempt 1/{maxAttempts}.",
                        AuthorKind.System);
                }
                else
                {
                    t.HeartbeatAttempts++;
                    await AddCommentAsync(t.Id,
                        $"Resuming in-progress ticket (attempt {t.HeartbeatAttempts}/{maxAttempts}) — the last run left no progress behind.",
                        AuthorKind.System);
                }
            }
            else
            {
                // Fresh claim into a new "-ing" phase — this is attempt 1 for that phase, and the
                // baseline every later resume is measured against.
                t.HeartbeatAttempts = 1;
                t.HeartbeatProgressMark = await ProgressMarkAsync(t);
                if (target == TicketPhase.Refining) await HandOverAnalysisAsync(t, gate);
                await TransitionAsync(t.Id, target, "claimed by heartbeat");
            }

            return new ClaimResult((await GetAsync(t.Id))!, skill, resumed,
                leases?.Select(l => l.ResourceKey).ToArray() ?? Array.Empty<string>(),
                leases?.FirstOrDefault(l => l.ResourceKey == ResourceLeaseService.TicketKey(t.Id))?.Id ?? 0,
                StackSlotOf(leases, t), Held: HeldOf(leases, t));
        }

        return null;
    }

    /// <summary>
    /// Which copy of the project's stack a run was given: the slot of its lease on one of the
    /// project's own resources (<c>alpha:app-stack</c>, or <c>alpha:app-stack@bravo-host</c>). Not
    /// simply the first resource by name: a machine-wide one such as <c>device:emulator</c> sorts
    /// ahead of it, has its own slots, and would hand a run on the stack's second copy the first
    /// copy's ports. A run holding none of the project's own falls back to its first resource.
    /// </summary>
    /// <summary>
    /// What the run holds beside the ticket, each with its slot and the device the ticket's project
    /// says that slot means. Without a registry (tests), no devices are named.
    /// </summary>
    private List<HeldResource> HeldOf(IReadOnlyList<ResourceLease>? leases, Ticket t)
    {
        ProjectConfig? cfg = null;
        try { cfg = _registry?.GetProjectConfig(t.ProjectKey); } catch { /* a malformed config names no device */ }
        return (leases ?? Array.Empty<ResourceLease>())
            .Where(l => l.ResourceKey != ResourceLeaseService.TicketKey(t.Id))
            .OrderBy(l => l.ResourceKey, StringComparer.Ordinal)
            .Select(l => new HeldResource(l.ResourceKey, l.Slot, cfg?.DeviceFor(l.ResourceKey, l.Slot),
                (cfg?.NamesDevicesFor(l.ResourceKey) ?? false) || MachineDevices.For(l.ResourceKey) is not null))
            .ToList();
    }

    private static int StackSlotOf(IReadOnlyList<ResourceLease>? leases, Ticket t)
    {
        var others = leases?.Where(l => l.ResourceKey != ResourceLeaseService.TicketKey(t.Id))
            .OrderBy(l => l.ResourceKey, StringComparer.Ordinal).ToList();
        if (others is null || others.Count == 0) return 0;
        var own = others.FirstOrDefault(l =>
            (WorkerHostConfig.SplitHostResource(l.ResourceKey)?.Resource ?? l.ResourceKey)
                .StartsWith($"{t.ProjectKey}:", StringComparison.Ordinal));
        return (own ?? others[0]).Slot;
    }

    /// <summary>
    /// Give the refinement pass about to start the analysis the gate found for it: record which one,
    /// copy its findings out as rows to rule on (once per analysis - a ticket sent back to
    /// refinement on the same commit keeps the rulings it already has), and say on the ticket what
    /// the pass was handed. Saved by the transition that follows.
    /// </summary>
    private async Task HandOverAnalysisAsync(Ticket t, GateReadiness? gate)
    {
        t.GateAnalysisId = gate?.AnalysisId;

        if (gate?.AnalysisId is { } analysisId)
        {
            var findings = await _db.GateFindings.CountAsync(f => f.TicketId == t.Id && f.AnalysisId == analysisId);
            if (findings == 0)
            {
                var json = await _db.TicketAnalyses.AsNoTracking()
                    .Where(a => a.Id == analysisId).Select(a => a.BlocksJson).FirstOrDefaultAsync() ?? "";
                var extracted = ClassroomGate.ExtractFindings(t.Id, analysisId, json);
                _db.GateFindings.AddRange(extracted);
                findings = extracted.Count;
            }
            _db.Comments.Add(new Comment
            {
                TicketId = t.Id,
                Author = AuthorKind.System,
                Phase = TicketPhase.Refining,
                Body = findings == 0
                    ? $"Independent Classroom analysis #{analysisId} read this commit and raised no risks or coverage gaps."
                    : $"Independent Classroom analysis #{analysisId} raised {findings} finding(s) - risks and coverage gaps. "
                    + "Refinement rules on each with rule_on_finding before this ticket can go to NeedsReview.",
            });
        }
        else if (gate?.Note is { } note)
        {
            _db.Comments.Add(new Comment
            {
                TicketId = t.Id,
                Author = AuthorKind.System,
                Phase = TicketPhase.Refining,
                Body = $"Refining without an independent Classroom analysis: {note}.",
            });
        }
    }

    /// <summary>
    /// Hand back the attempt the last claim charged, for a run that never got to work at all
    /// because the provider refused it - the account's session limit. The cap is for runs that
    /// were given a chance and did nothing with it; a refused launch was given no chance. Charging
    /// it is how #71 went from claimed to Blocked in sixty seconds: three launches straight into
    /// the same limit, three attempts gone, and a ticket that needed nothing but the reset parked
    /// for a human to unblock. Never below zero, and nothing else about the ticket moves.
    /// Returns the attempt count after the refund, or null for an unknown ticket.
    /// </summary>
    public async Task<int?> RefundAttemptAsync(int ticketId, string? reason)
    {
        var t = await _db.Tickets.FindAsync(ticketId);
        if (t is null) return null;
        if (t.HeartbeatAttempts > 0)
        {
            t.HeartbeatAttempts--;
            await _db.SaveChangesAsync();
            await AddCommentAsync(ticketId,
                $"This run did not count toward the attempt limit: {(string.IsNullOrWhiteSpace(reason) ? "the provider refused it" : reason.Trim())}",
                AuthorKind.System);
        }
        return t.HeartbeatAttempts;
    }

    /// <summary>
    /// Fingerprint the ticket state that a working run is expected to move: work items added and
    /// ticked off, QA items added and resolved, the recorded branch, the implementation summary, the
    /// learning brief. The brief earns its place because it is the one durable mark a refine run
    /// leaves on the ticket itself — without it, a refinement cut short after writing it looks like
    /// a run that achieved nothing and counts against the ticket's attempt limit.
    /// Deliberately NOT comment count — a run can narrate without achieving anything, and the System
    /// comments the claim itself writes would make every ticket look busy.
    /// Hashed rather than stored raw so the mark stays small and comparable, and SHA256 rather than
    /// string.GetHashCode() because this is persisted and compared across process restarts.
    /// </summary>
    private async Task<string> ProgressMarkAsync(Ticket t)
    {
        var workTotal  = await _db.WorkItems.CountAsync(w => w.TicketId == t.Id);
        var workDone   = await _db.WorkItems.CountAsync(w => w.TicketId == t.Id && w.Done);
        var qaTotal    = await _db.QaItems.CountAsync(q => q.TicketId == t.Id);
        var qaResolved = await _db.QaItems.CountAsync(q => q.TicketId == t.Id && q.Status != QaStatus.Todo);

        var raw = $"w{workDone}/{workTotal}|q{qaResolved}/{qaTotal}|{t.Branch}|{t.ImplementationSummary}|{t.LearningBrief}";
        // A discovery's progress is what its runs have written: a route, observations, proposals.
        if (t.Track == TicketTrack.Discovery)
            raw += $"|r{await _db.DiscoveryRoutes.CountAsync(r => r.TicketId == t.Id)}"
                 + $"|o{await _db.DiscoveryObservations.CountAsync(o => o.TicketId == t.Id)}"
                 + $"|p{await _db.DiscoveryProposals.CountAsync(p => p.TicketId == t.Id)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16];
    }

    /// <summary>
    /// Why a Discovery working phase may not hand off yet, or null. Each phase owes something
    /// written on THIS pass - after the ticket last went backwards - so a re-scout cannot hand off
    /// on the observations of the scout before it.
    /// </summary>
    private async Task<string?> DiscoveryUnmetAsync(Ticket t, TicketPhase to)
    {
        var req = HandoffRequirements.For(t.Phase, to, t);
        if (req is null) return null;
        var since = await LastBackwardAtAsync(t.Id) ?? DateTime.MinValue;
        switch (t.Phase, to)
        {
            case (TicketPhase.Charting, TicketPhase.NeedsScouting):
            case (TicketPhase.Charting, TicketPhase.NeedsRouteApproval):
                var route = await _db.DiscoveryRoutes.AsNoTracking().FirstOrDefaultAsync(r => r.TicketId == t.Id);
                if (route is null || route.Jobs.Count == 0 || route.WrittenAt < since)
                    return $"This discovery has no route written on this pass. {req.HowToSatisfy}";
                return null;
            case (TicketPhase.Scouting, TicketPhase.NeedsSifting):
                if (!await _db.DiscoveryObservations.AnyAsync(o => o.TicketId == t.Id && o.CreatedAt >= since))
                    return $"No observation has been logged on this pass. {req.HowToSatisfy}";
                return null;
            case (TicketPhase.Sifting, TicketPhase.NeedsVerdict):
                if (!await _db.DiscoveryProposals.AnyAsync(p => p.TicketId == t.Id && p.CreatedAt >= since
                        && (p.Status == ProposalStatus.Proposed || p.Status == ProposalStatus.Dropped)))
                    return $"This pass has written no proposal and dropped nothing. {req.HowToSatisfy}";
                return null;
            case (TicketPhase.Rechecking, TicketPhase.NeedsVerdict):
            case (TicketPhase.Rechecking, TicketPhase.NeedsReview):
                return await RecheckUnmetAsync(t, to, req);
            default:
                return null;
        }
    }

    /// <summary>
    /// What a recheck owes before it hands off: an outcome for every goal it was asked about, and
    /// its proposals sent where the rounds say - to the verdict while another round is allowed, to
    /// the sign-off once they are spent.
    /// </summary>
    private async Task<string?> RecheckUnmetAsync(Ticket t, TicketPhase to, HandoffRequirements.Requirement req)
    {
        var round = await RecheckRoundAsync(t.Id);
        var since = await RecheckPassStartAsync(t.Id) ?? DateTime.MinValue;
        var goals = await RecheckGoalIdsAsync(t.Id, round);
        var checkedIds = await _db.DiscoveryGoalChecks.Where(g => g.TicketId == t.Id && g.Round == round && g.At >= since)
            .Select(g => g.ProposalId).ToListAsync();
        var missing = goals.Except(checkedIds).ToList();
        if (missing.Count > 0)
            return $"Goal{(missing.Count == 1 ? "" : "s")} {string.Join(", ", missing.Select(i => $"#{i}"))} "
                 + $"{(missing.Count == 1 ? "has" : "have")} no outcome on this pass. {req.HowToSatisfy}";
        if (goals.Count == 0
            && !await _db.DiscoveryObservations.AnyAsync(o => o.TicketId == t.Id && o.Round == round && o.CreatedAt >= since)
            && !await _db.DiscoveryVisits.AnyAsync(v => v.TicketId == t.Id && v.At >= since))
            return "There are no approved goals to check, and this pass logged no visit or observation: use the product on the route's jobs first.";

        var proposed = await _db.DiscoveryProposals.CountAsync(p => p.TicketId == t.Id && p.Round == round
            && p.Status == ProposalStatus.Proposed);
        var cap = _registry?.GetProjectConfig(t.ProjectKey).Discovery.RecheckRounds ?? DiscoveryConfig.DefaultRecheckRounds;
        if (to == TicketPhase.NeedsVerdict)
        {
            if (round > cap)
                return $"This is recheck {round}, past the project's {cap} round{(cap == 1 ? "" : "s")} of verdict: "
                     + "hand off to NeedsReview, where the owner still sees what you proposed.";
            if (proposed == 0)
                return "This pass proposed nothing, so there is nothing for a verdict: hand off to NeedsReview.";
        }
        else if (proposed > 0 && round <= cap)
            return $"This pass wrote {proposed} proposal{(proposed == 1 ? "" : "s")}, and recheck {round} of {cap} "
                 + "still gets the owner's verdict: hand off to NeedsVerdict.";
        return null;
    }

    /// <summary>
    /// When a recheck's hand-off is refused because the other one is right - proposals inside the
    /// rounds go to the verdict, nothing (or past the rounds) to the sign-off - the phase it should
    /// have chosen, so the refusal says "go there" rather than "do more and try this again".
    /// Null when the refusal is about something left undone (a goal unchecked).
    /// </summary>
    private async Task<TicketPhase?> RecheckRouteInsteadAsync(Ticket t, TicketPhase to)
    {
        if (t.Phase != TicketPhase.Rechecking || to is not (TicketPhase.NeedsVerdict or TicketPhase.NeedsReview)) return null;
        var other = to == TicketPhase.NeedsVerdict ? TicketPhase.NeedsReview : TicketPhase.NeedsVerdict;
        return await DiscoveryUnmetAsync(t, other) is null ? other : null;
    }

    /// <summary>
    /// Which recheck a discovery is on: the number of times it has entered NeedsRecheck. 0 before
    /// its first. Read off the transition log, like every other count of where a ticket has been.
    /// </summary>
    public Task<int> RecheckRoundAsync(int ticketId) =>
        _db.PhaseTransitions.CountAsync(p => p.TicketId == ticketId && p.To == TicketPhase.NeedsRecheck);

    /// <summary>When the current recheck began: its last entry into NeedsRecheck. What "this pass" means to a recheck.</summary>
    public async Task<DateTime?> RecheckPassStartAsync(int ticketId) =>
        await _db.PhaseTransitions.Where(p => p.TicketId == ticketId && p.To == TicketPhase.NeedsRecheck)
            .OrderByDescending(p => p.At).Select(p => (DateTime?)p.At).FirstOrDefaultAsync();

    /// <summary>
    /// The goals recheck <paramref name="round"/> is asked about: every approved proposal that was
    /// filed as a ticket (Ticket or Bug), except those an earlier round already found met. A goal
    /// not met, or that could not be told, is asked about again.
    /// </summary>
    public async Task<List<int>> RecheckGoalIdsAsync(int ticketId, int round)
    {
        var filed = await _db.DiscoveryProposals.Where(p => p.TicketId == ticketId && p.Status == ProposalStatus.Filed
                && p.FiledTicketId != null && (p.Kind == ProposalKind.Ticket || p.Kind == ProposalKind.Bug))
            .OrderBy(p => p.Id).Select(p => p.Id).ToListAsync();
        var met = await _db.DiscoveryGoalChecks.Where(g => g.TicketId == ticketId && g.Round < round && g.Outcome == GoalOutcome.Met)
            .Select(g => g.ProposalId).Distinct().ToListAsync();
        return filed.Except(met).ToList();
    }

    /// <summary>
    /// Moves a discovery out of AwaitingWork once every ticket its verdicts filed is settled: Done,
    /// or gone (the owner deleted it, which counts as dropped, not as holding the discovery
    /// forever). A filed ticket that is Blocked, or anywhere short of Done, holds it. Called when a
    /// filed ticket reaches Done or is deleted, and whenever the discovery is read, so a missed
    /// moment is caught up by the next look. Returns whether it moved.
    /// </summary>
    public async Task<bool> SettleDiscoveryAsync(int discoveryId)
    {
        var d = await _db.Tickets.AsNoTracking().Where(x => x.Id == discoveryId)
            .Select(x => new { x.Track, x.Phase }).FirstOrDefaultAsync();
        if (d is null || d.Track != TicketTrack.Discovery || d.Phase != TicketPhase.AwaitingWork) return false;
        var filed = await _db.DiscoveryProposals.Where(p => p.TicketId == discoveryId && p.FiledTicketId != null)
            .Select(p => p.FiledTicketId!.Value).ToListAsync();
        var open = await _db.Tickets.AsNoTracking().Where(x => filed.Contains(x.Id) && x.Phase != TicketPhase.Done)
            .Select(x => x.Id).ToListAsync();
        if (open.Count > 0) return false;
        await TransitionAsync(discoveryId, TicketPhase.NeedsRecheck,
            $"every ticket it filed is settled ({string.Join(", ", filed.Select(i => $"#{i}"))}) - recheck the product against the approved goals");
        return true;
    }

    // ---- Ticket lifecycle ----

    public async Task<Ticket> CreateAsync(string projectKey, string? title, string? description, string? issueKey, string? issueUrl, TicketPhase phase,
        bool requiresSpeculationReview = false, bool requiresImplementationReview = false, string? masterNotes = null,
        bool skipQaTesting = false, TicketPriority priority = TicketPriority.Normal,
        TicketTrack track = TicketTrack.Delivery, ReviewTarget? reviewTarget = null,
        bool skipClassroomAnalysis = false, string? baseBranch = null, string? branch = null, int? planUnit = null,
        bool requiresRouteReview = false, string? reconFrom = null, int? reconDraftId = null, string? directionSource = null,
        TicketFiling? filing = null)
    {
        // A ticket's own base is a delivery ticket's: a review ticket is read against the target
        // its pull request names (ReviewTarget.TargetBranch).
        if (track == TicketTrack.Review && !string.IsNullOrWhiteSpace(baseBranch))
            throw new ArgumentException("A peer review ticket is read against its pull request's target, not a base of its own.", nameof(baseBranch));

        var maxOrder = await _db.Tickets.Where(t => t.ProjectKey == projectKey)
            .Select(t => (double?)t.BoardOrder).MaxAsync() ?? 0;

        var key = string.IsNullOrWhiteSpace(issueKey) ? null : issueKey.Trim();
        var ticket = new Ticket
        {
            ProjectKey = projectKey,
            // Linked tickets carry no local title/description (the tracker is the source of truth).
            Title = key != null ? null : title?.Trim(),
            Description = key != null ? null : description,
            IssueKey = key,
            IssueUrl = string.IsNullOrWhiteSpace(issueUrl) ? null : issueUrl.Trim(),
            Phase = phase,
            BoardOrder = maxOrder + 1,
            RequiresSpeculationReview = requiresSpeculationReview,
            RequiresImplementationReview = requiresImplementationReview,
            // A discovery's route gate; no other track has a route to look at.
            RequiresRouteReview = track == TicketTrack.Discovery && requiresRouteReview,
            // The Recon suggestion it was filed from; the create route has checked its shape.
            ReconFrom = track == TicketTrack.Discovery ? reconFrom : null,
            ReconDraftId = track == TicketTrack.Discovery ? reconDraftId : null,
            DirectionSource = track == TicketTrack.Discovery ? directionSource : null,
            SkipQaTesting = skipQaTesting,
            SkipClassroomAnalysis = skipClassroomAnalysis,
            Priority = priority,
            Track = track,
            MasterNotes = string.IsNullOrWhiteSpace(masterNotes) ? null : masterNotes.Trim(),
            BaseBranch = string.IsNullOrWhiteSpace(baseBranch) ? null : baseBranch.Trim(),
            // The slice it belongs to, when it was filed about another ticket's slice (FoundOn). A
            // link to the slice and none of its outcomes: what bases it, not what it delivers.
            PlanUnit = track == TicketTrack.Delivery ? planUnit : null,
            // A name chosen at filing, which the first run creates. Not BranchMadeAt: nothing exists yet.
            Branch = track == TicketTrack.Review || string.IsNullOrWhiteSpace(branch) ? null : branch.Trim(),
        };
        // Where it came from: the facts first, then the origin worked out from them, here and only
        // here, so no filing path can spell it a way of its own.
        filing ??= TicketFiling.ByOwner;
        ticket.CreatedBy = filing.CreatedBy;
        ticket.FoundOn = filing.FoundOn;
        ticket.RegressionOf = filing.RegressionOf;
        ticket.IntakeChannel = string.IsNullOrWhiteSpace(filing.IntakeChannel) ? null : filing.IntakeChannel;
        ticket.IntakeIssueId = ticket.IntakeChannel is null ? null : filing.IntakeIssueId;
        ticket.Origin = TicketOrigin.Of(ticket);

        // A Review ticket without a branch to review has nothing to work on, and the phase that
        // would claim it has no way to say so - it would fail deep in the worker, on a worktree
        // error that looks nothing like its cause. Refused here instead, at the one door that
        // creates one.
        if (track == TicketTrack.Review)
        {
            if (reviewTarget is null || string.IsNullOrWhiteSpace(reviewTarget.SourceBranch))
                throw new ArgumentException("A review ticket needs the branch it is reviewing.", nameof(reviewTarget));
            ticket.ReviewTarget = reviewTarget;
            reviewTarget.SourceBranch = reviewTarget.SourceBranch.Trim();
        }

        _db.Tickets.Add(ticket);
        await _db.SaveChangesAsync();
        WakeFor(phase);
        return (await GetAsync(ticket.Id))!;
    }

    // masterNotes is last and optional on purpose: the MCP tools call this positionally and stop
    // before it, so no Claude-driven path can rewrite the human's standing instructions. skipQaTesting
    // sits after it for the same reason — it decides how much QA a ticket gets, which is the human's
    // call, not something a worker talks itself into partway through a run. priority is last on that
    // same list and for the sharpest version of the reason: it decides what gets worked BEFORE this
    // ticket, so a worker able to set it could promote itself past every other project.
    public async Task<Ticket?> UpdateAsync(int id, string? title, string? description, string? issueKey, string? issueUrl, string? branch, string? projectKey,
        bool? requiresSpeculationReview = null, bool? requiresImplementationReview = null, string? masterNotes = null,
        bool? skipQaTesting = null, TicketPriority? priority = null, bool? shortLoopReview = null,
        bool? skipClassroomAnalysis = null, bool? fullQaRequired = null, string? needsResources = null,
        bool? requiresRouteReview = null)
    {
        var t = await _db.Tickets.FindAsync(id);
        if (t is null) return null;
        if (projectKey is not null && await SliceBoundary.MoveRefusalAsync(_db, t, projectKey) is { } cannotMove)
            throw new ArgumentException(cannotMove);

        // The route gate, on a discovery only. Last on the list for the reason the other gates are
        // out of a positional MCP call's reach: whether the owner looks is the owner's call.
        if (requiresRouteReview is not null && t.Track == TicketTrack.Discovery) t.RequiresRouteReview = requiresRouteReview.Value;

        // Editable between the send-back and the QA pass for the same reason the short loop is.
        if (fullQaRequired is not null) t.FullQaRequired = fullQaRequired.Value;

        // What testing needs whatever the branch changes. Last on the list for the same reason as
        // priority: it decides what the run waits on, so no positional MCP call reaches it.
        if (needsResources is not null) t.NeedsResources = needsResources.Length == 0 ? null : needsResources;

        if (requiresSpeculationReview is not null) t.RequiresSpeculationReview = requiresSpeculationReview.Value;
        if (requiresImplementationReview is not null) t.RequiresImplementationReview = requiresImplementationReview.Value;
        if (skipQaTesting is not null) t.SkipQaTesting = skipQaTesting.Value;
        if (skipClassroomAnalysis is not null) t.SkipClassroomAnalysis = skipClassroomAnalysis.Value;
        // The short loop is granted at the review gate, but it is spent much later - by the run that
        // takes the ticket back through implementation. Between those two moments the reviewer can
        // change their mind (the blocking questions get answered, the change turns out to be bigger
        // than it looked), and until this was editable the only way to take it back was to let the
        // work skip QA and refinement and then ask for them again.
        if (shortLoopReview is not null) t.ShortLoopReview = shortLoopReview.Value;
        if (priority is not null) t.Priority = priority.Value;
        if (masterNotes is not null) t.MasterNotes = string.IsNullOrWhiteSpace(masterNotes) ? null : masterNotes.Trim();

        if (title is not null) t.Title = title.Trim();
        if (description is not null) t.Description = description;
        if (issueKey is not null) t.IssueKey = string.IsNullOrWhiteSpace(issueKey) ? null : issueKey.Trim();
        if (issueUrl is not null) t.IssueUrl = string.IsNullOrWhiteSpace(issueUrl) ? null : issueUrl.Trim();
        if (branch is not null) t.Branch = string.IsNullOrWhiteSpace(branch) ? null : branch.Trim();
        // A base of its own names a branch of its project's repos, so a move to another project
        // leaves it behind: the ticket is on its new project's base until its owner says otherwise.
        if (projectKey is not null && projectKey != t.ProjectKey) t.BaseBranch = null;
        if (projectKey is not null) t.ProjectKey = projectKey;

        // Invariant: a linked ticket never keeps a local title/description (the tracker owns them);
        // when it becomes/stays linked, drop any that slipped in. Unlinking keeps the applied title.
        if (!string.IsNullOrEmpty(t.IssueKey)) { t.Title = null; t.Description = null; }

        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return await GetAsync(id);
    }

    /// <summary>What <see cref="SetBaseBranchAsync"/> did.</summary>
    public enum BaseBranchChange { Set, Unchanged, NotFound, Started, ReviewTrack }

    /// <summary>
    /// The owner choosing which branch <paramref name="id"/> forks from and is delivered into
    /// (<see cref="Ticket.BaseBranch"/>; null or blank is the project's base). The REST API is the
    /// only caller and no MCP tool reaches it, as with master notes.
    /// <para>
    /// Refused once the ticket has a branch or a worktree: its work was forked from the base it had,
    /// and a different base now would rebase that work onto another line at the next hand-off. A
    /// review ticket has no base of its own. Whether the branch exists is the caller's question
    /// (<see cref="TicketGitService.TicketBaseProblemAsync"/>), asked before this.
    /// </para>
    /// </summary>
    public async Task<BaseBranchChange> SetBaseBranchAsync(int id, string? baseBranch)
    {
        var t = await _db.Tickets.FindAsync(id);
        if (t is null) return BaseBranchChange.NotFound;
        var next = string.IsNullOrWhiteSpace(baseBranch) ? null : baseBranch.Trim();
        if (next == t.BaseBranch) return BaseBranchChange.Unchanged;
        if (t.Track == TicketTrack.Review) return BaseBranchChange.ReviewTrack;
        // A branch name chosen but not yet made is not a start: nothing has been forked yet.
        if (t.BranchStarted) return BaseBranchChange.Started;
        t.BaseBranch = next;
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return BaseBranchChange.Set;
    }

    /// <summary>
    /// The id of another open ticket of <paramref name="projectKey"/> whose branch is
    /// <paramref name="branch"/>, or null. Compared without case, as git does on Windows and macOS.
    /// </summary>
    public async Task<int?> OpenTicketWithBranchAsync(string projectKey, string branch, int? except)
    {
        var lower = branch.Trim().ToLower();
        var id = await _db.Tickets.AsNoTracking()
            .Where(t => t.ProjectKey == projectKey && t.Phase != TicketPhase.Done && t.Branch != null
                        && t.Branch.ToLower() == lower && (except == null || t.Id != except))
            .Select(t => (int?)t.Id).FirstOrDefaultAsync();
        return id;
    }

    /// <summary>
    /// The worker hosts a run of this ticket has been on, by name. A worker host's clone keeps the
    /// ticket's branch under its name, beside the ref it last agreed with the board on, so the branch
    /// lives there as well as here.
    /// </summary>
    public async Task<List<string>> WorkerHostsRunOnAsync(int ticketId) =>
        await _db.CycleRuns.AsNoTracking()
            .Where(r => r.TicketId == ticketId && r.Host != null && r.Host != WorkerHostSettings.Board)
            .Select(r => r.Host!).Distinct().ToListAsync();

    /// <summary>
    /// A run recording the branch it made or works on: the worker's <c>POST /api/tickets/{id}/branch</c>
    /// and the <c>set_branch</c> tool. Unlike the owner's edits it stamps <see cref="Ticket.BranchMadeAt"/>,
    /// because from now on the name is a branch in git, and changing it is a rename.
    /// </summary>
    public async Task<Ticket?> RecordRunBranchAsync(int id, string branch)
    {
        var t = await _db.Tickets.FindAsync(id);
        if (t is null) return null;
        var name = string.IsNullOrWhiteSpace(branch) ? null : branch.Trim();
        if (name is null) return await GetAsync(id);
        t.Branch = name;
        t.BranchMadeAt ??= DateTime.UtcNow;
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return await GetAsync(id);
    }

    /// <summary>
    /// Record where this ticket's branch is checked out for the agent. Separate from
    /// <see cref="UpdateAsync"/> because the heartbeat sets it as a fact about the machine, not as
    /// an edit to the ticket's content — and because there is deliberately no MCP tool for it: the
    /// worker does not choose its own workspace.
    /// </summary>
    public async Task<Ticket?> SetWorktreePathAsync(int id, string? worktreePath)
    {
        var t = await _db.Tickets.FindAsync(id);
        if (t is null) return null;
        t.WorktreePath = string.IsNullOrWhiteSpace(worktreePath) ? null : worktreePath.Trim();
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return await GetAsync(id);
    }

    /// <summary>
    /// Record the commit a local merge landed this ticket at. Called by both mergers, the board's
    /// route and the steward, straight after the merge succeeds and before the move to Done, so a
    /// ticket that is Done by a merge always says which one.
    /// </summary>
    /// <summary>Mark or unmark a ticket as a bug fix (see <see cref="Ticket.IsBug"/>). The owner's call.</summary>
    public async Task SetBugAsync(int id, bool isBug)
    {
        var t = await _db.Tickets.FindAsync(id);
        if (t is null) return;
        t.IsBug = isBug;
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
    }

    public async Task SetMergedAsync(int id, string? mergeSha)
    {
        var t = await _db.Tickets.FindAsync(id);
        if (t is null || string.IsNullOrWhiteSpace(mergeSha)) return;
        t.MergeSha = mergeSha.Trim();
        t.MergedAt = DateTime.UtcNow;
        // Merged is the end of a review: nobody reads that pull request again.
        t.ReviewedOn = null;
        t.ReviewedOnAt = null;
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        _bugTraces?.Enqueue(id);
    }

    /// <summary>
    /// Rewrite the ticket's learning brief — the human's reading material, written by refinement
    /// once the branch is final (see <see cref="Ticket.LearningBrief"/>). Rewrite semantics, like
    /// the implementation summary: a ticket that bounces and comes back gets a fresh brief for the
    /// work that actually landed, never an accreted one.
    /// </summary>
    public async Task<Ticket?> SetLearningBriefAsync(int id, string? brief)
    {
        var t = await _db.Tickets.FindAsync(id);
        if (t is null) return null;
        var text = string.IsNullOrWhiteSpace(brief) ? null : brief.Trim();
        t.LearningBrief = text;
        // Stamped together so the UI never shows a brief with no date, or a date with no brief.
        t.LearningBriefAt = text is null ? null : DateTime.UtcNow;
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return await GetAsync(id);
    }

    /// <summary>Rewrite the ticket's plain-language implementation summary (set at the end of each implement run).</summary>
    public async Task<Ticket?> SetImplementationSummaryAsync(int id, string? summary)
    {
        var t = await _db.Tickets.FindAsync(id);
        if (t is null) return null;
        t.ImplementationSummary = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return await GetAsync(id);
    }

    /// <summary>
    /// Replace a ticket's QA shots with the given set (already copied to storage). Each tuple is the
    /// stored filename + caption; order is the list order. Returns the reloaded ticket, or null if missing.
    /// </summary>
    /// <param name="noShotsReason">
    /// Why this ticket has no screenshots, for work that genuinely has none to take. Recorded only
    /// when <paramref name="shots"/> is empty — real shots are the better answer and always win, so
    /// attaching any clears a previously recorded reason rather than sitting alongside it.
    /// </param>
    public Task<Ticket?> SetQaShotsAsync(int ticketId, IReadOnlyList<(string ImageFile, string Caption)> shots,
        string? noShotsReason = null) =>
        SetQaShotsAsync(ticketId, shots.Select(s => new QaShotSave(s.ImageFile, s.Caption)).ToList(), noShotsReason);

    /// <summary>One stored shot to record: filename, caption, and the optional focus rectangle.</summary>
    public record QaShotSave(string ImageFile, string Caption, ImageRect? Focus = null);

    public async Task<Ticket?> SetQaShotsAsync(int ticketId, IReadOnlyList<QaShotSave> shots,
        string? noShotsReason = null)
    {
        var t = await _db.Tickets.Include(x => x.QaShots).FirstOrDefaultAsync(x => x.Id == ticketId);
        if (t is null) return null;

        _db.QaShots.RemoveRange(t.QaShots);
        for (int i = 0; i < shots.Count; i++)
        {
            var shot = new QaShot { TicketId = ticketId, Order = i, ImageFile = shots[i].ImageFile, Caption = shots[i].Caption.Trim() };
            shot.SetFocus(shots[i].Focus);
            t.QaShots.Add(shot);
        }

        var reason = string.IsNullOrWhiteSpace(noShotsReason) ? null : noShotsReason.Trim();
        if (shots.Count > 0)
        {
            t.QaShotsWaiver = null;
            t.QaShotsWaiverAt = null;
        }
        else if (reason is not null)
        {
            t.QaShotsWaiver = reason;
            t.QaShotsWaiverAt = DateTime.UtcNow;
        }

        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return await GetAsync(ticketId);
    }

    public async Task<bool> DeleteAsync(int id)
    {
        var t = await _db.Tickets.FindAsync(id);
        if (t is null) return false;
        var discoveryId = t.DiscoveryId;
        _db.Tickets.Remove(t);
        await _db.SaveChangesAsync();
        // A filed ticket the owner deleted is dropped, and dropped counts as settled.
        if (discoveryId is { } d) await SettleDiscoveryAsync(d);
        return true;
    }

    public async Task<bool> SetOrderAsync(int id, double boardOrder)
    {
        var t = await _db.Tickets.FindAsync(id);
        if (t is null) return false;
        t.BoardOrder = boardOrder;
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return true;
    }

    /// <summary>Filler a worker reaches for when it is not really saying anything.</summary>
    private static readonly HashSet<string> BlockFiller = new(StringComparer.OrdinalIgnoreCase)
    {
        "blocked", "stuck", "error", "failed", "failure", "broken", "n/a", "na", "none", "unknown",
        "see comment", "see comments", "see above", "see the comment", "as discussed", "cannot continue",
        "needs help", "need help", "needs input", "blocked by human", "unclear", "ambiguous",
    };

    /// <summary>
    /// A crude floor on the block reason: enough words to have said something, and not one of the
    /// stock non-answers. Deliberately mechanical - the point is not to grade the prose but to make
    /// the empty case impossible, because the reason is the whole interface between a stopped ticket
    /// and the person who can restart it. The refusal states this bar so a retry can clear it.
    /// </summary>
    private static bool IsUsableBlockReason(string? reason)
    {
        var r = reason?.Trim();
        if (string.IsNullOrEmpty(r)) return false;
        if (BlockFiller.Contains(r.TrimEnd('.', '!', '…'))) return false;
        return r.Length >= 20 && r.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 4;
    }

    /// <summary>
    /// Validated phase transition. Returns null if the ticket is missing; throws on an illegal move.
    /// <para>
    /// <paramref name="actor"/> defaults to <see cref="TransitionActor.System"/> because the
    /// dashboard's own moves — the claim lock, a skipped gate, the wedged-ticket breaker — are the
    /// ones that call this without saying who they are. The two doors a real actor comes through
    /// (the REST API and the MCP server) both name themselves.
    /// </para>
    /// <para>
    /// <paramref name="questions"/> is the structured form of a block (see <see cref="BlockPayload"/>)
    /// and is ignored for every other move. When it is given it REPLACES <paramref name="reason"/> as
    /// the account of the block: the reason becomes its preamble, and everything downstream keeps
    /// reading the one rendered string.
    /// </para>
    /// </summary>
    public Task<Ticket?> TransitionAsync(int id, TicketPhase to, string? reason,
        TransitionActor actor = TransitionActor.System, BlockPayload? questions = null, string? build = null) =>
        TransitionCoreAsync(id, to, reason, actor, questions, build, closing: null);

    /// <summary>
    /// Close a ticket that needs no delivery - not a bug, already fixed, a duplicate, no longer
    /// wanted - with its <see cref="Ticket.Resolution"/>, instead of deleting it. The move to Done
    /// is recorded like any other (comment, <see cref="PhaseTransition"/>), so the ticket stays in
    /// every count of what was filed and what was thrown away.
    /// <para>
    /// The one way to Done that is not the review gate's, so it bypasses the phase table, and only
    /// from a ticket nothing is working on: a queue, Backlog, Blocked or a review gate. A worker
    /// never reaches this - the callers are the owner's REST route and the steward's tool, which
    /// adds its own limits first (<c>StewardService.CloseNotNeededAsync</c>).
    /// </para>
    /// </summary>
    public async Task<Ticket?> CloseUnneededAsync(int id, TicketResolution resolution, string reason,
        TransitionActor actor, int? duplicateOf = null)
    {
        if (actor == TransitionActor.Worker)
            throw new InvalidOperationException("A worker does not close tickets.");
        var t = await GetAsync(id);
        if (t is null) return null;
        if (CloseUnneededProblem(t) is { } problem)
            throw new InvalidTransitionException(problem, t.Phase, PhaseMachine.NextPhasesFor(t));
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Say why it needs no work: that is the record of the close.");
        if (resolution == TicketResolution.Duplicate)
        {
            if (duplicateOf is not { } dup || dup == id)
                throw new ArgumentException("A duplicate names the other ticket it repeats.");
            var other = await _db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == dup);
            if (other is null || other.ProjectKey != t.ProjectKey)
                throw new ArgumentException($"No ticket {dup} in {t.ProjectKey} for this one to duplicate.");
        }
        else duplicateOf = null;

        var label = ResolutionLabel(resolution) + (duplicateOf is { } d ? $" of #{d}" : "");
        return await TransitionCoreAsync(id, TicketPhase.Done, $"Closed as {label}: {reason.Trim()}", actor, null, null,
            closing: (resolution, duplicateOf));
    }

    /// <summary>Why <paramref name="t"/> cannot be closed as not needed right now, or null when it can.</summary>
    public static string? CloseUnneededProblem(Ticket t) =>
        t.Phase == TicketPhase.Done ? $"Ticket {t.Id} is already Done."
        : PhaseMachine.IsInProgress(t.Phase) ? $"Ticket {t.Id} is {t.Phase}: a run is working on it. Close it once the run has handed off."
        : null;

    /// <summary>How a resolution reads in a sentence: "not a bug", "already fixed".</summary>
    public static string ResolutionLabel(TicketResolution r) => r switch
    {
        TicketResolution.NotABug => "not a bug",
        TicketResolution.AlreadyFixed => "already fixed",
        TicketResolution.Duplicate => "a duplicate",
        _ => "not needed",
    };

    private async Task<Ticket?> TransitionCoreAsync(int id, TicketPhase to, string? reason, TransitionActor actor,
        BlockPayload? questions, string? build, (TicketResolution Resolution, int? DuplicateOf)? closing)
    {
        var t = await GetAsync(id);
        if (t is null) return null;

        if (closing is null && !PhaseMachine.CanTransitionFor(t, to))
            throw new InvalidTransitionException($"Illegal transition {t.Phase} → {to}", t.Phase, PhaseMachine.NextPhasesFor(t));
        // Parking queued work is the owner's call about what the fleet does next. A worker's tool can
        // name any ticket, and a steward stands in for the owner only on the moves it was given.
        if (t.Phase == TicketPhase.NeedsSpeculation && to == TicketPhase.Backlog && actor != TransitionActor.Human)
            throw new InvalidTransitionException($"Only a person moves a ticket from {t.Phase} back to {to}", t.Phase,
                PhaseMachine.NextPhasesFor(t).Where(p => p != TicketPhase.Backlog).ToList());

        // What the ticket has to be CARRYING for this hand-off, checked only for the workers the
        // requirement is aimed at. A person moving a ticket by hand is making a deliberate choice
        // about their own ticket and is not the failure this guards against; the pipeline moving one
        // unattended, with nobody to notice the omission, is.
        if (actor == TransitionActor.Worker)
        {
            var unmet = HandoffRequirements.Unmet(t, t.Phase, to, await LastBackwardAtAsync(id));
            if (unmet is not null)
                throw new HandoffRequirementException(unmet, t.Phase, to, PhaseMachine.NextPhasesFor(t),
                    // An item refinement expired is not something more work here can clear: only QA can.
                    unmet == HandoffRequirements.ExpiredQaRequirement(t, t.Phase, to)?.HowToSatisfy ? TicketPhase.NeedsQa : null);

            // The Discovery track's artefacts live in tables of their own, so they are counted here.
            if (t.Track == TicketTrack.Discovery && await DiscoveryUnmetAsync(t, to) is { } discoveryUnmet)
                throw new HandoffRequirementException(discoveryUnmet, t.Phase, to, PhaseMachine.NextPhasesFor(t),
                    await RecheckRouteInsteadAsync(t, to));

            // Work the owner sent back from review is the pipeline's own miss, and the run that fixes
            // it is the one that knows what it was. Its forward hand-off waits until it has said so.
            if (await UnclassifiedCycleEscapeAsync(t, to) is { } escape)
                throw new HandoffRequirementException(EscapeGateMessage(escape), t.Phase, to, PhaseMachine.NextPhasesFor(t));

            // Work that left review only to be rebased waits, the same way, for the run that rebased it
            // to say whether the rebase reaches what QA and refinement proved: that is what routes it.
            if (await UnjudgedCycleRebaseReturnAsync(t, to) is { } rebaseReturn)
                throw new HandoffRequirementException(RebaseReturnGateMessage(rebaseReturn), t.Phase, to, PhaseMachine.NextPhasesFor(t));

            // A block that says nothing stops the work and withholds the one thing needed to restart
            // it: nobody can answer a question that was never asked, and the board shows the bare
            // word "Blocked". Refused rather than defaulted, and refused the same way a missing
            // learning brief is - "do this, then call again with the same phase" - because the move
            // itself is right. Only workers are held to it: a person blocking their own ticket by
            // hand is already the person who would have read the reason.
            //
            // Questions and prose are alternatives, and the bar is the same either way - a question
            // list is held to it per question, so it cannot pass by being a well-shaped list of
            // nothing.
            if (to == TicketPhase.Blocked)
            {
                var problem = questions is not null
                    ? BlockQuestions.Validate(questions)
                    : string.IsNullOrWhiteSpace(reason)
                        ? "This block carries no reason, so nothing can be done about it. "
                        : IsUsableBlockReason(reason)
                            ? null
                            : $"\"{reason.Trim()}\" does not say what a person has to do about this ticket. ";

                if (problem is not null)
                    throw new HandoffRequirementException(
                        problem + HandoffRequirements.For(t.Phase, to, t)!.HowToSatisfy,
                        t.Phase, to, PhaseMachine.NextPhases(t.Phase, t.Track));
            }
        }

        var from = t.Phase;

        // A discovery whose owner asked to see its route first is held at the route gate. Chart's
        // hand-off is NeedsScouting either way, so its skill never needs to know the switch; a
        // person moving the ticket by hand goes where they said.
        if (from == TicketPhase.Charting && to == TicketPhase.NeedsScouting && t.RequiresRouteReview && actor != TransitionActor.Human)
        {
            to = TicketPhase.NeedsRouteApproval;
            reason = "the route waits for the owner's approval (route review is on for this discovery)"
                + (string.IsNullOrWhiteSpace(reason) ? "" : $" - {reason.Trim()}");
        }

        if (to == TicketPhase.Blocked)
        {
            t.PhaseBeforeBlock = from;
            // The rendered questions ARE the reason. Keeping one string as the account of the block
            // is what lets the board, the comment trail and the next run's prompt stay ignorant of
            // whether this block was asked in prose or in choices.
            t.BlockedQuestionsJson = questions is null ? null : BlockQuestions.Serialize(questions);
            t.BlockedReason = questions is not null
                ? BlockQuestions.Render(questions)
                : string.IsNullOrWhiteSpace(reason) ? "Blocked" : reason.Trim();
        }
        else if (from == TicketPhase.Blocked)
        {
            t.BlockedReason = null;
            t.BlockedQuestionsJson = null;
            t.PhaseBeforeBlock = null;

            // "Blocked for review; unblock to retry" is a promise the counter used to break. A ticket
            // blocked by the attempt cap comes back with its attempts still at the cap, so unblocking
            // it into the same "-ing" phase re-blocks it on the very next claim unless something else
            // happened to move the progress mark in the meantime. Whatever the block was about, a
            // person has now looked at it, and the run after a human intervention is attempt one.
            t.HeartbeatAttempts = 0;

            // A finding refinement put to the owner is answered by the owner taking the ticket out of
            // the block it raised - or the steward, in their place. A worker cannot answer its own question.
            if (actor is TransitionActor.Human or TransitionActor.Steward)
            {
                var waiting = await _db.GateFindings
                    .Where(f => f.TicketId == id && f.Ruling == GateRuling.OwnerDecides && f.OwnerAnsweredAt == null)
                    .ToListAsync();
                foreach (var f in waiting) f.OwnerAnsweredAt = DateTime.UtcNow;
            }
        }

        // The short loop is one trip, not a setting: it is spent the moment the work is back in front
        // of the person who asked for it. Left standing, the next change request they make would
        // silently skip QA too - having been granted once, for a different change.
        if (to == TicketPhase.NeedsReview) t.ShortLoopReview = false;

        // Done is the end of a review, as a merge is: a ticket reopened after it starts a new one,
        // and its owner says so if it does.
        if (to == TicketPhase.Done)
        {
            t.ReviewedOn = null;
            t.ReviewedOnAt = null;
        }

        // A resolution says why a ticket is Done without its work. Written with the move that closes
        // it, and gone the moment it is reopened: a reopened ticket is being worked, not dismissed.
        if (closing is { } c)
        {
            t.Resolution = c.Resolution;
            t.DuplicateOf = c.DuplicateOf;
        }
        else if (from == TicketPhase.Done)
        {
            t.Resolution = null;
            t.DuplicateOf = null;
        }

        // The owner's full re-run is spent the same way: by the QA pass it asked for, once that pass
        // hands off clean. A QA run that sends the work back keeps it standing for the next one.
        if (from == TicketPhase.QaTesting && to is TicketPhase.NeedsRefinement or TicketPhase.NeedsReview)
            t.FullQaRequired = false;

        // Going round again puts the ball back in our court, so the submitted stamp has to go with
        // it - otherwise the gate would still read "awaiting dev" while a fresh pass was queued, and
        // the owner would be told to wait for a reply to feedback that is about to be superseded.
        // Set here rather than in the endpoint because both doors reach this method, and a stamp
        // that survived one route and not the other would be worse than either.
        if (to == TicketPhase.NeedsPeerReview && t.ReviewTarget is { SubmittedAt: not null })
        {
            t.ReviewTarget.SubmittedAt = null;
            t.ReviewTarget.UpdatedAt = DateTime.UtcNow;
        }

        // What this pass will compare against: the commits the last pass read, kept before the worker
        // records this pass's own over them (ReviewTarget.PreviousReviewedAtSha). Only on the claim,
        // so a run resumed in place keeps the value its first claim took.
        if (to == TicketPhase.PeerReviewing && from != TicketPhase.PeerReviewing && t.ReviewTarget is { } claimed)
            claimed.PreviousReviewedAtSha = claimed.ReviewedAtSha;

        t.Phase = to;
        t.UpdatedAt = DateTime.UtcNow;

        var note = to == TicketPhase.Blocked
            ? $"Blocked: {t.BlockedReason}"
            : $"Phase changed {from} → {to}" + (string.IsNullOrWhiteSpace(reason) ? "" : $" — {reason.Trim()}");
        t.Comments.Add(new Comment { Author = AuthorKind.System, Body = note, Phase = to });

        // The same move, recorded as a countable row (see PhaseTransition). Written in the same
        // SaveChanges as the phase itself so the log can never disagree with the board.
        // One clock reading for the move and any escape it logs: the escape gate finds the escape
        // that started an implementation cycle as the one logged at that cycle's move.
        var movedAt = DateTime.UtcNow;
        _db.PhaseTransitions.Add(new PhaseTransition
        {
            TicketId    = t.Id,
            ProjectKey  = t.ProjectKey,
            Track       = t.Track,
            From        = from,
            To          = to,
            Actor       = actor,
            // A block logs what the ticket is CARRYING, not the raw argument: the ticket's own
            // BlockedReason is cleared the moment it unblocks, so this row is the only surviving copy
            // and LastBlockEpisodeAsync reads it back to the next run. For a structured block the raw
            // reason is just the preamble, and quoting only that would lose the questions.
            Reason      = to == TicketPhase.Blocked
                ? t.BlockedReason
                : string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            Backward    = PhaseMachine.IsBackward(from, to),
            At          = movedAt,
        });

        // A person sending back work the pipeline called done is the one measure of what got past
        // all of it (EscapeEvent). Logged in the same SaveChanges as the move, unclassified.
        if (EscapeEvent.IsEscape(t.Track, from, to, actor))
            _db.EscapeEvents.Add(new EscapeEvent
            {
                TicketId = t.Id, ProjectKey = t.ProjectKey, Track = t.Track, FromPhase = from, ToPhase = to,
                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
                NoteCommentId = await EscapeNoteAsync(t.Id, movedAt),
                Build = string.IsNullOrWhiteSpace(build) ? null : build, At = movedAt,
            });

        // Finished work going back only to be rebased (RebaseReturn): logged with the move, unjudged.
        if (RebaseReturn.IsReturn(t.Track, from, to, actor, reason))
            _db.RebaseReturns.Add(new RebaseReturn
            {
                TicketId = t.Id, ProjectKey = t.ProjectKey, Track = t.Track, Actor = actor,
                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), At = movedAt,
            });

        // The two arrivals a project's steward exists to answer: finished work to sign off, and a
        // question somebody has to settle. Not its own moves - a run does not owe itself another.
        if (actor != TransitionActor.Steward && to is TicketPhase.NeedsReview or TicketPhase.Blocked && StewardCovers(t))
            await StewardDue.MarkAsync(_db, t.ProjectKey,
                to == TicketPhase.NeedsReview ? $"#{t.Id} is ready for review" : $"#{t.Id} is blocked");

        await _db.SaveChangesAsync();
        WakeFor(to);
        // A ticket closed as not needed has no fix to blame back to the tickets that wrote it.
        if (to == TicketPhase.Done && closing is null) _bugTraces?.Enqueue(t.Id);

        // A ticket a discovery filed, settling: the discovery may be waiting on it.
        if (to == TicketPhase.Done && t.DiscoveryId is { } discoveryId) await SettleDiscoveryAsync(discoveryId);

        // Leaving speculation means a plan now exists, built against the linked issue as it stands
        // right now — so this is the moment to record what it was built against. Every later phase
        // diffs against this. Captured here rather than asked of the worker: a baseline the worker
        // could forget to take is a baseline that silently isn't there.
        if (from == TicketPhase.Speculating && _snapshots is not null && !string.IsNullOrWhiteSpace(t.IssueKey))
        {
            var snapshot = await _snapshots.CaptureAsync(t);
            if (snapshot is not null)
            {
                t.IssueSnapshot = snapshot;
                t.IssueSnapshotAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }
        }

        // A ticket reaching Done keeps its worktree. It used to be removed here, but holding it
        // means the finished work stays inspectable in place while anyone is still likely to look.
        // It is not kept forever: WorktreeReaper takes it back once the ticket has been Done for
        // worktreeRetentionDays, because a worktree with its packages installed is a gigabyte.

        // The short loop home. A reviewer asked for a small change and said to bring it straight back
        // to them, so the implementation hand-off routes past QA and refinement to the sign-off gate.
        // Checked before the gate skip below and not folded into it: this is the opposite decision
        // (where to send the work), and it wins - a reviewer who asked for the work back has already
        // answered the question the implementation-review gate would be asking.
        if (from == TicketPhase.Implementing && to == TicketPhase.NeedsImplementationReview && t.ShortLoopReview)
            return await TransitionAsync(id, TicketPhase.NeedsReview,
                "short loop - the reviewer asked for this change back without a full QA and refinement cycle");

        // Back from review only to be rebased: the run that rebased it judged where it goes. Back to
        // review when nothing the base brought in reaches what QA and refinement proved - they passed
        // the build before, and the steward reviews the rebase itself before it merges; otherwise on
        // to QA, which measures from the rebase rather than re-driving everything. Recorded on the
        // return either way, so whether a verdict held can be read from what happens next.
        if (from == TicketPhase.Implementing && to == TicketPhase.NeedsImplementationReview
            && await CycleRebaseReturnAsync(id) is { Verdict: not null, HandedOffTo: null } back)
        {
            var home = back.Verdict == RebaseVerdict.BackToReview;
            back.HandedOffTo = home ? TicketPhase.NeedsReview : to;
            back.HandedOffAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            if (home)
                return await TransitionAsync(id, TicketPhase.NeedsReview, RebaseOnlyReason);
        }

        // A human review gate this ticket doesn't want is passed straight through, so the pipeline
        // never stalls waiting on a review nobody asked for. Only the automated hand-off skips —
        // a human moving a ticket onto a gate by hand keeps it there.
        if (PhaseMachine.TryGetGateSkip(from, to, out var skipTo))
        {
            if (!GateRequired(t, to))
                return await TransitionAsync(id, skipTo, $"{GateName(to)} review not required for this ticket");

            // Stopped at a gate by a hand-off: the project's steward, if it has one, can pass it in
            // the owner's place. Marked only once the skip has been ruled out, so a ticket that
            // went straight through never owes a run.
            if (StewardCovers(t))
            {
                await StewardDue.MarkAsync(_db, t.ProjectKey, $"#{t.Id} waits at its {GateName(to)} gate");
                await _db.SaveChangesAsync();
            }

            // Held by the plan rather than by the ticket's setting. Said in the trail as well as on
            // the drawer, because a ticket with speculation review switched off sitting at the gate
            // otherwise reads as the skip having broken.
            if (WorkItemScopes.HeldForExpansion(t))
            {
                var n = WorkItemScopes.OpenExpansionCount(t);
                t.Comments.Add(new Comment
                {
                    Author = AuthorKind.System,
                    Body = $"Held for approval: the plan includes {n} expansion item{(n == 1 ? "" : "s")} - work beyond what the ticket asked for. "
                         + "Speculation review is off for this ticket; it stopped here only because of those items. "
                         + "Approve to build them, or delete them first to keep the ticket to its ask.",
                    Phase = to,
                });
                await _db.SaveChangesAsync();
            }
        }

        return t;
    }

    /// <summary>
    /// When this ticket last moved backwards along the pipeline (QA failing, refinement finding a
    /// gap, a reviewer asking for changes), or null if it never has.
    /// <para>
    /// Read off the transition log rather than tracked on the ticket, because the log already
    /// records exactly this and a second copy could disagree with it. Used to age out the hand-off
    /// artefacts: anything written before the last bounce describes work that has since changed.
    /// </para>
    /// </summary>
    /// <summary>
    /// A ticket's most recent trip through Blocked, once it has come back out: what stopped it, and
    /// what the person who unblocked it said. Both sides come off the transition log, so nothing new
    /// is stored - the ticket's own BlockedReason is cleared when it unblocks, by design (it describes
    /// the present, and the present is no longer blocked).
    /// </summary>
    public record BlockEpisode(TicketPhase BlockedIn, string Reason, string? Answer, DateTime UnblockedAt, TicketPhase ResumedInto);

    /// <summary>
    /// The block this ticket has just come back from, or null - including when it has since been
    /// worked past that point.
    /// <para>
    /// "Since" is the whole subtlety. A worker asked a question, a human answered it by unblocking,
    /// and the very next run is the one that needs the answer - so the episode is reported only while
    /// no phase has been completed since. Claims are ignored (they move a queue phase to its "-ing"
    /// phase and nothing else), which is what lets the answer survive a resume of the same run
    /// without following the ticket around for the rest of its life.
    /// </para>
    /// </summary>
    public async Task<BlockEpisode?> LastBlockEpisodeAsync(int ticketId)
    {
        var log = await _db.PhaseTransitions
            .Where(p => p.TicketId == ticketId)
            .OrderBy(p => p.At).ThenBy(p => p.Id)
            .Select(p => new { p.From, p.To, p.Reason, p.At })
            .ToListAsync();

        var blockAt = log.FindLastIndex(p => p.To == TicketPhase.Blocked);
        if (blockAt < 0) return null;

        var unblockAt = log.FindIndex(blockAt + 1, p => p.From == TicketPhase.Blocked);
        if (unblockAt < 0) return null;   // still blocked - nobody is working it, so nobody needs this

        // Anything other than a claim means a phase actually finished after the unblock: the answer
        // has been acted on, and repeating it to later phases would be noise they cannot use.
        for (var i = unblockAt + 1; i < log.Count; i++)
            if (!PhaseMachine.IsInProgress(log[i].To)) return null;

        var block = log[blockAt];
        var unblock = log[unblockAt];
        return new BlockEpisode(block.From, block.Reason ?? "(no reason recorded)",
            string.IsNullOrWhiteSpace(unblock.Reason) ? null : unblock.Reason.Trim(),
            unblock.At, unblock.To);
    }

    /// <summary>
    /// The episode as a block of prose for a worker's prompt, or null when there is nothing to say.
    /// Rendered here beside the query rather than in the orchestrator, for the same reason the issue
    /// diff is: the wording is part of how the pipeline behaves, and PowerShell is a poor place to
    /// keep it.
    /// </summary>
    public static string? RenderBlockEpisode(BlockEpisode? e)
    {
        if (e is null) return null;

        var answer = e.Answer is null
            ? "**They did not leave a note.** The block reason above is all you have. Do not simply "
            + "block it again with the same reason - either the question has been settled somewhere "
            + "you can now read (the ticket description, the master notes, the comments, the linked "
            + "issue), or the answer is that you should proceed on the most reasonable reading and say "
            + "in a comment which one you took. Block again only if you find the same wall, and say in "
            + "the reason that it is the second time and what you already tried."
            : $"**What they said:**\n\n> {e.Answer.Replace("\n", "\n> ")}\n\nThis is a direct answer to "
            + "the question that stopped the last run, from the ticket's owner. Treat it with the "
            + "authority of the master notes for the decision it settles, and re-read it at the point "
            + "in your phase where it applies. If it does not actually settle the question, say so in "
            + "a comment and block again with what is still missing - narrower than last time.";

        return $"This ticket was **blocked during {e.BlockedIn}** and a person has since unblocked it "
             + $"into {e.ResumedInto} ({e.UnblockedAt:yyyy-MM-dd HH:mm} UTC). You are the run that "
             + "picks it up afterwards.\n\n"
             + $"**Why it was blocked:**\n\n> {e.Reason.Replace("\n", "\n> ")}\n\n{answer}";
    }

    /// <summary>
    /// When this ticket last went backwards in a way that undoes what QA and refinement proved - the
    /// line every pass, brief and waiver is measured against.
    /// <para>
    /// A rebase return that went home (<see cref="RebaseReturn.HandedOffTo"/> NeedsReview, the run
    /// that rebased it judged BackToReview) is not one: the ticket came back to review on the
    /// strength of the passes it already had, so counting the send-back would call every one of
    /// them stale on the build it just vouched for, and the steward's merge would flag them all as
    /// not passed. One judged Retest, or not yet handed off, still counts. The two share the move's
    /// timestamp (<c>movedAt</c> in <see cref="TransitionAsync"/>), which is how they are paired.
    /// </para>
    /// </summary>
    public async Task<DateTime?> LastBackwardAtAsync(int ticketId) =>
        await _db.PhaseTransitions
            .Where(p => p.TicketId == ticketId && p.Backward)
            .Where(p => !_db.RebaseReturns.Any(r => r.TicketId == p.TicketId && r.At == p.At
                                                     && r.HandedOffTo == TicketPhase.NeedsReview))
            .OrderByDescending(p => p.At)
            .Select(p => (DateTime?)p.At)
            .FirstOrDefaultAsync();

    /// <summary>
    /// The same answer for a whole board in one query — the cards need it to say how much of each
    /// ticket's QA evidence is current, and asking per card would be a round trip per row. Tickets
    /// that have never gone backwards are simply absent from the result.
    /// </summary>
    public async Task<Dictionary<int, DateTime>> LastBackwardAtAsync(IReadOnlyCollection<int> ticketIds) =>
        ticketIds.Count == 0
            ? new Dictionary<int, DateTime>()
            : await _db.PhaseTransitions
                .Where(p => p.Backward && ticketIds.Contains(p.TicketId))
                .Where(p => !_db.RebaseReturns.Any(r => r.TicketId == p.TicketId && r.At == p.At
                                                         && r.HandedOffTo == TicketPhase.NeedsReview))
                .GroupBy(p => p.TicketId)
                .Select(g => new { TicketId = g.Key, At = g.Max(p => p.At) })
                .ToDictionaryAsync(x => x.TicketId, x => x.At);


    /// <summary>
    /// Send a ticket back to speculation because the linked issue changed materially under it, and
    /// force the human speculation-review gate on for the replan regardless of the ticket's setting.
    /// <para>
    /// One call, because the alternative is a worker doing three things correctly in a row — set the
    /// flag, move the phase, explain why — and leaving it half-done when it doesn't.
    /// </para>
    /// </summary>
    public async Task<Ticket?> RequestRespeculationAsync(int id, string reason)
    {
        var t = await GetAsync(id);
        if (t is null) return null;

        // The worker's door only, and only from a phase a worker is standing in. NeedsReview can
        // reach speculation too, but that edge is the reviewer's replan (RequestChangesAsync), and a
        // stray call must not be able to pull a ticket back from under the owner's sign-off.
        if (!PhaseMachine.IsInProgress(t.Phase))
            throw new InvalidTransitionException(
                $"Respeculation is requested by the run working a ticket; a ticket in {t.Phase} is not being worked",
                t.Phase, PhaseMachine.NextPhases(t.Phase, t.Track));

        t.RequiresSpeculationReview = true;
        t.Comments.Add(new Comment
        {
            Author = AuthorKind.Claude,
            Body = $"Re-speculation requested — the linked issue changed materially since the plan was made: {reason.Trim()}\n\n"
                 + "Speculation review has been switched on for this ticket so the new plan gets a human look.",
            Phase = t.Phase,
        });
        await _db.SaveChangesAsync();

        // The stale baseline goes with the stale plan; a fresh one is taken on the way back out.
        t.IssueSnapshot = null;
        t.IssueSnapshotAt = null;

        return await TransitionAsync(id, TicketPhase.NeedsSpeculation, $"The linked issue changed materially: {reason.Trim()}",
            TransitionActor.Worker);
    }

    /// <summary>
    /// A reviewer asking for changes: the note, the files, the list of what to change and the route
    /// home, applied as one operation and one trip back to implementation.
    /// <para>
    /// One call rather than four, for the reason <see cref="RequestRespeculationAsync"/> is one call:
    /// the alternative is a person doing four things correctly in a row from a drawer - write the
    /// note, upload the screenshot, add the work items, move the phase - and the pipeline behaving
    /// wrongly, silently, when they stop after the third. The move is what the worker reacts to, so a
    /// move that lands without the note attached is the one ordering that must be impossible.
    /// </para>
    /// <para>
    /// The change list becomes WORK ITEMS, not just prose in the note. The implement phase is built
    /// entirely around that checklist - it starts items, ticks them, resumes from them, and the
    /// wedged-ticket breaker measures progress by them - so a change request that arrives as prose is
    /// a change request none of that machinery can see. The note carries the why; the items carry
    /// the what.
    /// </para>
    /// <para>
    /// <paramref name="priority"/> rides along for the same reason the rest of it does. "Fix this and
    /// bring it back quickly" is one thought, and a reviewer who has to close the drawer and go and
    /// find the priority control to finish saying it is a reviewer who will often not bother — which
    /// leaves the urgent change sitting in the same band as everything else. Null leaves the band
    /// alone, so a change request that is not urgent says nothing about priority at all.
    /// </para>
    /// <para>
    /// <paramref name="replan"/> sends it to speculation instead, with the speculation review gate
    /// switched on. Implementation works from a checklist and has no scope gate, so when the request
    /// is new scope rather than a correction — or leaves a product decision open — it gets built as
    /// the worker reads it, and the open question comes back as a note for the reviewer after the
    /// work is done. Speculation is the phase that labels scope, blocks on an open decision, and
    /// stops for the owner's yes before anything is built. The note still arrives as an owner note,
    /// and the speculate skill's replan section tells that run to plan the note, not the whole
    /// story again.
    /// </para>
    /// </summary>
    public async Task<Ticket?> RequestChangesAsync(int id, string body, IReadOnlyList<string>? changeItems,
        bool shortLoop, IReadOnlyList<NoteAttachment>? attachments = null, TicketPriority? priority = null,
        bool replan = false, TransitionActor actor = TransitionActor.Human, bool fullQa = false, string? build = null)
    {
        // A steward sends work back in the owner's place: the same note, the same move, under its
        // own name. Anything else through this door is a person.
        var author = actor == TransitionActor.Steward ? AuthorKind.Steward : AuthorKind.Human;

        var t = await GetAsync(id);
        if (t is null) return null;

        if (string.IsNullOrWhiteSpace(body))
            throw new InvalidOperationException("Say what you want changed — the note is what the next run works from.");

        // The two answer opposite questions: the short loop says the change is small enough to skip
        // the checks, a replan says it is big enough to need planning first.
        if (replan && shortLoop)
            throw new InvalidOperationException("A replan goes the full way round - it cannot also skip QA and refinement.");
        // A full re-run is a demand on the QA pass the short loop skips.
        if (fullQa && shortLoop)
            throw new InvalidOperationException("A full QA re-run cannot also skip QA - pick one.");

        var target = replan ? TicketPhase.NeedsSpeculation : TicketPhase.NeedsImplementation;
        if (!PhaseMachine.CanTransition(t.Phase, target, t.Track))
            throw new InvalidTransitionException(
                $"A ticket in {t.Phase} cannot be sent back {(replan ? "for a replan" : "for changes")}", t.Phase, PhaseMachine.NextPhases(t.Phase, t.Track));

        await AddCommentAsync(id, body, author, attachments);

        foreach (var item in (changeItems ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)))
            await AddWorkItemAsync(id, item);

        // Reloaded because the writes above went through their own contexts of this same ticket, and
        // the flag has to be set on the instance the transition below is about to save.
        t = await GetAsync(id);
        if (t is null) return null;
        t.ShortLoopReview = shortLoop;
        // Set before the move, not after: the transition is what puts this ticket back in front of
        // the heartbeat, and a band applied a moment later is a band applied to a ticket that may
        // already have been claimed out of the old one.
        if (priority is not null) t.Priority = priority.Value;
        // A replan exists so the owner sees the plan before it is built, so the gate goes on whatever
        // the ticket was set to — the same reason RequestRespeculationAsync forces it.
        if (replan) t.RequiresSpeculationReview = true;
        // Only ever switched on here: a request that says nothing about it leaves a full re-run the
        // owner already asked for standing, rather than quietly allowing carry-overs again.
        if (fullQa) t.FullQaRequired = true;
        await _db.SaveChangesAsync();

        // The move's own reason is the note's first line, so the transition log and the board read
        // usefully without the whole note being duplicated into them.
        var firstLine = body.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        if (firstLine.Length > 200) firstLine = firstLine[..197] + "...";
        return await TransitionAsync(id, target,
            $"{(replan ? "Replan requested" : "Changes requested")}: {firstLine}", actor, build: build);
    }

    /// <summary>Whether this ticket wants the human review gate it just landed on.</summary>
    private static bool GateRequired(Ticket t, TicketPhase gate) => gate switch
    {
        // A plan that goes beyond the ask gets a human look however the ticket is set: that yes is
        // the one decision no phase downstream is allowed to make on the owner's behalf.
        TicketPhase.NeedsApproval => t.RequiresSpeculationReview || WorkItemScopes.OpenExpansionCount(t) > 0,
        TicketPhase.NeedsImplementationReview => t.RequiresImplementationReview,
        _ => true,  // notably NeedsReview: the final sign-off is the owner's - a person's, or their steward's - and never skipped.
    };

    /// <summary>
    /// Whether this ticket's arrival is news to its project's steward: every ticket of a slice
    /// project, and on a feature-branch project only one on a feature (<see cref="ProjectConfig.StewardCovers"/>) -
    /// a run started for a ticket on the base would find nothing it may touch. Yes when the project
    /// cannot be read, as before there was a difference.
    /// </summary>
    private bool StewardCovers(Ticket t)
    {
        try { return _registry?.GetProjectConfig(t.ProjectKey).StewardCovers(t) ?? true; }
        catch { return true; }
    }

    private static string GateName(TicketPhase gate) => gate switch
    {
        TicketPhase.NeedsApproval => "speculation",
        TicketPhase.NeedsImplementationReview => "implementation",
        _ => gate.ToString(),
    };

    // ---- Independent analysis findings ----

    /// <summary>
    /// Record refinement's ruling on one finding of the analysis its current pass was handed.
    /// Returns the finding, or an error in words the caller can act on. Only the current pass's
    /// findings are open to ruling: an older analysis's findings describe a commit that has moved.
    /// </summary>
    public async Task<(GateFinding? finding, string? error)> RuleOnFindingAsync(
        int ticketId, int findingId, GateRuling ruling, string? note)
    {
        var t = await _db.Tickets.FindAsync(ticketId);
        if (t is null) return (null, $"Ticket {ticketId} not found");
        if (t.GateAnalysisId is null)
            return (null, "This refinement pass was not handed an independent analysis, so there is nothing to rule on.");

        var f = await _db.GateFindings.FirstOrDefaultAsync(x => x.Id == findingId && x.TicketId == ticketId);
        if (f is null)
            return (null, $"Ticket {ticketId} has no finding {findingId}. Use an id from get_ticket's independentReview.");
        if (f.AnalysisId != t.GateAnalysisId)
            return (null, $"Finding {findingId} belongs to an earlier analysis, not the one this pass was handed. "
                        + "It does not hold this hand-off, so leave it; if what it says still holds on this build, route it as a finding of your own. "
                        + "Rule on the findings listed in get_ticket's independentReview.");
        if (string.IsNullOrWhiteSpace(note))
            return (null, "Say why. A ruling with no reason is a vote, and the reviewer cannot weigh a vote.");

        // An OwnerDecides ruling is a question put to the owner, and the run that asked it is not the
        // one that gets to answer it. Withdrawing it as NotADefect stays open - the claim turning out
        // false is a finding about the code, not a decision about scope - but ruling it a Defect would
        // be the run deciding the question by doing the work, so that waits for the answer.
        if (f.Ruling == GateRuling.OwnerDecides && f.OwnerAnsweredAt is null && ruling == GateRuling.Defect)
            return (null, $"Finding {findingId} is waiting on the owner's answer (you ruled it OwnerDecides). "
                        + "Block the ticket with the question; it is re-ruled once they have answered. If the "
                        + "claim does not hold after all, NotADefect with the evidence withdraws the question.");

        if (ruling == GateRuling.OwnerDecides && f.Ruling != GateRuling.OwnerDecides)
            f.OwnerAnsweredAt = null;

        f.Ruling = ruling;
        f.RulingNote = note.Trim();
        f.RuledAt = DateTime.UtcNow;
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return (f, null);
    }

    // ---- Work items ----

    public async Task<WorkItem?> AddWorkItemAsync(int ticketId, string text, WorkItemScope scope = WorkItemScope.Required)
    {
        var t = await _db.Tickets.Include(x => x.WorkItems).FirstOrDefaultAsync(x => x.Id == ticketId);
        if (t is null) return null;
        var order = t.WorkItems.Count == 0 ? 0 : t.WorkItems.Max(w => w.Order) + 1;
        var wi = new WorkItem { TicketId = ticketId, Text = text.Trim(), Order = order, Scope = scope };
        _db.WorkItems.Add(wi);
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return wi;
    }

    public async Task<WorkItem?> UpdateWorkItemAsync(int id, string? text, bool? done, int? order)
    {
        var wi = await _db.WorkItems.FindAsync(id);
        if (wi is null) return null;
        if (text is not null) wi.Text = text.Trim();
        if (done is not null)
        {
            wi.Done = done.Value;
            // Finishing an item ends its turn as the in-flight one. Clearing it here rather than
            // only in StartWorkItemAsync is what keeps "started but not done" from ever being true
            // of a finished item — otherwise re-opening one later would resurrect it as the item
            // being worked, with nobody working it.
            if (wi.Done) wi.StartedAt = null;
        }
        if (order is not null) wi.Order = order.Value;
        await _db.SaveChangesAsync();
        return wi;
    }

    /// <summary>
    /// Mark one work item as the one being worked right now, and every sibling as not.
    /// <para>
    /// Single-slot by construction: the implement phase does one item at a time, and letting two be
    /// "in progress" at once would only ever mean an earlier one was never closed out. Moving the
    /// marker is therefore the same operation as clearing the old one, and a run that walks back up
    /// the list to redo an item needs no separate call to release the one it left.
    /// </para>
    /// </summary>
    public async Task<WorkItem?> StartWorkItemAsync(int id)
    {
        var wi = await _db.WorkItems.FindAsync(id);
        if (wi is null) return null;

        var siblings = await _db.WorkItems
            .Where(w => w.TicketId == wi.TicketId && w.StartedAt != null && w.Id != id)
            .ToListAsync();
        foreach (var s in siblings) s.StartedAt = null;

        // Re-opening is implied: the phase says "I am working this now", and an item it is working
        // is by definition not finished. Saves the caller a second call to undo a premature tick.
        wi.Done = false;
        wi.StartedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return wi;
    }

    public async Task<bool> DeleteWorkItemAsync(int id)
    {
        var wi = await _db.WorkItems.FindAsync(id);
        if (wi is null) return false;
        _db.WorkItems.Remove(wi);
        await _db.SaveChangesAsync();
        return true;
    }

    // ---- QA items ----

    public async Task<QaItem?> AddQaItemAsync(int ticketId, string text, string? persona = null)
    {
        var t = await _db.Tickets.Include(x => x.QaItems).FirstOrDefaultAsync(x => x.Id == ticketId);
        if (t is null) return null;
        var order = t.QaItems.Count == 0 ? 0 : t.QaItems.Max(q => q.Order) + 1;
        var qi = new QaItem
        {
            TicketId = ticketId, Text = text.Trim(), Order = order,
            Persona = string.IsNullOrWhiteSpace(persona) ? null : persona.Trim(),
        };
        _db.QaItems.Add(qi);
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return qi;
    }

    /// <param name="passedByInspection">Whether a Passed outcome was argued from the code rather
    /// than driven through the app (see <see cref="QaItem.PassedByInspection"/>). Null leaves the
    /// flag alone, which is what a caller that only means to retitle or reorder an item wants; any
    /// outcome other than Passed clears it regardless, because the distinction only exists between
    /// two kinds of pass.</param>
    /// <param name="verifiedOn">The build a Passed was taken on, as <see cref="QaCommits.Format"/>
    /// writes it - the callers read it from the ticket's branch. Stored only with a Passed; any new
    /// outcome replaces the old one, and a carry-over or an expiry on the item goes with it, because
    /// whatever was ruled about the old verdict is not a ruling about this one. Any outcome other than
    /// Todo is also written to the ruling log (<see cref="QaRulingEvent"/>) with this as its build.</param>
    /// <param name="actor">Who made the ruling, for the log: a worker run (whose live ticket lease
    /// names it) or a person at the drawer.</param>
    public async Task<QaItem?> UpdateQaItemAsync(int id, string? text, QaStatus? status, string? note, int? order,
        bool? passedByInspection = null, string? verifiedOn = null, TransitionActor actor = TransitionActor.Human,
        string? drivenAs = null)
    {
        var qi = await _db.QaItems.FindAsync(id);
        if (qi is null) return null;
        if (text is not null) qi.Text = text.Trim();
        Ticket? ruledOn = null;
        string? prior = null;
        if (status is not null and not QaStatus.Todo && await _db.Tickets.FindAsync(qi.TicketId) is { } owner)
        {
            ruledOn = owner;
            prior = HandoffRequirements.VerdictOf(qi, await LastBackwardAtAsync(owner.Id), !owner.FullQaRequired);
        }
        if (status is not null)
        {
            qi.Status = status.Value;
            // An outcome ends this item's turn as the one being tested. Back to Todo does not: that
            // is the state an item sits in *while* it is under test, so clearing there would drop
            // the marker off the item the phase is standing on.
            if (qi.Status != QaStatus.Todo) qi.StartedAt = null;

            // Stamp the evidence with its own age. A verdict recorded now is a verdict about the
            // code as it stands now, and that is the whole claim this column carries; going back to
            // Todo withdraws the verdict, so it withdraws the timestamp with it rather than leaving
            // a date behind that nothing is true of any more.
            qi.VerifiedAt = qi.Status == QaStatus.Todo ? null : DateTime.UtcNow;
            qi.VerifiedOn = qi.Status == QaStatus.Passed ? verifiedOn : null;
            qi.DrivenAs = qi.Status == QaStatus.Passed && !string.IsNullOrWhiteSpace(drivenAs) ? drivenAs.Trim() : null;
            if (qi.Status != QaStatus.Passed) qi.PassedByInspection = false;
            ClearRulings(qi);
        }
        if (passedByInspection is not null && qi.Status == QaStatus.Passed)
            qi.PassedByInspection = passedByInspection.Value;
        if (note is not null) qi.Note = string.IsNullOrWhiteSpace(note) ? null : note;
        if (order is not null) qi.Order = order.Value;
        if (ruledOn is not null)
        {
            var kind = qi.Status switch
            {
                QaStatus.Failed => QaRulingKind.Failed,
                QaStatus.Blocked => QaRulingKind.Blocked,
                _ => qi.PassedByInspection ? QaRulingKind.ByInspection : QaRulingKind.Driven,
            };
            await RecordRulingAsync(qi, ruledOn, kind, prior, verifiedOn, qi.Note, actor);
        }
        await _db.SaveChangesAsync();
        return qi;
    }

    /// <summary>
    /// Append one ruling to the log (<see cref="QaRulingEvent"/>), to be saved with the change it
    /// records. A worker's ruling is credited to the run holding the ticket's lease; an expiry is
    /// linked to the pass it overturns - the latest pass recorded on the item.
    /// </summary>
    private async Task RecordRulingAsync(QaItem qi, Ticket t, QaRulingKind kind, string? priorVerdict,
        string? verifiedOn, string? note, TransitionActor actor)
    {
        int? runId = null;
        if (actor == TransitionActor.Worker)
        {
            var key = ResourceLeaseService.TicketKey(t.Id);
            var now = DateTime.UtcNow;
            runId = await _db.ResourceLeases
                .Where(l => l.ResourceKey == key && l.ReleasedAt == null && l.ExpiresAt > now)
                .OrderByDescending(l => l.Id).Select(l => (int?)l.Id).FirstOrDefaultAsync();
        }

        int? overturns = null;
        if (kind == QaRulingKind.Expired)
            overturns = await _db.QaRulingEvents
                .Where(e => e.QaItemId == qi.Id && (e.Kind == QaRulingKind.Driven
                    || e.Kind == QaRulingKind.ByInspection || e.Kind == QaRulingKind.CarriedOver))
                .OrderByDescending(e => e.Id).Select(e => (int?)e.Id).FirstOrDefaultAsync();

        _db.QaRulingEvents.Add(new QaRulingEvent
        {
            TicketId = t.Id, QaItemId = qi.Id, ProjectKey = t.ProjectKey, Track = t.Track, Phase = t.Phase,
            Kind = kind, PriorVerdict = priorVerdict, VerifiedOn = verifiedOn,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            Actor = actor, RunId = runId, OverturnsEventId = overturns, At = DateTime.UtcNow,
        });
    }

    /// <summary>The ruling log for one ticket, oldest first.</summary>
    public Task<List<QaRulingEvent>> RulingsAsync(int ticketId) =>
        _db.QaRulingEvents.AsNoTracking().Where(e => e.TicketId == ticketId).OrderBy(e => e.Id).ToListAsync();

    /// <summary>
    /// The person's note that explains a move made at <paramref name="at"/>: their latest comment on
    /// the ticket within <see cref="EscapeEvent.NoteWindow"/> before it, or null.
    /// </summary>
    private Task<int?> EscapeNoteAsync(int ticketId, DateTime at)
    {
        var from = at - EscapeEvent.NoteWindow;
        return _db.Comments.AsNoTracking()
            .Where(c => c.TicketId == ticketId && c.Author == AuthorKind.Human && c.CreatedAt >= from && c.CreatedAt <= at)
            .OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id)
            .Select(c => (int?)c.Id).FirstOrDefaultAsync();
    }

    /// <summary>An escape as the Metrics page lists it: the row, its ticket's title, and the note that explains it.</summary>
    public sealed record EscapeView(EscapeEvent Event, string? TicketTitle, string? Note);

    /// <summary>Escapes newest first, optionally for one project, a date range, or only those nobody has classified.</summary>
    public async Task<List<EscapeView>> EscapesAsync(string? project, DateTime? since, DateTime? until,
        bool unclassifiedOnly, int limit = 200)
    {
        var q = _db.EscapeEvents.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(project)) q = q.Where(e => e.ProjectKey == project);
        if (since is not null) q = q.Where(e => e.At >= since);
        if (until is not null) q = q.Where(e => e.At < until);
        if (unclassifiedOnly) q = q.Where(e => e.Kind == null);
        var rows = await q.OrderByDescending(e => e.At).ThenByDescending(e => e.Id)
            .Take(Math.Clamp(limit, 1, 1000)).ToListAsync();

        var ticketIds = rows.Select(r => r.TicketId).Distinct().ToList();
        var noteIds = rows.Where(r => r.NoteCommentId != null).Select(r => r.NoteCommentId!.Value).Distinct().ToList();
        var titles = await _db.Tickets.AsNoTracking().Where(t => ticketIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Title }).ToDictionaryAsync(t => t.Id, t => t.Title);
        var notes = await _db.Comments.AsNoTracking().Where(c => noteIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Body }).ToDictionaryAsync(c => c.Id, c => c.Body);

        return rows.Select(r => new EscapeView(r, titles.GetValueOrDefault(r.TicketId),
            r.NoteCommentId is int n ? notes.GetValueOrDefault(n) : null)).ToList();
    }

    /// <summary>
    /// A person's correction of one escape, replacing whatever was there. Recorded as a person's: no
    /// run, and marked overridden when it replaces a run's call. Passing no kind clears it back to
    /// unclassified. Null when there is no such escape.
    /// </summary>
    public async Task<EscapeEvent?> ClassifyEscapeAsync(int id, EscapeKind? kind, EscapeSource? source, string? note)
    {
        var e = await _db.EscapeEvents.FirstOrDefaultAsync(x => x.Id == id);
        if (e is null) return null;
        var replacesRun = e.Kind is not null && e.ClassifiedBy == TransitionActor.Worker;
        e.Kind = kind;
        e.Source = kind is null ? null : source;
        e.ClassifierNote = kind is null || string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        e.ClassifiedAt = kind is null ? null : DateTime.UtcNow;
        e.ClassifiedBy = kind is null ? null : TransitionActor.Human;
        e.ClassifiedByRunId = null;
        e.Overridden = kind is not null && (replacesRun || e.Overridden);
        await _db.SaveChangesAsync();
        return e;
    }

    /// <summary>
    /// The escape that started the ticket's current implementation cycle: the one logged by the
    /// ticket's most recent move into NeedsImplementation, when a person's send-back was that move.
    /// A backfilled escape never counts - it was reconstructed after the fact, and nothing running
    /// now was asked to account for it.
    /// </summary>
    public async Task<EscapeEvent?> CycleEscapeAsync(int ticketId)
    {
        var move = await _db.PhaseTransitions.AsNoTracking()
            .Where(p => p.TicketId == ticketId && p.To == TicketPhase.NeedsImplementation)
            .OrderByDescending(p => p.At).ThenByDescending(p => p.Id)
            .Select(p => (DateTime?)p.At).FirstOrDefaultAsync();
        if (move is null) return null;
        return await _db.EscapeEvents
            .Where(e => e.TicketId == ticketId && !e.Backfilled && e.ToPhase == TicketPhase.NeedsImplementation && e.At == move)
            .OrderByDescending(e => e.Id).FirstOrDefaultAsync();
    }

    /// <summary>
    /// The escape a worker's move out of Implementing must classify first, or null when it may go:
    /// only a forward hand-off is held, and only by the escape that started this cycle.
    /// </summary>
    private async Task<EscapeEvent?> UnclassifiedCycleEscapeAsync(Ticket t, TicketPhase to)
    {
        if (t.Phase != TicketPhase.Implementing || to == TicketPhase.Blocked) return null;
        if (PhaseMachine.ProgressRank(to) <= PhaseMachine.ProgressRank(t.Phase)) return null;
        var e = await CycleEscapeAsync(t.Id);
        return e is { Kind: null } ? e : null;
    }

    private static string EscapeGateMessage(EscapeEvent e) =>
        $"This ticket came back from {e.FromPhase} because someone sent finished work back"
        + (string.IsNullOrWhiteSpace(e.Reason) ? "" : $" (\"{e.Reason.Trim()}\")")
        + ", and that escape is not classified yet. Call classify_escape with this ticket's id, the kind of miss "
        + "(OutsideContract, InheritedBehaviour, UiPolish, Logic, RequirementChange or Other), who found it "
        + "(Owner, PrReview or Other), and a why of one or two sentences - for RequirementChange, the why must "
        + "quote what the owner's note asks for that the description and master notes did not. "
        + "Then call set_phase again with the same phase.";

    /// <summary>The reason a rebase return judged back to review goes home with; what the steward's skill looks for.</summary>
    public const string RebaseOnlyReason =
        "rebase only - the run that rebased it judged that nothing the base brought in reaches what QA and refinement passed";

    /// <summary>
    /// The rebase return that started this implementation cycle - logged at the latest move into
    /// NeedsImplementation - or null when that move was anything else.
    /// </summary>
    public async Task<RebaseReturn?> CycleRebaseReturnAsync(int ticketId)
    {
        var move = await _db.PhaseTransitions.AsNoTracking()
            .Where(p => p.TicketId == ticketId && p.To == TicketPhase.NeedsImplementation)
            .OrderByDescending(p => p.At).ThenByDescending(p => p.Id)
            .Select(p => (DateTime?)p.At).FirstOrDefaultAsync();
        if (move is null) return null;
        return await _db.RebaseReturns
            .Where(r => r.TicketId == ticketId && r.At == move)
            .OrderByDescending(r => r.Id).FirstOrDefaultAsync();
    }

    /// <summary>The rebase return a worker's forward move out of Implementing must judge first, or null when it may go.</summary>
    private async Task<RebaseReturn?> UnjudgedCycleRebaseReturnAsync(Ticket t, TicketPhase to)
    {
        if (t.Phase != TicketPhase.Implementing || to == TicketPhase.Blocked) return null;
        if (PhaseMachine.ProgressRank(to) <= PhaseMachine.ProgressRank(t.Phase)) return null;
        var r = await CycleRebaseReturnAsync(t.Id);
        return r is { Verdict: null } ? r : null;
    }

    private static string RebaseReturnGateMessage(RebaseReturn r) =>
        "This ticket came back from review only because its branch no longer merged with the base"
        + (string.IsNullOrWhiteSpace(r.Reason) ? "" : $" (\"{r.Reason.Trim()}\")")
        + ". QA and refinement passed the build before, so say whether what the rebase brought in reaches what they proved: "
        + "call judge_rebase_return with this ticket's id, BackToReview or Retest, and a why that names the base commits "
        + "you read and what each touches. Then call set_phase again with the same phase.";

    /// <summary>
    /// The implementation run's verdict on the rebase return that started this cycle. Returns the
    /// return, or why it was refused.
    /// </summary>
    public async Task<(RebaseReturn? Return, string? Problem)> JudgeRebaseReturnAsync(int ticketId, RebaseVerdict verdict, string? why)
    {
        if (string.IsNullOrWhiteSpace(why) || why.Trim().Length < 40)
            return (null, "A verdict needs a why: the base commits the rebase brought in, what each touches, and why that does "
                + "or does not reach what QA and refinement passed.");
        var t = await _db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == ticketId);
        if (t is null) return (null, $"Ticket {ticketId} not found.");
        if (t.Phase != TicketPhase.Implementing)
            return (null, $"Ticket {ticketId} is in {t.Phase}. A rebase return is judged by the implementation run that rebased it.");
        var r = await CycleRebaseReturnAsync(ticketId);
        if (r is null)
            return (null, $"Ticket {ticketId} did not come back from review for a rebase this cycle, so there is nothing to judge.");
        if (r.HandedOffTo is not null)
            return (null, $"This rebase return was already judged {r.Verdict} and handed off to {r.HandedOffTo}.");
        r.Verdict = verdict;
        r.VerdictWhy = why.Trim();
        r.JudgedAt = DateTime.UtcNow;
        r.JudgedByRunId = await LiveRunIdAsync(ticketId);
        await _db.SaveChangesAsync();
        return (r, null);
    }

    /// <summary>The run holding the ticket's lease now - its id, as QA rulings record it - or null.</summary>
    /// <summary>The live run on a ticket: the id of its unreleased, unexpired ticket lease (<c>ClaimResult.RunId</c>), or null.</summary>
    public Task<int?> LiveRunIdAsync(int ticketId)
    {
        var key = ResourceLeaseService.TicketKey(ticketId);
        var now = DateTime.UtcNow;
        return _db.ResourceLeases
            .Where(l => l.ResourceKey == key && l.ReleasedAt == null && l.ExpiresAt > now)
            .OrderByDescending(l => l.Id).Select(l => (int?)l.Id).FirstOrDefaultAsync();
    }

    /// <summary>
    /// A run's classification of the escape that sent its ticket back: the one that started this
    /// cycle, or, failing that, the ticket's latest unclassified one written as it happened.
    /// Returns the escape, or a reason it was refused.
    /// </summary>
    public async Task<(EscapeEvent? Escape, string? Problem)> ClassifyEscapeByRunAsync(
        int ticketId, EscapeKind kind, EscapeSource source, string? why)
    {
        if (string.IsNullOrWhiteSpace(why))
            return (null, "A classification needs a why: one or two sentences saying what was missed and why it is this kind.");
        if (kind == EscapeKind.RequirementChange && !EscapeEvent.QuotesSomething(why))
            return (null, "A RequirementChange must quote, in double quotes, what the owner's note asks for that the "
                + "description and master notes did not. This why quotes nothing. If you cannot find such words, "
                + "it was not a change of mind - it was a miss, and one of the other kinds.");

        var e = await CycleEscapeAsync(ticketId)
            ?? await _db.EscapeEvents
                .Where(x => x.TicketId == ticketId && !x.Backfilled && x.Kind == null)
                .OrderByDescending(x => x.At).ThenByDescending(x => x.Id).FirstOrDefaultAsync();
        if (e is null)
            return (null, $"Ticket {ticketId} has no escape to classify: nobody has sent it back from review.");

        e.Kind = kind;
        e.Source = source;
        e.ClassifierNote = why.Trim();
        e.ClassifiedAt = DateTime.UtcNow;
        e.ClassifiedBy = TransitionActor.Worker;
        e.ClassifiedByRunId = await LiveRunIdAsync(ticketId);
        e.Overridden = false;

        // Found in PR review means the branch is in a pull request someone has read, so from here
        // the ticket works in rounds rather than one rewritten commit (Ticket.ReviewedOn). What the
        // reviewer saw is the build that was sent back - recorded with the move, before this run
        // touched anything - and a later round's send-back moves the point up to what they saw then.
        if (source == EscapeSource.PrReview && !string.IsNullOrWhiteSpace(e.Build)
            && await _db.Tickets.FindAsync(ticketId) is { Track: TicketTrack.Delivery } t)
        {
            t.ReviewedOn = e.Build.Trim();
            t.ReviewedOnAt = DateTime.UtcNow;
            t.UpdatedAt = DateTime.UtcNow;
        }

        await _db.SaveChangesAsync();
        return (e, null);
    }

    /// <summary>
    /// Put a ticket under review at <paramref name="reviewedOn"/> - the commits its PR's reviewer
    /// last saw, already checked against the branch by the caller - or take it out with null. The
    /// owner's switch on the drawer: a REST route with no tool behind it. Returns the ticket, or why
    /// it was refused; null and null when there is no such ticket.
    /// </summary>
    public async Task<(Ticket? Ticket, string? Problem)> SetReviewedOnAsync(int id, string? reviewedOn)
    {
        var t = await WithChildren().FirstOrDefaultAsync(x => x.Id == id);
        if (t is null) return (null, null);
        if (reviewedOn is not null)
        {
            if (t.Track != TicketTrack.Delivery)
                return (null, "Only a delivery ticket's own branch can be under review. A review-track ticket reads someone else's branch.");
            if (t.Phase == TicketPhase.Done)
                return (null, "This ticket is Done, and a review ends there. Reopen it first.");
            if (string.IsNullOrWhiteSpace(reviewedOn))
                return (null, "Name the commit the reviewer saw, or leave it out to take the branch as it is now.");
        }
        t.ReviewedOn = string.IsNullOrWhiteSpace(reviewedOn) ? null : reviewedOn.Trim();
        t.ReviewedOnAt = t.ReviewedOn is null ? null : DateTime.UtcNow;
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return (t, null);
    }

    /// <summary>
    /// One-off: the escapes that happened before the log existed, read from the phase history. Only
    /// moves recorded as they happened count - a backfilled transition's actor is a placeholder, so
    /// it cannot say whether a person made it. The build is unknown for these. Does nothing once any
    /// escape has been logged, so it is safe on every startup.
    /// </summary>
    public async Task<int> BackfillEscapesAsync()
    {
        if (await _db.EscapeEvents.AnyAsync()) return 0;

        var moves = await _db.PhaseTransitions.AsNoTracking()
            .Where(p => !p.Backfilled && p.Actor == TransitionActor.Human && p.Track == TicketTrack.Delivery
                        && (p.From == TicketPhase.NeedsReview || p.From == TicketPhase.Done))
            .OrderBy(p => p.At).ThenBy(p => p.Id).ToListAsync();
        moves = moves.Where(p => EscapeEvent.IsEscape(p.Track, p.From, p.To, p.Actor)).ToList();
        if (moves.Count == 0) return 0;

        foreach (var p in moves)
            _db.EscapeEvents.Add(new EscapeEvent
            {
                TicketId = p.TicketId, ProjectKey = p.ProjectKey, Track = p.Track, FromPhase = p.From, ToPhase = p.To,
                Reason = p.Reason, NoteCommentId = await EscapeNoteAsync(p.TicketId, p.At),
                At = p.At, Backfilled = true,
            });
        await _db.SaveChangesAsync();
        return moves.Count;
    }

    /// <summary>
    /// Mark one QA item as the one being tested right now, and every sibling as not. The QA mirror
    /// of <see cref="StartWorkItemAsync"/>, single-slot for the same reason.
    /// <para>
    /// Retesting is the common case here — QA comes back to an item after a fix, or after a flake —
    /// so starting one drops it back to <see cref="QaStatus.Todo"/>: an item under test does not
    /// have a current verdict, and leaving the old Passed in place would count a re-run that never
    /// finished as still passing. The note is deliberately kept. It explains the outcome being
    /// re-examined, and a run that dies mid-retest must not have erased why the item failed.
    /// </para>
    /// </summary>
    public async Task<QaItem?> StartQaItemAsync(int id)
    {
        var qi = await _db.QaItems.FindAsync(id);
        if (qi is null) return null;

        var siblings = await _db.QaItems
            .Where(q => q.TicketId == qi.TicketId && q.StartedAt != null && q.Id != id)
            .ToListAsync();
        foreach (var s in siblings) s.StartedAt = null;

        qi.Status = QaStatus.Todo;
        qi.VerifiedAt = null;
        qi.VerifiedOn = null;
        qi.PassedByInspection = false;
        ClearRulings(qi);
        qi.StartedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return qi;
    }

    /// <summary>The ticket a QA item is on, untracked - what the callers read its branch from.</summary>
    public Task<Ticket?> TicketOfQaItemAsync(int qaItemId) =>
        _db.QaItems.AsNoTracking().Where(q => q.Id == qaItemId).Select(q => q.Ticket).FirstOrDefaultAsync();

    /// <summary>One QA item, untracked.</summary>
    public Task<QaItem?> QaItemAsync(int qaItemId) =>
        _db.QaItems.AsNoTracking().FirstOrDefaultAsync(q => q.Id == qaItemId);

    /// <summary>A new verdict on an item ends whatever was ruled about the old one.</summary>
    private static void ClearRulings(QaItem qi)
    {
        qi.CarriedOverAt = null;
        qi.CarryOverNote = null;
        qi.ExpiredAt = null;
        qi.ExpiryNote = null;
    }

    /// <summary>
    /// QA's ruling that an item's expired pass still holds, because the rework's diff cannot reach
    /// its path: the third verdict (see <see cref="QaItem.CarriedOverAt"/>). Returns the item, or an
    /// error in words the run can act on.
    /// <para>
    /// Every refusal here errs toward driving the item. The item must have a pass that has expired -
    /// a current one needs nothing, and anything else was never a pass to carry. It must record the
    /// build it was verified on, because that is the only thing a carry can be measured from, and the
    /// note must name that build (its short sha, per repo): a note that does not is a note written
    /// without reading the diff it claims to have read. Refinement's expiry and the owner's full
    /// re-run each rule carrying out altogether. <see cref="QaItem.VerifiedAt"/> and
    /// <see cref="QaItem.VerifiedOn"/> stay as they are, so a second carry after a second rework is
    /// still measured from the build that was driven.
    /// </para>
    /// </summary>
    public async Task<(QaItem? item, string? error)> CarryOverQaItemAsync(int id, string? note,
        TransitionActor actor = TransitionActor.Worker)
    {
        var qi = await _db.QaItems.Include(q => q.Ticket).FirstOrDefaultAsync(q => q.Id == id);
        if (qi?.Ticket is not { } t) return (null, $"QA item {id} not found");

        if (t.Phase != TicketPhase.QaTesting)
            return (null, $"A QA item is carried over by the QA run, while the ticket is in QaTesting; this one is in {t.Phase}.");
        if (t.FullQaRequired)
            return (null, "The owner asked for a full QA re-run on this rework, so nothing may be carried over. "
                        + "Drive this item again: start_qa_item, exercise it, set_qa_status.");
        if (qi.ExpiredAt is not null)
            return (null, $"Refinement expired this item's pass ({qi.ExpiryNote}). It cannot be carried over - drive it again.");
        if (qi.Status != QaStatus.Passed)
            return (null, $"QA item {id} is {qi.Status}, not Passed: only an expired pass can be carried over. Test it.");

        var lastBackward = await LastBackwardAtAsync(t.Id);
        if (HandoffRequirements.IsVerified(qi, lastBackward))
            return (null, $"QA item {id}'s pass is already current for this rework; there is nothing to carry over.");

        var commits = QaCommits.Parse(qi.VerifiedOn);
        if (commits.Count == 0)
            return (null, $"QA item {id} has no record of the build it was verified on, so no diff can be measured "
                        + "from it and it cannot be carried over. Drive it again.");

        if (string.IsNullOrWhiteSpace(note))
            return (null, "A carry-over needs a note: name the rework's diff, from the commit this item was verified "
                        + $"on ({DescribeCommits(commits)}) to the branch now, and say why that diff cannot reach this item's path.");

        var missing = commits.Where(c => note.IndexOf(QaCommits.Short(c.Sha), StringComparison.OrdinalIgnoreCase) < 0).ToList();
        if (missing.Count > 0)
            return (null, $"The note does not name the build this item was verified on. Name the diff from "
                        + $"{DescribeCommits(missing)} to the branch (for example `git diff {QaCommits.Short(missing[0].Sha)}..<branch>`) "
                        + "and say why it cannot reach this item's path.");

        var prior = HandoffRequirements.VerdictOf(qi, lastBackward);
        qi.CarriedOverAt = DateTime.UtcNow;
        qi.CarryOverNote = note.Trim();
        qi.StartedAt = null;
        t.UpdatedAt = DateTime.UtcNow;
        await RecordRulingAsync(qi, t, QaRulingKind.CarriedOver, prior, qi.VerifiedOn, qi.CarryOverNote, actor);
        await _db.SaveChangesAsync();
        return (qi, null);
    }

    private static string DescribeCommits(IEnumerable<(string Dir, string Sha)> commits) =>
        string.Join(", ", commits.Select(c => c.Dir.Length == 0 ? QaCommits.Short(c.Sha) : $"{c.Dir}@{QaCommits.Short(c.Sha)}"));

    /// <summary>
    /// Refinement's ruling that a QA item's pass does not hold - a carry-over whose diff does reach
    /// the item, a by-inspection argument that does not convince - so QA has to drive it again. The
    /// item stays Passed in the record, with the expiry beside it; it counts as nothing for any
    /// hand-off, it cannot be carried over, and refinement cannot hand the ticket to review while it
    /// stands. Only a QA run driving it clears it.
    /// </summary>
    public async Task<(QaItem? item, string? error)> ExpireQaItemAsync(int id, string? reason,
        TransitionActor actor = TransitionActor.Worker)
    {
        var qi = await _db.QaItems.Include(q => q.Ticket).FirstOrDefaultAsync(q => q.Id == id);
        if (qi?.Ticket is not { } t) return (null, $"QA item {id} not found");

        if (t.Phase != TicketPhase.Refining)
            return (null, $"A QA item is expired by the refinement run, while the ticket is in Refining; this one is in {t.Phase}.");
        if (qi.Status != QaStatus.Passed)
            return (null, $"QA item {id} is {qi.Status}, not Passed, so there is no pass to expire - it already has to be tested.");
        if (string.IsNullOrWhiteSpace(reason))
            return (null, "Say why the pass does not hold - which change in the diff reaches this item's path, or what "
                        + "the argument misses. The QA run that re-drives it starts from what you write.");

        var prior = HandoffRequirements.VerdictOf(qi, await LastBackwardAtAsync(t.Id), !t.FullQaRequired);
        qi.ExpiredAt = DateTime.UtcNow;
        qi.ExpiryNote = reason.Trim();
        t.UpdatedAt = DateTime.UtcNow;
        await RecordRulingAsync(qi, t, QaRulingKind.Expired, prior, qi.VerifiedOn, qi.ExpiryNote, actor);
        await _db.SaveChangesAsync();
        return (qi, null);
    }

    public async Task<bool> DeleteQaItemAsync(int id)
    {
        var qi = await _db.QaItems.FindAsync(id);
        if (qi is null) return false;
        _db.QaItems.Remove(qi);
        await _db.SaveChangesAsync();
        return true;
    }

    // ---- Peer review: the branch under review, and the feedback staged against it ----
    //
    // Note what is absent from this whole section: anything that SENDS. Staging, editing, approving
    // and dismissing all live here and are all reachable from both doors; submitting is a separate
    // method reached only from the REST endpoint, and there is no MCP tool that calls it. That is
    // the same shape MasterNotes and Priority already use, and it is what makes "a worker can never
    // post to someone else's pull request" a fact about the tool list rather than a promise in prose.

    /// <summary>
    /// Which track a ticket runs on, or null when there is no such ticket. One column, no includes —
    /// the guards that use it only need to know whether a tool applies, and loading the whole
    /// aggregate to answer that would make every refusal cost more than the call it refuses.
    /// </summary>
    public Task<TicketTrack?> TrackOfAsync(int ticketId) =>
        _db.Tickets.Where(t => t.Id == ticketId).Select(t => (TicketTrack?)t.Track).FirstOrDefaultAsync();

    /// <summary>The project a ticket is on, or null when there is no such ticket.</summary>
    public Task<string?> ProjectOfAsync(int ticketId) =>
        _db.Tickets.Where(t => t.Id == ticketId).Select(t => (string?)t.ProjectKey).FirstOrDefaultAsync();

    /// <summary>The branch this ticket is reviewing, or null when it is not a review ticket.</summary>
    public Task<ReviewTarget?> GetReviewTargetAsync(int ticketId) =>
        _db.ReviewTargets.FirstOrDefaultAsync(r => r.TicketId == ticketId);

    /// <summary>
    /// Record what a run read: the commit it reviewed, and what origin was carrying at the time.
    /// This is what every staged comment's line numbers are dated against.
    /// </summary>
    public async Task<ReviewTarget?> SetReviewShasAsync(int ticketId, string? reviewedAtSha, string? headSha)
    {
        var r = await GetReviewTargetAsync(ticketId);
        if (r is null) return null;
        if (!string.IsNullOrWhiteSpace(reviewedAtSha)) r.ReviewedAtSha = reviewedAtSha.Trim();
        if (!string.IsNullOrWhiteSpace(headSha)) r.HeadSha = headSha.Trim();
        r.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return r;
    }

    /// <summary>
    /// What a pass on a project of several repos checked out: their branch's commit in each repo it
    /// is in (<c>Resolve-ReviewWorkspace</c>). Recorded by the worker before the agent starts, so the
    /// repos under review and the commits every comment is anchored to are the board's from the
    /// first tool call - a run is not asked to assemble <c>dir@sha</c> pairs itself. The set
    /// replaces the last one: a repo the author has since opened a pull request in joins the review.
    /// </summary>
    public async Task<ReviewTarget?> SetReviewHeadsAsync(int ticketId, IReadOnlyList<(string Dir, string Sha)> heads)
    {
        var r = await GetReviewTargetAsync(ticketId);
        if (r is null) return null;
        var kept = heads.Where(h => !string.IsNullOrWhiteSpace(h.Dir) && !string.IsNullOrWhiteSpace(h.Sha))
            .Select(h => (h.Dir.Trim(), h.Sha.Trim())).ToList();
        if (kept.Count == 0) return r;
        r.Repos = ReviewRepos.Format(kept.Select(h => h.Item1));
        r.ReviewedAtSha = QaCommits.Format(kept);
        r.HeadSha = r.ReviewedAtSha;
        r.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return r;
    }

    /// <summary>
    /// Record where origin says the branch under review is now (<see cref="ReviewHeadWatcher"/>).
    /// Writes <see cref="ReviewTarget.HeadSha"/> only - never what a pass read - so the drawer's
    /// "the branch has moved" and each staged comment's stale flag light up between passes, not
    /// only when the next one starts. A move is said once on the ticket, as a system note, so the
    /// owner sees when the author pushed without having to open the review.
    /// </summary>
    /// <returns>The target, and whether origin had moved since the board last looked; null when the ticket reviews nothing.</returns>
    public async Task<(ReviewTarget Target, bool Moved)?> RecordOriginHeadsAsync(int ticketId,
        IReadOnlyList<(string Dir, string Sha)> found, bool multiRepo, DateTime? now = null)
    {
        var t = await _db.Tickets.Include(x => x.ReviewTarget).Include(x => x.Comments)
            .FirstOrDefaultAsync(x => x.Id == ticketId);
        if (t?.ReviewTarget is not { } r) return null;

        var at = now ?? DateTime.UtcNow;
        var before = r.HeadSha;
        var after = ReviewRepos.WithOriginHeads(before, r.Repos, found, multiRepo);
        var moved = !string.IsNullOrWhiteSpace(after) && !string.Equals(before, after, StringComparison.OrdinalIgnoreCase);
        r.HeadCheckedAt = at;
        if (moved)
        {
            r.HeadSha = after;
            r.UpdatedAt = at;
            // Only a move from a head the board knew, and only while it differs from what was
            // reviewed: a first look before any pass has recorded one is not a push, and origin
            // coming back to the reviewed commit (a push reverted by force) is the review being
            // current again, not news.
            if (!string.IsNullOrWhiteSpace(before)
                && !string.Equals(after, r.ReviewedAtSha, StringComparison.OrdinalIgnoreCase))
                t.Comments.Add(new Comment
                {
                    Author = AuthorKind.System, Phase = t.Phase, CreatedAt = at,
                    Body = $"The author pushed: origin/{r.SourceBranch} is now at {ShortHeads(after)}"
                         + (r.ReviewedAtSha is { Length: > 0 } read ? $", and this review read {ShortHeads(read)}." : "."),
                });
        }
        await _db.SaveChangesAsync();
        return (r, moved);
    }

    private static string ShortHeads(string? heads) => string.Join(", ", QaCommits.Parse(heads)
        .Select(h => h.Dir.Length > 0 ? $"{h.Dir}@{QaCommits.Short(h.Sha)}" : QaCommits.Short(h.Sha)));

    /// <summary>
    /// Which repo of a review a comment on <paramref name="filePath"/> is about, and the path
    /// relative to it - or the refusal. On a project of one there is no repo and the path is only
    /// tidied (<see cref="ReviewFilePath"/>). On a review of several the repo is the one named, else
    /// the one the path starts with (a workspace names files that way), else the only one under
    /// review. A file in a review of several that says neither is refused rather than guessed: the
    /// comment is pasted into one repo's pull request, and the wrong one names nothing. A comment
    /// with no file is about the change as a whole and belongs to no repo.
    /// </summary>
    public static string? ReviewCommentRepoError(ReviewTarget? target, string? repo, string? filePath,
        out string? commentRepo, out string? path)
    {
        commentRepo = null;
        path = null;
        var repos = ReviewRepos.Parse(target?.Repos);
        var named = repo?.Trim() ?? "";
        if (repos.Count == 0)
        {
            path = ReviewFilePath(filePath, null);
            return named.Length == 0 ? null : $"This review is of one repo, so name no repo ('{named}').";
        }

        var list = string.Join(", ", repos);
        if (named.Length > 0)
        {
            commentRepo = ReviewRepos.Find(target, named);
            if (commentRepo is null)
                return $"'{named}' is not under review here. The repos under review are {list}.";
        }
        else if (!string.IsNullOrWhiteSpace(filePath))
        {
            var tidy = filePath.Trim().Replace('\\', '/');
            commentRepo = repos.FirstOrDefault(r => tidy.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase))
                ?? (repos.Count == 1 ? repos[0] : null);
            if (commentRepo is null)
                return $"This review is of {list}: say which one '{tidy}' is in - pass repo, or start the path with "
                     + "the repo's folder. The comment goes into that repo's pull request.";
        }

        path = ReviewFilePath(filePath, commentRepo);
        return null;
    }

    /// <summary>
    /// What this pass concluded about the branch as a whole. Stamped with its own time so a verdict
    /// left over from before the author's last push stops counting at the hand-off.
    /// </summary>
    public async Task<ReviewTarget?> SetReviewVerdictAsync(int ticketId, ReviewVerdict verdict)
    {
        var r = await GetReviewTargetAsync(ticketId);
        if (r is null) return null;
        r.Verdict = verdict;
        r.VerdictAt = DateTime.UtcNow;
        r.UpdatedAt = DateTime.UtcNow;
        await Touch(ticketId);
        await _db.SaveChangesAsync();
        return r;
    }

    /// <summary>
    /// A review comment's file, relative to the repo under review: the comment is pasted into that
    /// repo's pull request, where a path that starts with the repo's folder names nothing. A workspace
    /// of several repos names files that way everywhere else, so a run will often write it - the
    /// folder is dropped here rather than refused, as the one meaning it can have.
    /// </summary>
    public static string? ReviewFilePath(string? filePath, string? repo)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        var path = filePath.Trim().Replace('\\', '/');
        if (!string.IsNullOrWhiteSpace(repo) && path.StartsWith(repo.Trim() + "/", StringComparison.OrdinalIgnoreCase))
            path = path[(repo.Trim().Length + 1)..];
        return path;
    }

    public async Task<ReviewComment?> AddReviewCommentAsync(int ticketId, string body,
        ReviewSeverity severity, AuthorKind author, string? filePath = null, int? line = null,
        DiffSide side = DiffSide.Head, int? qaItemId = null, int? qaShotOrder = null, string? anchorSha = null,
        string? repo = null)
    {
        var t = await _db.Tickets.FindAsync(ticketId);
        if (t is null) return null;

        // Anchored to what the run says it read, falling back to what the target records - its own
        // repo's commit on a review of several. A comment with no anchor at all reads as "never
        // stale", which is the wrong way to be wrong - so the fallback matters more than it looks.
        var target = await GetReviewTargetAsync(ticketId);
        // A caller that has not checked (a person's own comment) gets the best reading rather than a
        // refusal: the repo the path names, or none.
        if (ReviewCommentRepoError(target, repo, filePath, out var commentRepo, out var path) is not null)
        {
            commentRepo = ReviewRepos.Find(target, repo);
            path = ReviewFilePath(filePath, commentRepo);
        }
        var anchor = string.IsNullOrWhiteSpace(anchorSha) ? ReviewRepos.HeadOf(target?.ReviewedAtSha, commentRepo) : anchorSha.Trim();

        var maxOrder = await _db.ReviewComments.Where(c => c.TicketId == ticketId)
            .Select(c => (int?)c.Order).MaxAsync() ?? -1;

        var rc = new ReviewComment
        {
            TicketId = ticketId,
            Body = body.Trim(),
            Severity = severity,
            Author = author,
            FilePath = path,
            Repo = commentRepo,
            Line = line,
            Side = side,
            QaItemId = qaItemId,
            QaShotOrder = qaShotOrder,
            AnchorSha = anchor,
            Order = maxOrder + 1,
        };
        _db.ReviewComments.Add(rc);
        await Touch(ticketId);
        await _db.SaveChangesAsync();
        return rc;
    }

    public async Task<ReviewComment?> UpdateReviewCommentAsync(int id, string? body,
        ReviewSeverity? severity, ReviewCommentStatus? status,
        int? qaShotOrder = null, bool clearQaShot = false)
    {
        var rc = await _db.ReviewComments.FindAsync(id);
        if (rc is null) return null;

        // A comment already sent is a matter of record - editing it here would leave the dashboard
        // disagreeing with what the author can actually read on the pull request.
        if (rc.Status == ReviewCommentStatus.Submitted) return rc;

        if (body is not null) rc.Body = body.Trim();
        if (severity is not null) rc.Severity = severity.Value;
        if (status is not null) rc.Status = status.Value;

        // The citation is settable AFTER the fact, and it has to be: shots are attached in one call
        // with the whole set, so the slot a finding belongs to does not exist yet at the moment the
        // finding is worth writing down. Without this, a run could only cite a shot by holding every
        // failure back until the end - which is the opposite of what the phase asks of it, and is
        // why ticket 57's six drive-test comments all carry a qaItemId and no shot.
        if (clearQaShot) rc.QaShotOrder = null;
        else if (qaShotOrder is not null) rc.QaShotOrder = qaShotOrder;
        rc.UpdatedAt = DateTime.UtcNow;
        await Touch(rc.TicketId);
        await _db.SaveChangesAsync();
        return rc;
    }

    public async Task<bool> DeleteReviewCommentAsync(int id)
    {
        var rc = await _db.ReviewComments.FindAsync(id);
        if (rc is null) return false;
        _db.ReviewComments.Remove(rc);
        await Touch(rc.TicketId);
        await _db.SaveChangesAsync();
        return true;
    }

    /// <summary>
    /// Record that the owner has sent this ticket's feedback to the pull request.
    /// <para>
    /// Deliberately unreachable from the MCP server — see the note at the top of this section. It
    /// records a thing a human did; it does not do it.
    /// </para>
    /// <para>
    /// Dismissed comments are left alone: they were not sent, and marking them Submitted would erase
    /// the owner's decision not to send them.
    /// </para>
    /// </summary>
    public async Task<ReviewTarget?> MarkReviewSubmittedAsync(int ticketId)
    {
        var r = await GetReviewTargetAsync(ticketId);
        if (r is null) return null;

        var now = DateTime.UtcNow;
        var pending = await _db.ReviewComments
            .Where(c => c.TicketId == ticketId
                     && c.Status != ReviewCommentStatus.Dismissed
                     && c.Status != ReviewCommentStatus.Submitted)
            .ToListAsync();
        foreach (var c in pending)
        {
            c.Status = ReviewCommentStatus.Submitted;
            c.SubmittedAt = now;
            c.UpdatedAt = now;
        }

        r.SubmittedAt = now;
        r.UpdatedAt = now;
        await Touch(ticketId);
        await _db.SaveChangesAsync();
        return r;
    }

    private async Task Touch(int ticketId)
    {
        var t = await _db.Tickets.FindAsync(ticketId);
        if (t is not null) t.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Intake's close (docs/intake-plan.md): a ticket no run is working moved straight to Done by the
    /// board, with the reason on its record, for the two cases where nobody is going to review
    /// anything - an issue its owner muted ("never file this again"), and a project's end-to-end
    /// test report. The phase machine reaches Done only from review, which is right for work; these
    /// were never work. Refused while a run holds the ticket, so a worker is never pulled out from
    /// under. Null when there is no such ticket; false when it was not closed.
    /// </summary>
    public async Task<bool?> CloseUnworkedAsync(int id, string reason, TransitionActor actor)
    {
        var t = await _db.Tickets.FirstOrDefaultAsync(x => x.Id == id);
        if (t is null) return null;
        if (t.Phase == TicketPhase.Done) return true;
        if (PhaseMachine.IsInProgress(t.Phase)) return false;
        var from = t.Phase;
        var at = DateTime.UtcNow;
        t.Phase = TicketPhase.Done;
        t.PhaseBeforeBlock = null;
        t.BlockedReason = null;
        t.ReviewedOn = null;
        t.ReviewedOnAt = null;
        t.UpdatedAt = at;
        _db.Comments.Add(new Comment { TicketId = t.Id, Author = AuthorKind.System, Body = $"Phase changed {from} → Done — {reason.Trim()}", Phase = TicketPhase.Done });
        _db.PhaseTransitions.Add(new PhaseTransition
        {
            TicketId = t.Id, ProjectKey = t.ProjectKey, Track = t.Track, From = from, To = TicketPhase.Done,
            Actor = actor, Reason = reason.Trim(), Backward = false, At = at,
        });
        await _db.SaveChangesAsync();
        return true;
    }

    // ---- Comments ----

    public async Task<Comment?> AddCommentAsync(int ticketId, string body, AuthorKind author,
        IReadOnlyList<NoteAttachment>? attachments = null)
    {
        var t = await _db.Tickets.FindAsync(ticketId);
        if (t is null) return null;
        var c = new Comment { TicketId = ticketId, Body = body.Trim(), Author = author, Phase = t.Phase };
        if (attachments is { Count: > 0 })
            foreach (var a in attachments) { a.TicketId = ticketId; c.Attachments.Add(a); }
        _db.Comments.Add(c);
        t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return c;
    }

    // ---- Owner notes: the human → worker channel -------------------------------

    /// <summary>
    /// The ticket's unanswered owner notes, oldest first. Empty for a ticket whose owner has said
    /// nothing since the last run answered them.
    /// </summary>
    public async Task<IReadOnlyList<Comment>> UnansweredOwnerNotesAsync(int ticketId)
    {
        var t = await GetAsync(ticketId);
        return t is null ? Array.Empty<Comment>() : HandoffRequirements.UnansweredOwnerNotes(t);
    }

    /// <summary>
    /// Stamp notes that have just been put in front of a worker as delivered.
    /// <para>
    /// Called AFTER <see cref="RenderOwnerNotes"/>, never before, and the ordering is load-bearing:
    /// the rendered block tells a note apart by whether it has been delivered already ("a previous
    /// run saw this and did not answer it"), so stamping first makes every note look like a repeat
    /// on the very first run that sees it.
    /// </para>
    /// <para>
    /// Only the FIRST delivery is recorded — a note re-delivered because the last run died keeps its
    /// original stamp. The stamp answers the human's question, and there the useful reading is "how
    /// long has this been sitting unanswered"; overwriting it every claim would make a note that has
    /// been ignored for four runs look like it arrived a minute ago.
    /// </para>
    /// </summary>
    public async Task MarkOwnerNotesDeliveredAsync(IReadOnlyList<Comment> notes)
    {
        var now = DateTime.UtcNow;
        var any = false;
        foreach (var n in notes.Where(n => n.DeliveredAt is null)) { n.DeliveredAt = now; any = true; }
        if (any) await _db.SaveChangesAsync();
    }

    /// <summary>Filler that does not answer a note any more than "blocked" is a block reason.</summary>
    private static readonly HashSet<string> AckFiller = new(StringComparer.OrdinalIgnoreCase)
    {
        "done", "ok", "okay", "yes", "no", "fixed", "noted", "acknowledged", "ack", "sure", "got it",
        "understood", "will do", "agreed", "makes sense", "thanks", "n/a", "na", "none", "see comment",
        "see above", "as requested", "completed", "complete", "handled", "addressed",
    };

    /// <summary>
    /// Record what a worker did about one owner note, releasing the hand-off it was holding.
    /// <para>
    /// Held to a floor for the same reason a block reason is: the acknowledgement is the entire proof
    /// that the note was acted on rather than read past, and "done" is not that proof. The bar is
    /// deliberately mechanical — length and a stock-phrase list — because the alternative is grading
    /// prose, which this cannot do and should not pretend to.
    /// </para>
    /// </summary>
    public async Task<(Comment? Note, string? Problem)> AcknowledgeNoteAsync(int noteId, string response)
    {
        var note = await _db.Comments.FirstOrDefaultAsync(c => c.Id == noteId);
        if (note is null) return (null, null);

        if (!AuthorKinds.IsDirective(note.Author))
            return (note, $"Note {noteId} was written by {note.Author}, not by the ticket's owner. Only "
                        + "the owner's notes are addressed to you, and only they need answering — your "
                        + "own notes and the phase log do not.");

        var r = response?.Trim() ?? "";
        if (r.Length == 0 || AckFiller.Contains(r.TrimEnd('.', '!', '…')) ||
            r.Length < 20 || r.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 4)
            return (note, $"\"{r}\" does not say what you did about this note. Write one or two full "
                        + "sentences naming what you actually changed (or why you did not), specific "
                        + "enough that the owner can tell it apart from every other note on this "
                        + "ticket. This is what they read instead of re-reviewing the branch.");

        // Re-answering is allowed and overwrites: a run that acknowledged a note, then found more to
        // say about it before handing off, should not have to leave the first answer standing as the
        // record. It stays one answer per note, which is what makes it render under the note.
        note.AcknowledgedAt = DateTime.UtcNow;
        note.Acknowledgement = r;

        var t = await _db.Tickets.FindAsync(note.TicketId);
        if (t is not null) t.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return (note, null);
    }

    /// <summary>
    /// The outstanding owner notes as a block of prose for a worker's prompt, or null when there are
    /// none. Rendered here beside the issue diff and the block episode, for the reason given there:
    /// the wording is part of how the pipeline behaves, and PowerShell is a poor place to keep it.
    /// </summary>
    /// <summary>Size a reader can use. Integer KB rounds a 130-byte log dump to "0KB", which reads as empty.</summary>
    private static string SizeLabel(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#}MB",
        >= 1024 => $"{bytes / 1024.0:0.#}KB",
        _ => $"{bytes} bytes",
    };

    public static string? RenderOwnerNotes(IReadOnlyList<Comment> notes, TicketFileStore? files = null)
    {
        if (notes.Count == 0) return null;

        var sb = new StringBuilder();
        sb.AppendLine(notes.Count == 1
            ? "The ticket's owner has left **one note** that no run has answered yet."
            : $"The ticket's owner has left **{notes.Count} notes** that no run has answered yet.");
        sb.AppendLine();
        sb.AppendLine("These are instructions from the person who owns this ticket, written after the "
                    + "work you are looking at. **They carry the authority of the master notes**: where "
                    + "one contradicts the ticket description, the work items, the linked issue or "
                    + "your skill's defaults, the note wins. A note is normally about the phase it was "
                    + "written in, but it is addressed to whoever picks the ticket up next - which is you.");
        sb.AppendLine();

        foreach (var n in notes)
        {
            var whereWhen = $"written {n.CreatedAt:yyyy-MM-dd HH:mm} UTC"
                          + (n.Phase is null ? "" : $", while the ticket was in {n.Phase}");
            sb.AppendLine($"### Note {n.Id} ({whereWhen})");
            sb.AppendLine();
            sb.AppendLine($"> {n.Body.Replace("\n", "\n> ")}");
            sb.AppendLine();

            if (n.Attachments.Count > 0)
            {
                // Named with their paths and an instruction to open them, not merely listed. A bare
                // list of attachments is the exact shape that got ignored on the tracker side until
                // get_ticket started saying what to do with it (see TicketTools.AttachmentsNote).
                sb.AppendLine(n.Attachments.Count == 1
                    ? "**They attached a file. Open it with the Read tool before you act on the note** - "
                    + "it is almost always the specific thing the note is talking about:"
                    : "**They attached these files. Open each one with the Read tool before you act on "
                    + "the note** - they are almost always the specific thing the note is talking about:");
                sb.AppendLine();
                foreach (var a in n.Attachments)
                {
                    var path = files is null ? a.FileName : files.PathFor(a).Replace('\\', '/');
                    sb.AppendLine($"- `{path}` ({a.FileName}, {SizeLabel(a.Bytes)})");
                }
                sb.AppendLine();
            }

            if (n.DeliveredAt is not null)
                sb.AppendLine($"*This note was already put in front of a run on {n.DeliveredAt:yyyy-MM-dd HH:mm} UTC "
                            + "and is still unanswered - either that run did not finish, or it worked past the "
                            + "note. Do not repeat whatever it did; deal with the note.*")
                  .AppendLine();
        }

        sb.AppendLine("**You cannot hand this ticket off until every one of these is answered.** For each "
                    + "note: do what it asks, then call `acknowledge_note` with the note's id and one or "
                    + "two sentences saying what you actually changed. The hand-off out of your phase is "
                    + "refused while any note is unanswered - that refusal is not a bug, it is this rule.");
        sb.AppendLine();
        sb.AppendLine("If a note asks for something you cannot do, or that contradicts something else on "
                    + "the ticket, still `acknowledge_note` saying so, then `set_phase` to Blocked with the "
                    + "question. Blocking is never gated on this.");
        return sb.ToString().TrimEnd();
    }
}

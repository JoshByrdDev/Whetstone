namespace Whetstone.Models;

/// <summary>
/// The local ticket lifecycle. We own this state machine — the tracker is only optional
/// read-only context. "-ing" phases mean the heartbeat is actively working the
/// ticket (a lock); "Needs*" phases are the queue it pulls from.
/// </summary>
public enum TicketPhase
{
    Backlog,
    NeedsSpeculation,
    Speculating,
    NeedsApproval,
    NeedsImplementation,
    Implementing,
    NeedsImplementationReview,
    NeedsQa,
    QaTesting,
    NeedsRefinement,
    Refining,
    // The Review track's one working pair (see TicketTrack). Deliberately its own phases rather than
    // a reuse of NeedsQa/QaTesting: a phase here is not a label but a tuple of behaviours — which
    // skill runs, which rank it claims at, what its hand-off owes, which bucket it costs into — and
    // every one of those differs. Sharing the QA pair would have put the track into SkillFor,
    // ProgressRank, Meanings, HandoffRequirements and PhaseCost, all to save two enum members.
    NeedsPeerReview,
    PeerReviewing,
    // The Discovery track's phases (see TicketTrack.Discovery, docs/discovery-track-plan.md): three
    // working pairs - a direction charted into a route, the route scouted in a browser, what was
    // seen sifted into proposals - and the owner's verdict on them. Their own for the reason the
    // Review pair is: every behaviour a working phase carries differs from every other track's.
    NeedsCharting,
    Charting,
    NeedsScouting,
    Scouting,
    NeedsSifting,
    Sifting,
    NeedsVerdict,
    // Step 2 of the track, the long tail: the owner's look at a route before it is walked (off
    // unless the ticket's switch is on), the wait while what the verdict filed is built, and the
    // recheck that drives the product again once it is.
    NeedsRouteApproval,
    AwaitingWork,
    NeedsRecheck,
    Rechecking,
    NeedsReview,
    Done,
    Blocked,
}

/// <summary>
/// Which pipeline a ticket runs on. Two tracks share one board, one heartbeat and one set of
/// entities; what differs is the path through the phases and who owns the code.
/// <para>
/// <see cref="Delivery"/> is our own work, start to finish — the pipeline this system was built for,
/// and what every ticket written before this existed carries. <see cref="Review"/> is someone
/// else's branch: we read it, we drive-test it, we stage feedback for a human to submit, and we
/// never change a line of it.
/// </para>
/// <para>
/// The two converge at <see cref="TicketPhase.NeedsReview"/> and share
/// <see cref="TicketPhase.Backlog"/>, <see cref="TicketPhase.Done"/> and
/// <see cref="TicketPhase.Blocked"/>. Those are parking spots — nothing claims them, no skill runs
/// on them — so sharing costs one conditional in the drawer and one in NextPhases. The phases that
/// dispatch an agent are split, because sharing those would have cost a conditional in every rule
/// that reads a phase.
/// </para>
/// <para>
/// The human's call, like <see cref="Ticket.Priority"/> and the review gates: fixed when the ticket
/// is created and reachable by no MCP tool, so a worker can neither read its way onto the other
/// track nor move itself off this one.
/// </para>
/// </summary>
public enum TicketTrack
{
    Delivery = 0,
    Review = 1,
    /// <summary>
    /// Nobody's code: the running product, used the way a person with a job to do would use it,
    /// and a short list of proposals the owner approves, edits or rejects. Approved ones are filed
    /// as Delivery tickets that link back (<see cref="Ticket.DiscoveryId"/>). Like Review it shares
    /// only the parking phases; see docs/discovery-track-plan.md.
    /// </summary>
    Discovery = 2,
}

/// <summary>What a reviewer concluded about someone else's branch, once a human has decided.</summary>
public enum ReviewVerdict
{
    /// <summary>Nothing outstanding — it can merge.</summary>
    Approve,
    /// <summary>Fine to merge, but there are notes worth reading.</summary>
    ApproveWithComments,
    /// <summary>Something must change before this merges.</summary>
    RequestChanges,
    /// <summary>The branch cannot be judged — the ticket contradicts itself, or it would not run.</summary>
    CannotTell,
}

/// <summary>How much a staged review comment is claiming. Ordered most serious first.</summary>
public enum ReviewSeverity
{
    /// <summary>This is wrong and must change before merge.</summary>
    Blocking,
    /// <summary>Something the author should answer; may or may not be a defect.</summary>
    Question,
    /// <summary>Worth saying, not worth blocking on.</summary>
    Nit,
    /// <summary>Worth saying because it is good. A review of only faults reads as a review of a fault-finder.</summary>
    Praise,
}

/// <summary>Where a staged comment is in the human's curation loop.</summary>
public enum ReviewCommentStatus
{
    /// <summary>Written by a run, not yet looked at.</summary>
    Draft,
    /// <summary>The human has okayed it for sending.</summary>
    Approved,
    /// <summary>The human killed it. Kept rather than deleted — a run that keeps re-raising the same
    /// dismissed point is worth being able to see.</summary>
    Dismissed,
    /// <summary>Sent to the pull request.</summary>
    Submitted,
}

/// <summary>
/// How far up the queue a ticket sits. Five named levels, <see cref="Normal"/> the default — and
/// what every ticket written before this existed carries.
/// <para>
/// The numbers are the point of the type rather than decoration: the claim orders by them
/// descending, so higher is more urgent. They are stored as the integer rather than the name
/// (unlike <see cref="TicketPhase"/>) for the same reason — a column that exists to be ordered by
/// is worth being orderable in SQL.
/// </para>
/// </summary>
public enum TicketPriority
{
    Lowest = 1,
    Low = 2,
    Normal = 3,
    High = 4,
    Critical = 5,
}

/// <summary>
/// A work item's relation to the ask. One ticket is the reason this exists: a plan that fixed the
/// reported bug also built a second cheque preview nobody asked for, and nothing on the ticket
/// could tell the two kinds of item apart until the reviewer read the whole diff.
/// </summary>
public enum WorkItemScope
{
    /// <summary>Produces the outcome the ticket asks for.</summary>
    Required,
    /// <summary>Unasked, but without it the ask is still wrong in a reachable case or something that works today breaks.</summary>
    Consequence,
    /// <summary>Adds something a user sees or a business rule that the ticket never asked for. Needs a human yes before it is built.</summary>
    Expansion,
}

public static class WorkItemScopes
{
    /// <summary>
    /// Expansion items not yet built. Done ones do not count: a plan replanned after the work
    /// shipped is not asking permission for work that already exists.
    /// </summary>
    public static int OpenExpansionCount(Ticket t) =>
        t.WorkItems.Count(w => w.Scope == WorkItemScope.Expansion && !w.Done);

    /// <summary>
    /// Sitting at NeedsApproval only because of expansion items — the one case where the stop has
    /// to explain itself, since the ticket's own setting says it would not have stopped.
    /// </summary>
    public static bool HeldForExpansion(Ticket t) =>
        t.Phase == TicketPhase.NeedsApproval && !t.RequiresSpeculationReview && OpenExpansionCount(t) > 0;
}

public enum QaStatus
{
    Todo,
    Passed,
    Failed,
    Blocked,
}

/// <summary>Who authored a comment / progress note.</summary>
public enum AuthorKind
{
    Human,
    Claude,
    System,
    /// <summary>
    /// The project's steward: the agent that stands in for the ticket's owner between worker runs.
    /// Its own name rather than <see cref="Human"/> so the record never claims a person said
    /// something they did not, and so what it did can be counted without reading comment text.
    /// </summary>
    Steward,
}

public static class AuthorKinds
{
    /// <summary>
    /// A note a worker has to answer before it hands off: the owner's, or the steward's speaking
    /// for them. The steward's send-back is the same instruction the owner's would have been, and
    /// a worker free to ignore it would make sending work back a suggestion.
    /// </summary>
    public static bool IsDirective(AuthorKind author) => author is AuthorKind.Human or AuthorKind.Steward;
}

/// <summary>A local ticket — the unit of work on the board. Belongs to one project (by key).</summary>
public class Ticket
{
    public int Id { get; set; }

    /// <summary>Project key — maps to data/projects/&lt;key&gt;/ (file-config source of truth).</summary>
    public string ProjectKey { get; set; } = "";

    /// <summary>
    /// Local title. NULL when the ticket is linked to an external issue — its title (and
    /// description) are the source-of-truth in that tracker and resolved live on read (see
    /// LinkedIssueResolver), never stored or maintained here. Required when there is no
    /// <see cref="IssueKey"/>.
    /// </summary>
    public string? Title { get; set; }
    /// <summary>Local description. NULL when linked (resolved from the tracker on read).</summary>
    public string? Description { get; set; }

    public TicketPhase Phase { get; set; } = TicketPhase.Backlog;

    /// <summary>
    /// Which pipeline this ticket runs on — see <see cref="TicketTrack"/>. The track is what a
    /// ticket <b>is</b>; <see cref="Phase"/> is where it is.
    /// <para>
    /// Fixed at creation. There is no MCP tool that reads or writes it, and no endpoint that changes
    /// it on an existing ticket: a ticket that switched tracks mid-flight would be sitting in a
    /// phase its new track does not have, and every rule that reads the pair would have to cope.
    /// Delivery is the default, so every ticket written before this existed is correct without being
    /// touched.
    /// </para>
    /// </summary>
    public TicketTrack Track { get; set; } = TicketTrack.Delivery;

    /// <summary>
    /// What this ticket is reviewing, when it is on the <see cref="TicketTrack.Review"/> track.
    /// Null for every Delivery ticket — which is why it is a table of its own rather than eight
    /// nullable columns here that are meaningless on all but a few rows.
    /// </summary>
    public ReviewTarget? ReviewTarget { get; set; }

    /// <summary>
    /// Feedback staged against someone else's pull request, awaiting the human's curation. Empty on
    /// a Delivery ticket.
    /// </summary>
    public List<ReviewComment> ReviewComments { get; set; } = new();

    /// <summary>
    /// Optional read-only link to an issue in this project's external tracker — a Jira key like
    /// <c>PROJ-123</c>, or an Azure DevOps work item id like <c>1234</c>. Which system it names is
    /// a property of the project, not of the ticket, so nothing here records it. We never write back.
    /// </summary>
    public string? IssueKey { get; set; }
    public string? IssueUrl { get; set; }

    /// <summary>
    /// This ticket's branch in every writable repo. Before a run has made it, a name its owner chose
    /// (at filing, or from the drawer), which the first run creates; null until then means the board's
    /// default (<see cref="Services.BranchNaming"/>). Once <see cref="BranchMadeAt"/> is set it names
    /// a real branch, and changing it means renaming that branch in git as well
    /// (<c>PUT /api/tickets/{id}/branch-name</c>), or the next run looks for one that is not there.
    /// </summary>
    public string? Branch { get; set; }

    /// <summary>
    /// When a run first recorded <see cref="Branch"/> as the branch it made (the worker's
    /// <c>POST /api/tickets/{id}/branch</c>, or the <c>set_branch</c> tool). Null while the name is
    /// only a choice. Tickets that had a branch before this was recorded were stamped by the
    /// migration that added it.
    /// </summary>
    public DateTime? BranchMadeAt { get; set; }

    /// <summary>
    /// Whether this ticket's branch exists as a branch somewhere and not only as a name: a run made
    /// it, or it has a worktree. What fixes its base, and what makes a new name a rename.
    /// </summary>
    public bool BranchStarted => BranchMadeAt is not null || !string.IsNullOrWhiteSpace(WorktreePath);

    /// <summary>
    /// The branch this ticket's work forks from, is measured against and is delivered into, when it
    /// is not the project's base: a feature branch that a set of tickets builds on, with one pull
    /// request of its own into the project's base at the end. Null - almost every ticket - is the
    /// project's base, or an open slice's branch on a project with slice branches
    /// (<see cref="Services.SliceBranches.ForTicketAsync"/>, which this outranks).
    /// <para>
    /// The owner's, like <see cref="MasterNotes"/>: set when the ticket is filed or by the REST API
    /// before it has a branch, and by no MCP tool. Once the ticket has a branch it is fixed,
    /// because a change then would rebase someone's work onto another line. Every writable repo
    /// uses it; a read-only repo stays at its own base.
    /// </para>
    /// </summary>
    public string? BaseBranch { get; set; }

    /// <summary>
    /// The git worktree this ticket's work happens in — a checkout of <see cref="Branch"/> that is
    /// the agent's alone, so the human's own checkout of the repo is never switched or dirtied
    /// underneath them.
    ///
    /// Written by the heartbeat when it creates the worktree, and read back for display and for
    /// cleanup when the ticket reaches Done. It is a cache, not the truth: git itself is the
    /// registry (<c>git worktree list</c>), and a path recorded here may already be gone — the user
    /// is free to remove a worktree by hand at any time.
    /// </summary>
    public string? WorktreePath { get; set; }

    /// <summary>
    /// Human-authored standing instructions for this ticket — the highest authority on how the work
    /// should be done. Where these contradict the description (or the linked issue), these win. Deliberately
    /// WRITE-ONLY-BY-HUMAN: exposed to the worker for reading (and injected into every phase's
    /// prompt) but there is no MCP tool that can modify it, so Claude can never edit its own orders.
    /// </summary>
    public string? MasterNotes { get; set; }

    /// <summary>
    /// A short, plain-language description of the delivered solution (a few sentences, mixing the
    /// business "what/why" with light technical detail). Rewritten by the implement phase every time
    /// it finishes, so it always reflects the latest state of the work. NULL until first implemented.
    /// </summary>
    public string? ImplementationSummary { get; set; }

    /// <summary>
    /// Reading material for the human, written by the refine phase once the branch is finished: what
    /// part of the target repo's domain this change lives in, how it worked before, why it was done
    /// this way, and where to start reading. Rewritten in full on every clean refine run, so it
    /// always describes the commit that is actually about to be reviewed.
    /// <para>
    /// Deliberately NOT the same artefact as <see cref="ImplementationSummary"/> (what was
    /// delivered) or the commit message (what changed, for the repo). This one exists to keep the
    /// ticket's owner learning the domain rather than drifting into trusting the pipeline blindly,
    /// so it is written for someone who knows the codebase in general but not this corner of it.
    /// It is also not a knowledge store: durable facts about the repo still go to that repo's notes
    /// store through reflection, and a brief only links to them.
    /// </para>
    /// </summary>
    public string? LearningBrief { get; set; }

    /// <summary>When <see cref="LearningBrief"/> was last written.</summary>
    public DateTime? LearningBriefAt { get; set; }

    /// <summary>
    /// Why this ticket finished QA with no screenshots — the escape hatch on the QA-shots hand-off
    /// requirement (see HandoffRequirements). Some work genuinely has nothing to photograph: a
    /// stored-procedure change, a migration, a build fix. Those tickets are not forced to invent a
    /// screenshot, but they ARE forced to say so, which is the difference between "nothing to show"
    /// and "the phase forgot".
    /// <para>
    /// Written only through set_qa_shots with an empty set, and cleared the moment real shots are
    /// attached, so the two can never both be true.
    /// </para>
    /// </summary>
    public string? QaShotsWaiver { get; set; }

    /// <summary>
    /// When <see cref="QaShotsWaiver"/> was recorded. Compared against the ticket's last backward
    /// move, so a waiver written on an earlier QA pass does not excuse a later one — the work may
    /// have grown a UI since.
    /// </summary>
    public DateTime? QaShotsWaiverAt { get; set; }

    /// <summary>
    /// What the linked issue looked like when the plan was made (captured on the way out of
    /// speculation, JSON — see IssueSnapshotService). Later phases diff the live issue against this
    /// to answer the only question about it they actually have: "has this moved under me since?".
    /// Null when the ticket has no link, or has not been speculated yet.
    /// </summary>
    public string? IssueSnapshot { get; set; }

    /// <summary>When <see cref="IssueSnapshot"/> was taken.</summary>
    public DateTime? IssueSnapshotAt { get; set; }

    /// <summary>Lower sorts first within a board column.</summary>
    public double BoardOrder { get; set; }

    /// <summary>
    /// Which band this ticket is claimed from. The heartbeat takes the highest band that has
    /// anything workable in it, and only then asks its usual question — most-progressed first — of
    /// the tickets inside that band. So a ticket one step off the starting line at
    /// <see cref="TicketPriority.High"/> is picked up ahead of one halfway to Done at
    /// <see cref="TicketPriority.Normal"/>, while the finish-what-you-started rule survives intact
    /// within each band rather than being replaced by this.
    /// <para>
    /// The human's call, like the review gates and <see cref="SkipQaTesting"/>: there is no MCP tool
    /// that sets it, so a worker can never move its own ticket up the queue.
    /// </para>
    /// </summary>
    public TicketPriority Priority { get; set; } = TicketPriority.Normal;

    /// <summary>
    /// Require a human to approve the speculation before implementation starts (the NeedsApproval
    /// gate). Off by default: the pipeline passes straight from Speculating to NeedsImplementation
    /// unless this ticket is explicitly flagged as wanting the review.
    /// </summary>
    public bool RequiresSpeculationReview { get; set; }

    /// <summary>
    /// Require a human to review the implementation before QA runs (the NeedsImplementationReview
    /// gate). Off by default: the pipeline passes straight from Implementing to NeedsQa unless set.
    /// Note this is NOT the final NeedsReview sign-off, which is never skipped.
    /// </summary>
    public bool RequiresImplementationReview { get; set; }

    /// <summary>
    /// A discovery's route-approval gate (<see cref="TicketPhase.NeedsRouteApproval"/>): the owner
    /// reads, and may edit, the route Chart wrote before a scout walks it. Off by default, defaulted
    /// from the project's <c>discovery.reviewRoute</c> when the ticket is filed. Meaningless on any
    /// other track. Like the other gates, the human's call: no MCP tool sets it.
    /// </summary>
    public bool RequiresRouteReview { get; set; }

    /// <summary>
    /// The Recon suggestion a discovery was filed from (docs/recon-tab-plan.md, "Scout this"):
    /// <c>gap:&lt;area&gt;[:&lt;role&gt;:&lt;width&gt;]</c>, <c>changed:&lt;area&gt;</c> or
    /// <c>rerun:&lt;discovery id&gt;</c>. It hides that suggestion while the discovery is open, and a
    /// rerun's results count toward the direction it reran. Set only by the REST create route, from
    /// the owner's form; no MCP tool takes it or shows it, and nothing changes it after filing.
    /// </summary>
    public string? ReconFrom { get; set; }

    /// <summary>
    /// The Recon draft a discovery's direction was picked from (<see cref="ReconDraft"/>), when it was.
    /// Set only by the REST create route, like <see cref="ReconFrom"/>.
    /// </summary>
    public int? ReconDraftId { get; set; }

    /// <summary>
    /// Where a discovery's direction came from, worked out by the create route when it is filed:
    /// <c>draft</c> (a drafted candidate as it was), <c>draft-edited</c> (one the owner changed),
    /// <c>rerun</c> (a past direction offered again, word for word) or <c>owner</c> (written by the
    /// owner, the default for every discovery filed any other way). Recon's yield is cut by it, which
    /// is what says whether drafting pays (docs/recon-tab-plan.md, "Drafted directions").
    /// </summary>
    public string? DirectionSource { get; set; }

    /// <summary>
    /// Run QA as a code review only — no app, no browser, no QA checklist. For work small or
    /// mechanical enough that standing a stack up to click through it costs more than it proves.
    /// Off by default, so an untouched ticket behaves exactly as it always has.
    /// <para>
    /// Deliberately NOT one of the review gates above. Those bypass a whole phase (see
    /// PhaseMachine.GateSkips); this one removes the second half of a phase that still runs. QA
    /// always reads the diff — that part is never skipped, and is the reason this is safe to turn on.
    /// </para>
    /// <para>
    /// What it switches off is otherwise unwritten behaviour: no skill file asks a phase to author
    /// QA items, but speculation and QA both do it anyway (the heartbeat prompt lists the tool, and
    /// an empty checklist invites filling). Prose asking them to stop would be no more reliable than
    /// the prose that never asked them to start, so add_qa_items itself refuses on a flagged ticket.
    /// The dashboard's own endpoint does not: the human who set the flag is entitled to overrule it
    /// by hand, and the flag still wins at test time.
    /// </para>
    /// </summary>
    public bool SkipQaTesting { get; set; }

    /// <summary>
    /// Resources this ticket's testing needs whatever its branch changes, comma-separated and named
    /// as the project's <c>resourcePaths</c> names them (<c>android:emulator</c>). Only those are
    /// accepted: a resource every run of a phase takes needs no asking for.
    /// <para>
    /// The paths answer "does this change need the device"; this answers "does this ticket's proof".
    /// A layout check whose acceptance criteria ask for screenshots inside a phone app changes no
    /// file of the app, so by its paths it never gets the emulator, and its QA run can only block.
    /// It happened twice in one plan before this existed. Set by whoever writes the acceptance
    /// criteria - the owner, or the steward filing or amending its own ticket - and never by a
    /// worker: a run that could ask for a lease mid-run would be choosing what it waits on.
    /// </para>
    /// </summary>
    public string? NeedsResources { get; set; }

    /// <summary>The names in <see cref="NeedsResources"/>.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public IReadOnlyList<string> Needs => ParseNeeds(NeedsResources);

    public static IReadOnlyList<string> ParseNeeds(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? Array.Empty<string>()
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>
    /// A slice's walk-through, filed by the board once every other outcome of the slice is done
    /// (docs/slice-branches.md, section 7). It changes no code: it is tested on the base branch
    /// as it stands, by a QA run that drives the slice's story end to end and captures each step.
    /// A pass goes to NeedsReview, where the next steward run closes it and calls Z1 done; a step
    /// that fails blocks it with the step, because there is no code of its own to send back.
    /// Set at creation, never by a tool.
    /// </summary>
    public bool Walkthrough { get; set; }

    /// <summary>
    /// A slice's catch-up (docs/slice-branches.md, "Keeping up with the base"): the branch this
    /// ticket merges into its slice's branch, because the board's own catch-up merge of it conflicted
    /// past the project's resolver, or merged clean and failed the sync checks. Filed by the board,
    /// on the slice (<see cref="PlanUnit"/>), so it forks from the slice's branch like any of its
    /// tickets. Its work is one real merge commit - <c>git merge --no-ff</c> of this branch, resolved
    /// - and that commit is the point: squashed or rebased it is a plain commit, the slice never
    /// records that it has this branch, and the next catch-up conflicts on the same lines. So nothing
    /// that rewrites a ticket's branch runs on one: the worker's start rebase, squash and hand-off
    /// rebase, the board's rebase and force push. Set at creation, never by a tool.
    /// </summary>
    public string? CatchUpFrom { get; set; }

    /// <summary>Whether this is a slice's catch-up (<see cref="CatchUpFrom"/>).</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool IsCatchUp => !string.IsNullOrWhiteSpace(CatchUpFrom);

    /// <summary>
    /// Hand this ticket to refinement without waiting for an independent Classroom analysis of it.
    /// <para>
    /// By default a delivery ticket in NeedsRefinement is not claimed until an analysis of its
    /// current commit exists, and refinement then has to rule on every risk and coverage gap that
    /// analysis raised (see <see cref="GateFinding"/>). The analysis reads the change from the
    /// system's side rather than from the plan's - one ticket passed QA and refinement with a
    /// picker and a saved group filtering accounts two different ways, and only the analysis
    /// noticed. It costs one analysis run per trip through refinement, which on a small ticket is
    /// time not worth spending; this is how a ticket says so.
    /// </para>
    /// <para>
    /// The human's call, set from the project's default when the ticket is created and editable
    /// afterwards. There is no MCP tool for it: it removes a check on the pipeline's own work.
    /// </para>
    /// </summary>
    public bool SkipClassroomAnalysis { get; set; }

    /// <summary>
    /// The analysis this ticket's current refinement pass was handed, when it was handed one. Set
    /// at the claim into Refining and read by the hand-off rule: every <see cref="GateFinding"/> of
    /// this analysis must be ruled on before the ticket may go to NeedsReview. Null when the pass
    /// ran without one - skipped, or the analysis could not be written.
    /// </summary>
    public int? GateAnalysisId { get; set; }

    /// <summary>
    /// Send the next implementation straight back to <see cref="TicketPhase.NeedsReview"/> instead of
    /// round-tripping it through QA and refinement — the "short loop" a reviewer asks for when the
    /// change they want is small enough that a full cycle costs more than it proves.
    /// <para>
    /// Set only by the review gate's change-request composer, and cleared the moment the ticket lands
    /// back on NeedsReview, so it is one trip and never a standing setting. Deliberately not offered
    /// to workers: it removes the two phases that exist to check their work, which makes it exactly
    /// the decision a worker should not be making about its own output.
    /// </para>
    /// <para>
    /// It is a routing flag, not a transition. The worker still hands off to
    /// NeedsImplementationReview exactly as it always does and never learns which way it was sent —
    /// the same shape as the optional review gates above (see PhaseMachine.GateSkips), for the same
    /// reason: a hand-off whose target depends on a flag is a hand-off a worker can get wrong.
    /// </para>
    /// </summary>
    public bool ShortLoopReview { get; set; }

    /// <summary>
    /// The owner's "re-run all of it": the next QA pass may carry no expired pass over (see
    /// <see cref="QaItem.CarriedOverAt"/>) and must drive every item again.
    /// <para>
    /// Set from the review gate's change request, or by hand from the drawer while the rework is on
    /// its way, and spent the moment QA hands off cleanly - like the short loop, one trip and never a
    /// standing setting. Carrying over is a judgement that a diff cannot reach an item, and this is
    /// the owner saying that, this time, they do not want that judgement made.
    /// </para>
    /// </summary>
    public bool FullQaRequired { get; set; }

    /// <summary>
    /// Who filed this ticket, when it was not a person: <see cref="TransitionActor.Steward"/> for
    /// one a steward wrote from the plan. Null for everything a person filed, and for every ticket
    /// from before this was recorded.
    /// </summary>
    public TransitionActor? CreatedBy { get; set; }

    /// <summary>
    /// Where this ticket came from, as attribution counts it (docs/intake-plan.md, section 6).
    /// Written once at filing by <see cref="TicketOrigin.Of"/> and never changed; no tool writes it.
    /// </summary>
    public TicketOriginKind Origin { get; set; } = TicketOriginKind.Owner;

    /// <summary>
    /// The ticket whose run noticed this one in passing (a defect a reflection filed), or the
    /// discovery that proposed it. What makes its origin <see cref="TicketOriginKind.FoundInRun"/>.
    /// Null on tickets found in a run before this was recorded: their origin was backfilled from
    /// the text the reflection writes, and the number was not.
    /// </summary>
    public int? FoundOn { get; set; }

    /// <summary>The Done ticket whose problem came back as this one, when it is a regression.</summary>
    public int? RegressionOf { get; set; }

    /// <summary>
    /// Set only on a ticket intake filed: the channel it came in on (<see cref="IntakeChannels"/>)
    /// and the <c>IntakeIssue</c> it stands for. Null on everything else.
    /// </summary>
    public string? IntakeChannel { get; set; }
    public int? IntakeIssueId { get; set; }

    /// <summary>
    /// The unit of the project's plan this ticket delivers part of, by number, and which of its
    /// outcomes (<see cref="PlanOutcomes"/>, comma-separated ids). Set when a steward files a
    /// ticket against the plan, and what lets "how far is this unit" be counted off the board
    /// rather than read back out of each ticket's description.
    /// </summary>
    public int? PlanUnit { get; set; }

    /// <summary>
    /// The Discovery ticket this one was filed from, when the owner approved one of its proposals
    /// (docs/discovery-track-plan.md). Written only by the discovery's Complete, a REST route with
    /// no tool behind it.
    /// </summary>
    public int? DiscoveryId { get; set; }
    public string? PlanOutcomes { get; set; }

    /// <summary>
    /// The commit that landed this ticket's branch in its base, and when, on a project that merges
    /// locally (by the board or by a steward). Null on a pull-request or TFVC project, where the
    /// merge happens somewhere this machine does not watch, and on every ticket merged before this
    /// was recorded. What lets a unit report say which commits in its range are the unit's own.
    /// </summary>
    public string? MergeSha { get; set; }
    public DateTime? MergedAt { get; set; }

    /// <summary>
    /// This ticket's branch is in a pull request someone has reviewed, and these are the commits
    /// they last saw: the branch head per repo, in the shape <see cref="QaCommits"/> writes. Null
    /// when the ticket is not under review - which is every ticket until its owner opens a PR.
    /// <para>
    /// Before review the pipeline keeps a branch to one commit per repo, squashing and rebasing as
    /// it goes. Once someone has commented on a PR, rewriting what they read would lose their
    /// threads and turn every push into a force push, so a ticket under review works in rounds
    /// instead: the reviewed commits stay byte for byte, each round adds one commit on top per
    /// touched repo, a bounce inside the round amends that commit, and nothing rebases it. The
    /// worker reads this off the claim (data/worker.ps1, Compress-ReviewRound) and the prompt
    /// names it to the run.
    /// </para>
    /// <para>
    /// Set by the owner from the drawer (a REST route with no tool behind it), which records each
    /// repo's branch head or a point they name, and by a run classifying a send-back as found in
    /// PR review (classify_escape with PrReview), which records the build that was sent back - the
    /// commits the reviewer was looking at. Not the review track's <see cref="ReviewTarget"/>,
    /// which is someone else's branch read by this board; this is this ticket's own branch read by
    /// someone else. Cleared when the ticket is Done or merged.
    /// </para>
    /// </summary>
    public string? ReviewedOn { get; set; }

    /// <summary>When <see cref="ReviewedOn"/> was last set. Null when the ticket is not under review.</summary>
    public DateTime? ReviewedOnAt { get; set; }

    public bool UnderReview => !string.IsNullOrWhiteSpace(ReviewedOn);

    /// <summary>
    /// This ticket fixes a bug. When it lands, the board blames the lines its fix changed back to
    /// the tickets that wrote them (see <see cref="BugLink"/>). A field rather than a label because
    /// it drives what the board does, and labels are promised never to. The owner's call: no MCP
    /// tool sets it.
    /// </summary>
    public bool IsBug { get; set; }

    /// <summary>
    /// Why a Done ticket is done without a delivery: it was not a bug, the base already did it, it
    /// repeats another ticket, or it is no longer wanted. Null on every ticket closed by its work -
    /// merged, signed off, closed unchanged after QA proved it on the base - and on every ticket
    /// not Done. Cleared when a ticket is reopened.
    /// <para>
    /// Set only by <c>TicketService.CloseUnneededAsync</c>, which the owner reaches by a REST route
    /// and the steward through <c>steward_close_not_needed</c>. It replaces deleting such a ticket:
    /// a deleted ticket takes its transitions, runs and costs with it, so a bug the pipeline filed
    /// and then threw away would vanish from every count of how many it files and how many hold up.
    /// </para>
    /// </summary>
    public TicketResolution? Resolution { get; set; }

    /// <summary>The ticket this one repeats, when <see cref="Resolution"/> is <see cref="TicketResolution.Duplicate"/>.</summary>
    public int? DuplicateOf { get; set; }

    /// <summary>Set when Phase == Blocked.</summary>
    public string? BlockedReason { get; set; }

    /// <summary>
    /// The same block as a <see cref="BlockPayload"/>, when the worker asked in questions rather
    /// than in prose. Null for a hand-written block and for every ticket blocked before the
    /// structured form existed.
    /// <para>
    /// Strictly additive: <see cref="BlockedReason"/> above is rendered FROM this and remains the
    /// copy everything else reads. This one exists so the drawer can offer the answer as a choice,
    /// and losing it costs nothing but that.
    /// </para>
    /// </summary>
    public string? BlockedQuestionsJson { get; set; }

    /// <summary>Phase the ticket was in before it was blocked, to support unblock-to-prior.</summary>
    public TicketPhase? PhaseBeforeBlock { get; set; }

    /// <summary>
    /// Consecutive heartbeat work attempts that achieved nothing — the wedged-ticket circuit
    /// breaker. A fresh claim seeds it to 1; a resume increments it only when the previous run left
    /// no progress behind (see <see cref="HeartbeatProgressMark"/>), and resets it to 1 when the run
    /// did advance the ticket. Once it reaches the configured max the ticket is Blocked instead of
    /// resumed. A fresh claim into a new "-ing" phase reseeds it, so it never carries across phases.
    /// </summary>
    public int HeartbeatAttempts { get; set; }

    /// <summary>
    /// Fingerprint of the ticket's progress as of the last heartbeat claim: work items added and
    /// ticked off, QA items added and resolved, the implementation summary, the recorded branch.
    /// Comparing it on the next claim answers the only question the circuit breaker actually has —
    /// did the last run advance this ticket, or achieve nothing? Sitting in an "-ing" phase does not
    /// answer that on its own: a ticket bigger than one run ends every run still Implementing, and
    /// counting those as failures would block the ticket for making progress. NULL for a ticket that
    /// has never been claimed (and for one mid-phase when this was introduced).
    /// </summary>
    public string? HeartbeatProgressMark { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public List<WorkItem> WorkItems { get; set; } = new();
    public List<QaItem> QaItems { get; set; } = new();
    public List<Comment> Comments { get; set; } = new();
    public List<QaShot> QaShots { get; set; } = new();
    public List<GateFinding> GateFindings { get; set; } = new();
}

/// <summary>Where a <see cref="GateFinding"/> came from in the analysis document.</summary>
public enum GateFindingKind
{
    /// <summary>A <c>risk</c> callout: something the analysis believes is wrong or will go wrong.</summary>
    Risk,
    /// <summary>A requirement the coverage map says nothing in the change addresses.</summary>
    Gap,
    /// <summary>A requirement the coverage map says was only partly delivered.</summary>
    Partial,
}

/// <summary>What refinement concluded about one finding.</summary>
public enum GateRuling
{
    /// <summary>Real, and it goes back to implementation.</summary>
    Defect,
    /// <summary>
    /// Checked, and the claim does not hold: the code already handles it, or no requirement asks for
    /// it - with the evidence recorded. Not "real, but not this ticket's": that is
    /// <see cref="OwnerDecides"/>.
    /// </summary>
    NotADefect,
    /// <summary>
    /// Real, and whether this ticket answers it is a call only the owner can make - a scope line, an
    /// access rule, a product choice. The ticket blocks with the question, and the finding cannot be
    /// ruled anything else until the owner has answered (<see cref="GateFinding.OwnerAnsweredAt"/>).
    /// <para>
    /// It exists because the run that owns a ticket is the wrong judge of what its ticket may leave
    /// out. One ruled a real access gap "not this ticket's defect - flagging it for the reviewer",
    /// the flag sat in a ruling note nobody read before the pull request, and the reviewer found it
    /// there two days later. A flag is a question, and a question stops the ticket.
    /// </para>
    /// </summary>
    OwnerDecides,
}

/// <summary>
/// One thing an independent Classroom analysis raised that refinement must rule on.
/// <para>
/// Copied out of the analysis document at the claim, rather than read from it on demand, because a
/// ruling needs something stable to hang on: the document is a presentation format, and a finding
/// identified by its position in it would silently point at a different callout after a re-render.
/// </para>
/// </summary>
public class GateFinding
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    /// <summary>The analysis this came from. A new analysis means a new set of findings.</summary>
    public int AnalysisId { get; set; }

    public int Order { get; set; }
    public GateFindingKind Kind { get; set; }

    /// <summary>The callout's title, or the requirement line in the ticket's own words.</summary>
    public string Title { get; set; } = "";

    /// <summary>The callout's text, or the coverage map's evidence for the verdict.</summary>
    public string Text { get; set; } = "";

    public GateRuling? Ruling { get; set; }
    public string? RulingNote { get; set; }
    public DateTime? RuledAt { get; set; }

    /// <summary>
    /// When the owner answered the block an <see cref="GateRuling.OwnerDecides"/> ruling stopped the
    /// ticket with: stamped when a person (or the steward, in their place) takes the ticket out of
    /// Blocked. Until then the ruling stands and the only move a worker can make is the block; after
    /// it, refinement re-rules the finding on the owner's answer. Null for every other ruling.
    /// </summary>
    public DateTime? OwnerAnsweredAt { get; set; }
}

/// <summary>
/// A "QA shot": one screenshot of the completed work plus a short caption, captured by the QA
/// phase. A ticket keeps at most 3, rewritten each QA run, so a reviewer can eyeball what was
/// verified at a glance. The image bytes live on disk (data/qa-shots/&lt;ticketId&gt;/); only the
/// filename + caption are stored here.
/// </summary>
public class QaShot
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    /// <summary>0-based slot (0..2) — also the display order.</summary>
    public int Order { get; set; }
    /// <summary>Two sentences max describing what the screenshot shows.</summary>
    public string Caption { get; set; } = "";
    /// <summary>Filename (not a full path) under data/qa-shots/&lt;ticketId&gt;/, e.g. "0.png".</summary>
    public string ImageFile { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When capture retention deleted this shot's file (docs/capture-retention.md). The row stays,
    /// so the drawer can say "removed on" in its place rather than show a broken image. Null while
    /// the file is kept.
    /// </summary>
    public DateTime? PrunedAt { get; set; }

    // The part of the screenshot that proves the caption, in the image's own pixels. Optional: a
    // full-page shot of a small change leaves the reader hunting, and QA is the one phase that knows
    // where to look. A walkthrough zooms to it; all four are set together or not at all.
    public int? FocusX { get; set; }
    public int? FocusY { get; set; }
    public int? FocusW { get; set; }
    public int? FocusH { get; set; }

    public Whetstone.Services.ImageRect? Focus() =>
        FocusX is int x && FocusY is int y && FocusW is int w && FocusH is int h ? new(x, y, w, h) : null;

    public void SetFocus(Whetstone.Services.ImageRect? r) =>
        (FocusX, FocusY, FocusW, FocusH) = ((int?)r?.X, (int?)r?.Y, (int?)r?.W, (int?)r?.H);
}

/// <summary>A unit of implementation work — produced locally by speculate/approval (replaces the tracker's own checklist field).</summary>
public class WorkItem
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    public string Text { get; set; } = "";
    public bool Done { get; set; }
    public int Order { get; set; }

    /// <summary>
    /// How this item relates to what the ticket asked for, as speculation classified it. An open
    /// <see cref="WorkItemScope.Expansion"/> item holds the ticket at NeedsApproval whatever
    /// <see cref="Ticket.RequiresSpeculationReview"/> says — see <see cref="WorkItemScopes"/>.
    /// </summary>
    public WorkItemScope Scope { get; set; } = WorkItemScope.Required;

    /// <summary>
    /// When the implement phase said it was picking this item up — the ticket's one in-flight item.
    /// <para>
    /// Deliberately an invariant rather than a free field: starting an item clears it on every
    /// sibling, and finishing one clears its own, so a ticket has at most one item with a
    /// <c>StartedAt</c> and that item is never <see cref="Done"/>. Reading it is therefore just
    /// "which item is being worked right now", with no arithmetic over the list.
    /// </para>
    /// <para>
    /// It records intent, not truth: a run killed mid-item leaves it set forever, because nothing
    /// runs afterwards to clear it. The UI is what makes that harmless — it only draws the working
    /// marker while a live agent actually holds the ticket, so a stale flag simply stops being
    /// rendered rather than claiming work nobody is doing.
    /// </para>
    /// </summary>
    public DateTime? StartedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A QA test item — produced/verified locally (replaces the tracker's own test-case field).</summary>
public class QaItem
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    public string Text { get; set; } = "";
    public QaStatus Status { get; set; } = QaStatus.Todo;
    /// <summary>Reason for a Failed/Blocked outcome.</summary>
    public string? Note { get; set; }
    public int Order { get; set; }

    /// <summary>
    /// When the QA phase said it was testing this item — the ticket's one in-flight test. Same
    /// single-slot invariant as <see cref="WorkItem.StartedAt"/>: starting one clears every sibling,
    /// recording an outcome clears its own, and the UI only draws it while a live agent holds the
    /// ticket so a run that died mid-test leaves nothing claiming to be under way.
    /// <para>
    /// It matters more here than on the work items. A QA item reads <see cref="QaStatus.Todo"/>
    /// both before anyone looks at it and while it is being tested, so without this a run halfway
    /// through fourteen items is indistinguishable from one that has not started.
    /// </para>
    /// </summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>
    /// When the current <see cref="Status"/> was recorded — the age of this item's evidence.
    /// <para>
    /// A status on its own says what QA concluded, but not what it concluded it ABOUT. A ticket that
    /// bounces back for rework returns with different code, and a Passed from before that bounce is
    /// a verdict on a version that no longer exists. Compared against the ticket's last backward
    /// move (see HandoffRequirements), this is what tells those apart, so a pass expires at the
    /// bounce instead of being carried forward by a run with no way to know it was stale.
    /// </para>
    /// <para>
    /// The outcome and its note are deliberately NOT cleared when that happens. Expiry is derived
    /// rather than destructive: the board keeps showing what the last pass proved and when — exactly
    /// the context a re-test wants — while the pipeline stops counting it as verification. NULL for
    /// a Todo item, and for every item recorded before this column existed; an unknown age reads as
    /// stale, which is the safe direction.
    /// </para>
    /// </summary>
    public DateTime? VerifiedAt { get; set; }

    /// <summary>
    /// This item passed by reading the code rather than by driving the app — "the file this guards
    /// is untouched since the run that already passed it", not "I ran it and watched it work".
    /// <para>
    /// Sometimes that is the honest and correct answer: an import path nothing in the diff reaches,
    /// a guard settled by the query plan. But it is a materially weaker claim than an executed test,
    /// and it is the claim that let a regression through on a real ticket — the run wrote its reasoning
    /// in the note, the note was prose, and a green item is a green item. So the two are recorded as
    /// different things rather than left for a reader to catch in the wording.
    /// </para>
    /// <para>
    /// Not refused at the hand-off, on purpose. Making it fatal would buy nothing except runs that
    /// stop admitting it; making it visible costs nothing and puts the choice in front of the human
    /// signing the ticket off. Cleared whenever the item is re-tested, like <see cref="VerifiedAt"/>.
    /// </para>
    /// </summary>
    public bool PassedByInspection { get; set; }

    /// <summary>
    /// Who this item has to be driven as: the role and how they stand to the data - "a Trustee signer
    /// from an organization other than the one that created the agreement", not a login. Null for an
    /// item where it makes no difference who drives it.
    /// <para>
    /// Written when the item is, by the phase that knows who the feature is for, because QA otherwise
    /// drives everything as whichever login is to hand. One QA pass played every signer on a ticket by
    /// pointing their sessions at the admin's email; the admin belonged to the organization that owned
    /// every agreement, so the one case the feature was for - a signer from somewhere else - was never
    /// run, and the reviewer found it broken.
    /// </para>
    /// </summary>
    public string? Persona { get; set; }

    /// <summary>
    /// Who QA actually drove the Passed as, in its own words: the login, and what makes it the
    /// <see cref="Persona"/> - its organization, its roles, its own session rather than one pointed at
    /// it. Required for a driven pass of an item with a persona; a pass driven as a stand-in is refused,
    /// since it is a pass for somebody else. Cleared with the outcome, like <see cref="VerifiedOn"/>.
    /// </summary>
    public string? DrivenAs { get; set; }

    /// <summary>
    /// The build this item's pass was taken on: the ticket's branch head in each repo it had touched
    /// when the Passed was recorded (see <see cref="QaCommits"/> for the shape). Null for anything not
    /// Passed, and for a pass recorded where no branch could be read.
    /// <para>
    /// It is what a carry-over is measured from, so a carry-over leaves it alone: a chain of them is
    /// always measured from the build that was actually driven, never from the last ruling that it
    /// did not need to be.
    /// </para>
    /// </summary>
    public string? VerifiedOn { get; set; }

    /// <summary>
    /// When QA ruled, after a rework, that this item's expired pass still holds because the rework's
    /// diff cannot reach its path - instead of driving it again. Null when it was not carried over.
    /// <para>
    /// A third verdict beside a fresh pass and <see cref="PassedByInspection"/>, and narrower than
    /// both: it claims nothing about the item except that the code it runs through is byte-for-byte
    /// the code that was driven on <see cref="VerifiedOn"/>. It counts as verified for the hand-off
    /// (see HandoffRequirements.IsVerified) for as long as no later rework expires it; refinement
    /// audits each one against the diff its note names, and expires the ones that do not hold.
    /// </para>
    /// </summary>
    public DateTime? CarriedOverAt { get; set; }

    /// <summary>The carry-over's reasoning: the diff it read, and why that diff cannot reach this item.</summary>
    public string? CarryOverNote { get; set; }

    /// <summary>
    /// When refinement ruled this item's pass does not hold - a carry-over whose diff does reach it,
    /// a by-inspection argument that does not convince - and that QA has to drive it again. Null
    /// otherwise. Cleared only by a re-run: an expired item cannot be carried over again, and the
    /// ticket cannot leave refinement while one stands.
    /// </summary>
    public DateTime? ExpiredAt { get; set; }

    /// <summary>Why refinement expired it, for the QA run that re-drives it.</summary>
    public string? ExpiryNote { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// The commits a QA pass was verified on, written to <see cref="QaItem.VerifiedOn"/>. A project of
/// one repo stores the bare sha; a project of several stores <c>dir@sha</c> per touched repo, comma
/// separated, in config order - readable as it stands in a prompt, which is where it is mostly read.
/// </summary>
public static class QaCommits
{
    public static string? Format(IReadOnlyList<(string Dir, string Sha)> heads)
    {
        var parts = heads.Where(h => !string.IsNullOrWhiteSpace(h.Sha))
            .Select(h => string.IsNullOrEmpty(h.Dir) ? h.Sha.Trim() : $"{h.Dir}@{h.Sha.Trim()}")
            .ToList();
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    public static IReadOnlyList<(string Dir, string Sha)> Parse(string? verifiedOn) =>
        string.IsNullOrWhiteSpace(verifiedOn)
            ? Array.Empty<(string, string)>()
            : verifiedOn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => p.LastIndexOf('@') is var at and > 0 ? (p[..at], p[(at + 1)..]) : ("", p))
                .ToList();

    /// <summary>A sha as a note may name it: the first seven characters git prints by default.</summary>
    public static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}

/// <summary>A local progress note on a ticket (replaces tracker comments — the async channel).</summary>
public class Comment
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    public AuthorKind Author { get; set; } = AuthorKind.Claude;
    public string Body { get; set; } = "";
    /// <summary>Phase the ticket was in when this note was written (for context in the timeline).</summary>
    public TicketPhase? Phase { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When this note was first injected into a worker's prompt. Recorded for the human's benefit
    /// only — the drawer says "delivered" rather than leaving them guessing whether anyone saw it —
    /// and never used to decide what to deliver. <see cref="AcknowledgedAt"/> is what does that.
    /// </summary>
    public DateTime? DeliveredAt { get; set; }

    /// <summary>
    /// When a worker said what it did about this note, or null while it is still outstanding.
    /// <para>
    /// Only <see cref="AuthorKind.Human"/> notes ever carry this. It is the whole difference between
    /// a progress note and a directive: an unacknowledged human note is re-delivered to every run
    /// that claims the ticket and REFUSES the phase's hand-off (see HandoffRequirements), so a note
    /// left at the review gate cannot be quietly worked past. Delivery alone was never enough —
    /// a prompt a run has read is not a prompt a run has acted on, and nothing downstream could tell
    /// those apart.
    /// </para>
    /// </summary>
    public DateTime? AcknowledgedAt { get; set; }

    /// <summary>
    /// What the worker said it did about this note, written through acknowledge_note. Kept on the
    /// note rather than posted as a reply comment so the answer renders under the question it
    /// answers — a timeline where the two are eleven entries apart is how the pipeline lost track of
    /// this kind of exchange in the first place.
    /// </summary>
    public string? Acknowledgement { get; set; }

    /// <summary>Files the author attached — screenshots, log dumps, sample payloads.</summary>
    public List<NoteAttachment> Attachments { get; set; } = new();
}

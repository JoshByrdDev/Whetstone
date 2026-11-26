namespace Whetstone.Models;

/// <summary>Where a dependency came from.</summary>
public enum DependencyOrigin
{
    /// <summary>
    /// Derived from a blocking link in the project's external tracker, and refreshed from it.
    /// <para>
    /// Stored as its ordinal (0), which is why this member kept its position when it was renamed
    /// from <c>Jira</c>: every row written before this system had a second tracker still reads back
    /// as exactly what it was.
    /// </para>
    /// </summary>
    Tracker,
    /// <summary>Added here by a person, because the block was discovered while working.</summary>
    Local,
    /// <summary>
    /// Added by the board when a run files a bug it found on another open ticket of the same base
    /// (<see cref="TicketDependencyService.HoldForFinderAsync"/>): the bug waits for its finder to
    /// merge. A person can switch it off or delete it like a local row, and adding the reverse order
    /// switches it off for them.
    /// </summary>
    FoundOn,
}

/// <summary>
/// One thing a ticket is waiting on.
/// <para>
/// The tracker is the live source for the links it knows about, so a block removed there disappears
/// here on the next refresh. What it must never do is overrule a person: a dependency discovered
/// while actually doing the work is real whether or not anyone recorded it upstream, and a block the
/// human has judged irrelevant stays gone. That is what <see cref="Override"/> is - set either way
/// it pins the answer and refresh leaves the row alone.
/// </para>
/// </summary>
public class TicketDependency
{
    public int Id { get; set; }

    /// <summary>The ticket that is blocked.</summary>
    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    /// <summary>
    /// The blocker as an external issue key. Deliberately NOT resolved to a local ticket id at write
    /// time: the local ticket may not exist yet, and when someone creates it later the dependency
    /// should start pointing at it without anyone having to go back and fix the row.
    /// </summary>
    public string? BlockerIssueKey { get; set; }

    /// <summary>The blocker as a local ticket, for a dependency between two unlinked tickets.</summary>
    public int? BlockerTicketId { get; set; }

    public DependencyOrigin Origin { get; set; } = DependencyOrigin.Tracker;

    /// <summary>
    /// The human's verdict, which outranks the tracker. Null means "follow the tracker"; true means
    /// this blocks regardless of what the tracker says; false means it does not, regardless. A row
    /// with an override is never removed or altered by a refresh.
    /// </summary>
    public bool? Override { get; set; }

    /// <summary>Why a person added or suppressed this, when they said.</summary>
    public string? Note { get; set; }

    /// <summary>
    /// Last-known status of an external blocker - one with no local ticket of its own. The category
    /// (an <c>IssueStatusCategory</c> name) is what decides satisfaction; the name is for display.
    /// Both are resolved by the tracker as it discovers the link, so keeping them costs no extra call.
    /// <para>
    /// Rows written before the trackers were abstracted hold Jira's own category keys here
    /// ("new" / "indeterminate" / "done"). Nothing needs migrating: the only test ever applied is
    /// case-insensitive equality with "done", which both vocabularies answer identically.
    /// </para>
    /// </summary>
    public string? BlockerStatus { get; set; }
    public string? BlockerStatusCategory { get; set; }

    public DateTime? RefreshedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A claim on something only one worker at a time may use.
/// <para>
/// The thing that actually caps how many workers can run is not the process model - it is
/// contention. QA brings the stack up on fixed ports against one database, so two QA runs in a
/// project cannot both be right no matter how cleanly their worktrees are separated. A lease is
/// taken in the same transaction as the phase claim, so a ticket is never locked for work it then
/// cannot do.
/// </para>
/// <para>
/// The concurrency limiter for the whole fleet falls out of this for free: a resource named
/// <c>claude:slot</c> with a capacity of N, required by every phase, IS an N-worker cap. Nothing
/// declares it yet - it is here so that when it is wanted, it is configuration rather than code.
/// </para>
/// </summary>
public class ResourceLease
{
    public int Id { get; set; }

    /// <summary>Fully-qualified resource name - <c>myproject:app-stack</c>, or a bare global like <c>claude:slot</c>.</summary>
    public string ResourceKey { get; set; } = "";

    /// <summary>
    /// Which of the resource's capacity slots this lease holds (0-based). Exists so the database can
    /// enforce the limit with a unique index rather than trusting every caller to count correctly -
    /// the whole point of a lease is that it holds under concurrency.
    /// </summary>
    public int Slot { get; set; }

    /// <summary>The ticket the lease was taken for, which is also how it is released.</summary>
    public int TicketId { get; set; }

    /// <summary>
    /// Set when a PERSON holds this, not a ticket's run - the dashboard's start/stop control taking
    /// the QA stack so the human poking at localhost:8080 and a QA agent cannot both have it.
    /// <para>
    /// Null for every worker lease, which is what keeps the two kinds apart everywhere it matters:
    /// <see cref="ResourceLeaseService.ReleaseAllAsync"/> wipes worker leases when the orchestrator
    /// restarts, on the reasoning that a fresh orchestrator has no workers - reasoning that says
    /// nothing about a person, whose stack is still up and still theirs across that restart.
    /// <see cref="TicketId"/> is 0 for these; there is no ticket to point at.
    /// </para>
    /// </summary>
    public string? HolderLabel { get; set; }

    /// <summary>Skill the holder is running, for display - "who has the QA stack right now".</summary>
    public string? Skill { get; set; }

    public DateTime AcquiredAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When this lease stops counting even if nobody released it. A worker that is killed, or an
    /// orchestrator that dies mid-cycle, must not hold the QA stack forever - so every lease has an
    /// expiry a comfortable margin past the worker timeout, and a claim sweeps the dead ones first.
    /// </summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary>Set when the lease was given back. Null means held.</summary>
    public DateTime? ReleasedAt { get; set; }

    /// <summary>Why it ended - released normally, or reclaimed after expiry.</summary>
    public string? ReleaseReason { get; set; }
}

/// <summary>Who caused a phase to change.</summary>
public enum TransitionActor
{
    /// <summary>A person, through the board UI or the REST API.</summary>
    Human,
    /// <summary>A heartbeat worker, through the <c>tickets</c> MCP server.</summary>
    Worker,
    /// <summary>The dashboard itself — the claim lock, a skipped review gate, the wedged-ticket breaker.</summary>
    System,
    /// <summary>
    /// The project's steward, acting for the owner within the mode the owner set. Not held to a
    /// worker's hand-off requirements, because the moves it makes are the owner's moves; what it
    /// may do at all is decided before it gets here, by the steward's own policy.
    /// </summary>
    Steward,
}

/// <summary>
/// One phase change, recorded as data rather than prose.
/// <para>
/// Every transition already leaves a System comment behind, which is the right thing for a human
/// reading a ticket's story and the wrong thing for counting: answering "how often does QA send work
/// back?" against comment text means parsing sentences that were written to be read, not queried.
/// This table is the queryable half. It is written by <c>TicketService.TransitionAsync</c>, the one
/// funnel every phase change already goes through, so it cannot drift from what actually happened —
/// including the second hop when a review gate is auto-skipped, which recurses through the same
/// method and so lands here as its own row.
/// </para>
/// </summary>
public class PhaseTransition
{
    public int Id { get; set; }

    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    /// <summary>
    /// Denormalised from the ticket so per-project metrics never need a join — and so a transition
    /// stays attributable to the project it happened under even if the ticket is later moved.
    /// </summary>
    public string ProjectKey { get; set; } = "";

    /// <summary>
    /// Denormalised from the ticket for the same reason <see cref="ProjectKey"/> is, and needed for
    /// a reason that only looks cosmetic: both tracks pass through
    /// <see cref="TicketPhase.NeedsReview"/>, and the Review track's re-review loop leaves it
    /// backwards. Grouped by <see cref="From"/> alone, those rows would inflate the delivery
    /// pipeline's bounce rate with a number that means "the author pushed a fix" — an interesting
    /// figure, and not the one that gauge is reporting.
    /// </summary>
    public TicketTrack Track { get; set; } = TicketTrack.Delivery;

    public TicketPhase From { get; set; }
    public TicketPhase To { get; set; }

    public TransitionActor Actor { get; set; } = TransitionActor.System;

    /// <summary>The reason given for the move, when one was.</summary>
    public string? Reason { get; set; }

    /// <summary>
    /// True when this move went <b>backwards</b> along the pipeline — QA failing, refinement finding
    /// gaps, a reviewer asking for changes. Stored rather than derived on read because it is the
    /// number the whole table exists to produce, and computing it at write time means the definition
    /// lives in exactly one place (<see cref="Persistence.PhaseMachine.IsBackward"/>). Blocked edges
    /// are not backward moves — being blocked is its own outcome, not rework.
    /// </summary>
    public bool Backward { get; set; }

    /// <summary>
    /// True for rows reconstructed from the System comments that predate this table, rather than
    /// written as the move happened. Their <see cref="Actor"/> is a placeholder — the old comments
    /// never recorded who moved the ticket — so anything counting by actor must exclude them. The
    /// phases and timings are real, which is what the bounce rate needs.
    /// </summary>
    public bool Backfilled { get; set; }

    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>How a heartbeat worker run ended.</summary>
public enum CycleOutcome
{
    /// <summary>The worker returned a result — whatever it decided to do with the ticket.</summary>
    Completed,
    /// <summary>The watchdog killed it at the configured worker timeout.</summary>
    Timeout,
    /// <summary>It stopped without a result before the timeout (a crash, or a reported error).</summary>
    Error,
}

/// <summary>
/// One heartbeat worker run: what it worked, how long it took, and what it spent.
/// <para>
/// The <c>claude -p</c> stream already ends with a <c>result</c> event carrying duration, turn count
/// and token usage; until now the heartbeat read the summary text off it and dropped the rest, so
/// nothing in the system could answer what a ticket costs or which phase burns the budget. Note what
/// is deliberately NOT here: a dollar figure. This runs on a Max subscription with no per-call
/// billing, so the scarce resource is rate-limit headroom measured in tokens, and a cost column
/// would be a number nobody is charged.
/// </para>
/// </summary>
public class CycleRun
{
    public int Id { get; set; }

    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    public string ProjectKey { get; set; } = "";

    /// <summary>
    /// Which pipeline this run belonged to. Denormalised like <see cref="ProjectKey"/>, so the cost
    /// and duration medians can be read per track — a peer-review pass and a QA pass are different
    /// work with different shapes, and averaging them together describes neither.
    /// </summary>
    public TicketTrack Track { get; set; } = TicketTrack.Delivery;

    /// <summary>The "-ing" phase the worker ran in.</summary>
    public TicketPhase Phase { get; set; }

    /// <summary>Skill the worker executed (speculate / implement / qa-test / refine / review-pr).</summary>
    public string Skill { get; set; } = "";

    /// <summary>True when this run resumed an already in-progress ticket rather than claiming a fresh one.</summary>
    public bool Resumed { get; set; }

    /// <summary>Model the worker ran under, so a later model change is visible in the numbers.</summary>
    public string? Model { get; set; }

    public DateTime StartedAt { get; set; }
    public DateTime EndedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Wall-clock seconds for the whole cycle — including worktree preparation, which on a project
    /// with an <c>npm ci</c> setup step is minutes of real time that the model's own duration does
    /// not see. This is the number that decides how many tickets a day the loop can finish.
    /// </summary>
    public double DurationSeconds { get; set; }

    /// <summary>The model's own reported duration, when the run produced a result. Null otherwise.</summary>
    public double? ApiDurationSeconds { get; set; }

    public int? NumTurns { get; set; }

    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    /// <summary>Tokens served from the prompt cache — cheap against the rate limit, so counted apart.</summary>
    public int? CacheReadTokens { get; set; }
    public int? CacheCreationTokens { get; set; }

    /// <summary>
    /// The largest prompt any one turn of the main conversation was sent. A run's cache-read total
    /// is roughly turns times the average of this, so the two together say whether a costly run
    /// was long or fat - which are fixed in different places.
    /// </summary>
    public int? PeakContextTokens { get; set; }

    /// <summary>
    /// The context window the run's model had, as its CLI reported it - what
    /// <see cref="PeakContextTokens"/> is measured against. Null for a provider that does not say;
    /// the board then shows the peak alone rather than a share of a guessed window.
    /// </summary>
    public int? ContextWindowTokens { get; set; }

    /// <summary>
    /// How many times the CLI compacted the conversation to fit its window. A run's peak can look
    /// ordinary after one, so this is what says the run actually ran out of room. Null when the
    /// provider has no such event to count.
    /// </summary>
    public int? Compactions { get; set; }

    /// <summary>Characters every tool call handed back, in all. Text only; images are counted per result.</summary>
    public int? ToolResultChars { get; set; }

    /// <summary>
    /// The handful of tool results that were biggest, as JSON (<see cref="Services.MetricsService.ToolResultSize"/>).
    /// A result enters the conversation once and is re-read on every later turn, so these name
    /// what to trim. Null for a provider whose stream does not report results.
    /// </summary>
    public string? LargestToolResultsJson { get; set; }

    /// <summary>Ticket-mutating tool calls the worker made — the crude "did this run do anything" signal.</summary>
    public int Mutations { get; set; }

    public CycleOutcome Outcome { get; set; } = CycleOutcome.Completed;

    /// <summary>
    /// The phase the ticket sat in once the run was over, filled in by the dashboard rather than
    /// reported by the worker. Together with <see cref="Phase"/> it makes "did this run hand the
    /// ticket on, leave it where it was, or send it backwards?" a single-row question instead of a
    /// join against the transition log.
    /// </summary>
    public TicketPhase? PhaseAfter { get; set; }

    // ---- Why the run happened (worked out by the dashboard, like PhaseAfter) ----------

    /// <summary>
    /// What put the ticket in this run's queue (<see cref="Services.RunEntryReasons"/>): the forward
    /// hand-off, QA failing it, refinement sending it back, a merge conflict, a reviewer's changes,
    /// an unblock, or a resumed run. Read off the transition log as the run is recorded, so "how much
    /// of QA's time is re-testing work it already failed once?" is a group-by, not a reconstruction.
    /// Null when the log holds nothing before the run.
    /// </summary>
    public string? EntryReason { get; set; }

    /// <summary>Which run of this skill on this ticket this was - 1 for the first. Counted as recorded.</summary>
    public int? Pass { get; set; }

    // ---- What ran it, so a change of model, effort, skill or prompt shows in the numbers ----

    /// <summary>The agent CLI (claude / codex / gemini).</summary>
    public string? Provider { get; set; }

    /// <summary>The reasoning effort the run was started with, as the role configured it.</summary>
    public string? Effort { get; set; }

    /// <summary>The CLI's own version, as its stream reported it. Null for a CLI that does not say.</summary>
    public string? CliVersion { get; set; }

    /// <summary>
    /// The first 12 hex digits of the SHA-256 of the skill text the run was given. Two runs with the
    /// same hash were told the same thing; a new hash is the moment a skill changed, which is what
    /// lets a jump in a phase's numbers be put down to the skill or ruled out.
    /// </summary>
    public string? SkillHash { get; set; }

    /// <summary>The same, for the worker prompt template the run was built from.</summary>
    public string? PromptHash { get; set; }

    /// <summary>
    /// The CLI's id for the session. Claude Code keeps each session's full transcript - every tool
    /// call, its result and when each happened - under this id, so it is what joins a run to its own
    /// per-call timings. Null for a CLI that does not report one.
    /// </summary>
    public string? SessionId { get; set; }

    // ---- Where the wall clock went --------------------------------------------------

    /// <summary>Seconds from the start of the cycle until the agent was launched: the worktree, its setup, the start rebase.</summary>
    public double? PrepSeconds { get; set; }

    /// <summary>Seconds from launching the agent until its session was up - MCP servers connecting, mostly.</summary>
    public double? StartupSeconds { get; set; }

    /// <summary>Seconds after the agent finished: the leftover commit, the squash, the hand-off rebase, the branch hand-back.</summary>
    public double? HandoffSeconds { get; set; }

    /// <summary>
    /// What the start rebase found (implement and QA): <c>rebased</c>, <c>current</c>, <c>conflict</c>
    /// or <c>skipped</c>. Null where it does not run.
    /// </summary>
    public string? StartRebase { get; set; }

    /// <summary>Commits the base had that the branch did not, as the run started. Null where nobody looked.</summary>
    public int? BaseBehind { get; set; }

    // ---- What the branch looked like when it was over -------------------------------

    /// <summary>Files the branch changes against its base, once the run was over.</summary>
    public int? FilesChanged { get; set; }

    /// <summary>Lines the branch adds against its base, once the run was over.</summary>
    public int? LinesAdded { get; set; }

    /// <summary>Lines the branch removes against its base, once the run was over.</summary>
    public int? LinesRemoved { get; set; }

    /// <summary>Commits the agent itself made during the run, counted before any squash.</summary>
    public int? RunCommits { get; set; }

    /// <summary>
    /// The paths the branch changes against its base, as a JSON array, at most 200. Which tickets in
    /// flight touch the same files is what predicts the next merge conflict - and on a project of
    /// several repos each path starts with its repo's folder.
    /// </summary>
    public string? ChangedFilesJson { get; set; }

    /// <summary>
    /// Where the run's own commits are, as JSON: <c>[{repo, from, to}]</c>, each writable repo's HEAD
    /// when the agent started and when it ended. Null when it made none. Exact while those commits
    /// exist; a squash rewrites them, which is what <see cref="RunFilesJson"/> outlives.
    /// </summary>
    public string? CommitRangeJson { get; set; }

    /// <summary>
    /// The paths the run's own commits changed, as a JSON array, at most 200 - repo-prefixed on a
    /// project of several. Unlike <see cref="ChangedFilesJson"/> (the whole branch) this is one run's
    /// work, and it survives a squash: it is how a bug blamed to a squashed commit finds its run.
    /// </summary>
    public string? RunFilesJson { get; set; }

    // ---- Which experiment arm it ran in (docs/bugs-and-experiments-plan.md, 2.2) -------------

    /// <summary>The experiment the ticket is enrolled in for this run's skill, or null.</summary>
    public int? ExperimentId { get; set; }

    /// <summary>The arm the ticket is assigned: <c>control</c> or <c>variant</c>.</summary>
    public string? ExperimentArm { get; set; }

    /// <summary>
    /// Whether the arm's overrides were actually applied. False after a stop, or when the variant file
    /// was missing or a model was not the provider's: a run that fell back is never counted as the arm's.
    /// </summary>
    public bool? ExperimentApplied { get; set; }

    /// <summary>
    /// The machine the run ran on: <c>@board</c> for this one (the dispatch order's name for it), or
    /// a worker host's name. Null for a run from before it was recorded that nothing could place - not
    /// the board, because a worker host's speculate or implement run left no trace of where it was.
    /// </summary>
    public string? Host { get; set; }

    /// <summary>
    /// The berth it ran in. A worker host's are numbered in its own block after the board host's (see
    /// "Worker hosts" in CLAUDE.md), so the slot says the machine too, and with the other runs out at
    /// the time, how loaded that machine was.
    /// </summary>
    public int? Slot { get; set; }

    /// <summary>
    /// The run's ticket lease id (<c>ClaimResult.RunId</c>) - what a QA ruling made during the run
    /// records as its run (<see cref="QaRulingEvent.RunId"/>). Null for a run from before it was sent.
    /// </summary>
    public int? LeaseRunId { get; set; }
}

/// <summary>
/// One machine's berths at one minute: how many there were, how many were working, and - when some
/// were not - the one reason that best explains why. Written by <see cref="Services.CapacitySampler"/>
/// once a minute per place, and read back as slot-minutes by reason on the System page.
/// </summary>
public class CapacitySample
{
    public int Id { get; set; }

    public DateTime At { get; set; }

    /// <summary><c>@board</c> for this machine, or a worker host's name.</summary>
    public string Place { get; set; } = "";

    public int Slots { get; set; }

    public int Busy { get; set; }

    /// <summary>
    /// Why the free berths were free (a <see cref="Services.CapacityReasons"/> key). Null when every
    /// berth was working.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// What the reason was made of, as JSON: the skip counts of the last empty claim, or where the
    /// tickets were sitting when nothing was ready. For the page's detail line, never for the totals.
    /// </summary>
    public string? DetailJson { get; set; }
}

/// <summary>
/// One machine's hardware as it stood from <see cref="FirstSeen"/> to <see cref="LastSeen"/>. A new
/// row is written only when the report changes, so a new row for a place is an upgrade (or a
/// reinstall, or Docker given more memory) and the dates say when. Written by
/// <see cref="Services.MachineInventoryStore"/>; docs/machine-limits-plan.md section 1.
/// </summary>
public class MachineInventory
{
    public int Id { get; set; }

    /// <summary><c>@board</c> for this machine, or a worker host's name.</summary>
    public string Place { get; set; } = "";

    public DateTime FirstSeen { get; set; }

    public DateTime LastSeen { get; set; }

    /// <summary>Of the normalised report; equal hashes are the same hardware.</summary>
    public string Hash { get; set; } = "";

    /// <summary>The whole report, tool versions included.</summary>
    public string Json { get; set; } = "";

    // The fields worth searching and charting, promoted from the report.
    public string? CpuModel { get; set; }
    public int? PhysicalCores { get; set; }
    public int? LogicalCores { get; set; }
    public int? PerfCores { get; set; }
    public int? EffCores { get; set; }
    public long? RamMb { get; set; }
    public string? Os { get; set; }
    public string? OsVersion { get; set; }
    public string? Arch { get; set; }
    public string? DiskKind { get; set; }
    public double? DiskTotalGb { get; set; }
    public int? DockerCpus { get; set; }
    public long? DockerMemMb { get; set; }
}

/// <summary>
/// One machine's load at one minute, beside its <see cref="CapacitySample"/>: what the machine
/// measured, and which of its berths were working at that minute and in what phase. Null fields are
/// ones the machine could not read, never zero. Written by <see cref="Services.CapacitySampler"/>.
/// </summary>
public class MachineLoadSample
{
    public int Id { get; set; }

    public DateTime At { get; set; }

    public string Place { get; set; } = "";

    public double? CpuPct { get; set; }
    public long? MemAvailMb { get; set; }
    public long? MemTotalMb { get; set; }
    public long? SwapUsedMb { get; set; }

    /// <summary>0 normal, 1 warn, 2 critical (<see cref="Services.MachinePressure"/>).</summary>
    public int? Pressure { get; set; }

    public double? DiskFreeGb { get; set; }
    public double? NetInKbps { get; set; }
    public double? NetOutKbps { get; set; }
    public long? DockerMemUsedMb { get; set; }
    public long? DockerMemLimitMb { get; set; }

    /// <summary>Berths working at that minute.</summary>
    public int Busy { get; set; }

    /// <summary>How many of them were in each phase, as JSON: <c>{"implement":3,"qa-test":1}</c>.</summary>
    public string? PhasesJson { get; set; }
}

/// <summary>What a <see cref="QaRulingEvent"/> records.</summary>
public enum QaRulingKind
{
    /// <summary>A Passed driven through the app.</summary>
    Driven,
    /// <summary>A Passed argued from the code (<see cref="QaItem.PassedByInspection"/>).</summary>
    ByInspection,
    /// <summary>An expired pass kept because the rework's diff cannot reach it (<see cref="QaItem.CarriedOverAt"/>).</summary>
    CarriedOver,
    Failed,
    Blocked,
    /// <summary>Refinement ruling that a pass does not hold (<see cref="QaItem.ExpiredAt"/>).</summary>
    Expired,
}

/// <summary>
/// One ruling on one QA item, as it was made: append-only, never updated or deleted.
/// <para>
/// The item itself only holds its current standing, and a re-drive clears what was ruled about the
/// one before (the carry-over, refinement's expiry). That is right for the item and wrong for the
/// question this table answers: how often QA's weaker calls - a carry-over, a pass by inspection -
/// are overturned by refinement's audit, and how often the re-drive then finds a real defect. A
/// high rate says QA's ruling needs tuning, and the run id joins each call to the run that made
/// it, so the tuning can be by skill, model, effort or provider. The re-drive's outcome is not
/// stored twice: it is the next driven ruling on the same item, read from this log.
/// </para>
/// </summary>
public class QaRulingEvent
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    /// <summary>The item ruled on. Not a foreign key: the log outlives an item someone deletes.</summary>
    public int QaItemId { get; set; }

    public string ProjectKey { get; set; } = "";
    public TicketTrack Track { get; set; } = TicketTrack.Delivery;

    /// <summary>The phase the ticket was in when the ruling was made.</summary>
    public TicketPhase Phase { get; set; }

    public QaRulingKind Kind { get; set; }

    /// <summary>
    /// What the item stood on just before this ruling (QaItemDto's verdict: Driven, ByInspection,
    /// CarriedOver, Expired, Stale), or null for an item with no pass. For an expiry, the call it
    /// overturned; for a re-drive, whether it was stale or expired.
    /// </summary>
    public string? PriorVerdict { get; set; }

    /// <summary>
    /// The build the ruling was made on: the branch head per touched repo for a ruling that drove
    /// the app, the item's own <see cref="QaItem.VerifiedOn"/> for a carry-over or an expiry.
    /// </summary>
    public string? VerifiedOn { get; set; }

    public string? Note { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;

    /// <summary>Who made it: a worker run, or a person at the drawer.</summary>
    public TransitionActor Actor { get; set; }

    /// <summary>
    /// The run that made it: the id of the ticket lease held while the call was made, which is the
    /// run's id (<c>ClaimResult.RunId</c>) and is recorded on its <see cref="CycleRun.LeaseRunId"/>.
    /// Null for a person's ruling, and for a worker call made with no live lease.
    /// </summary>
    public int? RunId { get; set; }

    /// <summary>For an expiry: the ruling it overturns - the latest pass recorded on the item. Null otherwise.</summary>
    public int? OverturnsEventId { get; set; }
}

/// <summary>What sent a ticket back after the pipeline called it done (<see cref="EscapeEvent.Kind"/>).</summary>
public enum EscapeKind
{
    /// <summary>A stand-in for, or an assumption about, a service this machine cannot reach was wrong.</summary>
    OutsideContract,
    /// <summary>Old behaviour or data a new rule depends on: a ported screen, a field one path never collects.</summary>
    InheritedBehaviour,
    /// <summary>How a screen looks or moves: layout, alignment, a size that jumps.</summary>
    UiPolish,
    /// <summary>A plain defect.</summary>
    Logic,
    /// <summary>The owner asked for something new or changed their mind. Not a pipeline miss.</summary>
    RequirementChange,
    Other,
}

/// <summary>Who found an escape (<see cref="EscapeEvent.Source"/>).</summary>
public enum EscapeSource
{
    /// <summary>The ticket's owner, trying the work themselves.</summary>
    Owner,
    /// <summary>A reviewer on the pull request.</summary>
    PrReview,
    Other,
}

/// <summary>
/// One time a person sent a ticket back after the pipeline had called it done: a move by a person
/// from <see cref="TicketPhase.NeedsReview"/> or <see cref="TicketPhase.Done"/> back into the
/// working phases, on the delivery track. Written with the move, and never changed afterwards
/// except for the classification a person adds.
/// <para>
/// <see cref="QaRulingEvent"/> counts QA's wrong calls inside the pipeline; this counts what got past
/// all of it. The kind says which part of the pipeline should have caught it, so a rising count of
/// one kind says which skill to tighten, and the build it escaped from joins it to the runs that
/// produced that build. A requirement change is recorded too, and counted apart: it is a ticket
/// coming back, not a miss.
/// </para>
/// </summary>
public class EscapeEvent
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    public string ProjectKey { get; set; } = "";
    public TicketTrack Track { get; set; } = TicketTrack.Delivery;

    public TicketPhase FromPhase { get; set; }
    public TicketPhase ToPhase { get; set; }

    /// <summary>The reason given with the move.</summary>
    public string? Reason { get; set; }

    /// <summary>
    /// The person's note or comment that explains the move: their latest on the ticket within
    /// <see cref="NoteWindow"/> before it. Not a foreign key: the log outlives a deleted comment.
    /// </summary>
    public int? NoteCommentId { get; set; }

    /// <summary>The build that escaped: the branch head per touched repo, as <see cref="QaItem.VerifiedOn"/> writes it. Null when unknown.</summary>
    public string? Build { get; set; }

    public DateTime At { get; set; } = DateTime.UtcNow;

    /// <summary>True for a row reconstructed from <see cref="PhaseTransition"/> history rather than written with the move.</summary>
    public bool Backfilled { get; set; }

    /// <summary>
    /// What kind of miss it was; null until classified. The implementation run that picks up the
    /// send-back classifies it (classify_escape) and cannot hand off until it has; a person can
    /// correct it afterwards.
    /// </summary>
    public EscapeKind? Kind { get; set; }
    public EscapeSource? Source { get; set; }

    /// <summary>Why it is that kind, in a sentence or two. For a requirement change, it quotes what the owner asked for that nothing before did.</summary>
    public string? ClassifierNote { get; set; }
    public DateTime? ClassifiedAt { get; set; }

    /// <summary>Who classified it: a worker run, or a person on the board. Null while unclassified.</summary>
    public TransitionActor? ClassifiedBy { get; set; }

    /// <summary>The run that classified it: its ticket lease id, as <see cref="QaRulingEvent.RunId"/>. Null for a person.</summary>
    public int? ClassifiedByRunId { get; set; }

    /// <summary>True when a person replaced a run's classification - the run's own call on its miss did not hold.</summary>
    public bool Overridden { get; set; }

    /// <summary>
    /// Whether a move is an escape: a person, on the delivery track, from review or done back into
    /// the working phases. Not a block (its own outcome) and not a shelving to the backlog. The
    /// review track's own trip back from NeedsReview is the author pushing a fix, not a miss.
    /// </summary>
    public static bool IsEscape(TicketTrack track, TicketPhase from, TicketPhase to, TransitionActor actor) =>
        actor == TransitionActor.Human
        && track == TicketTrack.Delivery
        && from is TicketPhase.NeedsReview or TicketPhase.Done
        && to is not (TicketPhase.Backlog or TicketPhase.Blocked)
        && Whetstone.Persistence.PhaseMachine.IsBackward(from, to);

    /// <summary>How long before the move a person's comment still counts as the note that explains it.</summary>
    public static readonly TimeSpan NoteWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Whether a run's reason for a requirement change quotes the owner: text inside straight or
    /// curly double quotes, at least a few characters long. The pipeline is judging its own misses,
    /// and calling one a change of mind is the easy way out, so that call has to show its evidence.
    /// </summary>
    public static bool QuotesSomething(string? why) =>
        !string.IsNullOrWhiteSpace(why)
        && System.Text.RegularExpressions.Regex.IsMatch(why, "[\"“][^\"“”]{3,}[\"”]");
}

/// <summary>What the implementation run that rebased a <see cref="RebaseReturn"/> judged it needs next.</summary>
public enum RebaseVerdict
{
    /// <summary>
    /// Nothing the rebase brought in reaches what QA and refinement proved, and the ticket's own
    /// change is the same change: it goes straight back to review, past QA and refinement.
    /// </summary>
    BackToReview,
    /// <summary>The rebase reaches tested behaviour, or the conflict was settled by hand: QA again, measured from the rebase.</summary>
    Retest,
}

/// <summary>
/// One time finished work left review only because its branch no longer merged with the base:
/// refinement's hand-off rebase conflicting, or a steward's "rebase only" send-back. QA and
/// refinement had both passed the build before, so what the rebase brought in is the only new
/// risk. The implementation run that resolves it says which kind it is (judge_rebase_return) and
/// cannot hand off until it has, and the board routes the hand-off by that verdict.
/// <para>
/// Written with the move, like <see cref="EscapeEvent"/>; the verdict and where the hand-off went
/// are added once. Whether a verdict held is read later from what happened next - a send-back for
/// a defect before Done, or an escape - not stored here.
/// </para>
/// </summary>
public class RebaseReturn
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public Ticket? Ticket { get; set; }

    public string ProjectKey { get; set; } = "";
    public TicketTrack Track { get; set; } = TicketTrack.Delivery;

    /// <summary>Who sent it back: the board (a hand-off rebase) or the steward.</summary>
    public TransitionActor Actor { get; set; }

    /// <summary>The reason given with the move.</summary>
    public string? Reason { get; set; }

    public DateTime At { get; set; } = DateTime.UtcNow;

    /// <summary>Null until the implementation run that rebased it says.</summary>
    public RebaseVerdict? Verdict { get; set; }
    /// <summary>Why: what the rebase brought in, and why it does or does not reach what was tested.</summary>
    public string? VerdictWhy { get; set; }
    public DateTime? JudgedAt { get; set; }
    /// <summary>The run that judged it: its ticket lease id, as <see cref="EscapeEvent.ClassifiedByRunId"/>.</summary>
    public int? JudgedByRunId { get; set; }

    /// <summary>Where the implementation hand-off went: NeedsReview for a verdict of back to review, the QA path otherwise.</summary>
    public TicketPhase? HandedOffTo { get; set; }
    public DateTime? HandedOffAt { get; set; }

    /// <summary>
    /// Whether a move is a rebase return: off review, back to implementation, because the branch
    /// conflicts with its base (<see cref="Whetstone.Services.RunEntryReasons.ConflictMarker"/>), by the
    /// board or the steward. A person's send-back is an escape, whatever it says.
    /// </summary>
    public static bool IsReturn(TicketTrack track, TicketPhase from, TicketPhase to, TransitionActor actor, string? reason) =>
        track == TicketTrack.Delivery
        && from == TicketPhase.NeedsReview && to == TicketPhase.NeedsImplementation
        && actor is TransitionActor.System or TransitionActor.Worker or TransitionActor.Steward
        && reason?.Contains(Whetstone.Services.RunEntryReasons.ConflictMarker, StringComparison.OrdinalIgnoreCase) == true;
}

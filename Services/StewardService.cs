using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Persistence;

namespace Whetstone.Services;

/// <summary>
/// What a steward verb answers. <paramref name="Answer"/> is one word the caller acts on
/// ("merged", "behind", "owner", "proposed"); <paramref name="Why"/> says it in a sentence when the
/// word alone would not; <paramref name="Data"/> carries whatever goes with it.
/// <para>
/// A refusal is an answer, not an error. The steward is meant to read "limit" or "owner" and do
/// the next right thing - ask, wait, move on - and an exception would only tell it that something
/// broke, which is the one reading that sends an agent looking for another way in.
/// </para>
/// </summary>
public record StewardReply(string Answer, string? Why = null, object? Data = null);

/// <summary>What a steward wants filed as a ticket.</summary>
public record StewardTicketDraft(
    int Unit, IReadOnlyList<string> Outcomes, string Title, string Description,
    IReadOnlyList<int>? DependsOn = null, string? Priority = null, bool CodeReviewOnly = false,
    IReadOnlyList<string>? Needs = null, bool PlanReview = false, bool ImplementationReview = false);

/// <summary>What a steward wants to put to the owner.</summary>
/// <param name="Touches">The register's decisions the question bears on; empty when none does. Required.</param>
/// <param name="Changes">For each option, by its label, which of <paramref name="Touches"/> picking it would change.</param>
public record StewardAsk(
    string Key, string Question, string Why, IReadOnlyList<BlockOption>? Options, string HeldUp, int? TicketId = null,
    int? Unit = null, IReadOnlyList<int>? Decisions = null, IReadOnlyList<int>? Touches = null,
    IReadOnlyDictionary<string, IReadOnlyList<int>>? Changes = null, IReadOnlyList<int>? FollowUps = null,
    StewardIdeaProposal? Idea = null, StewardStoryChange? Story = null, int? Slice = null, bool Convention = false);

/// <summary>The sentence of a slice's story an answer would change, and its rewording under each option, by label.</summary>
public record StewardStoryChange(string Sentence, IReadOnlyDictionary<string, string>? Rewordings);

/// <summary>
/// A project's steward: everything it may do, and every limit on it.
/// <para>
/// A steward stands in for a ticket's owner between worker runs. It decides what is built next
/// from a plan the owner agreed, answers what the plan already answers, reviews what comes back,
/// merges it, and brings the owner only what is the owner's. The judgment is an agent's. Nothing
/// else is: the mode, the limits, the lock, what a merge must prove and what it may never carry
/// all live here, in code, where a prompt cannot talk its way past them.
/// </para>
/// <para>
/// Three rules shape every verb below.
/// <list type="bullet">
/// <item>The mode is the owner's. <see cref="StewardMode.Propose"/> runs every check and then only
/// says what it would have done; <see cref="StewardMode.Manage"/> never merges; nothing here can
/// change it.</item>
/// <item>A change needs a run. Verbs that write refuse unless a run holds the project's steward
/// lease, so two runs cannot interleave and a stray call between runs does nothing.</item>
/// <item>What is the owner's stays the owner's. Answering a question, agreeing a slice
/// and raising a limit have no verb the steward can reach.</item>
/// </list>
/// </para>
/// </summary>
public partial class StewardService
{
    /// <summary>A run that died holding the lease stops the next one, not all of them.</summary>
    private static readonly TimeSpan RunLeaseTtl = TimeSpan.FromMinutes(90);

    /// <summary>
    /// With work left to do and nothing new on the board, how long before another run is worth
    /// starting. What a steward waits on is workers, and their arrivals mark it due by themselves;
    /// this is only for what does not announce itself - a limit that has lifted, a new day.
    /// </summary>
    private static readonly TimeSpan IdleInterval = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The least time between one run starting and the next. It batches arrivals - three tickets
    /// finishing a minute apart are one run's work, not three - and it is what stops a run that
    /// cannot start (a missing skill, a refused login) from being relaunched every few seconds.
    /// </summary>
    public TimeSpan MinGapBetweenRuns { get; set; } = TimeSpan.FromMinutes(5);

    private const int DiffMaxChars = 120_000;
    private const string HolderLabel = "steward";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly DashboardDbContext _db;
    private readonly TicketService _tickets;
    private readonly ProjectRegistry _registry;
    private readonly IStewardGit _git;
    private readonly ResourceLeaseService _leases;
    private readonly TicketDependencyService? _deps;
    private readonly IStewardProjectFlags? _projectFlags;
    private readonly NotificationSender? _notify;
    private readonly HeartbeatManager? _heartbeat;
    private readonly CapacitySnapshot? _capacity;
    /// <summary>Files the whole-feature review after a feature's last ticket merges. Null in tests that do not need it.</summary>
    private readonly FeatureReview? _featureReview;

    private OwnerTaskService? _ownerTasks;
    /// <summary>The owner's to-do list, over this service's own context, so a note and its item save together.</summary>
    private OwnerTaskService OwnerTasks => _ownerTasks ??= new OwnerTaskService(_db, _registry, _notify, _heartbeat);

    public StewardService(DashboardDbContext db, TicketService tickets, ProjectRegistry registry, IStewardGit git,
        ResourceLeaseService leases, TicketDependencyService? deps = null, IStewardProjectFlags? projectFlags = null,
        NotificationSender? notify = null, HeartbeatManager? heartbeat = null, CapacitySnapshot? capacity = null,
        FeatureReview? featureReview = null)
        => (_db, _tickets, _registry, _git, _leases, _deps, _projectFlags, _notify, _heartbeat, _capacity, _featureReview)
         = (db, tickets, registry, git, leases, deps, projectFlags, notify, heartbeat, capacity, featureReview);

    public static string LeaseKey(string projectKey) => $"steward:{projectKey}";

    private static string Today() => DateTime.Now.ToString("yyyy-MM-dd");   // this machine's day

    private static StewardReply Refuse(string answer, string why, object? data = null) => new(answer, why, data);

    // ---- the gates every verb goes through -----------------------------------

    private ProjectConfig? Config(string projectKey) =>
        _registry.IsEnabled(projectKey) ? _registry.GetProjectConfig(projectKey) : null;

    /// <summary>Why this project's steward may not act at all, or null when it may.</summary>
    private static StewardReply? Off(ProjectConfig? cfg, string projectKey) =>
        cfg is null ? Refuse("no-project", $"There is no enabled project '{projectKey}'.")
        : cfg.IsMultiRepo && !cfg.StewardOnFeatures ? Refuse("off", $"{cfg.DisplayName} has no steward: a project of several repos can have one only on its feature branches (mergeIntoFeatureBranches).")
        : cfg.StewardMode == StewardMode.Off ? Refuse("off", $"{cfg.DisplayName} has no steward: its mode is off, and only its owner changes that.")
        : null;

    /// <summary>
    /// Which kind of steward this is, said at the top of every begin and status so a run reads its
    /// own rules for it: "slices", or "features" - only the tickets filed on a feature branch, no
    /// filing, no slices, and the merge into the feature the owner's (data/steward-prompt.md).
    /// </summary>
    private static string Scope(ProjectConfig cfg) => cfg.StewardOnFeatures ? "features" : "slices";

    public async Task<bool> RunOpenAsync(string projectKey) =>
        await _leases.HolderOfAsync(LeaseKey(projectKey)) is not null;

    /// <summary>The gate for a verb that changes something: a steward, and a run in progress.</summary>
    private async Task<(ProjectConfig? Cfg, StewardReply? No)> WritableAsync(string projectKey)
    {
        var cfg = Config(projectKey);
        if (Off(cfg, projectKey) is { } off) return (null, off);
        if (!await RunOpenAsync(projectKey))
            return (null, Refuse("no-run", "No run is open for this project. A change is only made inside a run: begin one first."));
        return (cfg, null);
    }

    private static StewardReply Proposed(string would) => new("proposed", null, new { would });

    private async Task<(Ticket? T, StewardReply? No)> TicketOfAsync(string projectKey, int ticketId)
    {
        var t = await _tickets.GetAsync(ticketId);
        if (t is null) return (null, Refuse("no-ticket", $"No ticket {ticketId}."));
        if (t.ProjectKey != projectKey) return (null, Refuse("no-ticket", $"Ticket {ticketId} belongs to {t.ProjectKey}, not {projectKey}."));
        if (Config(projectKey) is { } cfg && !cfg.StewardCovers(t))
            return (null, Refuse("not-yours", t.UnderReview
                ? $"Ticket {ticketId} is under PR review: someone has read its pull request, so it is finished there, by its owner. Leave it alone."
                : $"Ticket {ticketId} is on {cfg.DisplayName}'s base, not on a feature branch. A steward here works only on tickets "
                  + "filed on a feature branch; this one, and its pull request, are the owner's. Leave it alone."));
        return (t, null);
    }

    private Task<int> SendBacksAsync(int ticketId) =>
        _db.PhaseTransitions.CountAsync(p => p.TicketId == ticketId && p.Actor == TransitionActor.Steward && p.Backward);

    // ---- whether a run is owed -----------------------------------------------

    /// <summary>
    /// Whether this project's steward should run now, and why. Asked by the heartbeat before each
    /// pass; it costs a few reads and no agent, which is the point - a board where nothing has
    /// changed starts nothing.
    /// </summary>
    public async Task<(bool Due, string Reason)> DueAsync(string projectKey, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (cfg is null || cfg.StewardMode == StewardMode.Off) return (false, "off");
        if (await RunOpenAsync(projectKey)) return (false, "a run is already open");

        var s = await _db.StewardStates.AsNoTracking().FirstOrDefaultAsync(x => x.ProjectKey == projectKey, ct);
        if (s?.LastRunStartedAt is { } started && DateTime.UtcNow - started < MinGapBetweenRuns)
            return (false, "a run was started a moment ago");
        if (!string.IsNullOrEmpty(s?.DueReason)) return (true, s!.DueReason!);
        if (s?.LastRunEndedAt is null) return (true, "first run");

        // A run that left nothing to do, with the base and every open slice still where it left
        // them, has already seen whatever a slice behind is: begin brings every slice up it can, so
        // one still behind at the end is a conflict put to the owner or one the owner chose to leave.
        // Asked before the slices below, or such a slice woke a run every few minutes that found
        // the same thing and rested again - one owner's "leave it behind" cost dozens of runs a day.
        var mark = s.RestingAtSha is null ? null : await RestMarkAsync(cfg, ct);
        if (mark is not null && mark == s.RestingAtSha)
            return (false, "nothing has changed since a run that left nothing to do");

        // An open slice that has not taken the base's latest - or its parent's - is owed the merge.
        foreach (var slice in await OpenSlicesAsync(cfg, ct))
            if ((await _git.SyncSliceAsync(projectKey, slice.Branch, true, slice.From, ct)).Answer == "proposed")
                return (true, $"{slice.Branch} is behind {slice.From ?? "the base"}");

        if (s.RestingAtSha is not null) return (true, "the base branch has moved");

        return DateTime.UtcNow - s.LastRunEndedAt.Value >= IdleInterval
            ? (true, "work was left for a later run")
            : (false, "the last run was a moment ago");
    }


    /// <summary>
    /// What a run that left nothing to do saw, for <see cref="StewardState.RestingAtSha"/>: the base's
    /// head on a project with no open slice, and otherwise a hash of it with every open slice's head
    /// and its parent's, so a slice or a parent moving is news as the base moving is. Null when the
    /// base cannot be read, which never rests.
    /// </summary>
    private async Task<string?> RestMarkAsync(ProjectConfig cfg, CancellationToken ct)
    {
        var head = await _git.BaseHeadAsync(cfg.Name, ct);
        if (head is null) return null;
        var branches = (await OpenSlicesAsync(cfg, ct))
            .SelectMany(o => new[] { o.Branch, o.From }).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (branches.Count == 0) return head;
        var heads = await _git.BranchHeadsAsync(cfg.Name, branches, ct);
        var seen = head + "\n" + string.Join("\n", branches.Select((b, i) => $"{b} {heads.ElementAtOrDefault(i)}"));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seen))).ToLowerInvariant();
    }

    /// <summary>Note that a run is owed, and make sure a sleeping heartbeat hears about it.</summary>
    public async Task MarkDueAsync(string projectKey, string reason)
    {
        await StewardDue.MarkAsync(_db, projectKey, reason);
        await _db.SaveChangesAsync();
        _heartbeat?.Wake();
    }

    // ---- a run's beginning and end --------------------------------------------

    /// <summary>
    /// Open a run: take the project's steward lease, bring the base branch up to date with the
    /// branch it follows, and hand over the board as it stands. "locked" means another run is still
    /// going, and the caller stops there.
    /// </summary>
    public async Task<StewardReply> BeginAsync(string projectKey, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (Off(cfg, projectKey) is { } off) return off;

        var lease = await _leases.TryAcquireAllAsync(new[] { LeaseKey(projectKey) }, 0, "steward", RunLeaseTtl, HolderLabel);
        if (lease is null)
        {
            var held = await _leases.HolderOfAsync(LeaseKey(projectKey));
            return Refuse("locked", "Another run is still going. Stop now and do nothing.",
                new { since = held?.AcquiredAt, minutes = held is null ? 0 : (int)(DateTime.UtcNow - held.AcquiredAt).TotalMinutes });
        }

        var s = await StewardDue.StateAsync(_db, projectKey);
        var why = s.DueReason;
        // Handed over, not yet dealt with: the reasons, answers and instructions below are only
        // marked done by steward_end. A run that dies part-way leaves them for the next one.
        s.RunDueReason = why;
        s.LastRunStartedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        var fresh = await _db.StewardQuestions.AsNoTracking()
            .Where(q => q.ProjectKey == projectKey && q.Answer != null && q.AnswerDeliveredAt == null).ToListAsync(ct);
        var said = await _db.StewardEntries.AsNoTracking()
            .Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.OwnerSaid && e.DeliveredAt == null)
            .OrderBy(e => e.At).ToListAsync(ct);
        var reversed = await _db.StewardEntries.AsNoTracking()
            .Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.Ruling && e.ReversedAt != null && e.DeliveredAt == null)
            .OrderBy(e => e.ReversedAt).ToListAsync(ct);
        var changed = await UndeliveredAsync(projectKey, ct);
        var instructed = await _db.StewardInstructions.AsNoTracking()
            .Where(i => i.ProjectKey == projectKey && i.ClosedAt == null && i.DeliveredAt == null).OrderBy(i => i.At).ToListAsync(ct);

        // Every open slice takes what has landed on the base since, by a merge (docs/slice-branches.md,
        // section 2). A conflict nothing settled - or a clean merge the sync checks fail - becomes a
        // catch-up ticket the board files, for a worker to merge by hand; while one is open the board
        // does not try the merge again, since only that ticket's merge will settle it.
        var slices = new List<object>();
        foreach (var open in await OpenSlicesAsync(cfg!, ct))
        {
            var slice = open.Branch;
            if (cfg.StewardMode != StewardMode.Propose && await OpenCatchUpAsync(projectKey, open.Unit, ct) is { } catching)
            {
                slices.Add(new
                {
                    branch = slice, from = open.From, answer = "catching-up", catchUp = catching.Id,
                    note = $"#{catching.Id} is bringing {slice} up to {catching.CatchUpFrom} (it is in {catching.Phase}). Nothing to ask: leave it to the pipeline.",
                });
                continue;
            }
            var r = await _git.SyncSliceAsync(projectKey, slice, cfg.StewardMode == StewardMode.Propose, open.From, ct);
            if (r.Answer == "up-to-date") continue;
            var catchUp = r.Answer is "conflict" or "check-failed" ? await CatchUpAsync(cfg, open, r, ct) : null;
            slices.Add(new
            {
                branch = slice, from = open.From, answer = r.Answer, commits = r.Commits, files = r.Files.Count == 0 ? null : r.Files, why = r.Why,
                catchUp = catchUp?.TicketId,
                note = catchUp?.Say,
                ask = catchUp is not null ? null : r.Answer switch
                {
                    "conflict" or "check-failed" => $"Would file a catch-up ticket for a worker to merge {open.From ?? "the base"} into {slice}: say so, and ask nothing.",
                    _ => null,
                },
            });
        }

        var (still, gone) = await FreshReasonsAsync(projectKey, why, ct);
        var walkthroughs = await WalkthroughsAsync(cfg, ct);

        return new StewardReply("started", null, new
        {
            mode = cfg.StewardMode.ToString().ToLowerInvariant(),
            scope = Scope(cfg),
            // Why this run was owed, checked against the board as it is now: a ticket that was
            // blocked when the reason was written may have been answered since.
            because = still.Count > 0 ? string.Join("; ", still) : "nothing in particular: a look at whether anything is left to file",
            noLongerSo = gone.Count > 0 ? gone : null,
            newAnswers = fresh.Select(q => new { q.Key, q.Question, q.Answer, ticket = q.TicketId, feature = q.Feature }),
            newInstructions = said.Select(e => e.Text)
                .Concat(instructed.Select(i => $"[instruction {i.Id}] {i.Text} - until {i.Until}. Close it with steward_close_instruction when that comes.")),
            // Rulings of yours the owner has reversed since the last run that ended properly: stop
            // applying each, and apply what the owner said instead. Each is a decision made.
            reversedRulings = reversed.Select(e => new { e.Id, ruling = e.Text, ownerSaid = e.ReversedBecause }),
            // The owner's own changes to the register since the last run: a decision recorded,
            // withdrawn, or now replacing another. Apply what is in force; stop applying what is not.
            changedDecisions = changed.Select(d => new
            {
                number = d.Number, rule = d.Rule,
                withdrawn = d.WithdrawnAt is null ? null : d.WithdrawnBecause,
                replaces = d.Replaces.Count == 0 ? null : d.Replaces.Select(r => new { number = r.Number, why = r.Why }),
            }),
            // Open slices brought up to the base, or that could not be. Absent when there is none to say.
            slices = slices.Count == 0 ? null : slices,
            // The slice's decisions in force, provisional ones coming due, rulings reading a decision
            // that no longer holds, open follow-ups and instructions.
            briefing = await BriefingAsync(cfg, ct),
            // Walk-throughs the board closed (passed: Z1 done) or filed (every other outcome done).
            walkthroughs,
            status = (await StatusAsync(projectKey, ct)).Data,
        });
    }

    private static readonly Regex TicketReason = new(@"^#(\d+) is (ready for review|blocked)$");

    /// <summary>
    /// The reasons a run is owed, split into those still true and those the board has moved past.
    /// Only a reason about where a ticket stands can go stale; every other reason (an answer, an
    /// instruction, a run that did not finish) is news until a run has dealt with it.
    /// </summary>
    private async Task<(List<string> Still, List<string> Gone)> FreshReasonsAsync(string projectKey, string? why, CancellationToken ct)
    {
        var still = new List<string>();
        var gone = new List<string>();
        var reasons = (why ?? "").Split("; ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var r in reasons)
        {
            var m = TicketReason.Match(r);
            if (!m.Success) { still.Add(r); continue; }
            var id = int.Parse(m.Groups[1].Value);
            var phase = await _db.Tickets.AsNoTracking().Where(t => t.Id == id && t.ProjectKey == projectKey)
                .Select(t => (TicketPhase?)t.Phase).FirstOrDefaultAsync(ct);
            var want = m.Groups[2].Value == "blocked" ? TicketPhase.Blocked : TicketPhase.NeedsReview;
            if (phase == want) still.Add(r);
            else gone.Add($"{r} (now {phase?.ToString() ?? "gone"})");
        }
        return (still, gone);
    }

    /// <summary>
    /// Close a run: record what it did, release the lease, and nudge the owner once a day about
    /// anything still waiting on them. <paramref name="nothingToFile"/> is the run's own word that
    /// it left nothing the next run could start by itself; while that holds and nothing changes,
    /// no further run is started.
    /// </summary>
    public async Task<StewardReply> EndAsync(string projectKey, string? summary, bool nothingToFile, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (Off(cfg, projectKey) is { } off) return off;

        // Before the head is read below: a run that rests is resting at the commit this leaves.
        var exported = await ExportDecisionsAsync(cfg!, ct);

        var s = await StewardDue.StateAsync(_db, projectKey);
        // What this run was handed at its start is dealt with now, and only now. Anything that
        // arrived while it ran (an answer, a ticket at review) is still news for the next.
        if (s.LastRunStartedAt is { } began)
        {
            var now = DateTime.UtcNow;
            foreach (var q in await _db.StewardQuestions.Where(q => q.ProjectKey == projectKey && q.Answer != null
                         && q.AnswerDeliveredAt == null && q.AnsweredAt <= began).ToListAsync(ct))
                q.AnswerDeliveredAt = now;
            foreach (var e in await _db.StewardEntries.Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.OwnerSaid
                         && e.DeliveredAt == null && e.At <= began).ToListAsync(ct))
                e.DeliveredAt = now;
            foreach (var e in await _db.StewardEntries.Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.Ruling
                         && e.ReversedAt != null && e.DeliveredAt == null && e.ReversedAt <= began).ToListAsync(ct))
                e.DeliveredAt = now;
            await DeliveredAsync(projectKey, began, ct);
            foreach (var i in await _db.StewardInstructions.Where(i => i.ProjectKey == projectKey && i.DeliveredAt == null && i.At <= began).ToListAsync(ct))
                i.DeliveredAt = now;
        }
        StewardDue.Settle(s);
        s.LastRunEndedAt = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(summary)) s.LastRunSummary = summary.Trim();
        _db.StewardEntries.Add(new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Run,
            Text = string.IsNullOrWhiteSpace(summary) ? "Ended without saying what it did." : summary.Trim(),
        });
        // A run that only proposed changed nothing, so it has not earned the board a rest.
        s.RestingAtSha = nothingToFile && cfg!.StewardMode != StewardMode.Propose
            ? await RestMarkAsync(cfg, ct) : null;
        await _db.SaveChangesAsync(ct);

        await _leases.ReleaseHumanLeaseAsync(LeaseKey(projectKey), "run ended");
        var reminder = await RemindAsync(cfg!, ct);
        return new StewardReply("ended", null, new { resting = s.RestingAtSha is not null, reminder, decisions = exported });
    }

    /// <summary>
    /// A run is about to be launched for this project. Stamped before the agent starts, so a run
    /// that dies before it can open itself still counts as an attempt and is not retried at once.
    /// </summary>
    public async Task<StewardReply> LaunchingAsync(string projectKey)
    {
        var cfg = Config(projectKey);
        if (Off(cfg, projectKey) is { } off) return off;
        var s = await StewardDue.StateAsync(_db, projectKey);
        s.LastRunStartedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return new StewardReply("launching");
    }

    /// <summary>
    /// Give the lease back without a run having ended properly: the process that held it is gone.
    /// Called by whatever launched the run, never by the steward.
    /// </summary>
    public async Task<bool> AbandonRunAsync(string projectKey, string reason)
    {
        var released = await _leases.ReleaseHumanLeaseAsync(LeaseKey(projectKey), reason);
        if (released)
        {
            var s = await StewardDue.StateAsync(_db, projectKey);
            s.LastRunEndedAt = DateTime.UtcNow;
            s.RestingAtSha = null;
            // What it was handed is still due (begin never cleared it), and the next run is told
            // this one stopped part-way, so it checks what was left half done. The gap between runs
            // still holds, so a run that dies on every start is not restarted in a loop.
            s.RunDueReason = null;
            await StewardDue.MarkAsync(_db, projectKey, "the last run did not finish");
            _db.StewardEntries.Add(new StewardEntry
            {
                ProjectKey = projectKey, Kind = StewardEntryKind.Run, Text = $"Did not finish: {reason}.",
            });
            await _db.SaveChangesAsync();
        }
        return released;
    }

    /// <summary>
    /// Write the register of decisions out to the project's repo, when it names a file for them.
    /// Best-effort by design: the hub is a person's checkout, and when it is busy or dirty this
    /// says so and leaves it - the next change to the register, or the end of the next run, writes
    /// the whole file again, so nothing is lost by skipping once.
    /// </summary>
    private async Task<string?> ExportDecisionsAsync(ProjectConfig cfg, CancellationToken ct)
    {
        var file = cfg.Steward.DecisionsFile;
        if (file.Length == 0 || cfg.StewardMode is StewardMode.Off or StewardMode.Propose) return null;
        if (await RegisterTextAsync(cfg, ct) is not { } text) return null;

        var (sha, unchanged, refusal) = await _git.CommitFileAsync(cfg.Name, file, text, "The owner's decisions, written out from the board's register", ct);
        return refusal is not null ? $"not written to {file}: {refusal}" : unchanged ? null : $"written to {file} at {sha}";
    }

    /// <summary>A question is announced once when asked. After that, one nudge a day while any still waits.</summary>
    private async Task<string?> RemindAsync(ProjectConfig cfg, CancellationToken ct)
    {
        var today = Today();
        var old = await _db.StewardQuestions
            .Where(q => q.ProjectKey == cfg.Name && q.Answer == null && q.WithdrawnAt == null).OrderBy(q => q.AskedAt).ToListAsync(ct);
        old = old.Where(q => q.AskedAt.ToLocalTime().ToString("yyyy-MM-dd") != today).ToList();
        if (old.Count == 0 || old.Any(q => q.RemindedOn == today) || _notify is null) return null;

        var list = string.Join("\n", old.Select(q => $"- {q.Question} (held up: {q.HeldUp})"));
        var sent = await _notify.SendAsync("steward_reminder",
            $"{cfg.DisplayName}: {old.Count} question{(old.Count > 1 ? "s" : "")} still waiting", list, ct);
        if (sent.Sent)
        {
            foreach (var q in old) q.RemindedOn = today;
            await _db.SaveChangesAsync(ct);
        }
        return sent.Sent ? "sent" : sent.Message;
    }

    // ---- reading the board -----------------------------------------------------

    /// <summary>
    /// The board as a steward needs it: every open ticket and what it waits on, the limits and
    /// how much of each is used, the plan and how far it is, what is waiting on the owner, and the
    /// steward's own notes, rulings and recent runs.
    /// </summary>
    public async Task<StewardReply> StatusAsync(string projectKey, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (Off(cfg, projectKey) is { } off) return off;

        // On a feature-branch project the steward sees only the tickets it may act on: a ticket on
        // the base is the owner's, and listing it would only invite a call refused one by one.
        var all = (await _tickets.ListAsync(projectKey, null)).Where(cfg!.StewardCovers).ToList();
        var open = all.Where(t => t.Phase != TicketPhase.Done).ToList();
        var waitingOn = _deps is null
            ? new Dictionary<int, List<TicketDependencyService.ResolvedBlocker>>()
            : await _deps.ResolveAsync(open.Select(t => t.Id).ToList());

        var rows = new List<object>();
        foreach (var t in open.OrderBy(t => t.Id))
        {
            var unanswered = HandoffRequirements.UnansweredOwnerNotes(t).Count;
            rows.Add(new
            {
                id = t.Id,
                phase = t.Phase.ToString(),
                title = t.Title,
                updated = t.UpdatedAt,
                outcomes = t.PlanUnit is null ? null : $"{t.PlanUnit}: {t.PlanOutcomes}",
                feature = cfg.StewardOnFeatures ? cfg.FeatureOf(t) : null,
                waitingOn = waitingOn.TryGetValue(t.Id, out var b) && b.Count > 0 ? b : null,
                unansweredNotes = unanswered > 0 ? unanswered : (int?)null,
                blockedIn = t.Phase == TicketPhase.Blocked ? t.PhaseBeforeBlock?.ToString() : null,
                question = t.Phase == TicketPhase.Blocked ? t.BlockedReason : null,
                sentBack = t.Phase is TicketPhase.Blocked or TicketPhase.NeedsReview or TicketPhase.NeedsApproval
                    or TicketPhase.NeedsImplementationReview ? await SendBacksAsync(t.Id) : (int?)null,
                gate = GateNote(t),
            });
        }

        var s = await _db.StewardStates.AsNoTracking().FirstOrDefaultAsync(x => x.ProjectKey == projectKey, ct);
        var created = s?.CreatedDay == Today() ? s.CreatedCount : 0;
        var plan = await _git.PlanAsync(projectKey, ct);
        var states = await StatesAsync(projectKey, ct);
        var mine = all.ToList();
        var current = StewardProgress.Current(plan, states);
        var recentRuns = await _db.StewardEntries.AsNoTracking()
            .Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.Run)
            .OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(3).ToListAsync(ct);
        var byId = all.ToDictionary(t => t.Id);
        // Every open ticket note, by ticket - Done tickets included, since what is left to do after
        // a merge is most of what these say. A note whose ticket is gone has nothing to act on.
        var ticketNotes = (await OpenNotesAsync(projectKey, null, ct))
            .Where(n => n.TicketId is { } id && byId.ContainsKey(id))
            .GroupBy(n => n.TicketId!.Value)
            .Select(g => new
            {
                ticket = g.Key,
                phase = byId[g.Key].Phase.ToString(),
                title = byId[g.Key].Title,
                notes = g.Select(n => new { n.Id, n.Text, n.At }),
            }).ToList();
        var waiting = await _db.StewardQuestions.AsNoTracking()
            .Where(q => q.ProjectKey == projectKey && q.Answer == null && q.WithdrawnAt == null).OrderBy(q => q.AskedAt).ToListAsync(ct);
        // A ruling that read only decisions retired with their slices is over with them.
        var retiredRulings = await RetiredRulingsAsync(projectKey, ct);
        var rulings = (await _db.StewardEntries.AsNoTracking()
            .Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.Ruling && e.ReversedAt == null)
            .OrderBy(e => e.At).ToListAsync(ct)).Where(e => !retiredRulings.Contains(e.Id)).ToList();
        var learned = await UnplacedAsync(projectKey, ct);
        var flags = await RulingFlagsAsync(projectKey, ct);
        var instructions = await OpenInstructionsAsync(projectKey, ct);
        var ownerTodos = await OwnerTasks.ListAsync(projectKey, "open", ct);

        return new StewardReply("status", null, new
        {
            mode = cfg.StewardMode.ToString().ToLowerInvariant(),
            scope = Scope(cfg),
            heartbeat = _heartbeat is null ? null : _heartbeat.IsRunning ? "running" : "stopped: nothing is worked until its owner starts it",
            capacity = await CapacityAsync(all),
            limits = new
            {
                createdToday = $"{created}/{cfg.Steward.CreatedPerDay}",
                open = await OpenCountAsync(all) is var oc
                    ? $"{oc.Counted}/{cfg.Steward.OpenAtOnce} workable ({oc.Say()}); {oc.Total}/{OpenCeiling(cfg.Steward)} in all"
                    : "",
                sendBacksPerTicket = cfg.Steward.SendBacksPerTicket,
                closedNotNeededToday = $"{await ClosedTodayAsync(projectKey)}/{cfg.Steward.ClosedPerDay}",
            },
            plan = plan.Count == 0
                ? (object)"This project has no plan configured (steward.plan.units), so there is nothing to file tickets from."
                : plan.Select(u => new { unit = u.Number, u.File, u.Agreed, u.Draft, outcomes = u.Outcomes.Count }),
            progress = current is null ? null : StewardProgress.For(current, states, mine),
            // Every outcome not yet Done, in every agreed unit - not only the earliest unit with one
            // left. One outcome waiting on the owner for weeks would otherwise hide every later
            // unit's notes from the run, and the notes are where what is left to file now lives.
            outcomes = plan.Where(u => u.Agreed).SelectMany(u => u.Outcomes.Select(o => (u, o)))
                .Select(x => (x.u, x.o, st: states.FirstOrDefault(s => s.Unit == x.u.Number && s.Outcome == x.o)))
                .Where(x => x.st?.State != StewardOutcomeState.Done)
                .Select(x => new
                {
                    unit = x.u.Number,
                    outcome = x.o,
                    state = (x.st?.State ?? StewardOutcomeState.NotStarted).ToString(),
                    moreToFile = x.st?.MoreToFile ?? false,
                    note = x.st?.Note,
                    tickets = mine.Where(t => t.PlanUnit == x.u.Number && StewardProgress.OutcomesOf(t).Contains(x.o))
                        .Select(t => $"#{t.Id} {t.Phase}"),
                }),
            // Open slices with outcomes left and nothing at all in hand for them.
            stalled = await StalledAsync(cfg!, plan, states, mine, waiting, ownerTodos, ct) is { Count: > 0 } st ? st : null,
            waitingOnOwner = waiting.Select(q => new { q.Key, q.Question, q.HeldUp, asked = q.AskedAt, ticket = q.TicketId, feature = q.Feature }),
            // The owner's to-do list for this project, open and waiting: what only they can do. Read it
            // before adding to it (owner_todo_add refuses a likely duplicate); closing one is theirs.
            ownerTodos = ownerTodos.Select(t => new
            {
                @ref = t.Ref, t.Title, kind = t.Kind.ToString().ToLowerInvariant(), status = t.Status.ToString().ToLowerInvariant(),
                ticket = t.TicketId, t.HoldsRelease, t.AfterRelease, suggested = t.Suggestion,
            }),
            done = all.Count - open.Count,
            tickets = rows,
            // What earlier runs meant to do, by ticket. Each stays until closed with steward_done_with.
            ticketNotes,
            // Your standing rulings, in force until the owner reverses one. Apply them as you would
            // a decision already made - they are readings of decisions, never new ones.
            rulings = rulings.Select(e => new
            {
                e.Id, ruling = e.Text, restsOn = e.Basis, reads = Numbers(e.Reads), ticket = e.TicketId, keptByOwner = e.HandledAt != null,
                // A ruling reading a decision that no longer holds: apply it no further until the owner says.
                flagged = flags.TryGetValue(e.Id, out var f) ? f : null,
            }),
            // What the owner told you to do for a while, each with its end. Close one with
            // steward_close_instruction when its end has come.
            instructions = instructions.Select(i => new { i.Id, i.Text, i.Until }),
            // Facts you said with steward_learned that are not in the notes store yet: they go in
            // after this run. Until then the store's index does not list them, so they are here.
            learnedPending = learned.Select(e => e.Text),
            // The last three runs, newest first: what each did, or why it stopped.
            recentRuns = recentRuns.Select(e => new { e.At, e.Text }),
        });
    }

    /// <summary>One option a question offered, as <see cref="DecisionsAsync"/> hands it back.</summary>
    private sealed record Offered(string Label, string? Detail, bool Picked, bool StewardsPick);

    // ---- finished tickets ----------------------------------------------------------

    /// <summary>
    /// The change as its flags are judged on it, by everything that judges them: the steward's review,
    /// the owner's card, the owner's clearance and the merge. One of them reading it differently is a
    /// clearance the card shows and the merge does not honour. A catch-up's change against its slice is
    /// the other side's whole change, which passed its own flags where it merged, so what is put to the
    /// flags is what the catch-up itself decided - the whole change when that cannot be told.
    /// </summary>
    private async Task<BranchChange> FlaggedChangeAsync(string projectKey, Ticket t, BranchChange change, CancellationToken ct) =>
        t.IsCatchUp && await _git.CatchUpOwnFilesAsync(projectKey, t.Branch!, t.CatchUpFrom!, ct) is { } own
            ? change with { Files = own } : change;

    private async Task<List<StewardFlag>> FlagsAsync(ProjectConfig cfg, Ticket t, BranchChange change, CancellationToken ct)
    {
        var flags = StewardFlags.BuiltIn(cfg.Steward, t, change, await _tickets.LastBackwardAtAsync(t.Id));
        if (_projectFlags is not null)
        {
            var plan = await _git.PlanAsync(cfg.Name, ct);
            flags.AddRange(await _projectFlags.RunAsync(cfg.Name, new StewardFlagInput(
                cfg.Name, t.Id, t.Branch!, change.BaseRef, cfg.ProjectPath, t.WorktreePath, change.Files, t.SkipQaTesting,
                t.QaShots.OrderBy(q => q.Order).Select(q => q.ImageFile).ToList(),
                plan.Where(u => u.Agreed).Select(u => u.File).ToList()), ct));
        }
        return flags;
    }

    /// <summary>
    /// Flags that say nothing was checked, so there is nothing for the owner to have looked at and
    /// waved through. A clearance of one would clear everything the check it stands for would raise.
    /// </summary>
    private static readonly HashSet<string> NeverCleared = new(StringComparer.OrdinalIgnoreCase) { "project-flags-did-not-run" };

    /// <summary>
    /// The files a flag is about, sorted, when it is a flag about files: every one of its details is
    /// a file the change touches (a never-merged path, an env file, a project's flag on a migration).
    /// Null for any other flag.
    /// </summary>
    public static IReadOnlyList<string>? PathsOf(StewardFlag f, BranchChange change)
    {
        if (f.Detail is not { Count: > 0 } detail) return null;
        var files = change.Files.Select(p => p.Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        var paths = detail.Select(p => p.Replace('\\', '/')).Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
        return paths.All(files.Contains) ? paths : null;
    }

    /// <summary>
    /// Exactly what a flag asks the owner about, as one string - what a clearance of it is tied to
    /// beside the whole change (<see cref="StewardClearance.About"/>). The flag's own
    /// <see cref="StewardFlag.About"/> when it says one; for a flag about files, those files and the
    /// change id of their diff alone; otherwise null, and the clearance holds for the whole change only.
    /// </summary>
    public async Task<string?> FingerprintAsync(string projectKey, Ticket t, StewardFlag f, BranchChange change, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(f.About)) return "about:" + f.About.Trim();
        if (PathsOf(f, change) is not { } paths || string.IsNullOrWhiteSpace(t.Branch)) return null;
        var id = await _git.PathsChangeIdAsync(projectKey, t.Branch, paths, ct);
        return id is null ? null : "files:" + string.Join("\n", paths) + "\n" + id;
    }

    /// <summary>
    /// Whether a clearance of this same change, given for <paramref name="cleared"/>, takes in what the
    /// flag is about now. One given for the whole change does, and one given for files does when they
    /// include every file the flag names now.
    /// </summary>
    private static bool Covers(string? cleared, string? now)
    {
        if (string.IsNullOrEmpty(cleared) || cleared == now) return true;
        const string files = "files:";
        if (now is null || !cleared.StartsWith(files, StringComparison.Ordinal) || !now.StartsWith(files, StringComparison.Ordinal)) return false;
        // The last line is the change id of those files' diff, which is the same diff here.
        static IEnumerable<string> Paths(string about) => about[files.Length..].Split('\n').SkipLast(1);
        return Paths(now).All(Paths(cleared).ToHashSet(StringComparer.Ordinal).Contains);
    }

    /// <summary>What a flag is about, as the record says it to a person.</summary>
    private static string Describe(StewardFlag f, BranchChange change) =>
        !string.IsNullOrWhiteSpace(f.About) ? f.About.Trim()
        : PathsOf(f, change) is { } paths ? "its change to " + string.Join(", ", paths)
        : "the whole change";

    /// <summary>
    /// The flags the owner has cleared for the change as it stands: for this exact change, or for a
    /// flag raised now about the same thing it was cleared for (<see cref="FingerprintAsync"/>),
    /// however the rest of the branch has moved since. Those are also returned as <c>Carried</c>, for
    /// <see cref="RecordCarriedClearancesAsync"/>.
    /// </summary>
    private async Task<(HashSet<string> Cleared, List<(StewardFlag Flag, string About)> Carried)> ClearedAsync(string projectKey, Ticket t,
        BranchChange change, IReadOnlyList<StewardFlag> flags, CancellationToken ct)
    {
        var cleared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var carried = new List<(StewardFlag, string)>();
        if (string.IsNullOrEmpty(change.ChangeId)) return (cleared, carried);
        var held = await _db.StewardClearances.AsNoTracking()
            .Where(c => c.ProjectKey == projectKey && c.TicketId == t.Id).ToListAsync(ct);
        foreach (var c in held.Where(c => c.ChangeId == change.ChangeId && !NeverCleared.Contains(c.Flag)))
        {
            // A catch-up's flags are about the files it decided, and those can grow while its diff against
            // the slice reads the same (the other side moved, and was merged keeping the old text). The
            // clearance is for what the owner was shown.
            if (t.IsCatchUp && flags.FirstOrDefault(f => string.Equals(f.Flag, c.Flag, StringComparison.OrdinalIgnoreCase)) is { } f
                && !Covers(c.About, await FingerprintAsync(projectKey, t, f, change, ct))) continue;
            cleared.Add(c.Flag);
        }

        foreach (var f in flags.Where(f => f.Owner && !cleared.Contains(f.Flag) && !NeverCleared.Contains(f.Flag)))
        {
            var earlier = held.Where(c => string.Equals(c.Flag, f.Flag, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.About)).ToList();
            if (earlier.Count == 0) continue;
            var now = await FingerprintAsync(projectKey, t, f, change, ct);
            if (now is null || !earlier.Any(c => c.About == now)) continue;
            cleared.Add(f.Flag);
            carried.Add((f, now));
        }
        return (cleared, carried);
    }

    /// <summary>
    /// A clearance that held by what its flag is about rather than by the whole change, written down
    /// for the change as it now stands, with a line on the record saying why - so what was merged
    /// past is never only an inference from two hashes.
    /// </summary>
    private async Task RecordCarriedClearancesAsync(string projectKey, Ticket t, BranchChange change,
        List<(StewardFlag Flag, string About)> carried, CancellationToken ct)
    {
        if (carried.Count == 0 || string.IsNullOrEmpty(change.ChangeId)) return;
        foreach (var (f, about) in carried)
        {
            if (await _db.StewardClearances.AnyAsync(c => c.ProjectKey == projectKey && c.TicketId == t.Id
                    && c.Flag == f.Flag && c.ChangeId == change.ChangeId, ct)) continue;
            _db.StewardClearances.Add(new StewardClearance
            {
                ProjectKey = projectKey, TicketId = t.Id, Flag = f.Flag, ChangeId = change.ChangeId!, Sha = change.Tip, About = about,
            });
        }
        _db.StewardEntries.Add(new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Call, TicketId = t.Id,
            Text = $"Ticket {t.Id}: the owner's clearance of {string.Join(", ", carried.Select(c => $"'{c.Flag.Flag}'"))} still holds"
                + (change.Tip is { Length: >= 7 } tip ? $" at {tip[..7]}" : "")
                + ": the branch moved since it was cleared, but what the flag is about is the same as when the owner cleared it ("
                + string.Join("; ", carried.Select(c => $"{c.Flag.Flag}: {Describe(c.Flag, change)}")) + ").",
        });
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>A finished ticket's record, what it changed, and what about it a merge has to weigh.</summary>
    /// <summary>
    /// The most of a review sent in one answer. Past it, an MCP client saves the answer to a file the
    /// steward has no way to read whole - so a long review is sent as its head and its flags, and the
    /// rest by part.
    /// </summary>
    public const int ReviewMaxChars = 24000;

    /// <summary>The parts a long review is read in.</summary>
    public static readonly string[] ReviewParts = { "record", "checks", "findings", "flags" };

    public async Task<StewardReply> ReviewAsync(string projectKey, int ticketId, CancellationToken ct = default) =>
        await ReviewAsync(projectKey, ticketId, null, ct);

    public async Task<StewardReply> ReviewAsync(string projectKey, int ticketId, string? part, CancellationToken ct = default)
    {
        part = part?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(part) && !ReviewParts.Contains(part))
            return Refuse("bad-request", $"A review's parts are {string.Join(", ", ReviewParts)}.");
        var cfg = Config(projectKey);
        if (Off(cfg, projectKey) is { } off) return off;
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;

        var change = string.IsNullOrWhiteSpace(t.Branch) ? null : await _git.BranchChangeAsync(projectKey, t.Branch, ct);
        var flagged = change is null ? null : await FlaggedChangeAsync(projectKey, t, change, ct);
        var raised = flagged is null ? new List<StewardFlag>() : await FlagsAsync(cfg!, t, flagged, ct);
        var lastBackward = await _tickets.LastBackwardAtAsync(t.Id);
        var said =t.Comments.Where(c => c.Author != AuthorKind.System).OrderBy(c => c.CreatedAt).ToList();

        var notes = await OpenNotesAsync(projectKey, t.Id, ct);
        var qa = t.QaItems.OrderBy(q => q.Order).ToList();
        var findings = HandoffRequirements.CurrentGateFindings(t).ToList();

        // Every answer opens with this: which ticket, and what an earlier run meant to do about it -
        // first, because it is often why this review matters. Close each with steward_done_with.
        var reply = new Dictionary<string, object?>
        {
            ["id"] = t.Id,
            ["phase"] = t.Phase.ToString(),
            ["title"] = t.Title,
            ["yourNotes"] = notes.Select(n => new { n.Id, n.Text, n.At }),
        };
        var parts = new Dictionary<string, Dictionary<string, object?>>
        {
            ["record"] = new()
            {
                ["description"] = t.Description,
                ["summary"] = t.ImplementationSummary,
                ["workItems"] = t.WorkItems.OrderBy(w => w.Order).Select(w => new { w.Done, scope = w.Scope.ToString(), w.Text }),
                // A worker never edits the owner's own documents: the line it would have written is in
                // its comment under this heading, wherever in the record that comment now sits.
                ["forTheOwnersDocs"] = said.Where(c => Regex.IsMatch(c.Body, @"for the owner['’]s docs", RegexOptions.IgnoreCase))
                    .Select(c => new { by = c.Author.ToString(), @in = c.Phase?.ToString(), c.Body }),
                // The last things the phases said, newest last: the refinement hand-off is where open questions sit.
                ["comments"] = said.TakeLast(4).Select(c => new { by = c.Author.ToString(), @in = c.Phase?.ToString(), c.Body }),
            },
            ["checks"] = new()
            {
                ["codeReviewOnly"] = t.SkipQaTesting,
                ["qaShots"] = t.QaShots.Count,
                ["qaItems"] = qa.Select(q => new
                {
                    status = q.Status.ToString(),
                    verified = HandoffRequirements.IsVerified(q, lastBackward),
                    byInspection = q.PassedByInspection,
                    carriedOver = HandoffRequirements.IsCarriedOver(q, lastBackward),
                    expired = q.ExpiredAt is not null,
                    q.Text,
                    q.Note,
                }),
            },
            ["findings"] = new()
            {
                ["independentReview"] = findings.Select(f => new { f.Title, ruling = f.Ruling?.ToString(), why = f.RulingNote }),
            },
            ["flags"] = new()
            {
                ["sentBackBefore"] = await SendBacksAsync(t.Id),
                ["changed"] = change is null ? "this ticket has no branch" : change,
                ["flags"] = raised,
                // Owner flags the owner has cleared for this change as it stands: merge does not stop on these.
                ["clearedByOwner"] = flagged is null ? new List<string>() : (await ClearedAsync(projectKey, t, flagged, raised, ct)).Cleared.ToList(),
            },
        };

        if (!string.IsNullOrEmpty(part))
        {
            foreach (var kv in parts[part]) reply[kv.Key] = kv.Value;
            return new StewardReply("review", null, reply);
        }

        var whole = new Dictionary<string, object?>(reply);
        foreach (var p in parts.Values) foreach (var kv in p) whole[kv.Key] = kv.Value;
        if (System.Text.Json.JsonSerializer.Serialize(whole).Length <= ReviewMaxChars)
            return new StewardReply("review", null, whole);

        // Too long to send whole. The flags are what a merge stops on, so they always come; the rest
        // is counted, so the steward knows what it is asking for.
        foreach (var kv in parts["flags"]) reply[kv.Key] = kv.Value;
        reply["checksAtAGlance"] = new
        {
            items = qa.Count,
            passedAndCurrent = qa.Count(q => q.Status == QaStatus.Passed && HandoffRequirements.IsVerified(q, lastBackward)),
            byInspection = qa.Count(q => q.PassedByInspection),
            carriedOver = qa.Count(q => HandoffRequirements.IsCarriedOver(q, lastBackward)),
        };
        reply["findingsAtAGlance"] = new { findings = findings.Count, unruled = findings.Count(f => f.Ruling is null) };
        reply["parts"] = ReviewParts.ToDictionary(p => p, p => System.Text.Json.JsonSerializer.Serialize(parts[p]).Length);
        return new StewardReply("review",
            "Too long to send whole, so this is its head and its flags. Ask again with part = record, checks or findings for the "
            + "rest; 'parts' gives each one's size in characters.", reply);
    }

    /// <summary>The ticket's change itself. With <paramref name="path"/>, one file of it.</summary>
    public async Task<StewardReply> DiffAsync(string projectKey, int ticketId, string? path, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (Off(cfg, projectKey) is { } off) return off;
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;

        // A catch-up's diff against its slice is everything the parent did, reviewed and merged there
        // already; what this ticket did is its merge's resolution, so that is what is shown.
        var d = string.IsNullOrWhiteSpace(t.Branch) ? null
            : t.IsCatchUp ? await _git.CatchUpDiffAsync(projectKey, t.Branch, path, DiffMaxChars, ct)
            : await _git.BranchDiffAsync(projectKey, t.Branch, path, DiffMaxChars, ct);
        if (d is null) return Refuse("no-branch", $"Ticket {ticketId} has no branch to show.");
        if (t.IsCatchUp && !d.Value.Cut)
            return new StewardReply("diff", $"A catch-up of {t.CatchUpFrom}: its own commits on the slice, each merge shown as git log --remerge-diff - "
                + "the difference between git's automatic merge (conflict markers included) and the merge as committed. That is the resolution alone; "
                + "what either side brought unchanged is not here, because it was reviewed and merged on that side.", d.Value.Text);
        return new StewardReply("diff", d.Value.Cut
            ? $"Cut: the diff is {d.Value.Length} characters. Ask again with a path for one file's share of it."
            : null, d.Value.Text);
    }

    /// <summary>
    /// Check a finished ticket, then merge it into the base branch and close it.
    /// <para>
    /// Every answer short of "merged" names what to do instead, and none of them is an invitation
    /// to find another way: "owner" is asked about, "not-proved" and "check-failed" are sent back,
    /// "behind" is rebased, "check-timed-out" is left at review and merged again on a later run, and
    /// "check-could-not-run" is the machine and waits for its owner.
    /// </para>
    /// </summary>
    public async Task<StewardReply> MergeAsync(string projectKey, int ticketId, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        // Propose mode runs every check below and then says what it would have done. A feature-branch
        // steward in manage runs them too and, where they all hold, marks the ticket ready for the
        // owner's merge into the feature rather than merging it (ReadyForOwnerAsync).
        var readyOnly = cfg.StewardOnFeatures && cfg.StewardMode == StewardMode.Manage;
        if (cfg.StewardMode == StewardMode.Manage && !readyOnly)
            return Refuse("not-in-this-mode", cfg.StewardModeSetting == StewardMode.Full
                ? $"{cfg.DisplayName} does not deliver by a local merge, so its steward never merges: finishing this ticket is its owner's."
                : "The mode is manage, which never merges. Only the owner changes the mode.");

        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        if (t.Track != TicketTrack.Delivery) return Refuse("not-ready", "Only a delivery ticket is merged.");
        if (t.Phase != TicketPhase.NeedsReview)
            return Refuse("not-ready", $"Ticket {ticketId} is in {t.Phase}. Only a ticket at NeedsReview is merged.{await LeftReviewAsync(t)}");

        var change = string.IsNullOrWhiteSpace(t.Branch) ? null : await _git.BranchChangeAsync(projectKey, t.Branch, ct);
        if (change is null || change.Ahead == 0)
            return Refuse("nothing-to-merge", $"Ticket {ticketId} has no commits that the base lacks: there is nothing to merge. "
                + "If its review holds because what it asked for is already true on the base, close it with steward_close_unchanged, "
                + "saying why, then set its outcomes and note anything for release as after a merge. If the work should be "
                + "there and is not, send it back to NeedsImplementation saying so.");

        // Behind first, before any flag is put to the owner. A rebase can change the change - the
        // project's resolver renumbering a migration that collided - so an owner asked about a
        // stale tip clears a change that is not the one that would merge, and was asked again
        // after every rebase. Rebased first, the question is about the tip that merges.
        // Not for a feature's ticket: the merge into the feature is a merge commit, never a rebase,
        // and the feature moving under it is every other ticket of the feature landing. A conflict
        // between them is the merge's to say, and it changes nothing when it does.
        if (change.Behind > 0 && !cfg.StewardOnFeatures)
            return Refuse("behind", t.IsCatchUp
                ? $"The slice has moved by {change.Behind} commit(s) since this catch-up was made. Bring it up with steward_rebase - for a catch-up that merges the slice into it, never a rebase - then merge again."
                : $"The base has moved by {change.Behind} commit(s) since this branch was last rebased. Rebase it, then merge again.");

        var flagged = await FlaggedChangeAsync(projectKey, t, change, ct);
        var flags = await FlagsAsync(cfg, t, flagged, ct);
        var (cleared, carriedOver) = await ClearedAsync(projectKey, t, flagged, flags, ct);
        await RecordCarriedClearancesAsync(projectKey, t, flagged, carriedOver, ct);
        if (flags.Where(f => f.Owner && !cleared.Contains(f.Flag)).ToList() is { Count: > 0 } owners)
            return Refuse("owner", "These are the owner's to decide, not yours. Ask, and leave the ticket unmerged.", owners);
        if (flags.Where(f => f.Blocks).ToList() is { Count: > 0 } blocking)
            return Refuse("not-proved", "The work is not proved yet. Send it back saying exactly what each of these says.", blocking);

        // A feature's ticket goes into its feature by a merge commit pushed to origin, checked as
        // that commit before the push (MergeFeatureTicketAsync).
        if (cfg.StewardOnFeatures)
            return await MergeFeatureTicketAsync(projectKey, cfg, t, change, readyOnly, ct);

        // The branch holds everything the base has, so its tip is exactly the tree the merge will
        // make: checking it in its own worktree is checking the result.
        var checks = cfg.Steward.MergeChecks
            .Where(c => c.WhenChanged.Length == 0 || change.Files.Any(f => c.WhenChanged.Any(p =>
                f.StartsWith(p.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))).ToList();
        if (checks.Count > 0)
        {
            // In the ticket's own worktree when it is here and on the tip. Otherwise in one the board
            // makes at the tip: a ticket a worker host built has no worktree on this machine at all,
            // and one off the tip may be somebody's by hand - so it is left alone, not checked.
            var wt = t.WorktreePath;
            CheckTree? tree = null;
            if (string.IsNullOrWhiteSpace(wt) || !Directory.Exists(wt) || !await _git.WorktreeAtTipAsync(projectKey, wt, t.Branch!, ct))
            {
                tree = await _git.CheckTreeAsync(projectKey, t.Branch!, ct);
                if (tree.Dir is null)
                    return Refuse("check-could-not-run",
                        $"Ticket {ticketId} has no worktree on this machine at the tip of {t.Branch}, and one could not be made to check it in, "
                        + "so nothing is proved either way. Leave the ticket at NeedsReview and ask the owner once: this is the machine's to fix, not the ticket's.",
                        new { output = tree.Error });
                wt = tree.Dir;
            }

            // What the check is checking against, so a project's check can narrow itself to what the
            // ticket changed (a test runner's "--changed"). The base as a ref, not a commit: compared
            // three-dot from the tip, a base that moves while the check runs changes nothing.
            var env = new Dictionary<string, string> { [BaseRefVariable] = change.BaseRef };

            Task<StewardReply?> VerdictAsync(StewardCheck c, CheckRun run) => CheckVerdictAsync(projectKey, t, change, c, run, ct);

            try
            {
                if (cfg.Steward.ParallelChecks && checks.Count > 1)
                {
                    // All at once, answered by whichever settles it first. The first one that does
                    // stops the rest: a ticket already going back gains nothing from them, and a
                    // database suite left running is a machine kept busy for every other run.
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var running = checks.ToDictionary(
                        c => _git.RunMergeCheckAsync(wt, c, env, stop.Token), c => c);
                    StewardReply? verdict = null;
                    while (running.Count > 0 && verdict is null)
                    {
                        var done = await Task.WhenAny(running.Keys);
                        var c = running[done];
                        running.Remove(done);
                        verdict = await VerdictAsync(c, await done);
                    }
                    if (verdict is not null)
                    {
                        stop.Cancel();
                        // Wait for the ones stopped to be gone before the tree they run in is given back.
                        try { await Task.WhenAll(running.Keys); } catch { /* stopped: their answer is not wanted */ }
                        return verdict;
                    }
                }
                else
                {
                    foreach (var c in checks)
                        if (await VerdictAsync(c, await _git.RunMergeCheckAsync(wt, c, env, ct)) is { } verdict)
                            return verdict;
                }
            }
            finally
            {
                if (tree is not null) await tree.Release();
            }
        }

        if (cfg.StewardMode == StewardMode.Propose)
            return Proposed($"merge ticket {ticketId} into the base ({change.Stat}) and close it");

        // One merge at a time per project, from here to the merge commit: two tickets checked side by
        // side would otherwise each find the base where it was and both merge, the second carrying a
        // result no check ever saw - its tree with the first ticket's change in it.
        var gate = MergeGates.GetOrAdd(projectKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // The checks can outlast the call that started them (see StewardMerges), and so can outlast
            // the run. A change needs a run: one that has ended since gets no merge.
            if (!await RunOpenAsync(projectKey))
                return Refuse("no-run", $"The run ended while ticket {ticketId} was being checked, so it was not merged. Begin a run and merge it again.");

            // What was checked is the merge's result only while the base and the branch are where they
            // were when the checks started. Another merge landing in the meantime moved the base.
            if (checks.Count > 0)
            {
                var now = await _git.BranchChangeAsync(projectKey, t.Branch!, ct);
                if (now is null || now.Behind > 0 || now.Tip != change.Tip)
                    return Refuse("behind", now is { Behind: > 0 }
                        ? $"The base moved by {now.Behind} commit(s) while ticket {ticketId}'s checks ran - another merge landed - so what was checked is not what this merge would make. Rebase it, then merge again."
                        : $"Ticket {ticketId}'s branch moved while its checks ran, so what was checked is not what this merge would make. Merge it again.");
            }

            return await MergeCheckedAsync(projectKey, t, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// What one merge check's run says about a ticket: null when it holds, otherwise the answer -
    /// the machine's (could not run, ran out of time with nothing failing) or the ticket's (failed).
    /// Every merge's checks are judged here, a slice ticket's and a feature ticket's alike.
    /// </summary>
    private async Task<StewardReply?> CheckVerdictAsync(string projectKey, Ticket t, BranchChange change, StewardCheck c, CheckRun run,
        CancellationToken ct)
        {
            if (run.Ok)
            {
                // Passed only once its slow tests ran on their own: merged, and said so on the
                // record, so a test that is slow on every busy merge is still seen - by its name.
                if (run.RanAlone is { Count: > 0 } alone)
                {
                    _db.StewardEntries.Add(new StewardEntry
                    {
                        ProjectKey = projectKey, Kind = StewardEntryKind.Call, TicketId = t.Id,
                        Text = $"Merge check '{c.Name}' failed only on tests that ran out of their own time under load "
                               + $"({string.Join(", ", alone)}); run again on their own, they passed, so the check holds.",
                    });
                    await _db.SaveChangesAsync(ct);
                }
                return null;
            }
            // The command never got as far as checking anything. That is the machine, not the ticket.
            if (c.MachineFault.Length > 0 && Regex.IsMatch(run.Output, c.MachineFault, RegexOptions.IgnoreCase))
                return Refuse("check-could-not-run",
                    $"'{c.Name}' did not get as far as checking anything, so nothing is proved either way. Leave the ticket at NeedsReview and ask the owner once: this is the machine's to fix, not the ticket's.",
                    new { check = c.Name, output = run.Output });
            // Out of time with nothing failing in what it printed: proof of a slow machine, not
            // of a broken ticket. A check that is slow because many workers share the machine
            // is retried, and only when it runs out again on the same tip is it the owner's.
            if (run.TimedOut && (run.Failures?.Count ?? 0) == 0)
                return await TimedOutAsync(projectKey, t, change, c, run, false, ct);
            // Every failing test failed only by running out of its own time: the same busy
            // machine, seen one test at a time. Counted with the whole check running out.
            if (c.SlowFault.Length > 0 && CheckFailures.OnlySlow(run.Failures, c.SlowFault))
                return await TimedOutAsync(projectKey, t, change, c, run, true, ct);
            await RecordCheckFailedAsync(projectKey, t, change, c, run, ct);
            return Refuse("check-failed",
                run.TimedOut ? $"'{c.Name}' did not finish in {c.TimeoutMinutes} minutes on the merged result, and what it printed before then "
                               + "names failures. Send it back to NeedsImplementation with this: 'failing' is every line in the whole output "
                               + "that names a failure, 'output' is how it ended."
                             : $"'{c.Name}' fails on the merged result. Send it back to NeedsImplementation with this: "
                               + "'failing' is every line in the whole output that names a failure, 'output' is how it ended.",
                new { check = c.Name, failing = run.Failures ?? Array.Empty<string>(), output = run.Output });
        }

    /// <summary>
    /// A feature ticket that passed its review and flags, into its feature branch. The board's own
    /// feature merge (<see cref="TicketGitService.MergeIntoFeatureBaseAsync(string, string, string?, string?, Func{IReadOnlyList{FeatureMergeCommit}, Task{bool}}?, CancellationToken)"/>)
    /// writes a merge commit in every repo the ticket touched against origin's feature, fresh;
    /// before any is pushed the project's merge checks run on those commits, each in its own repo;
    /// and only then is each pushed - a plain push, which origin takes only as a fast-forward, so
    /// what was checked is exactly what lands, and a feature that moved meanwhile is "behind" and
    /// merged again onto where it is. In manage and propose nothing is pushed: every check runs,
    /// and the ticket is marked ready for the owner's merge, or the merge is said.
    /// <para>
    /// No lock is held across the checks: the push is the lock. Two tickets of one feature checked
    /// side by side each push only onto the commit they checked against, so the second is refused
    /// and checked again on top of the first.
    /// </para>
    /// </summary>
    private async Task<StewardReply> MergeFeatureTicketAsync(string projectKey, ProjectConfig cfg, Ticket t, BranchChange change,
        bool readyOnly, CancellationToken ct)
    {
        var feature = cfg.FeatureOf(t)!;
        var checks = cfg.Steward.MergeChecks
            .Where(c => c.WhenChanged.Length == 0 || change.Files.Any(f => c.WhenChanged.Any(p =>
                f.StartsWith(p.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))).ToList();
        if (cfg.IsMultiRepo)
        {
            // A check runs in one repo's tree, and a project of several has no tree of the whole.
            if (checks.FirstOrDefault(c => c.Repo.Length == 0) is { } whole)
                return Refuse("check-could-not-run",
                    $"Merge check '{whole.Name}' names no repo, and {cfg.DisplayName} is several repos, so there is no tree to run it in and "
                    + "nothing is proved either way. Leave the ticket at NeedsReview and ask the owner once to give the check its repo.",
                    new { check = whole.Name });
            checks = checks.Where(c => change.Files.Any(f => f.StartsWith(c.Repo + "/", StringComparison.OrdinalIgnoreCase))).ToList();
        }

        StewardReply? held = null;
        async Task<bool> BeforePushAsync(IReadOnlyList<FeatureMergeCommit> commits)
        {
            foreach (var c in checks)
            {
                var commit = cfg.IsMultiRepo
                    ? commits.FirstOrDefault(m => string.Equals(m.Dir, c.Repo, StringComparison.OrdinalIgnoreCase))
                    : commits.FirstOrDefault();
                if (commit is null) continue; // the merge brings nothing new into that repo
                var tree = await _git.RepoCheckTreeAtAsync(projectKey, commit.Dir, t.Branch!, commit.Sha, ct);
                if (tree.Dir is null)
                {
                    held = Refuse("check-could-not-run",
                        $"A tree at the merge into {feature} could not be made to run '{c.Name}' in, so nothing is proved either way. "
                        + "Leave the ticket at NeedsReview and ask the owner once: this is the machine's to fix, not the ticket's.",
                        new { check = c.Name, output = tree.Error });
                    return false;
                }
                try
                {
                    // What the check is checking against: origin's feature, which the commit merges into.
                    var env = new Dictionary<string, string> { [BaseRefVariable] = commit.BaseRef };
                    if (await CheckVerdictAsync(projectKey, t, change, c, await _git.RunMergeCheckAsync(tree.Dir, c, env, ct), ct) is { } verdict)
                    {
                        held = verdict;
                        return false;
                    }
                }
                finally { await tree.Release(); }
            }
            if (readyOnly || cfg.StewardMode == StewardMode.Propose) return false;
            // The checks can outlast the run that asked for them (StewardMerges). A change needs a run.
            if (!await RunOpenAsync(projectKey))
            {
                held = Refuse("no-run", $"The run ended while ticket {t.Id} was being checked, so it was not merged. Begin a run and merge it again.");
                return false;
            }
            return true;
        }

        var r = await _git.MergeIntoFeatureAsync(projectKey, t.Branch!, $"{t.Title} (#{t.Id})", BeforePushAsync, ct);
        if (held is not null) return held;
        if (r.Held)
            return cfg.StewardMode == StewardMode.Propose
                ? Proposed($"merge ticket {t.Id} into {feature} ({change.Stat}), push it there, and close it")
                : await ReadyForOwnerAsync(projectKey, t, feature, change, ct);
        if (!r.Ok)
        {
            var clashing = r.Repos.Where(x => x.Outcome == "conflict").ToList();
            if (clashing.Count > 0)
                return Refuse("conflict",
                    $"The merge into {feature} conflicts, and nothing was pushed. Send it back to NeedsImplementation naming these files - "
                    + "with kind rebase when the review otherwise holds.",
                    clashing.SelectMany(x => x.ConflictedFiles.Select(f => x.Dir.Length > 0 ? $"{x.Dir}/{f}" : f)).ToList());
            if (r.Repos.Any(x => x.Outcome == "merged"))
                return Refuse("partly-merged",
                    $"{r.Error} Call steward_merge for this ticket again: the repos that landed answer as already merged, and the rest are merged then.",
                    r.Repos.Select(x => new { x.Dir, x.Outcome }));
            if (r.Repos.Any(x => x.Outcome == "not-pushed"))
                return Refuse("behind",
                    $"Origin's {feature} moved while this was checked - another ticket of the feature landed - so nothing was pushed. "
                    + "Call steward_merge again: it merges onto where the feature is now, and checks that. Never rebase a feature's ticket.",
                    new { error = r.Error });
            return Refuse("refused", r.Error ?? "The merge was refused.");
        }

        var sha = r.MergeSha?[..Math.Min(7, r.MergeSha.Length)];
        await _tickets.SetMergedAsync(t.Id, r.MergeSha);
        await _tickets.TransitionAsync(t.Id, TicketPhase.Done, $"Merged into {feature} and pushed, at {sha}", TransitionActor.Steward);
        var review = _featureReview is null ? null : await _featureReview.AfterTicketMergedAsync(t.Id, projectKey, feature, ct);
        return new StewardReply("merged", null, new
        {
            into = feature, commit = sha, pushed = true, closed = true,
            repos = r.Repos.Select(x => new { x.Dir, x.Outcome, note = x.LocalNote }),
            featureReview = review,
        });
    }

    /// <summary>How a feature ticket's ready mark starts on the record; what finds the last one for the same tip.</summary>
    public const string ReadyMark = "Ready for the merge into";

    /// <summary>
    /// A feature's ticket that every check of <see cref="MergeAsync"/> passes, on a project whose
    /// steward does not merge into a feature yet: said on the ticket, where the owner presses the
    /// merge, and on the record as a call they can read back. Once per branch tip - a second
    /// steward_merge on the same tip says so and writes nothing.
    /// </summary>
    private async Task<StewardReply> ReadyForOwnerAsync(string projectKey, Ticket t, string feature, BranchChange change, CancellationToken ct)
    {
        var tip = change.Tip ?? change.ChangeId ?? "unknown";
        var mark = $"{ReadyMark} {feature} at {tip[..Math.Min(40, tip.Length)]}";
        var said = await _db.StewardEntries.AsNoTracking()
            .AnyAsync(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.Call && e.TicketId == t.Id && e.Text.StartsWith(mark), ct);
        var data = new { feature, change = change.Stat, files = change.Files };
        if (said)
            return new StewardReply("ready-for-owner", $"Already marked ready for the owner's merge into {feature} at this tip. Nothing more to do on it.", data);

        await _tickets.AddCommentAsync(t.Id,
            $"Reviewed by the steward: nothing holds this ticket - no flag is the owner's, nothing is unproved. "
            + $"It is ready for the merge into `{feature}` ({change.Stat}).", AuthorKind.Steward);
        _db.StewardEntries.Add(new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Call, TicketId = t.Id,
            Text = $"{mark}: every check held, so #{t.Id} was left at NeedsReview for the owner's merge.",
        });
        await _db.SaveChangesAsync(ct);
        return new StewardReply("ready-for-owner",
            $"Every check holds. The ticket is marked ready on the board, and its merge into {feature} is the owner's press: "
            + "leave it at NeedsReview and go on.", data);
    }

    /// <summary>Per project: one merge between its last look at the base and its merge commit. See <see cref="MergeAsync"/>.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> MergeGates = new(StringComparer.OrdinalIgnoreCase);

    private async Task<StewardReply> MergeCheckedAsync(string projectKey, Ticket t, CancellationToken ct)
    {
        var ticketId = t.Id;
        // The merge commit is named for the ticket, as it is when a person merges one from the board.
        var merged = await _git.MergeAsync(projectKey, t.Branch!, $"{t.Title} (#{t.Id})", null, ct);
        if (!merged.Ok)
            return merged.Conflicted
                ? Refuse("conflict", "The merge conflicts and was rolled back. Send it back to NeedsImplementation naming these files - with kind rebase when the review otherwise holds.", merged.ConflictedFiles)
                : Refuse("refused", merged.Error ?? "The merge was refused.");

        var sha = merged.MergeSha?[..Math.Min(7, merged.MergeSha.Length)];
        await _tickets.SetMergedAsync(ticketId, merged.MergeSha);
        await _tickets.TransitionAsync(ticketId, TicketPhase.Done, $"Merged into {merged.BaseBranch} at {sha}", TransitionActor.Steward);
        return new StewardReply("merged", null, new { commit = sha, closed = true });
    }

    /// <summary>
    /// The environment variable a merge check is handed the base ref in: what the ticket's branch is
    /// measured against (<see cref="BranchChange.BaseRef"/>), for a check that runs only what the
    /// change can reach. A check run any other way does not have it, and should run everything.
    /// </summary>
    public const string BaseRefVariable = "WHETSTONE_BASE_REF";

    /// <summary>How the board's record of a merge check that ran out of time starts; what finds the last one.</summary>
    internal const string TimedOutMark = "Merge check timed out";

    /// <summary>
    /// A merge check ran out of time and printed no failure. The first time on a branch tip it is
    /// left at review and a later run is owed to merge it again; the second time in a row on the
    /// same tip it is the owner's, as a check that could not run is. Each one goes on the record,
    /// which is also how the next one knows it is the second.
    /// </summary>
    private async Task<StewardReply> TimedOutAsync(string projectKey, Ticket t, BranchChange change, StewardCheck c,
        CheckRun run, bool slow, CancellationToken ct)
    {
        var tip = change.Tip ?? change.ChangeId ?? "unknown";
        tip = tip[..Math.Min(12, tip.Length)];
        var mark = $"{TimedOutMark} at {tip}:";
        var last = await _db.StewardEntries.AsNoTracking()
            .Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.Call && e.TicketId == t.Id
                        && e.Text.StartsWith(TimedOutMark))
            .OrderByDescending(e => e.Id).Select(e => e.Text).FirstOrDefaultAsync(ct);
        var again = last is not null && last.StartsWith(mark);

        _db.StewardEntries.Add(new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Call, TicketId = t.Id,
            Text = $"{mark} '{c.Name}' " + (slow ? "failed only on tests that ran out of their own time. "
                                                 : $"did not finish in {c.TimeoutMinutes} minutes and printed no failure. ")
                + (again ? "The second time on this tip, so it waits at NeedsReview for the owner."
                         : "Left at NeedsReview to merge again on a later run."),
        });
        if (!again) await StewardDue.MarkAsync(_db, projectKey, $"a merge check on #{t.Id} ran out of time");
        await _db.SaveChangesAsync(ct);
        if (!again) _heartbeat?.Wake();

        if (slow)
        {
            var slowData = new { check = c.Name, tip, failing = run.Failures ?? Array.Empty<string>(), output = run.Output };
            return again
                ? Refuse("check-could-not-run",
                    $"'{c.Name}' failed again on the same branch tip only on tests that ran out of their own time, and none of them "
                    + "failed an assertion. Nothing is proved either way: that is the machine too busy for the suite, not the ticket. "
                    + "Leave the ticket at NeedsReview and ask the owner once: whether the machine is too busy, or the tests' time "
                    + "limits are too short, is theirs.", slowData)
                : Refuse("check-timed-out",
                    $"'{c.Name}' failed only on tests that ran out of their own time, and none of them failed an assertion: that is a "
                    + "busy machine, not proof against the ticket. Do not send it back. Leave it at NeedsReview: a later run is already "
                    + "owed and merges it again then. If it happens again on the same tip, it becomes the owner's.", slowData);
        }
        var data = new { check = c.Name, minutes = c.TimeoutMinutes, tip, output = run.Output };
        return again
            ? Refuse("check-could-not-run",
                $"'{c.Name}' ran out of time again on the same branch tip, after {c.TimeoutMinutes} minutes, with no failure in what it printed. "
                + "Nothing is proved either way: a check this slow is the machine, not the ticket. Leave the ticket at NeedsReview "
                + "and ask the owner once: whether the machine is too busy, or the check's time limit is too short, is theirs.", data)
            : Refuse("check-timed-out",
                $"'{c.Name}' did not finish in {c.TimeoutMinutes} minutes, and nothing it printed names a failure: that is a busy "
                + "machine, not proof against the ticket. Do not send it back. Leave it at NeedsReview: a later run is already owed "
                + "and merges it again then. If it runs out of time again on the same tip, it becomes the owner's.", data);
    }

    /// <summary>
    /// Why a ticket is no longer at NeedsReview, from the transition that took it away - so a merge
    /// or a send-back refused as not-ready says where it went and who moved it, not only that it moved.
    /// Empty when it never was at review.
    /// </summary>
    private async Task<string> LeftReviewAsync(Ticket t)
    {
        var left = await _db.PhaseTransitions.AsNoTracking()
            .Where(p => p.TicketId == t.Id && p.From == TicketPhase.NeedsReview)
            .OrderByDescending(p => p.At).ThenByDescending(p => p.Id).FirstOrDefaultAsync();
        if (left is null) return "";
        var mins = (int)(DateTime.UtcNow - left.At).TotalMinutes;
        var when = mins < 2 ? "just now" : mins < 120 ? $"{mins} minutes ago" : $"{mins / 60} hours ago";
        var why = string.IsNullOrWhiteSpace(left.Reason) ? "" : $": {Head(left.Reason.Trim(), 300)}";
        return $" It left NeedsReview for {left.To} {when}, moved by {left.Actor.ToString().ToLowerInvariant()}{why}."
            + " Nothing for you to do about it now: it comes back to review by itself.";
    }

    /// <summary>
    /// Close a ticket at review that has nothing to merge, because what it asked for is already true
    /// on the base. Only in full mode, which is the mode that closes tickets; only at NeedsReview;
    /// only when the branch really has no commit the base lacks. The reason goes on the record.
    /// </summary>
    public async Task<StewardReply> CloseUnchangedAsync(string projectKey, int ticketId, string why, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        if (cfg.StewardMode == StewardMode.Manage)
            return Refuse("not-in-this-mode", "Closing a ticket is the owner's in this mode. Ask them, with the ticket's id.");
        why = why?.Trim() ?? "";
        if (why.Length == 0) return Refuse("bad-request", "Say why there is nothing to merge: what on the base already does what it asked.");
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        if (t.Track != TicketTrack.Delivery) return Refuse("not-ready", "Only a delivery ticket is closed this way.");
        if (t.Walkthrough)
            return Refuse("board", $"Ticket {ticketId} is a walk-through: the board closes it at the start of the next run, and calls its outcome done with it. Leave it at NeedsReview.");
        if (t.Phase != TicketPhase.NeedsReview)
            return Refuse("not-ready", $"Ticket {ticketId} is in {t.Phase}. Only a ticket at NeedsReview is closed.{await LeftReviewAsync(t)}");
        var change = string.IsNullOrWhiteSpace(t.Branch) ? null : await _git.BranchChangeAsync(projectKey, t.Branch, ct);
        if (change is not null && change.Ahead > 0)
            return Refuse("has-commits", $"Ticket {ticketId} has {change.Ahead} commit(s) the base lacks. It is merged, not closed.");
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"close ticket {ticketId} unchanged: {Head(why, 200)}");

        _db.StewardEntries.Add(new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Call, TicketId = ticketId,
            Text = $"Closed with nothing to merge. {why}",
        });
        await _db.SaveChangesAsync(ct);
        await _tickets.TransitionAsync(ticketId, TicketPhase.Done, $"Closed with nothing to merge: {Head(why, 300)}", TransitionActor.Steward);
        return new StewardReply("closed", null, new { closed = true });
    }

    /// <summary>
    /// Close a ticket that needs no work - what it reports is not a bug, the base already does it, it
    /// repeats another ticket, or it is no longer wanted - with its resolution, instead of leaving it
    /// blocked for the owner to delete. The ticket stays, so it is still counted as filed, and as
    /// closed without work, in every mart that counts tickets.
    /// <para>
    /// The limits are here, not in the prompt: full mode only, as for every close; never a ticket the
    /// owner filed, whose worth is theirs to judge; never one with commits its base lacks, which is
    /// work to merge or send back, not to drop; never one a run is working; at most
    /// <see cref="StewardConfig.ClosedPerDay"/> a day. The reason goes on the ticket and the record.
    /// </para>
    /// </summary>
    public async Task<StewardReply> CloseNotNeededAsync(string projectKey, int ticketId, string resolution, string why,
        int? duplicateOf = null, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        if (cfg.StewardMode == StewardMode.Manage)
            return Refuse("not-in-this-mode", "Closing a ticket is the owner's in this mode. Ask them, with the ticket's id and why it needs no work.");
        if (!Enum.TryParse<TicketResolution>(resolution, true, out var r) || !Enum.IsDefined(r))
            return Refuse("bad-request", $"Unknown resolution '{resolution}'. Use NotABug, AlreadyFixed, Duplicate or NotNeeded.");
        why = why?.Trim() ?? "";
        if (why.Length == 0)
            return Refuse("bad-request", "Say why it needs no work, and what shows it: the decision (#n), the commit or ticket that fixed it, or what the code does.");
        if (r == TicketResolution.Duplicate && duplicateOf is null)
            return Refuse("bad-request", "A duplicate names the ticket it repeats (duplicateOf).");
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        if (t.Origin == TicketOriginKind.Owner)
            return Refuse("owner", $"The owner filed ticket {ticketId}, so whether it is needed is theirs. Ask them, with the ticket's id and why it needs no work.");
        if (t.Track != TicketTrack.Delivery) return Refuse("not-ready", "Only a delivery ticket is closed this way.");
        if (t.Walkthrough) return Refuse("refused", "A slice's walk-through is the board's: it is filed and closed by the board, not by you.");
        if (TicketService.CloseUnneededProblem(t) is { } problem) return Refuse("not-ready", problem);
        if (r == TicketResolution.Duplicate)
        {
            var (other, none) = await TicketOfAsync(projectKey, duplicateOf!.Value);
            if (other is null) return none!;
            if (other.Id == t.Id) return Refuse("bad-request", "A ticket does not duplicate itself.");
        }
        var change = string.IsNullOrWhiteSpace(t.Branch) ? null : await _git.BranchChangeAsync(projectKey, t.Branch, ct);
        if (change is not null && change.Ahead > 0)
            return Refuse("has-commits", $"Ticket {ticketId} has {change.Ahead} commit(s) its base lacks. That is work: it is reviewed and merged, " +
                "or sent back - or, if it should be thrown away, the owner's to decide. Ask.");
        var closed = await ClosedTodayAsync(projectKey, ct);
        if (closed >= cfg.Steward.ClosedPerDay)
            return Refuse("limit", $"{cfg.Steward.ClosedPerDay} tickets have been closed as not needed today. Leave the rest for tomorrow's runs.");

        var label = TicketService.ResolutionLabel(r) + (r == TicketResolution.Duplicate ? $" of #{duplicateOf}" : "");
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"close ticket {ticketId} as {label}: {Head(why, 200)}");

        _db.StewardEntries.Add(new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Call, TicketId = ticketId,
            Text = $"Closed as {label}, with no work done. {why}",
        });
        await _db.SaveChangesAsync(ct);
        await _tickets.CloseUnneededAsync(ticketId, r, why, TransitionActor.Steward, r == TicketResolution.Duplicate ? duplicateOf : null);
        return new StewardReply("closed", null, new
        {
            closed = true, resolution = r.ToString(), closedToday = $"{closed + 1}/{cfg.Steward.ClosedPerDay}",
            next = t.PlanUnit is null ? null : "It was a slice's ticket: set its outcome if this close settles it, as after a merge.",
        });
    }

    /// <summary>How many tickets this project's steward has closed as not needed since this machine's midnight.</summary>
    private Task<int> ClosedTodayAsync(string projectKey, CancellationToken ct = default)
    {
        var since = DateTime.Today.ToUniversalTime();
        return _db.PhaseTransitions.AsNoTracking()
            .Where(p => p.ProjectKey == projectKey && p.Actor == TransitionActor.Steward && p.To == TicketPhase.Done && p.At >= since)
            .Join(_db.Tickets.AsNoTracking().Where(x => x.Resolution != null), p => p.TicketId, x => x.Id, (p, _) => p.TicketId)
            .Distinct().CountAsync(ct);
    }

    /// <summary>
    /// What a ticket is right now, as far as a merge's answer depends on it: its phase, its branch's
    /// tip, and how far it is from the base either way. See <see cref="StewardMerges"/>.
    /// </summary>
    public async Task<string?> MergeStampAsync(string projectKey, int ticketId, CancellationToken ct = default)
    {
        var t = await _db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == ticketId && x.ProjectKey == projectKey, ct);
        if (t is null) return null;
        var change = string.IsNullOrWhiteSpace(t.Branch) ? null : await _git.BranchChangeAsync(projectKey, t.Branch, ct);
        return $"{t.Phase}|{change?.Tip}|{change?.Behind}|{change?.Ahead}";
    }

    /// <summary>
    /// What the open-at-once limit counts. A ticket parked in Backlog is not being worked, and one
    /// waiting on another ticket cannot be: counting either let a deep chain of dependents fill the
    /// limit and stop the steward filing the independent work that would have used the free berths.
    /// So the limit counts the rest, and <see cref="OpenCeiling"/> still bounds the whole board.
    /// </summary>
    private async Task<OpenCount> OpenCountAsync(IReadOnlyList<Ticket> all)
    {
        var open = all.Where(t => t.Phase != TicketPhase.Done).ToList();
        var parked = open.Count(t => t.Phase == TicketPhase.Backlog);
        var live = open.Where(t => t.Phase != TicketPhase.Backlog).Select(t => t.Id).ToList();
        var waiting = _deps is null || live.Count == 0 ? 0 : (await _deps.BlockedTicketIdsAsync(live)).Count;
        return new OpenCount(open.Count - parked - waiting, waiting, parked, open.Count);
    }

    /// <summary>Every open ticket, waiting or parked, counted against twice the open limit.</summary>
    internal static int OpenCeiling(StewardConfig s) => s.OpenAtOnce * 2;

    private record OpenCount(int Counted, int Waiting, int Parked, int Total)
    {
        public string Say() => $"{Waiting} more waiting on another ticket, {Parked} parked in Backlog";
    }

    public async Task<StewardReply> RebaseAsync(string projectKey, int ticketId, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        if (string.IsNullOrWhiteSpace(t.Branch)) return Refuse("no-branch", $"Ticket {ticketId} has no branch.");
        // A feature's ticket reaches its feature by a merge commit, so the feature moving is never a
        // reason to rewrite it; a conflict with the feature goes back to a worker, who sees the files.
        if (cfg.StewardOnFeatures)
            return Refuse("not-in-this-mode", $"Ticket {ticketId} merges into its feature branch by a merge, not a rebase, so there is nothing "
                + "to rebase here. If it conflicts with the feature, send it back to NeedsImplementation with kind rebase, naming the files.");
        if (t.Phase != TicketPhase.NeedsReview)
            return Refuse("not-ready", $"Ticket {ticketId} is in {t.Phase}. A branch is only rebased from here while it waits at NeedsReview: at any other time a worker may be in it.{await LeftReviewAsync(t)}");
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"rebase {t.Branch} onto the base");

        // A rebase a killed run left stopped in this ticket's worktree holds the branch, and no run
        // will start there again to clear it. At NeedsReview no run is in it, so it is cleared here -
        // without moving the branch - and kept, rather than put to the owner as a stale worktree.
        var (keptStopped, stuck) = await _git.ClearStoppedRebasesAsync(projectKey, t.Branch, ct);
        foreach (var k in keptStopped)
            await _tickets.AddCommentAsync(t.Id, TicketGitService.SayStoppedRebaseKept(k, t.Branch), AuthorKind.System);
        if (stuck is not null) return Refuse("refused", stuck);

        // A catch-up's work is its merge commit, which a rebase would flatten: it is brought up by
        // merging the slice into it instead, and a conflict there goes back like a rebase's does.
        if (t.IsCatchUp)
        {
            var m = await _git.MergeSliceIntoCatchUpAsync(projectKey, t.Branch, ct);
            if (m.Conflicted) return Refuse("conflict", "Merging the slice into this catch-up conflicts, and was rolled back: nothing was changed. "
                + "Send it back to NeedsImplementation naming these files, with kind rebase: its implementation run merges the slice in and resolves them.", m.ConflictedFiles);
            if (!m.Ok) return Refuse("refused", m.Error ?? "The slice could not be merged into the catch-up.");
            return new StewardReply("rebased", "A catch-up is brought up by merging its slice into it, never rebased: its merge commit is its work.",
                new { branch = t.Branch, from = m.PreviousSha, to = m.NewSha, merged = true });
        }

        var before = await _git.BranchChangeAsync(projectKey, t.Branch, ct);
        var r = await _git.RebaseAsync(projectKey, t.Branch, ct);
        if (r.Conflicted) return Refuse("conflict", "The rebase conflicts and was rolled back: nothing was changed. Send it back to NeedsImplementation naming these files - with kind rebase when the review otherwise holds." +
            (r.Error is { } e && e.Contains("resolver") ? $" {e}" : ""), r.ConflictedFiles);
        if (!r.Ok) return Refuse("refused", r.Error ?? "The rebase was refused.");
        if (r.Resolved.Count == 0)
            return new StewardReply("rebased", null, new { branch = t.Branch, from = r.PreviousSha, to = r.NewSha, resolved = r.Resolved });

        var carried = await CarryClearancesAsync(projectKey, t.Id, before, r, ct);
        return new StewardReply("rebased",
            $"The project's rebase resolver settled {string.Join(", ", r.Resolved)}, so the change itself moved: its merge checks run again on the new tip. What it did: {string.Join(" | ", r.Output.Where(l => l.StartsWith("[rebase-resolve")))}"
            + (carried.Count > 0 ? $" The owner's clearance of {string.Join(", ", carried)} carried over to the new tip, because the resolver's settling is not rework: do not ask about it again." : ""),
            new { branch = t.Branch, from = r.PreviousSha, to = r.NewSha, resolved = r.Resolved, clearancesCarried = carried });
    }

    /// <summary>
    /// A rebase whose only conflicts the project's resolver settled - a migration that collided on
    /// its number, renumbered with its SQL proved the same - changes the change's id without being
    /// rework. A clearance the owner gave the change before it keeps holding after it, and the
    /// record says so. Without this an owner's clearance lapsed at every renumber, and on a busy
    /// base the next collision landed before the owner had cleared it again.
    /// <para>
    /// It rests on the resolver's contract (TicketGitService, RebaseResolverOf): it settles only
    /// conflicts with one right answer, and what it stages does not change what the change does.
    /// A rebase that conflicted on anything it declined never gets here - it was rolled back.
    /// </para>
    /// </summary>
    private async Task<List<string>> CarryClearancesAsync(string projectKey, int ticketId, BranchChange? before, RebaseResult r, CancellationToken ct)
    {
        var carried = new List<string>();
        if (string.IsNullOrEmpty(before?.ChangeId)) return carried;
        var t = await _db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == ticketId && x.ProjectKey == projectKey, ct);
        var after = string.IsNullOrWhiteSpace(t?.Branch) ? null : await _git.BranchChangeAsync(projectKey, t.Branch, ct);
        if (string.IsNullOrEmpty(after?.ChangeId) || after.ChangeId == before.ChangeId) return carried;

        var held = await _db.StewardClearances
            .Where(c => c.ProjectKey == projectKey && c.TicketId == ticketId && c.ChangeId == before.ChangeId)
            .ToListAsync(ct);
        foreach (var c in held.Where(c => !NeverCleared.Contains(c.Flag)))
        {
            if (await _db.StewardClearances.AnyAsync(x => x.ProjectKey == projectKey && x.TicketId == ticketId
                    && x.Flag == c.Flag && x.ChangeId == after.ChangeId, ct)) continue;
            _db.StewardClearances.Add(new StewardClearance
            {
                ProjectKey = projectKey, TicketId = ticketId, Flag = c.Flag, ChangeId = after.ChangeId, Sha = after.Tip,
                About = c.About,
            });
            carried.Add(c.Flag);
        }
        if (carried.Count == 0) return carried;

        _db.StewardEntries.Add(new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Call, TicketId = ticketId,
            Text = $"Ticket {ticketId}: the owner's clearance of {string.Join(", ", carried.Select(f => $"'{f}'"))} carried over a rebase"
                + $" ({Short(r.PreviousSha)} to {Short(r.NewSha)}) whose only conflicts the project's resolver settled"
                + $" ({string.Join(", ", r.Resolved)}). That is bookkeeping, not rework of what was cleared.",
        });
        await _db.SaveChangesAsync(ct);
        return carried;

        static string Short(string? sha) => string.IsNullOrEmpty(sha) ? "?" : sha[..Math.Min(7, sha.Length)];
    }

    /// <summary>
    /// Return a finished ticket with a note saying what is wrong, where, and what done looks like.
    /// To NeedsImplementation when code must change, NeedsRefinement when the code is right but a
    /// check or the record is missing, NeedsSpeculation when the plan was wrong.
    /// </summary>
    public async Task<StewardReply> SendBackAsync(string projectKey, int ticketId, string phase, string note, CancellationToken ct = default)
        => await SendBackAsync(projectKey, ticketId, phase, note, SendBackKind.Change, ct);

    /// <summary>
    /// What a send-back is for. <see cref="SendBackKind.Change"/> is the ordinary kind: something
    /// in the work is wrong. The other two are the two reasons finished, reviewed work used to go
    /// round the whole loop for nothing - and each now costs only what it needs.
    /// </summary>
    public enum SendBackKind
    {
        Change,
        /// <summary>
        /// The review holds and only the rebase failed. It goes back as a conflict, so it is logged as a
        /// <see cref="RebaseReturn"/>: the run that rebases it judges whether the rebase reaches what
        /// QA and refinement passed, and only then does it go through them again.
        /// </summary>
        Rebase,
        /// <summary>
        /// The review holds and a merge check failed on something the ticket does not touch. Nothing
        /// moves: the ticket stays at NeedsReview and a later run merges it again. The same test failing
        /// again at the same tip is the owner's, and so is a tip held <see cref="RerunsPerTip"/> times.
        /// </summary>
        Rerun,
    }

    /// <summary>How the record of a merge re-run held at review starts; what finds the last one.</summary>
    public const string RerunMark = "Merge re-run held";

    public async Task<StewardReply> SendBackAsync(string projectKey, int ticketId, string phase, string note, SendBackKind kind,
        CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        var allowed = new[] { TicketPhase.NeedsImplementation, TicketPhase.NeedsRefinement, TicketPhase.NeedsSpeculation };
        if (!Enum.TryParse<TicketPhase>(phase, true, out var to) || !allowed.Contains(to))
            return Refuse("bad-request", $"Send back to one of: {string.Join(", ", allowed)}.");
        if (string.IsNullOrWhiteSpace(note) || note.Trim().Length < 40)
            return Refuse("bad-request", "The note is what the next run works from: say what is wrong, where, and what done looks like.");

        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        if (t.Phase != TicketPhase.NeedsReview && !Gates.Contains(t.Phase))
            return Refuse("not-ready", $"Ticket {ticketId} is in {t.Phase}. Only a ticket at NeedsReview, NeedsApproval or "
                + $"NeedsImplementationReview is sent back from here.{await LeftReviewAsync(t)}");
        // A gate the owner put the ticket on by hand is theirs to pass or send back, not ours.
        if (Gates.Contains(t.Phase) && await OwnerPlacedAsync(t, ct))
            return Refuse("owner", $"The owner put ticket {ticketId} at {t.Phase} by hand, so they mean to look themselves. Leave it there.");
        if (kind != SendBackKind.Change && t.Phase != TicketPhase.NeedsReview)
            return Refuse("refused", $"A {kind.ToString().ToLowerInvariant()} send-back is for reviewed work at NeedsReview; ticket {ticketId} is at {t.Phase}.");
        if (kind == SendBackKind.Rebase && to != TicketPhase.NeedsImplementation)
            return Refuse("refused", "A rebase goes to NeedsImplementation: only an implementation run can settle a conflict.");
        if (kind == SendBackKind.Rerun)
            return await HoldForRerunAsync(projectKey, cfg, t, note, ct);

        var before = await SendBacksAsync(ticketId);
        if (before >= cfg.Steward.SendBacksPerTicket)
            return Refuse("limit", $"Ticket {ticketId} has been sent back {before} time(s) already. The next is the owner's: ask.");
        // Each gate has one way back. Not left to CanTransition: NeedsApproval to NeedsImplementation
        // is the board's approve edge, and a send-back through it would build the plan it rejects.
        var gateBack = t.Phase switch
        {
            TicketPhase.NeedsApproval => TicketPhase.NeedsSpeculation,
            TicketPhase.NeedsImplementationReview => TicketPhase.NeedsImplementation,
            _ => (TicketPhase?)null,
        };
        if (gateBack is { } back && to != back)
            return Refuse("refused", $"A ticket at {t.Phase} goes back to {back}. To let it through, approve it (steward_approve).");
        if (!PhaseMachine.CanTransition(t.Phase, to, t.Track))
            return Refuse("refused", $"The board does not allow {t.Phase} to {to}.");
        if (cfg.StewardMode == StewardMode.Propose)
            return Proposed($"send ticket {ticketId} back to {to} with: {Head(note, 200)}");

        // A rebase says so in its first line, which is the move's reason: "conflicts with" is what logs
        // it as a rebase return and counts its run as a conflict rather than a reviewer's changes.
        var head = kind == SendBackKind.Rebase
            ? $"Sent back to {to} ({before + 1} of {cfg.Steward.SendBacksPerTicket}): rebase only - the branch {RunEntryReasons.ConflictMarker} its base."
            : $"Sent back to {to} ({before + 1} of {cfg.Steward.SendBacksPerTicket}).";
        var body = $"{head}\n\n{note.Trim()}";
        if (to == TicketPhase.NeedsRefinement)
        {
            // Nothing to build: the note is the directive, and the move is a plain one.
            await _tickets.AddCommentAsync(ticketId, body, AuthorKind.Steward);
            await _tickets.TransitionAsync(ticketId, to, $"Sent back: {Head(note, 200)}", TransitionActor.Steward);
        }
        else
        {
            await _tickets.RequestChangesAsync(ticketId, body, null, shortLoop: false,
                replan: to == TicketPhase.NeedsSpeculation, actor: TransitionActor.Steward);
        }
        return new StewardReply("sent-back", null, new { to = to.ToString() });
    }

    /// <summary>How the board's record of a merge check that failed starts; what a hold reads to tell a repeat from a new flake.</summary>
    internal const string CheckFailedMark = "Merge check failed";

    /// <summary>Between the check's name and the tests it names, in a <see cref="CheckFailedMark"/> record.</summary>
    private const string FailedTestsSeparator = "' on: ";

    /// <summary>How many times one branch tip is held for a merge to run again before it is the owner's, however different each failure.</summary>
    internal const int RerunsPerTip = 3;

    /// <summary>
    /// A merge check failed with failures named. On the record, by the tests it named, so a hold for a
    /// re-run can tell the same test failing again (a repeat, the owner's) from a different one (a flake).
    /// </summary>
    private async Task RecordCheckFailedAsync(string projectKey, Ticket t, BranchChange change, StewardCheck c, CheckRun run, CancellationToken ct)
    {
        var tip = change.Tip ?? change.ChangeId ?? "unknown";
        tip = tip[..Math.Min(12, tip.Length)];
        var tests = CheckFailures.Tests(run.Failures);
        _db.StewardEntries.Add(new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Call, TicketId = t.Id,
            Text = $"{CheckFailedMark} at {tip}: '{c.Name}{FailedTestsSeparator}"
                + (tests.Count == 0 ? "(no failing test named)" : string.Join(" | ", tests)),
        });
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>The failing tests a <see cref="CheckFailedMark"/> record names; empty when it named none.</summary>
    private static IReadOnlyList<string> FailedTestsOf(string text)
    {
        var at = text.IndexOf(FailedTestsSeparator, StringComparison.Ordinal);
        if (at < 0) return Array.Empty<string>();
        var rest = text[(at + FailedTestsSeparator.Length)..];
        return rest.StartsWith('(') ? Array.Empty<string>()
            : rest.Split(" | ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// A merge check failed on something the ticket does not touch: hold it at review for a later run
    /// to merge again, rather than sending reviewed work round the loop to change nothing. A later failure
    /// at the same branch tip is held again only when the board can see it is a different test: one
    /// test failing twice at a tip is a repeat, and a repeat is the owner's. So is a failure that named
    /// no test, and a tip held <see cref="RerunsPerTip"/> times already.
    /// </summary>
    private async Task<StewardReply> HoldForRerunAsync(string projectKey, ProjectConfig cfg, Ticket t, string note, CancellationToken ct)
    {
        var change = string.IsNullOrWhiteSpace(t.Branch) ? null : await _git.BranchChangeAsync(projectKey, t.Branch, ct);
        var tip = change?.Tip ?? change?.ChangeId ?? "unknown";
        tip = tip[..Math.Min(12, tip.Length)];
        var mark = $"{RerunMark} at {tip}:";
        var failedMark = $"{CheckFailedMark} at {tip}:";
        var here = await _db.StewardEntries.AsNoTracking()
            .Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.Call && e.TicketId == t.Id
                        && (e.Text.StartsWith(mark) || e.Text.StartsWith(failedMark)))
            .OrderBy(e => e.Id).Select(e => e.Text).ToListAsync(ct);
        var holds = here.Count(e => e.StartsWith(mark));
        if (holds > 0)
        {
            var failures = here.Where(e => e.StartsWith(failedMark)).Select(FailedTestsOf).ToList();
            if (holds >= RerunsPerTip)
                return Refuse("owner", $"Ticket {t.Id} has been held {holds} times at this tip for a merge check to run again, and it failed "
                    + "each time. However different each failure, that many is not a flake to wave through again: ask the owner whether it is "
                    + "the machine, the tests, or the ticket.");
            // One failure per hold plus this one, each naming its tests: anything less, the board cannot tell a repeat from a flake.
            if (failures.Count <= holds || failures.Any(f => f.Count == 0))
                return Refuse("owner", $"Ticket {t.Id} was already held at this tip for a merge check to run again, and it failed again, "
                    + "and the board cannot see which tests failed each time to tell a new flake from a repeat: ask the owner whether it is "
                    + "the machine, the test, or the ticket.");
            var repeated = failures.SelectMany(f => f.Distinct()).GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (repeated.Count > 0)
                return Refuse("owner", $"Ticket {t.Id} was already held at this tip for a merge check to run again, and the same test failed "
                    + $"again: {string.Join(", ", repeated)}. A failure that repeats is not a flake you can wave through: ask the owner "
                    + "whether it is the machine, the test, or the ticket.", new { repeated });
        }
        if (cfg.StewardMode == StewardMode.Propose)
            return Proposed($"hold ticket {t.Id} at NeedsReview to merge again later: {Head(note, 200)}");

        _db.StewardEntries.Add(new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Call, TicketId = t.Id,
            Text = $"{mark} {Head(note, 400)} Left at NeedsReview to merge again on a later run.",
        });
        await StewardDue.MarkAsync(_db, projectKey, $"#{t.Id} waits to merge again after a merge check failed on something it does not touch");
        await _db.SaveChangesAsync(ct);
        _heartbeat?.Wake();
        return new StewardReply("held", $"Ticket {t.Id} stays at NeedsReview, and a later run merges it again. Nothing goes back to a worker: "
            + "the work is reviewed, and a check that fails on what it does not touch says nothing about it. If the same test fails again at this tip, "
            + $"or it has been held {RerunsPerTip} times here, it is the owner's.",
            new { tip });
    }

    // ---- blocked tickets, and tickets that were wrong -------------------------------

    /// <summary>Answer a blocked ticket from a decision already made, and return it to its queue.</summary>
    public async Task<StewardReply> AnswerBlockAsync(string projectKey, int ticketId, string answer, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        if (string.IsNullOrWhiteSpace(answer)) return Refuse("bad-request", "Say the answer, and the place that decides it.");
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        if (t.Phase != TicketPhase.Blocked) return Refuse("not-blocked", $"Ticket {ticketId} is in {t.Phase}, not Blocked.");

        var to = PhaseMachine.ResumeAfterBlock(t.PhaseBeforeBlock) ?? TicketPhase.NeedsSpeculation;
        if (cfg.StewardMode == StewardMode.Propose)
            return Proposed($"answer ticket {ticketId} and return it to {to} with: {Head(answer, 200)}");
        await _tickets.TransitionAsync(ticketId, to, answer.Trim(), TransitionActor.Steward);
        return new StewardReply("answered", null, new { to = to.ToString() });
    }

    /// <summary>Correct a ticket the steward itself got wrong: its title, its description, how it is tested, what its testing needs.</summary>
    public async Task<StewardReply> AmendAsync(string projectKey, int ticketId, string? title, string? description,
        bool? codeReviewOnly, IReadOnlyList<string>? needs = null, CancellationToken ct = default) =>
        await AmendAsync(projectKey, ticketId, title, description, codeReviewOnly, needs, null, null, ct);

    /// <summary>
    /// As above, and also whether the ticket stops at either review gate - its plan, or its build
    /// before QA - for a look, which the steward then gives (<see cref="ApproveAsync"/>).
    /// </summary>
    public async Task<StewardReply> AmendAsync(string projectKey, int ticketId, string? title, string? description,
        bool? codeReviewOnly, IReadOnlyList<string>? needs, bool? planReview, bool? implementationReview,
        CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        title = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        description = string.IsNullOrWhiteSpace(description) ? null : description;
        if (title is null && description is null && codeReviewOnly is null && needs is null && planReview is null && implementationReview is null)
            return Refuse("bad-request", "Give a title, a description, how it is tested, what its testing needs, which review gates it stops at, or more than one.");
        string? needsValue = null;
        if (needs is not null)
        {
            var (v, err) = cfg.NeedsFrom(needs);
            if (err is not null) return Refuse("bad-request", err);
            needsValue = v;
        }
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        // What its testing needs is not the ticket's words, so a linked ticket's can still be set.
        if (!string.IsNullOrEmpty(t.IssueKey) && (title is not null || description is not null || codeReviewOnly is not null))
            return Refuse("refused", "This ticket's words belong to its tracker issue, and that is the owner's to edit.");

        var what = string.Join(" and ", new[]
        {
            title is null ? null : "title",
            description is null ? null : "description",
            codeReviewOnly == true ? "testing (now read, not run)" : codeReviewOnly == false ? "testing (now tested in full)" : null,
            needsValue is null ? null
                : needsValue.Length == 0 ? "testing's needs (now nothing beyond what its branch takes)"
                : $"testing's needs (now {needsValue.Replace(",", ", ")}, whatever its branch changes)",
            planReview == true ? "plan gate (now stops for a look)" : planReview == false ? "plan gate (now passed through)" : null,
            implementationReview == true ? "build gate (now stops before QA for a look)"
                : implementationReview == false ? "build gate (now passed through)" : null,
        }.Where(x => x is not null));
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"amend ticket {ticketId}: {what}");

        // The plan line is the steward's own and is what ties the ticket to its outcomes on a read.
        if (description is not null && PlanLine(t) is { } line && !description.Contains(line)) description = $"{description.TrimEnd()}\n\n{line}";
        await _tickets.UpdateAsync(ticketId, title, description, null, null, null, null,
            requiresSpeculationReview: planReview, requiresImplementationReview: implementationReview,
            skipQaTesting: codeReviewOnly, needsResources: needsValue);
        await _tickets.AddCommentAsync(ticketId, $"Amended the {what}.", AuthorKind.Steward);
        return new StewardReply("amended");
    }

    private static string? PlanLine(Ticket t) =>
        t.PlanUnit is null ? null
            : $"**Slice**\n\nSlice {t.PlanUnit}{(string.IsNullOrWhiteSpace(t.PlanOutcomes) ? "" : $": {t.PlanOutcomes}")}.";

    // ---- the next tickets ---------------------------------------------------------

    /// <summary>
    /// File a ticket against an agreed slice. Parked first and queued last, because a
    /// ticket in a queue can be claimed within seconds - before its dependencies are on it.
    /// </summary>
    public async Task<StewardReply> CreateAsync(string projectKey, StewardTicketDraft d, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        // A feature's tickets are the owner's to file - with their story, their feature branch and
        // their order. There is no agreed slice here for a steward to file against.
        if (cfg.StewardOnFeatures)
            return Refuse("not-in-this-mode", $"{cfg.DisplayName}'s steward works on the tickets its owner filed on feature branches; it files none. "
                + "If one is missing, ask the owner (steward_ask_owner) or put it on their list.");

        var title = d.Title?.Trim() ?? "";
        if (title.Length is < 10 or > 110) return Refuse("bad-request", "The title is one line, 10 to 110 characters.");
        if ((d.Description?.Length ?? 0) < 200)
            return Refuse("bad-request", "The description is the whole ask. The agent that plans it has this and the repo and nothing else.");
        foreach (var part in new[] { "acceptance criteria", "out of scope" })
            if (!d.Description!.Contains(part, StringComparison.OrdinalIgnoreCase))
                return Refuse("bad-request", $"The description has no \"{part}\" part.");
        var priority = TicketPriority.Normal;
        if (!string.IsNullOrWhiteSpace(d.Priority)
            && (!Enum.TryParse(d.Priority, true, out priority) || !Enum.IsDefined(priority) || priority == TicketPriority.Critical))
            return Refuse("bad-request", "Priority is Lowest, Low, Normal or High. Critical is the owner's.");

        // Only an agreed unit may be worked, and only its own outcomes: the spec is read from git.
        var plan = await _git.PlanAsync(projectKey, ct);
        if (plan.Count == 0) return Refuse("no-plan", "This project has no plan to file tickets from.");
        var unit = plan.FirstOrDefault(u => u.Number == d.Unit);
        if (unit is null) return Refuse("bad-request", $"The plan has no unit numbered {d.Unit}.");
        if (!unit.Agreed) return Refuse("unit-not-agreed", $"{unit.File} is not agreed. Only the owner agrees a slice.");
        var outcomes = (d.Outcomes ?? Array.Empty<string>()).Select(o => o.Trim()).Where(o => o.Length > 0).Distinct().ToList();
        if (WalkthroughOf(cfg.Steward.Plan, unit) is { } walk && outcomes.Contains(walk))
            return Refuse("board", $"{walk} is the walk-through, and the board files it once every other outcome of the unit is done.");
        if (outcomes.Count == 0) return Refuse("bad-request", "Say which of the unit's outcomes this ticket delivers.");
        if (outcomes.Where(o => !unit.Outcomes.Contains(o)).ToList() is { Count: > 0 } unknown)
            return Refuse("bad-request", $"{unit.File} has no outcome {string.Join(", ", unknown)}.");

        var all = await _tickets.ListAsync(projectKey, null);
        var open = await OpenCountAsync(all);
        var s = await StewardDue.StateAsync(_db, projectKey);
        if (s.CreatedDay != Today()) { s.CreatedDay = Today(); s.CreatedCount = 0; }
        if (s.CreatedCount >= cfg.Steward.CreatedPerDay)
            return Refuse("limit", $"{cfg.Steward.CreatedPerDay} tickets have been created today. The next run continues.");
        if (open.Counted >= cfg.Steward.OpenAtOnce)
            return Refuse("limit", $"{open.Counted} tickets are open and workable ({open.Say()}), and {cfg.Steward.OpenAtOnce} is the most at once. Finish some first.");
        if (open.Total >= OpenCeiling(cfg.Steward))
            return Refuse("limit", $"{open.Total} tickets are open in all ({open.Say()}), and {OpenCeiling(cfg.Steward)} - twice the open limit - is the most however many of them wait. Finish some first.");
        if (all.FirstOrDefault(t => string.Equals(t.Title?.Trim(), title, StringComparison.OrdinalIgnoreCase)) is { } same)
            return Refuse("duplicate", $"Ticket {same.Id} ({same.Phase}) already has this title.");
        var dependsOn = (d.DependsOn ?? Array.Empty<int>()).Distinct().ToList();
        if (dependsOn.Where(id => all.All(t => t.Id != id)).ToList() is { Count: > 0 } missing)
            return Refuse("bad-request", $"It depends on tickets that are not this project's: {string.Join(", ", missing)}. "
                + "A slice holds only its own project's work. An outcome only another project can build is a question for the owner: ask whether to take it out of the slice.");
        var (needs, needsError) = cfg.NeedsFrom(d.Needs);
        if (needsError is not null) return Refuse("bad-request", needsError);

        if (cfg.StewardMode == StewardMode.Propose)
            return Proposed($"create \"{title}\" for slice {unit.Number} {string.Join(", ", outcomes)}"
                + (dependsOn.Count > 0 ? $", after {string.Join(", ", dependsOn)}" : "")
                + (d.PlanReview ? ", stopping at its plan for a look" : "")
                + (d.ImplementationReview ? ", stopping before QA for a look" : ""));

        var made = await _tickets.CreateAsync(projectKey, title, d.Description, null, null, TicketPhase.Backlog,
            requiresSpeculationReview: d.PlanReview, requiresImplementationReview: d.ImplementationReview,
            skipQaTesting: d.CodeReviewOnly, priority: priority, skipClassroomAnalysis: cfg.SkipClassroomAnalysisByDefault,
            filing: new TicketFiling(CreatedBy: TransitionActor.Steward));
        var row = await _db.Tickets.FirstAsync(t => t.Id == made.Id, ct);
        row.PlanUnit = unit.Number;
        row.PlanOutcomes = string.Join(", ", outcomes);
        row.NeedsResources = string.IsNullOrEmpty(needs) ? null : needs;
        row.Description = $"{d.Description!.TrimEnd()}\n\n{PlanLine(row)}";
        s.CreatedCount++;
        await _db.SaveChangesAsync(ct);

        if (_deps is not null)
            foreach (var dep in dependsOn)
                if (await _deps.AddLocalAsync(made.Id, null, dep, "built on this") is null)
                    return new StewardReply("created-but-parked", $"Could not add the dependency on {dep}. It is in Backlog.", new { id = made.Id });

        await _tickets.TransitionAsync(made.Id, TicketPhase.NeedsSpeculation,
            $"Filed for slice {unit.Number}: {string.Join(", ", outcomes)}", TransitionActor.Steward);
        return new StewardReply("created", null, new { id = made.Id, createdToday = $"{s.CreatedCount}/{cfg.Steward.CreatedPerDay}" });
    }

    /// <summary>Record where one outcome of a slice stands, and whether a ticket for it is still to be written.</summary>
    public async Task<StewardReply> SetOutcomeAsync(string projectKey, int unit, string outcome, string state,
        bool moreToFile, string? note, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        if (!Enum.TryParse<StewardOutcomeState>(state, true, out var st) || !Enum.IsDefined(st))
            return Refuse("bad-request", "State is NotStarted, InProgress or Done.");
        var plan = await _git.PlanAsync(projectKey, ct);
        var u = plan.FirstOrDefault(x => x.Number == unit);
        if (u is null || !u.Agreed) return Refuse("unit-not-agreed", $"Slice {unit} is not agreed.");
        outcome = outcome?.Trim() ?? "";
        if (!u.Outcomes.Contains(outcome)) return Refuse("bad-request", $"{u.File} has no outcome {outcome}.");
        if (outcome == WalkthroughOf(cfg.Steward.Plan, u) && st == StewardOutcomeState.Done)
            return Refuse("board", $"{outcome} is the walk-through: the board calls it done when its ticket passes QA, and nothing else does.");
        if (note?.Length > 400)
            return Refuse("bad-request", "The note is a line for the next run: what is left to file and what it waits on. 400 characters at most. What a merged ticket built is in the code.");
        if (st == StewardOutcomeState.Done && moreToFile)
            return Refuse("bad-request", "An outcome with a ticket still to be written is not done.");
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"mark {unit} {outcome} as {st}");

        var row = await _db.StewardOutcomes.FirstOrDefaultAsync(
            o => o.ProjectKey == projectKey && o.Unit == unit && o.Outcome == outcome, ct);
        if (row is null) _db.StewardOutcomes.Add(row = new StewardOutcome { ProjectKey = projectKey, Unit = unit, Outcome = outcome });
        row.State = st;
        row.MoreToFile = moreToFile;
        row.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return new StewardReply("recorded");
    }

    /// <summary>
    /// Write or revise a draft spec: any idea expanded in place, or a draft revised, whatever its
    /// number - numbers are the order slices were written in, not the order they are built. Never
    /// one that says it is agreed: that is a commit only the owner makes.
    /// </summary>
    public async Task<StewardReply> DraftUnitAsync(string projectKey, string fileName, string text, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        if (cfg.StewardOnFeatures)
            return Refuse("not-in-this-mode", $"{cfg.DisplayName}'s steward works on feature branches, not slices: there is nothing to draft.");
        var p = cfg.Steward.Plan;
        if (!p.Configured) return Refuse("no-plan", "This project has no plan folder to draft into.");

        var m = Regex.Match(fileName?.Trim() ?? "", p.UnitFile, RegexOptions.IgnoreCase);
        if (!m.Success || fileName!.Contains('/') || fileName.Contains('\\') || !int.TryParse(m.Groups[1].Value, out var number))
            return Refuse("bad-request", "Name the file the way the plan's other units are named, number first.");
        var plan = await _git.PlanAsync(projectKey, ct);
        var path = $"{p.UnitsDir}/{fileName.Trim()}";
        var there = plan.FirstOrDefault(u => u.Number == number);
        if (there is { Agreed: true })
            return Refuse("already-agreed", $"Slice {number} is agreed as {there.File}. A draft is written from an idea, or over a draft, and never over an agreed slice.");
        // A slice's number is the order it was written in, not the order it is built: any idea can be
        // the next one drafted, whatever is agreed above it. Only a plan from before ideas, which
        // drafts slices no idea stands for, numbers a new one after every slice it has.
        if (there is null && !plan.Any(u => u.Idea))
        {
            var last = plan.Select(u => u.Number).DefaultIfEmpty(0).Max();
            if (number != last + 1)
                return Refuse("not-next", $"Slice {last} is the plan's last, so a new slice is numbered {last + 1}.");
        }
        if (there is not null && !string.Equals(there.File, path, StringComparison.OrdinalIgnoreCase))
            return Refuse("exists", $"Slice {number} is already {(there.Idea ? "an idea" : "drafted")} as {there.File}. {(there.Idea ? "Expand" : "Revise")} that file, under its own name.");
        // A plan of ideas is drafted only from its ideas: the steward writes none, it expands the
        // next one in place. A plan from before ideas has none, and drafts as it always has.
        if (there is null && plan.Any(u => u.Idea))
            return Refuse("no-idea", $"There is no idea numbered {number} to expand. Ideas are the owner's: propose one with steward_ask_owner (idea).");

        var unit = TicketGitService.ReadUnit(p, number, path, text ?? "");
        if (unit.Agreed || !unit.Draft)
            return Refuse("bad-request", "Its status line must say it is a draft. Only the owner agrees a unit.");
        if (unit.Outcomes.Count == 0) return Refuse("bad-request", "The draft has no outcomes written the way the plan's other units write them.");
        // The story is the promise: every step cites the outcomes that make it true, and a story
        // too long to read is a slice too big to build (docs/slice-branches.md, section 7).
        var story = SliceStory.Check(text ?? "", unit.Outcomes);
        if (story.Errors.Count > 0)
            return Refuse("story", string.Join(" ", story.Errors), new { words = story.Words, notes = story.Notes });
        // A decision keeps its number when the owner settles it, and numbers are the project's,
        // once: one the register already holds would be two decisions under one name.
        var asks = UnitDecisions.Open(text ?? "").Select(d => d.Number).ToList();
        if (asks.Count > 0)
        {
            if (await _db.StewardDecisions.Where(d => d.ProjectKey == projectKey && asks.Contains(d.Number))
                    .Select(d => (int?)d.Number).FirstOrDefaultAsync(ct) is { } taken)
                return Refuse("number-taken", $"#{taken} is already decision #{taken} in the register. Number what the draft leaves open from steward_decisions' 'next'.");
        }
        if (cfg.StewardMode == StewardMode.Propose)
            return Proposed($"{(there is null ? "write" : "revise")} the draft spec {path} ({unit.Outcomes.Count} outcomes)");

        var (sha, unchanged, refusal) = await _git.CommitFileAsync(projectKey, path, text!,
            there is null ? $"A draft spec for slice {number}" : $"The draft spec for slice {number}, revised", ct);
        if (refusal is not null) return Refuse("refused", refusal);
        return unchanged ? new StewardReply("unchanged")
            : new StewardReply(there is null || there.Idea ? "drafted" : "revised", story.Notes.Count > 0 ? string.Join(" ", story.Notes) : null,
                new { file = path, outcomes = unit.Outcomes.Count, commit = sha, storyWords = story.Words, notCited = story.Uncited });
    }

    // ---- what goes to the owner, and the record ---------------------------------------

    /// <summary>Put one question to the owner, once: recorded where the board shows it, and announced.</summary>
    public async Task<StewardReply> AskAsync(string projectKey, StewardAsk a, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        var key = a.Key?.Trim() ?? "";
        if (!Regex.IsMatch(key, "^[a-z0-9-]{4,50}$"))
            return Refuse("bad-request", "The key is a short name for this question, lowercase with hyphens, like \"sms-provider\".");
        foreach (var (name, value) in new[] { ("question", a.Question), ("why", a.Why), ("heldUp", a.HeldUp) })
            if (string.IsNullOrWhiteSpace(value)) return Refuse("bad-request", $"\"{name}\" is missing.");
        var options = (a.Options ?? Array.Empty<BlockOption>()).Where(o => !string.IsNullOrWhiteSpace(o.Label)).ToList();
        // A question about a unit's open decisions is answered on those decisions themselves, so it
        // needs no options of its own - and has to name decisions the spec really leaves open, or
        // the owner is handed an empty sheet.
        var asks = (a.Decisions ?? Array.Empty<int>()).Distinct().ToList();
        var story = a.Story;
        // A feature-branch project has no slices: what an answer decides for is the feature its
        // ticket is on, read from the ticket here, or - said so - every feature, as a convention.
        string? aboutFeature = null;
        if (cfg.StewardOnFeatures)
        {
            if (a.Unit is not null || a.Slice is not null || asks.Count > 0 || story is not null || a.Idea is not null)
                return Refuse("bad-request", "This project works on feature branches and has no slices: ask about a feature's ticket "
                    + "(ticketId), with no unit, slice, decisions, story or idea.");
            if (a.TicketId is { } tid)
            {
                var (t, no) = await TicketOfAsync(projectKey, tid);
                if (t is null) return no!;
                if (!a.Convention) aboutFeature = cfg.FeatureOf(t);
            }
            else if (!a.Convention)
                return Refuse("bad-request", "Say what the answer decides for: name the ticket that raised it (ticketId), and it decides "
                    + "for that ticket's feature - or say it is a convention every feature keeps (convention).");
        }
        if (asks.Count > 0 && a.Unit is null) return Refuse("bad-request", "Name the unit whose open decisions these are.");
        if (story is not null && a.Unit is null) return Refuse("bad-request", "A story is a slice's: name the slice (unit) it belongs to.");
        if (a.Unit is not null && asks.Count == 0 && story is null)
            return Refuse("bad-request", "Name a unit with its open decisions, or with the sentence of its story an answer would change - or neither.");
        if (a.Idea is not null && (a.Unit is not null || asks.Count > 0))
            return Refuse("bad-request", "A proposed idea is its own question: ask it without a unit or decisions.");
        if (a.Unit is { } unitNo)
        {
            var spec = (await _git.PlanAsync(projectKey, ct)).FirstOrDefault(u => u.Number == unitNo);
            if (spec is null) return Refuse("bad-request", $"The plan has no unit numbered {unitNo}.");
            var open = UnitDecisions.Open(spec.Text).Select(d => d.Number).ToHashSet();
            if (asks.FirstOrDefault(n => !open.Contains(n)) is var missing and > 0)
                return Refuse("bad-request", $"#{missing} is not an open decision in {spec.File}. Only a decision written under \"To decide\" in the template's shape can be asked this way.");
            if (story is not null)
            {
                // Only a slice being built has a story that changes with the owner's answers: a
                // draft is the steward's to revise, and a built slice's story is never rewritten.
                if (!spec.Agreed) return Refuse("bad-request", $"{spec.File} is not agreed: revise the draft's story with steward_draft_unit instead.");
                if ((await BuiltUnitsAsync(cfg, ct)).Contains(unitNo))
                    return Refuse("bad-request", $"Slice {unitNo} is built: its story is history and is never rewritten. A later slice says what it changes.");
                if (string.IsNullOrWhiteSpace(story.Sentence) || !SliceStory.Has(spec.Text, story.Sentence))
                    return Refuse("bad-request", $"Quote the sentence exactly as {spec.File}'s story has it, once.");
                if ((story.Rewordings ?? new Dictionary<string, string>()).Count == 0)
                    return Refuse("bad-request", "Give the sentence's rewording under each option that changes it.");
                foreach (var label in story.Rewordings!.Keys)
                    if (options.All(o => !string.Equals(o.Label.Trim(), label.Trim(), StringComparison.OrdinalIgnoreCase)))
                        return Refuse("bad-request", $"\"{label}\" is not one of the options.");
            }
        }
        // What the answer will decide for (docs/slice-branches.md, section 4): a slice, or every
        // slice as a convention. A question that names a unit, or comes from a ticket of a slice,
        // says it already; any other has to say it, because "the whole project" is no longer one.
        int? aboutSlice = null;
        if (a.Slice is not null || a.Convention)
        {
            if (a.Slice is not null && a.Convention) return Refuse("bad-request", "A convention is every slice's: name a slice or say convention, not both.");
            if (a.Idea is not null) return Refuse("bad-request", "A proposed idea is its own question: ask it without a slice or convention.");
            if (a.Convention && a.Unit is not null) return Refuse("bad-request", "A convention is every slice's: ask it without a unit.");
            if (a.Slice is { } sn && a.Unit is { } un && sn != un) return Refuse("bad-request", $"The unit is slice {un}: the slice it decides for is that one.");
        }
        if (a.Idea is null && a.Unit is null && !cfg.StewardOnFeatures)
        {
            var ticketUnit = a.TicketId is { } tid
                ? await _db.Tickets.AsNoTracking().Where(t => t.Id == tid && t.ProjectKey == projectKey).Select(t => t.PlanUnit).FirstOrDefaultAsync(ct)
                : null;
            if (ticketUnit is null && a.Slice is null && !a.Convention)
                return Refuse("bad-request", "Say what the answer decides for: the slice (slice), or that it is a convention every slice keeps (convention).");
            if (a.Slice is { } sn)
            {
                if (ticketUnit is { } tu && tu != sn) return Refuse("bad-request", $"Ticket {a.TicketId} is slice {tu}'s: its answer decides for that slice.");
                if ((await _git.PlanAsync(projectKey, ct)).All(u => u.Number != sn)) return Refuse("bad-request", $"There is no slice {sn}.");
                if (await _db.StewardUnits.AsNoTracking().AnyAsync(u => u.ProjectKey == projectKey
                        && u.Unit == sn && (u.ReleasedAt != null || u.AbandonedAt != null), ct))
                    return Refuse("bad-request", $"Slice {sn} is over: what it decided retired with it. Ask for the slice that is changing it.");
                aboutSlice = sn;
            }
        }
        if (a.Idea is not null)
        {
            if (!cfg.Steward.Plan.Configured) return Refuse("no-plan", "This project has no plan folder for an idea.");
            if (IdeaRefusal(cfg.Steward.Plan, await _git.PlanAsync(projectKey, ct), a.Idea) is { } no) return Refuse("bad-request", no);
            // The owner says yes or no to the idea as written: the board's two answers, not the steward's.
            options = new List<BlockOption> { new(CommitIdea, $"Commit {a.Idea.File.Trim()} as written", true), new(LeaveIdeas) };
        }
        if (asks.Count == 0 || options.Count > 0)
        {
            if (options.Count < 2) return Refuse("bad-request", "Give at least two options, each with what it costs or rules out.");
            if (options.Count(o => o.Recommended) != 1)
                return Refuse("bad-request", "Mark exactly one option as the one you would pick.");
        }

        // What it touches is the steward's claim, made where the owner can see it: an override is
        // declared when it is asked about, never found afterwards.
        if (a.Touches is null)
            return Refuse("bad-request", "Say which decisions this bears on (touches), by number, from steward_decisions - an empty list when none does.");
        var touches = a.Touches.Distinct().ToList();
        if (touches.Count > 0)
        {
            var all = await RegisterAsync(projectKey, track: false, ct);
            var map = await IndexAsync(projectKey, all, ct);
            foreach (var n in touches)
            {
                var d = all.FirstOrDefault(x => x.Number == n);
                if (d is null) return Refuse("bad-request", $"There is no decision #{n}.");
                var st = StatusOf(d, map);
                if (st.Name == Withdrawn) return Refuse("bad-request", $"#{n} is withdrawn: there is nothing in force to touch.");
                if (st.Name == Retired)
                    return Refuse("bad-request", $"#{n} retired with its slice: its code is the decision now. Decide afresh for this slice, touching nothing.");
                if (st.Name == Replaced)
                    return Refuse("bad-request", $"#{n} no longer holds; touch what replaced it ({string.Join(", ", st.ReplacedBy.Select(r => $"#{r.By}"))}).");
            }
        }
        var changes = new Dictionary<string, List<int>>();
        foreach (var (label, nums) in a.Changes ?? new Dictionary<string, IReadOnlyList<int>>())
        {
            if (options.All(o => !string.Equals(o.Label.Trim(), label.Trim(), StringComparison.OrdinalIgnoreCase)))
                return Refuse("bad-request", $"\"{label}\" is not one of the options.");
            if (nums.FirstOrDefault(n => !touches.Contains(n)) is var stray and > 0)
                return Refuse("bad-request", $"An option can only change a decision the question touches; #{stray} is not in touches.");
            if (nums.Count > 0) changes[label.Trim()] = nums.Distinct().ToList();
        }

        var (citing, notWaiting) = await FollowUpsToCiteAsync(projectKey, a.FollowUps, ct);
        if (notWaiting is not null) return notWaiting;

        if (await _db.StewardQuestions.AnyAsync(q => q.ProjectKey == projectKey && q.Key == key, ct))
            return Refuse("already-asked", $"\"{key}\" has been asked already. A question is asked once.");
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"ask the owner: {a.Question.Trim()}");
        Cite(citing, $"question:{key}");

        _db.StewardQuestions.Add(new StewardQuestion
        {
            ProjectKey = projectKey,
            Key = key,
            Question = a.Question.Trim(),
            Why = a.Why.Trim(),
            OptionsJson = JsonSerializer.Serialize(options, Json),
            HeldUp = a.HeldUp.Trim(),
            TicketId = a.TicketId,
            PlanUnit = a.Unit ?? aboutSlice,
            Convention = a.Convention,
            Feature = aboutFeature,
            Decisions = asks.Count == 0 ? null : string.Join(",", asks),
            Touches = string.Join(",", touches),
            OptionChangesJson = changes.Count == 0 ? null : JsonSerializer.Serialize(changes, Json),
            ProposedFile = a.Idea?.File.Trim(),
            ProposedText = a.Idea?.Text,
            StorySentence = story?.Sentence.Trim(),
            StoryRewordingsJson = story is null ? null : JsonSerializer.Serialize(story.Rewordings, Json),
        });
        await _db.SaveChangesAsync(ct);

        var pick = options.FirstOrDefault(o => o.Recommended)?.Label
            ?? $"the spec's picks for {string.Join(", ", asks.Select(n => $"#{n}"))}";
        var notice = _notify is null ? null : await _notify.SendAsync("steward_question",
            $"{cfg.DisplayName} needs a decision",
            $"{a.Question.Trim()}\n\nI would pick: {pick}\n\nHeld up: {a.HeldUp.Trim()}"
            + (aboutFeature is null ? "" : $"\n\nFor the feature {aboutFeature}")
            + "\n\nAnswer it on the board, under Steward.", ct);
        return new StewardReply("asked", null, new { notice = notice is null ? "no notifier" : notice.Sent ? "sent" : notice.Message });
    }

    /// <summary>
    /// Take back a question the steward asked, because nothing hangs on it any more: what held it up
    /// was settled another way (a ticket fixed the cause, the work it was about was closed). It leaves
    /// the owner's list and the daily nudge, and decides nothing - a withdrawal is not an answer, so
    /// the register is untouched and no run is told anything was decided. The owner sees it with its
    /// reason, and can ask for it back or answer it anyway. Only a question still waiting.
    /// </summary>
    public async Task<StewardReply> WithdrawQuestionAsync(string projectKey, string key, string because, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        key = key?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(because))
            return Refuse("bad-request", "Say why nothing hangs on it any more (because), naming what settled it - the owner reads it beside the question.");
        var q = await _db.StewardQuestions.FirstOrDefaultAsync(x => x.ProjectKey == projectKey && x.Key == key, ct);
        if (q is null) return Refuse("not-waiting", $"No question named \"{key}\".");
        if (q.Answer is not null) return Refuse("not-waiting", $"\"{key}\" was answered on {q.AnsweredAt:yyyy-MM-dd}: an answer is the owner's and stands.");
        if (q.WithdrawnAt is not null) return Refuse("not-waiting", $"\"{key}\" was withdrawn on {q.WithdrawnAt:yyyy-MM-dd}.");
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"withdraw the question {key}: {because.Trim()}");
        q.WithdrawnAt = DateTime.UtcNow;
        q.WithdrawnBecause = Regex.Replace(because.Trim(), @"\s*\n\s*", " ");
        await _db.SaveChangesAsync(ct);
        return new StewardReply("withdrawn", null);
    }

    /// <summary>
    /// Add a line to the record the owner reads back: a call made for them about one ticket, or
    /// something to read before the base branch is released. Written once and never read again by
    /// the steward - which is what keeps it out of every later run.
    /// </summary>
    public async Task<StewardReply> RecordAsync(string projectKey, StewardEntryKind kind, int ticketId, string text,
        string? release = null, CancellationToken ct = default, string? when = null)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        if (kind == StewardEntryKind.OwnerSaid) return Refuse("refused", "What the owner said is the owner's to write.");
        if (string.IsNullOrWhiteSpace(text)) return Refuse("bad-request", "Say what was decided, and the place that decided it.");
        // A note for a release says what kind of thing it is, because that is how it is read back:
        // hundreds of them in the order tickets merged is a list nobody reads before a release.
        StewardReleaseKind? releaseKind = null;
        if (kind == StewardEntryKind.BeforeRelease)
        {
            if (ParseRelease(release) is not { } rk)
                return Refuse("bad-request", "Say what kind of note it is: migration, config, action, words, terms, docs or note. One note, one kind - "
                    + "a ticket that leaves a migration and wording to check gets two notes.");
            releaseKind = rk;
        }
        // A job says which side of the deploy it is on. Before holds the release; after waits for the
        // deploy and holds nothing - a job that needs what the release puts up, made to hold that
        // release, is a slice that can never go out.
        bool afterDeploy = false;
        if (releaseKind is StewardReleaseKind.Config or StewardReleaseKind.Action)
        {
            if (ParseWhen(when) is not { } w)
                return Refuse("bad-request", "Say when it is needed: 'before' when the release or the push needs it done first (a secret the "
                    + "deployed code reads, an account it calls) - it holds the release; 'after' when it needs what the deploy itself puts up "
                    + "(a role on a bucket the deploy creates, a step that reads from it) - it goes on the list linked to this slice and holds nothing.");
            afterDeploy = w;
        }
        else if (ParseWhen(when) == true)
            return Refuse("bad-request", "Only a job - config or action - can be for after the deploy. The other kinds are read with the release.");
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"note for ticket {ticketId}: {Head(text, 200)}");

        // Something to set up, or something the owner has to do, is a job and not reading: it goes on
        // the owner's to-do list, holding this release or waiting for its deploy (docs/owner-todo-plan.md).
        if (releaseKind is StewardReleaseKind.Config or StewardReleaseKind.Action)
        {
            var r = await OwnerTasks.AddAsync(new OwnerTaskDraft(projectKey, Head(text, OwnerTaskService.TitleMax), text.Trim(),
                releaseKind == StewardReleaseKind.Config ? "config" : "action", null, ticketId, t.PlanUnit,
                HoldsRelease: !afterDeploy, AfterRelease: afterDeploy), "steward", ct, requireBody: false);
            var flag = afterDeploy ? "afterRelease" : "holdsRelease";
            return r.Answer switch
            {
                "added" or "merged" => new StewardReply("noted", r.Why ?? (afterDeploy
                    ? "On the owner's to-do list for after this slice deploys; it does not hold the release."
                    : "On the owner's to-do list, holding this release."), r.Data),
                "possible-duplicate" => Refuse("possible-duplicate", r.Why + $" For a release, add with owner_todo_add and {flag} true, "
                    + (afterDeploy ? "or append to the one it is and say it is for after this slice deploys." : "or append to the one it is and say it holds this release."), r.Data),
                "not-a-job" => Refuse("not-a-job", r.Why + $" If it is a job for the owner's hands after all, owner_todo_add with {flag} true takes a plain title of its own.", r.Data),
                _ => Refuse(r.Answer, r.Why ?? "", r.Data),
            };
        }

        _db.StewardEntries.Add(new StewardEntry { ProjectKey = projectKey, Kind = kind, TicketId = ticketId, Text = text.Trim(), Release = releaseKind });
        await _db.SaveChangesAsync(ct);
        return new StewardReply("noted");
    }

    /// <summary>The longest a ticket note may be: one thing to do, not an essay.</summary>
    public const int TicketNoteMaxChars = 600;

    /// <summary>
    /// Write down something to do about one ticket, for later runs: it is shown by
    /// <see cref="ReviewAsync"/> and in every run's status until <see cref="DoneWithAsync"/> closes it.
    /// </summary>
    public async Task<StewardReply> NoteTicketAsync(string projectKey, int ticketId, string text, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        text = text?.Trim() ?? "";
        if (text.Length == 0) return Refuse("bad-request", "Say what is to be done, and when.");
        if (text.Length > TicketNoteMaxChars)
            return Refuse("bad-request", $"A ticket note is one thing to do, at most {TicketNoteMaxChars} characters. "
                + "A fact about the repo is not a ticket note; a call for the owner goes on the record.");
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"note on ticket {ticketId}: {Head(text, 200)}");

        var e = new StewardEntry { ProjectKey = projectKey, Kind = StewardEntryKind.TicketNote, TicketId = ticketId, Text = text };
        _db.StewardEntries.Add(e);
        await _db.SaveChangesAsync(ct);
        return new StewardReply("noted", null, new { id = e.Id });
    }

    /// <summary>Close a ticket note: what it said is done, or no longer to be done.</summary>
    public async Task<StewardReply> DoneWithAsync(string projectKey, int noteId, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        var e = await _db.StewardEntries.FirstOrDefaultAsync(
            x => x.Id == noteId && x.ProjectKey == projectKey && x.Kind == StewardEntryKind.TicketNote, ct);
        if (e is null) return Refuse("not-found", $"There is no ticket note {noteId} here.");
        if (e.HandledAt is not null) return new StewardReply("already-done");
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"close note {noteId} on ticket {e.TicketId}");
        e.HandledAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return new StewardReply("done");
    }

    /// <summary>The longest a ruling, or what it rests on, may be.</summary>
    public const int RulingMaxChars = 600;

    /// <summary>
    /// Record a standing call: something the steward has taken as settled and will apply again,
    /// with the decision or document it rests on. It applies at once, is handed to every run, and
    /// is the owner's to keep or reverse.
    /// </summary>
    public async Task<StewardReply> RuleAsync(string projectKey, string text, string basis, int? ticketId = null, CancellationToken ct = default) =>
        await RuleAsync(projectKey, text, basis, ticketId, null, ct);

    /// <summary>
    /// As above, with the register's decisions the ruling reads. When one of them is replaced or
    /// withdrawn the ruling is flagged on the record and in the next briefing.
    /// </summary>
    public async Task<StewardReply> RuleAsync(string projectKey, string text, string basis, int? ticketId, IReadOnlyList<int>? reads,
        CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        text = text?.Trim() ?? "";
        basis = basis?.Trim() ?? "";
        if (text.Length == 0) return Refuse("bad-request", "Say what you will take as settled from now on.");
        if (basis.Length == 0)
            return Refuse("bad-request", "Say what it rests on: the spec and section, the plan's decision, or the owner's answer by its key. "
                + "A ruling that rests on nothing the owner decided is a question for the owner.");
        if (text.Length > RulingMaxChars || basis.Length > RulingMaxChars)
            return Refuse("bad-request", $"A ruling and what it rests on are each at most {RulingMaxChars} characters: one call, not a policy.");
        if (ticketId is { } tid && (await TicketOfAsync(projectKey, tid)).Item1 is null)
            return Refuse("not-found", $"There is no ticket {tid} here.");
        var live = await _db.StewardEntries.AsNoTracking().Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.Ruling
            && e.ReversedAt == null).ToListAsync(ct);
        if (live.FirstOrDefault(e => string.Equals(e.Text.Trim(), text, StringComparison.OrdinalIgnoreCase)) is { } had)
            return new StewardReply("already-ruled", "That ruling is already in force.", new { id = had.Id });
        var read = (reads ?? Array.Empty<int>()).Distinct().ToList();
        if (read.Count > 0)
        {
            var all = await RegisterAsync(projectKey, track: false, ct);
            var map = await IndexAsync(projectKey, all, ct);
            foreach (var n in read)
            {
                var d = all.FirstOrDefault(x => x.Number == n);
                if (d is null) return Refuse("bad-request", $"There is no decision #{n}.");
                if (StatusOf(d, map).Gone) return Refuse("bad-request", $"#{n} no longer holds: a ruling cannot read it.");
            }
        }
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"rule: {Head(text, 200)}");

        var r = new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Ruling, TicketId = ticketId, Text = text, Basis = basis,
            Reads = reads is null ? null : string.Join(",", read),
        };
        _db.StewardEntries.Add(r);
        await _db.SaveChangesAsync(ct);
        return new StewardReply("ruled", null, new { id = r.Id });
    }

    /// <summary>The owner has read a ruling and lets it stand. Not a reason to run. No tool reaches this.</summary>
    public async Task<StewardReply> OwnerKeepsRulingAsync(string projectKey, int id, CancellationToken ct = default)
    {
        var e = await RulingAsync(projectKey, id, ct);
        if (e is null) return Refuse("not-found", $"There is no ruling {id} here.");
        if (e.ReversedAt is not null) return Refuse("bad-request", "That ruling was reversed.");
        e.HandledAt ??= DateTime.UtcNow;
        // Kept while it reads a decision that no longer holds: it stands on what replaced it now,
        // and a withdrawn one it read drops out of what it reads.
        if (e.Reads is not null && Config(projectKey) is { } cfg)
        {
            var all = await RegisterAsync(projectKey, track: false, ct);
            var map = await IndexAsync(projectKey, all, ct);
            var now = new List<int>();
            foreach (var n in Numbers(e.Reads))
            {
                var d = all.FirstOrDefault(x => x.Number == n);
                var st = d is null ? null : StatusOf(d, map);
                if (st?.Name == Replaced) now.AddRange(st.ReplacedBy.Select(r => r.By));
                else if (st?.Name is not (Withdrawn or Retired)) now.Add(n);
            }
            e.Reads = string.Join(",", now.Distinct());
        }
        await _db.SaveChangesAsync(ct);
        return new StewardReply("kept");
    }

    /// <summary>
    /// The owner reverses a ruling, saying what should hold instead. It stops being handed to runs,
    /// and the reversal reaches the next run as a decision made. No tool reaches this.
    /// </summary>
    public async Task<StewardReply> OwnerReversesRulingAsync(string projectKey, int id, string because, CancellationToken ct = default)
    {
        because = because?.Trim() ?? "";
        if (because.Length == 0) return Refuse("bad-request", "Say what should hold instead: the steward reads it as a decision made.");
        var e = await RulingAsync(projectKey, id, ct);
        if (e is null) return Refuse("not-found", $"There is no ruling {id} here.");
        if (e.ReversedAt is not null) return Refuse("bad-request", "That ruling is already reversed.");
        e.ReversedAt = DateTime.UtcNow;
        e.ReversedBecause = because;
        e.HandledAt ??= e.ReversedAt;
        e.DeliveredAt = null;
        if (Config(projectKey)?.StewardMode is { } m && m != StewardMode.Off)
            await StewardDue.MarkAsync(_db, projectKey, $"the owner reversed ruling {id}");
        await _db.SaveChangesAsync(ct);
        _heartbeat?.Wake();
        return new StewardReply("reversed");
    }

    private Task<StewardEntry?> RulingAsync(string projectKey, int id, CancellationToken ct) =>
        _db.StewardEntries.FirstOrDefaultAsync(x => x.Id == id && x.ProjectKey == projectKey && x.Kind == StewardEntryKind.Ruling, ct);

    /// <summary>The longest a learned fact may be.</summary>
    public const int LearnedMaxChars = 1200;

    /// <summary>
    /// Queue a fact about the repo for the project's notes store. Saved at once; placed by the
    /// launcher after the run, beside the notes already there.
    /// </summary>
    public async Task<StewardReply> LearnedAsync(string projectKey, string fact, string? key = null, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        fact = System.Text.RegularExpressions.Regex.Replace(fact ?? "", @"\s+", " ").Trim();
        if (fact.Length == 0) return Refuse("bad-request", "Say the fact.");
        if (fact.Length > LearnedMaxChars)
            return Refuse("bad-request", $"A fact is at most {LearnedMaxChars} characters. Two facts are two calls.");
        key = NoteKey(key);
        if ((await UnplacedAsync(projectKey, ct)).Any(e => string.Equals(e.Text, fact, StringComparison.OrdinalIgnoreCase)))
            return new StewardReply("already-queued");
        if (cfg.StewardMode == StewardMode.Propose) return Proposed($"learn: {Head(fact, 200)}");

        _db.StewardEntries.Add(new StewardEntry { ProjectKey = projectKey, Kind = StewardEntryKind.Learned, Text = fact, Placed = key });
        await _db.SaveChangesAsync(ct);
        return new StewardReply("queued", cfg.ResolvedMemoryDir.Length == 0
            ? "This project keeps no notes store, so it waits on the board for its owner."
            : "It goes into the notes store after this run.");
    }

    /// <summary>A note key as the store spells them: lowercase words and hyphens, at most 60 characters. Null when there is none.</summary>
    public static string? NoteKey(string? key)
    {
        var k = System.Text.RegularExpressions.Regex.Replace((key ?? "").ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (k.Length > 60) k = k[..60].TrimEnd('-');
        return k.Length == 0 ? null : k;
    }

    /// <summary>The facts not yet placed in the notes store, oldest first.</summary>
    public Task<List<StewardEntry>> UnplacedAsync(string projectKey, CancellationToken ct = default) =>
        _db.StewardEntries.AsNoTracking()
            .Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.Learned && e.HandledAt == null)
            .OrderBy(e => e.At).ThenBy(e => e.Id).ToListAsync(ct);

    /// <summary>
    /// The launcher placed a learned fact: say where it went. Called by <c>steward.ps1</c> after a
    /// run, never by the steward. A fact placed already keeps its first answer.
    /// </summary>
    public async Task<StewardReply> PlacedAsync(string projectKey, int id, string where, CancellationToken ct = default)
    {
        var e = await _db.StewardEntries.FirstOrDefaultAsync(
            x => x.Id == id && x.ProjectKey == projectKey && x.Kind == StewardEntryKind.Learned, ct);
        if (e is null) return Refuse("not-found", $"There is no learned fact {id} here.");
        if (e.HandledAt is not null) return new StewardReply("already-placed");
        e.HandledAt = DateTime.UtcNow;
        e.Placed = string.IsNullOrWhiteSpace(where) ? "placed" : where.Trim();
        await _db.SaveChangesAsync(ct);
        return new StewardReply("placed");
    }

    /// <summary>The open ticket notes, oldest first; one ticket's with <paramref name="ticketId"/>.</summary>
    private async Task<List<StewardEntry>> OpenNotesAsync(string projectKey, int? ticketId, CancellationToken ct)
    {
        var q = _db.StewardEntries.AsNoTracking().Where(e => e.ProjectKey == projectKey
            && e.Kind == StewardEntryKind.TicketNote && e.HandledAt == null);
        if (ticketId is { } id) q = q.Where(e => e.TicketId == id);
        return await q.OrderBy(e => e.At).ThenBy(e => e.Id).ToListAsync(ct);
    }

    /// <summary>
    /// When a release job is needed: <c>before</c> (false - it holds the release) or <c>after</c> (true -
    /// it waits for the deploy). Null when it is neither, or not said.
    /// </summary>
    public static bool? ParseWhen(string? when) => (when ?? "").Trim().ToLowerInvariant() switch
    {
        "before" or "before-release" or "before release" => false,
        "after" or "after-deploy" or "after deploy" or "after-release" or "after release" => true,
        _ => null,
    };

    /// <summary>A release note's kind by name. Null for anything that is not one: a number is not a kind.</summary>
    public static StewardReleaseKind? ParseRelease(string? name)
    {
        var n = name?.Trim() ?? "";
        foreach (var k in Enum.GetValues<StewardReleaseKind>())
            if (string.Equals(k.ToString(), n, StringComparison.OrdinalIgnoreCase)) return k;
        return null;
    }

    // ---- the owner's side: no steward verb reaches these --------------------------------

    /// <summary>The owner's answer to one waiting question. A decision made, and a reason to run.</summary>
    public Task<StewardReply> OwnerAnswersAsync(string projectKey, string key, string answer, CancellationToken ct = default) =>
        OwnerAnswersAsync(projectKey, key, answer, null, ct);

    /// <summary>
    /// The owner's answer, and which of the decisions the question touched it replaces. Null
    /// <paramref name="replaces"/> takes what the picked option said it would change; an empty list
    /// replaces nothing. Only a decision the question touched can be replaced this way: the override
    /// is the one the owner was shown.
    /// </summary>
    public async Task<StewardReply> OwnerAnswersAsync(string projectKey, string key, string answer, IReadOnlyList<int>? replaces,
        CancellationToken ct = default) => await OwnerAnswersAsync(projectKey, key, answer, replaces, null, ct);

    /// <summary>
    /// As above; for a question about a slice being built, <paramref name="story"/> is the owner's
    /// own wording of the sentence the answer changes (null takes the picked option's).
    /// </summary>
    public async Task<StewardReply> OwnerAnswersAsync(string projectKey, string key, string answer, IReadOnlyList<int>? replaces,
        string? story, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(answer)) return Refuse("bad-request", "The answer is empty.");
        var q = await _db.StewardQuestions.FirstOrDefaultAsync(x => x.ProjectKey == projectKey && x.Key == key, ct);
        if (q is null) return Refuse("not-waiting", $"No question named \"{key}\".");
        if (q.Answer is not null) return Refuse("not-waiting", $"\"{key}\" was answered on {q.AnsweredAt:yyyy-MM-dd}.");
        var touched = Numbers(q.Touches);
        var picked = replaces?.Distinct().ToList() ?? ChangesOf(q, answer);
        if (picked.FirstOrDefault(n => !touched.Contains(n)) is var stray and > 0)
            return Refuse("bad-request", $"\"{key}\" does not touch #{stray}, so its answer cannot replace it. Record a change to #{stray} on the register instead.");
        var cfg = Config(projectKey);
        var text = Regex.Replace(answer.Trim(), @"\s*\n\s*", " ");
        // Answered after the steward withdrew it: the owner's word stands over the withdrawal, and is
        // delivered like any other answer.
        q.WithdrawnAt = null;
        q.WithdrawnBecause = null;

        // A proposed idea is committed on a yes, and is no decision: ideas are the owner's text.
        var idea = q.ProposedFile is not null;
        string? ideaDone = null;
        if (idea && text.StartsWith(CommitIdea, StringComparison.OrdinalIgnoreCase))
        {
            if (cfg is null) return Refuse("no-project", $"There is no enabled project '{projectKey}'.");
            if (await CommitIdeaAsync(cfg, q, ct) is { } no) return Refuse("refused", no);
            ideaDone = $"{q.ProposedFile} committed";
        }

        q.Answer = text;
        q.AnsweredAt = DateTime.UtcNow;
        StewardDecision? made = null;
        if (!idea)
        {
            // The answer is a decision, and the register is where its status lives from now on.
            made = await AnswerDecisionAsync(q, picked, ct);
        }

        // An answer about a slice being built rewords the sentence of its story it changes, and
        // writes itself under "Decided", in one commit: the story stays true, and only answers change it.
        string? storyDone = null;
        if (made is not null && cfg is not null && q.StorySentence is not null && q.PlanUnit is { } unit
            && (story ?? RewordingOf(q, text)) is { Length: > 0 } rewording)
        {
            var spec = (await _git.PlanAsync(projectKey, ct)).FirstOrDefault(u => u.Number == unit);
            if (spec is null || !spec.Agreed) return Refuse("refused", $"Slice {unit} is not an agreed slice now, so its story was not changed and nothing was recorded.");
            var reworded = SliceStory.Reword(spec.Text, q.StorySentence, rewording);
            if (reworded is null) return Refuse("refused", $"The sentence is no longer in {spec.File}'s story as it was asked about. Nothing was recorded; answer it without the story, or have it asked again.");
            reworded = UnitDecisions.AppendDecided(reworded,
                $"- **(#{made.Number}) {Head(q.Question, 160).TrimEnd('?', '.')}.** Decided by the owner {DateTime.Now:yyyy-MM-dd}: {text.TrimEnd('.')}.");
            var (sha, _, no) = await _git.CommitFileAsync(projectKey, spec.File, reworded,
                $"Slice {unit}: #{made.Number}, and the story sentence it changes, by its owner", ct);
            if (no is not null) return Refuse("refused", no);
            made.SourceRef = spec.File;
            storyDone = $"{spec.File} reworded at {sha}";
        }

        await StewardDue.MarkAsync(_db, projectKey, $"the owner answered {key}");
        await _db.SaveChangesAsync(ct);
        var exported = cfg is not null ? await ExportDecisionsAsync(cfg, ct) : null;
        _heartbeat?.Wake();
        return new StewardReply("recorded", string.Join("; ", new[] { exported, ideaDone, storyDone }.Where(x => x is not null)) is { Length: > 0 } w ? w : null);
    }

    /// <summary>
    /// The owner asking for a question the steward withdrew back: it waits again, as it was asked,
    /// under the same key. The owner's alone - no steward verb reaches it - so a steward cannot put a
    /// question back that it took away, or take one the owner kept.
    /// </summary>
    public async Task<StewardReply> OwnerReopensQuestionAsync(string projectKey, string key, CancellationToken ct = default)
    {
        var q = await _db.StewardQuestions.FirstOrDefaultAsync(x => x.ProjectKey == projectKey && x.Key == key, ct);
        if (q is null) return Refuse("not-waiting", $"No question named \"{key}\".");
        if (q.Answer is not null) return Refuse("not-waiting", $"\"{key}\" was answered on {q.AnsweredAt:yyyy-MM-dd}.");
        if (q.WithdrawnAt is null) return Refuse("not-withdrawn", $"\"{key}\" is still waiting.");
        q.WithdrawnAt = null;
        q.WithdrawnBecause = null;
        await _db.SaveChangesAsync(ct);
        return new StewardReply("reopened", null);
    }

    /// <summary>The rewording of a story sentence under the option the answer starts with.</summary>
    private static string? RewordingOf(StewardQuestion q, string answer)
    {
        if (string.IsNullOrEmpty(q.StoryRewordingsJson)) return null;
        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(q.StoryRewordingsJson, Json) ?? new();
        return map.Where(kv => answer.StartsWith(kv.Key.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(kv => kv.Key.Length).Select(kv => kv.Value).FirstOrDefault();
    }

    /// <summary>
    /// The flags on a ticket's change that are its owner's to decide, and which of them the owner
    /// has already cleared for the change as it stands.
    /// </summary>
    public async Task<StewardReply> OwnerFlagsAsync(string projectKey, int ticketId, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (Off(cfg, projectKey) is { } off) return off;
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        var change = string.IsNullOrWhiteSpace(t.Branch) ? null : await _git.BranchChangeAsync(projectKey, t.Branch, ct);
        if (change is null || change.Ahead == 0) return new StewardReply("flags", null, new { tip = (string?)null, flags = Array.Empty<object>() });

        var flagged = await FlaggedChangeAsync(projectKey, t, change, ct);
        var raised = await FlagsAsync(cfg!, t, flagged, ct);
        var (cleared, _) = await ClearedAsync(projectKey, t, flagged, raised, ct);
        var flags = raised.Where(f => f.Owner).Select(f => new
        {
            f.Flag, f.Say, f.Detail,
            cleared = cleared.Contains(f.Flag),
            clearable = !NeverCleared.Contains(f.Flag) && !string.IsNullOrEmpty(change.ChangeId),
        });
        return new StewardReply("flags", null, new { tip = change.Tip, phase = t.Phase.ToString(), flags });
    }

    /// <summary>
    /// The owner clears one flag on a ticket's change: the steward may merge past it. Only a flag
    /// that is raised now and is the owner's, and only for the change as it stands - rework of the
    /// ticket lets it lapse, and the flag is asked about again.
    /// </summary>
    public async Task<StewardReply> OwnerClearsFlagAsync(string projectKey, int ticketId, string flag, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (cfg is null) return Refuse("no-project", $"There is no enabled project '{projectKey}'.");
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        if (NeverCleared.Contains(flag))
            return Refuse("refused", $"'{flag}' means nothing was checked, so there is nothing to clear. Fix what stopped the check, or merge it yourself.");
        var change = string.IsNullOrWhiteSpace(t.Branch) ? null : await _git.BranchChangeAsync(projectKey, t.Branch, ct);
        if (change is null || change.Ahead == 0) return Refuse("nothing-to-merge", $"Ticket {ticketId} has no commits that the base lacks.");
        if (string.IsNullOrEmpty(change.ChangeId)) return Refuse("no-change", $"Ticket {ticketId}'s change could not be read, so there is nothing to tie a clearance to.");
        var flagged = await FlaggedChangeAsync(projectKey, t, change, ct);
        var raised = (await FlagsAsync(cfg, t, flagged, ct)).FirstOrDefault(f => f.Owner && string.Equals(f.Flag, flag, StringComparison.OrdinalIgnoreCase));
        if (raised is null) return Refuse("not-raised", $"'{flag}' is not raised as the owner's on ticket {ticketId} now.");

        // A flag that says what it is about is cleared for that too, so rework elsewhere keeps it.
        var about = await FingerprintAsync(projectKey, t, raised, flagged, ct);
        var had = await _db.StewardClearances.FirstOrDefaultAsync(c => c.ProjectKey == projectKey && c.TicketId == ticketId
            && c.Flag == raised.Flag && c.ChangeId == change.ChangeId, ct);
        if (had is null || (t.IsCatchUp && had.About != about))
        {
            if (had is null)
                _db.StewardClearances.Add(new StewardClearance
                {
                    ProjectKey = projectKey, TicketId = ticketId, Flag = raised.Flag, ChangeId = change.ChangeId, Sha = change.Tip, About = about,
                });
            else
            {
                // The same change, and a catch-up's flag is about other files of it now (ClearedAsync):
                // what the owner has just been shown is what they cleared.
                had.About = about;
                had.Sha = change.Tip;
                had.At = DateTime.UtcNow;
            }
            // The record says so, where the owner reads back what was decided about this ticket.
            _db.StewardEntries.Add(new StewardEntry
            {
                ProjectKey = projectKey, Kind = StewardEntryKind.OwnerSaid, TicketId = ticketId,
                Text = $"Ticket {ticketId}: '{raised.Flag}' is cleared for its change as it stands"
                    + (change.Tip is { Length: >= 7 } tip ? $" (at {tip[..7]})" : "")
                    + (about is null
                        ? ". It may be merged past this flag; rework lets the clearance lapse."
                        : $". It may be merged past this flag while what it is about stays the same ({Describe(raised, flagged)}); a change to that lets the clearance lapse."),
            });
            await StewardDue.MarkAsync(_db, projectKey, $"the owner cleared {raised.Flag} on #{ticketId}");
            await _db.SaveChangesAsync(ct);
            _heartbeat?.Wake();
        }
        return new StewardReply("cleared", null, new { flag = raised.Flag, tip = change.Tip });
    }

    /// <summary>
    /// The owner links a ticket to a unit of one of the project's plans, and to which of its
    /// outcomes it carries, or unlinks it (<paramref name="unit"/> null). The link is what every
    /// count of a unit's progress is taken from, so it is checked against the plan as committed:
    /// the unit and each outcome must be in it. Outcomes are optional - a ticket can belong to a
    /// unit without carrying any one of its outcomes. Not the steward's: no tool reaches this.
    /// </summary>
    public async Task<StewardReply> LinkTicketAsync(int ticketId, int? unit, IReadOnlyList<string>? outcomes,
        CancellationToken ct = default)
    {
        var t = await _db.Tickets.FirstOrDefaultAsync(x => x.Id == ticketId, ct);
        if (t is null) return Refuse("not-found", $"There is no ticket {ticketId}.");
        var cfg = Config(t.ProjectKey);
        if (cfg is null) return Refuse("no-project", $"There is no enabled project '{t.ProjectKey}'.");

        var picked = new List<string>();
        if (unit is not null)
        {
            if (!cfg.Steward.Plan.Configured) return Refuse("no-plan", $"{cfg.DisplayName} has no slices.");
            var units = await _git.PlanAsync(t.ProjectKey, ct);
            var u = units.FirstOrDefault(x => x.Number == unit);
            if (u is null) return Refuse("bad-request", $"{cfg.DisplayName} has no slice {unit}.");
            picked = (outcomes ?? Array.Empty<string>()).Select(o => o.Trim()).Where(o => o.Length > 0).Distinct().ToList();
            if (picked.Where(o => !u.Outcomes.Contains(o)).ToList() is { Count: > 0 } unknown)
                return Refuse("bad-request", $"{u.File} has no outcome {string.Join(", ", unknown)}.");
            // In the spec's own order, whatever order they were ticked in.
            picked = u.Outcomes.Where(picked.Contains).ToList();
        }

        var joined = unit is null ? null : string.Join(", ", picked);
        if (t.PlanUnit == unit && (t.PlanOutcomes ?? "") == (joined ?? ""))
            return new StewardReply("unchanged");
        if (unit is { } into && t.PlanUnit != unit && await SliceBoundary.LinkRefusalAsync(_db, t, into, ct) is { } across)
            return Refuse("other-project", across);

        var was = t.PlanUnit;
        t.PlanUnit = unit;
        t.PlanOutcomes = joined;
        // A ticket the steward filed carries its link as a line in its description too, for the
        // agents that read it. Kept in step, never added to a description that had none.
        if (t.Description is { } d && PlanLineAt.IsMatch(d))
        {
            var rest = PlanLineAt.Replace(d, "").TrimEnd();
            t.Description = PlanLine(t) is { } line ? $"{rest}\n\n{line}" : rest;
        }
        t.UpdatedAt = DateTime.UtcNow;
        // Out of the plan, the steward has nothing more to do about it.
        if (unit is null)
            foreach (var n in await _db.StewardEntries.Where(e => e.TicketId == ticketId
                         && e.Kind == StewardEntryKind.TicketNote && e.HandledAt == null).ToListAsync(ct))
                n.HandledAt = DateTime.UtcNow;
        if (cfg.StewardMode != StewardMode.Off)
            await StewardDue.MarkAsync(_db, t.ProjectKey, unit is null
                ? $"the owner took #{ticketId} out of slice {was}"
                : $"the owner linked #{ticketId} to slice {unit}");
        await _db.SaveChangesAsync(ct);

        await _tickets.AddCommentAsync(ticketId, unit is null
            ? $"Taken out of slice {was} by the owner."
            : $"Linked to slice {unit}{(picked.Count > 0 ? $" ({string.Join(", ", picked)})" : "")} by the owner.", AuthorKind.System);
        if (cfg.StewardMode != StewardMode.Off) _heartbeat?.Wake();
        return new StewardReply("linked", null, new { unit, outcomes = picked });
    }

    // "**Plan** / Unit N" is how the line read before slices were the top level; tickets filed then still carry it.
    private static readonly System.Text.RegularExpressions.Regex PlanLineAt = new(
        @"(\r?\n)*\*\*(?:Plan|Slice)\*\*\r?\n\r?\n(?:Unit|Slice) \d+[^\r\n]*\s*$");

    /// <summary>
    /// The owner ticks a line of the record off, or says what kind of release note it is. Either
    /// may be left out. A kind is only for a release note; a call or an instruction has none.
    /// </summary>
    public async Task<StewardReply> OwnerMarksEntryAsync(string projectKey, int id, bool? handled, string? release, CancellationToken ct = default)
    {
        var e = await _db.StewardEntries.FirstOrDefaultAsync(x => x.Id == id && x.ProjectKey == projectKey, ct);
        if (e is null) return Refuse("no-entry", $"No line {id} in this project's record.");
        if (e.Kind == StewardEntryKind.TicketNote) return Refuse("bad-request", "A ticket note is the steward's own, and it closes it.");
        if (e.Kind == StewardEntryKind.Ruling) return Refuse("bad-request", "A ruling is kept or reversed, not ticked off.");
        if (e.Kind == StewardEntryKind.Learned) return Refuse("bad-request", "A learned fact is placed in the notes store, not ticked off.");
        if (release is not null)
        {
            if (e.Kind != StewardEntryKind.BeforeRelease) return Refuse("bad-request", "Only a note for a release has a kind.");
            if (ParseRelease(release) is not { } rk) return Refuse("bad-request", "The kind is migration, config, action, words, terms, docs or note.");
            e.Release = rk;
        }
        if (handled is { } h) e.HandledAt = h ? e.HandledAt ?? DateTime.UtcNow : null;
        // Sorted into a job: it is the to-do list's now, and the note row goes.
        if (e.Kind == StewardEntryKind.BeforeRelease && e.Release is StewardReleaseKind.Config or StewardReleaseKind.Action)
        {
            var moved = await OwnerTasks.FromReleaseNoteAsync(e, "owner", ct);
            return new StewardReply("recorded", $"Moved to the to-do list as {moved.Ref}.", new { ownerTodo = moved.Ref });
        }
        await _db.SaveChangesAsync(ct);
        return new StewardReply("recorded");
    }

    /// <summary>
    /// The owner has read every call the steward made: each is ticked off at once. Only calls - a
    /// release note is ticked one by one, because ticking one is what lets a slice be released.
    /// </summary>
    public async Task<StewardReply> OwnerReadsAllCallsAsync(string projectKey, CancellationToken ct = default)
    {
        if (Config(projectKey) is null) return Refuse("no-project", $"There is no enabled project '{projectKey}'.");
        var now = DateTime.UtcNow;
        var read = await _db.StewardEntries
            .Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.Call && e.HandledAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.HandledAt, now), ct);
        return new StewardReply("recorded", null, new { read });
    }

    /// <summary>
    /// Say what kind each of many release notes is, in one go: for a record written before notes
    /// had kinds. A line that is not this project's release note, or a kind that is not one, is
    /// passed over and counted.
    /// </summary>
    public async Task<StewardReply> OwnerSortsReleaseNotesAsync(string projectKey, IReadOnlyDictionary<int, string> kinds, CancellationToken ct = default)
    {
        if (Config(projectKey) is null) return Refuse("no-project", $"There is no enabled project '{projectKey}'.");
        var rows = await _db.StewardEntries
            .Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.BeforeRelease).ToListAsync(ct);
        int sorted = 0;
        foreach (var e in rows)
        {
            if (!kinds.TryGetValue(e.Id, out var name) || ParseRelease(name) is not { } rk) continue;
            e.Release = rk;
            sorted++;
        }
        await _db.SaveChangesAsync(ct);
        foreach (var e in rows.Where(e => e.Release is StewardReleaseKind.Config or StewardReleaseKind.Action).ToList())
            await OwnerTasks.FromReleaseNoteAsync(e, "owner", ct);
        return new StewardReply("recorded", null, new { sorted, passedOver = kinds.Count - sorted });
    }

    private Task<List<StewardOutcome>> StatesAsync(string projectKey, CancellationToken ct) =>
        _db.StewardOutcomes.AsNoTracking().Where(o => o.ProjectKey == projectKey).ToListAsync(ct);

    /// <summary>One plan's notes for a release, each under the unit it will go out with.</summary>
    private sealed record UnitNotes(Dictionary<int, List<StewardEntry>> ByUnit, Dictionary<int, List<OwnerTask>> TasksByUnit,
        Dictionary<int, List<OwnerTask>> AfterByUnit)
    {
        /// <summary>The to-do items that wait for this slice's deploy, open or not. They never hold it.</summary>
        public IReadOnlyList<OwnerTask> AfterOf(int unit) => AfterByUnit.TryGetValue(unit, out var l) ? l : new List<OwnerTask>();

        public IReadOnlyList<StewardEntry> Of(int unit) => ByUnit.TryGetValue(unit, out var l) ? l : new List<StewardEntry>();

        /// <summary>The to-do items that hold this slice's release, open or not.</summary>
        public IReadOnlyList<OwnerTask> TasksOf(int unit) => TasksByUnit.TryGetValue(unit, out var l) ? l : new List<OwnerTask>();

        /// <summary>What a release still waits on: unticked migrations, and open to-do items holding it.</summary>
        public int OutstandingOf(int unit) => Of(unit).Count(Outstanding) + TasksOf(unit).Count(t => t.IsOpen);
    }

    /// <summary>
    /// Which unit each note for a release belongs to. A note goes with its ticket's unit. One with
    /// no unit to go with - written about a ticket filed outside the plan, or brought in from an
    /// older record - goes out with whatever is released next, so it is put with the earliest unit
    /// not yet released: nothing noted for a release may be left where no release asks about it.
    /// </summary>
    private async Task<UnitNotes> UnitNotesAsync(string projectKey,
        IReadOnlyList<PlanUnit> units, IReadOnlyCollection<StewardUnit> rows, IReadOnlyCollection<Ticket> all, bool track, CancellationToken ct)
    {
        var q = _db.StewardEntries.Where(e => e.ProjectKey == projectKey && e.Kind == StewardEntryKind.BeforeRelease);
        var notes = await (track ? q : q.AsNoTracking()).ToListAsync(ct);
        var unitOf = all.Where(t => t.PlanUnit is not null).ToDictionary(t => t.Id, t => t.PlanUnit!.Value);
        var next = units.Where(u => u.Agreed && rows.All(r => r.Unit != u.Number || r.ReleasedAt is null)).Select(u => (int?)u.Number).FirstOrDefault();

        var by = new Dictionary<int, List<StewardEntry>>();
        foreach (var n in notes)
        {
            int? unit = n.TicketId is { } id && unitOf.TryGetValue(id, out var at) ? at : next;
            if (unit is not { } u) continue;
            if (!by.TryGetValue(u, out var list)) by[u] = list = new();
            list.Add(n);
        }
        // A to-do item that holds a release is placed the same way: its own slice, else its ticket's, else the next.
        var tasks = new Dictionary<int, List<OwnerTask>>();
        foreach (var t in await OwnerTasks.HoldingReleaseAsync(projectKey, ct))
        {
            int? unit = t.Unit ?? (t.TicketId is { } id && unitOf.TryGetValue(id, out var at) ? at : t.IsOpen ? next : null);
            if (unit is not { } u) continue;
            if (!tasks.TryGetValue(u, out var list)) tasks[u] = list = new();
            list.Add(t);
        }
        // One for after a deploy goes with its own slice or its ticket's, never "the next": it waits for one
        // particular deploy, and it is shown there and counted nowhere.
        var after = new Dictionary<int, List<OwnerTask>>();
        foreach (var t in await OwnerTasks.AfterReleaseAsync(projectKey, ct))
        {
            int? unit = t.Unit ?? (t.TicketId is { } id && unitOf.TryGetValue(id, out var at) ? at : null);
            if (unit is not { } u) continue;
            if (!after.TryGetValue(u, out var list)) after[u] = list = new();
            list.Add(t);
        }
        return new UnitNotes(by, tasks, after);
    }

    /// <summary>
    /// The slice each note for a release will go out with, by the note's
    /// id - so the record can show a unit's notes as the same set its release is held for.
    /// </summary>
    /// <summary>
    /// The slice each to-do item that holds a release is holding, by the item's id - placed exactly as
    /// the release gate places it (its own slice, else its ticket's, else the next to be released),
    /// so the list names the same slice the release is refused for.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, OwnerTaskSlice>> ReleaseSliceOfTodosAsync(string projectKey, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (cfg is null || !cfg.Steward.Plan.Configured) return new Dictionary<int, OwnerTaskSlice>();
        var plan = await _git.PlanAsync(projectKey, ct);
        var rows = await _db.StewardUnits.AsNoTracking().Where(u => u.ProjectKey == projectKey).ToListAsync(ct);
        var placed = await UnitNotesAsync(projectKey, plan, rows, await _tickets.ListPlacesAsync(projectKey), track: false, ct);
        string Title(int unit) => plan.FirstOrDefault(u => u.Number == unit) is { } u ? TicketGitService.UnitTitle(u) : "";
        return placed.TasksByUnit.Concat(placed.AfterByUnit)
            .SelectMany(kv => kv.Value.Select(t => (t.Id, Slice: new OwnerTaskSlice(kv.Key, Title(kv.Key)))))
            .ToDictionary(x => x.Id, x => x.Slice);
    }

    public async Task<IReadOnlyDictionary<int, int>> ReleaseUnitOfNotesAsync(string projectKey, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (cfg is null || !cfg.Steward.Plan.Configured) return new Dictionary<int, int>();
        var plan = await _git.PlanAsync(projectKey, ct);
        var rows = await _db.StewardUnits.AsNoTracking().Where(u => u.ProjectKey == projectKey).ToListAsync(ct);
        var notes = await UnitNotesAsync(projectKey, plan, rows, await _tickets.ListPlacesAsync(projectKey), track: false, ct);
        return notes.ByUnit.SelectMany(kv => kv.Value.Select(n => (n.Id, Unit: kv.Key))).ToDictionary(x => x.Id, x => x.Unit);
    }

    /// <summary>What a release waits on from the record: an unticked migration, or terms a customer agrees to.</summary>
    private static bool Outstanding(StewardEntry e) =>
        e.HandledAt is null && e.Release is StewardReleaseKind.Migration or StewardReleaseKind.Terms;

    /// <summary>
    /// The slices as their owner reads them: every slice with its own name, its spec, and its outcomes
    /// under the headings the spec puts them beneath - each with its sentence, where it stands and
    /// the tickets that carry it - and where the slice is on its way from a draft to released. Read
    /// from the base branch as committed. It is the owner's view and no run is shown it: a run reads
    /// the specs.
    /// </summary>
    public async Task<StewardReply> PlanViewAsync(string projectKey, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (cfg is null) return Refuse("no-project", $"There is no enabled project '{projectKey}'.");
        var which = cfg.Steward.Plan;
        if (!which.Configured)
            return Refuse("no-plan", "This project names no slices folder (steward.slices), so there is nothing to file tickets from.");

        var plan = await _git.PlanAsync(projectKey, ct);
        var all = await _tickets.ListPlacesAsync(projectKey);
        var mine = all.ToList();
        var states = await StatesAsync(projectKey, ct);
        var rows = await _db.StewardUnits.AsNoTracking().Where(u => u.ProjectKey == projectKey).ToListAsync(ct);
        var notes = await UnitNotesAsync(projectKey, plan, rows, all, track: false, ct);
        var current = StewardProgress.Current(plan, states);
        var moved = await MovedSlicesAsync(projectKey, which, plan, ct);
        // A slice released by the board's merge shows its decisions, to tick the ones kept.
        var sliceDecisions = await _db.StewardDecisions.AsNoTracking()
            .Where(d => d.ProjectKey == projectKey && d.PlanUnit != null && d.WithdrawnAt == null)
            .OrderBy(d => d.Number).ToListAsync(ct);

        return new StewardReply("plan", null, new
        {
            // Where a release promotes decisions to; null when the project has no such file.
            conventions = cfg.Steward.Conventions.Length > 0 ? cfg.Steward.Conventions : null,
            // Agreed slices whose number or file changed since: tickets and outcomes carry those.
            moved = moved.Values,
            plan = new { which.UnitsDir },
            current = current?.Number,
            units = plan.Select(u =>
            {
                var p = StewardProgress.For(u, states, mine);
                var its = mine.Where(t => t.PlanUnit == u.Number).ToList();
                var row = rows.FirstOrDefault(r => r.Unit == u.Number);
                var built = u.Agreed && p.Outcomes > 0 && p.Done == p.Outcomes;
                var left = notes.Of(u.Number).Where(n => n.HandledAt is null).ToList();
                int Left(StewardReleaseKind k) => left.Count(n => (n.Release ?? StewardReleaseKind.Note) == k);
                var todo = notes.TasksOf(u.Number).Where(t => t.IsOpen).ToList();
                var outstanding = notes.OutstandingOf(u.Number);
                var sliceBranch = SliceBranches.BaseFor(cfg, u.Number, row);
                return new
                {
                    unit = u.Number,
                    u.File,
                    title = TicketGitService.UnitTitle(u),
                    u.Agreed,
                    u.Draft,
                    // Built is every outcome called done, and a unit with none has built nothing.
                    done = built,
                    // Where it is on the way from a draft to released, in one word.
                    stage = row?.ReleasedAt is not null ? "released" : row?.AbandonedAt is not null ? "abandoned" : built ? "built"
                        : u.Agreed ? u.Number == current?.Number ? "building" : "agreed"
                        : u.Draft ? "draft" : u.Idea ? "idea" : "notAgreed",
                    movedFrom = moved.TryGetValue(u.Number, out var mv) ? mv : null,
                    // An idea's paragraph, which is what the plan shows of it.
                    idea = u.Idea ? SliceStory.IdeaParagraph(u.Text) : null,
                    story = SliceStory.Find(u.Text)?.Text,
                    agreedAt = row?.AgreedAt,
                    releasedAt = row?.ReleasedAt,
                    // The slice's own branch while it is open: releasing it is then the board's merge.
                    sliceBranch,
                    // The open slice this one is built on, and the open slices built on this one.
                    builtOn = row?.ParentUnit,
                    builtOnIt = rows.Where(r => r.ParentUnit == u.Number && r.ReleasedAt == null && r.AbandonedAt == null).Select(r => r.Unit),
                    abandonedAt = row?.AbandonedAt,
                    // Released by the board's merge of its branch: a revert by hand, not a record to take back.
                    releasedByMerge = row?.ReleasedAt is not null && !string.IsNullOrWhiteSpace(row.Branch),
                    conventions = sliceBranch is not null && cfg.Steward.Conventions.Length > 0 ? cfg.Steward.Conventions : null,
                    decisions = sliceBranch is null ? null : sliceDecisions.Where(d => d.PlanUnit == u.Number).Select(d => new
                    {
                        d.Number, d.Title, d.Rule,
                        suggested = d.PromoteSuggestedAt is not null, why = d.PromoteWhy, promoted = d.PromotedAt is not null,
                    }),
                    // Why a draft cannot be agreed from here, or null when it can (or is not a draft).
                    cannotAgree = u.Idea ? "An idea is drafted before it is agreed: the steward expands it when its turn comes."
                        : !u.Draft ? null
                        : ParentOf(cfg, u.Number, u.Text, rows).No is { } noParent ? noParent.Why
                        : InFlight(cfg, rows) is { } full ? full.Why
                        : TicketGitService.MarkAgreed(which, u.Text, DateTime.Now) is null
                            ? "Its status line is not written the way the board can rewrite. Mark it agreed in the file and commit that."
                        : null,
                    release = !u.Agreed ? null : new
                    {
                        migrations = Left(StewardReleaseKind.Migration),
                        // On the owner's to-do list now: to set up (secrets, config, infra, accounts), and theirs to do.
                        config = todo.Count(t => t.Kind is OwnerTaskKind.Secret or OwnerTaskKind.Config or OwnerTaskKind.Infra or OwnerTaskKind.Account),
                        actions = todo.Count(t => t.Kind is OwnerTaskKind.Action or OwnerTaskKind.Deploy),
                        todos = todo.Select(t => new { @ref = t.Ref, t.Id, t.Title, kind = t.Kind.ToString().ToLowerInvariant() }),
                        // For after it deploys: on the list, linked here, and holding nothing.
                        afterDeploy = notes.AfterOf(u.Number).Where(t => t.IsOpen)
                            .Select(t => new { @ref = t.Ref, t.Id, t.Title, kind = t.Kind.ToString().ToLowerInvariant() }),
                        toKnow = Left(StewardReleaseKind.Note) + Left(StewardReleaseKind.Words) + Left(StewardReleaseKind.Docs),
                        words = Left(StewardReleaseKind.Words),
                        terms = Left(StewardReleaseKind.Terms),
                        docs = Left(StewardReleaseKind.Docs),
                        outstanding,
                    },
                    progress = new { p.Percent, p.Done, p.InProgress, p.NotStarted, p.Outcomes },
                    // What its spec still leaves for the owner to decide, by number.
                    openDecisions = UnitDecisions.Open(u.Text).Select(d => d.Number),
                    u.Text,
                    groups = TicketGitService.UnitGroups(which, u).Select(g => new
                    {
                        g.Heading,
                        outcomes = g.Outcomes.Select(o =>
                        {
                            var st = states.FirstOrDefault(x => x.Unit == u.Number && x.Outcome == o.Outcome);
                            return new
                            {
                                o.Outcome,
                                o.Text,
                                state = (st?.State ?? StewardOutcomeState.NotStarted).ToString(),
                                moreToFile = st?.MoreToFile ?? false,
                                note = st?.Note,
                                // When the steward last said where it stands: how long a held outcome has sat.
                                updatedAt = st is null ? (DateTime?)null : DateTime.SpecifyKind(st.UpdatedAt, DateTimeKind.Utc),
                                tickets = its.Where(t => StewardProgress.OutcomesOf(t).Contains(o.Outcome)).OrderBy(t => t.Id)
                                    .Select(t => new { t.Id, phase = t.Phase.ToString(), t.Title }),
                            };
                        }),
                    }),
                };
            }),
        });
    }

    private async Task<StewardUnit> UnitRowAsync(string projectKey, int unit, CancellationToken ct)
    {
        var row = await _db.StewardUnits.FirstOrDefaultAsync(u => u.ProjectKey == projectKey && u.Unit == unit, ct);
        if (row is null) _db.StewardUnits.Add(row = new StewardUnit { ProjectKey = projectKey, Unit = unit });
        return row;
    }

    /// <summary>
    /// The owner agrees a draft unit: its status line is rewritten and committed to the base
    /// branch, which is the only thing that has ever made a unit agreed. This is that same commit,
    /// made from the board instead of an editor - and it has no tool, so it is still the owner's
    /// alone. Units are agreed in order, and only a spec that says it is a draft can be agreed by
    /// rule: anything else is left for a person to edit.
    /// </summary>
    public Task<StewardReply> OwnerAgreesUnitAsync(string projectKey, int unit, CancellationToken ct = default) =>
        OwnerDecidesAsync(projectKey, unit, Array.Empty<UnitDecisionChoice>(), agree: true, answering: null, ct);

    /// <summary>The decisions a slice still leaves open, read from its spec as committed.</summary>
    public async Task<StewardReply> UnitDecisionsAsync(string projectKey, int unit, CancellationToken ct = default)
    {
        if (Config(projectKey) is null) return Refuse("no-project", $"There is no enabled project '{projectKey}'.");
        var u = (await _git.PlanAsync(projectKey, ct)).FirstOrDefault(x => x.Number == unit);
        if (u is null) return Refuse("bad-request", $"The plan has no unit numbered {unit}.");
        return new StewardReply("decisions", null, new
        {
            unit, file = u.File, title = TicketGitService.UnitTitle(u), u.Agreed, u.Draft,
            open = UnitDecisions.Open(u.Text),
        });
    }

    /// <summary>
    /// The owner settles some of a unit's open decisions, and may agree the unit in the same commit.
    /// <para>
    /// The answers are written into the spec, under "Decided" - the document every run files from -
    /// rather than only into the record beside it: a decision a steward has to find in two places
    /// is one it will one day find in neither. Like agreeing, this has no tool behind it. Given the
    /// key of a question that asked for these decisions, it answers that question too, so the
    /// owner says it once.
    /// </para>
    /// </summary>
    public async Task<StewardReply> OwnerDecidesAsync(string projectKey, int unit, IReadOnlyList<UnitDecisionChoice> choices,
        bool agree, string? answering, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (cfg is null) return Refuse("no-project", $"There is no enabled project '{projectKey}'.");
        var p = cfg.Steward.Plan;
        var plan = await _git.PlanAsync(projectKey, ct);
        var u = plan.FirstOrDefault(x => x.Number == unit);
        if (u is null) return Refuse("bad-request", $"The plan has no unit numbered {unit}.");
        if (choices.Count == 0 && !agree) return Refuse("bad-request", "There is nothing to settle.");

        StewardQuestion? q = null;
        if (!string.IsNullOrWhiteSpace(answering))
        {
            q = await _db.StewardQuestions.FirstOrDefaultAsync(x => x.ProjectKey == projectKey && x.Key == answering, ct);
            if (q is null) return Refuse("not-waiting", $"No question named \"{answering}\".");
            if (q.Answer is not null) return Refuse("not-waiting", $"\"{answering}\" was answered on {q.AnsweredAt:yyyy-MM-dd}.");
        }

        var text = u.Text;
        // A settled decision keeps the number its spec gave it, so an open one whose number has been
        // taken since - by the register, or by another slice's spec - is given the next free one
        // here, in the same commit, and the owner's answers follow it. Asking the owner to renumber
        // it by hand was a refusal they could do nothing about from the page that raised it.
        var renumbered = await RenumberTakenAsync(projectKey, u, plan, ct);
        if (renumbered.Count > 0)
        {
            text = UnitDecisions.Renumber(text, renumbered);
            choices = choices.Select(c => renumbered.TryGetValue(c.Number, out var to) ? c with { Number = to } : c).ToList();
        }
        IReadOnlyList<string> said = Array.Empty<string>();
        IReadOnlyList<(int Number, string Title, string Rule)> each = Array.Empty<(int, string, string)>();
        if (choices.Count > 0)
        {
            var (settled, s, e, refusal) = UnitDecisions.SettleEach(text, choices, DateTime.Now);
            if (settled is null) return Refuse("bad-request", refusal!);
            (text, said, each) = (settled, s, e);
        }
        StewardUnit? parent = null;
        if (agree)
        {
            if (u.Agreed) return Refuse("already-agreed", $"{u.File} is already agreed.");
            if (!u.Draft) return Refuse("not-a-draft", $"{u.File} does not say it is a draft, so there is nothing here to agree by rule. Mark it agreed in the file and commit that.");
            // A slice branch is cut from the base's local tip once the agreement is committed. A base
            // that is not a local branch has nothing to cut it from, so the agreement waits too.
            if (await _git.BaseHeadAsync(projectKey, ct) is null)
                return Refuse("no-base", $"{cfg.DisplayName}'s base is not a local branch to cut slice {unit}'s from.");
            // A slice built on another is checked against that one before anything is committed.
            var (parentRow, noParent) = ParentOf(cfg, unit, text,
                await _db.StewardUnits.AsNoTracking().Where(x => x.ProjectKey == projectKey).ToListAsync(ct));
            if (noParent is not null) return noParent;
            if (InFlight(cfg, await _db.StewardUnits.AsNoTracking().Where(x => x.ProjectKey == projectKey).ToListAsync(ct)) is { } full)
                return full;
            parent = parentRow;
            if (TicketGitService.MarkAgreed(p, text, DateTime.Now) is not { } marked)
                return Refuse("not-by-rule", $"The status line of {u.File} is not written the way the board can rewrite. Mark it agreed in the file and commit that.");
            text = marked;
        }

        var n = said.Count;
        var moved = renumbered.Count == 0 ? null
            : string.Join(", ", renumbered.OrderBy(r => r.Key).Select(r => $"#{r.Key} is now #{r.Value}"));
        var message = agree
            ? n == 0 ? $"Slice {unit}, agreed by its owner" : $"Slice {unit}, agreed by its owner with {n} decision{(n == 1 ? "" : "s")}"
            : $"Slice {unit}: {n} decision{(n == 1 ? "" : "s")}, made by its owner";
        if (moved is not null)
            message += $"\n\nRenumbered, because the register had already given those numbers: {moved}.";
        var (sha, _, no) = await _git.CommitFileAsync(projectKey, u.File, text, message, ct);
        if (no is not null) return Refuse("refused", no);

        var summary = $"Slice {unit}: {(n == 0 ? "agreed" : $"{(agree ? "agreed, and " : "")}decided {string.Join("; ", said)}")}"
            + (moved is null ? "" : $" ({moved}: the old numbers were taken)")
            + $". Written into {u.File} at {sha}.";
        string? sliceBranch = null, sliceRefusal = null;
        if (agree)
        {
            var row = await UnitRowAsync(projectKey, unit, ct);
            (row.AgreedAt, row.AgreedFile) = (DateTime.UtcNow, u.File);
            // Agreeing is the moment a slice's branch is cut (docs/slice-branches.md, section 2):
            // from the base's tip, which now holds the agreement.
            var name = row.Branch ?? SliceBranches.NameFor(unit, u.File);
            // Built on another slice: cut from that one's tip, and kept up with it from now on.
            var (cutAt, no2) = await _git.CutSliceBranchAsync(projectKey, name, parent?.Branch, ct);
            if (cutAt is not null) (row.Branch, row.ParentUnit, sliceBranch) = (name, parent?.Unit, name);
            else
            {
                // The agreement is committed and stands; the reply says the branch is missing.
                // The base was there a moment ago (asked before the commit), so this is rare.
                sliceRefusal = no2;
            }
        }
        // The register holds each decision's status; the spec keeps the words, written once, above.
        foreach (var (number, title, rule) in each)
            _db.StewardDecisions.Add(new StewardDecision
            {
                ProjectKey = projectKey, Number = number, Title = title, Rule = rule, Source = StewardDecisionSource.Slice,
                PlanUnit = unit, SourceRef = u.File,
                QuestionKey = q?.Key, Question = q?.Question, DeliveredAt = DateTime.UtcNow,
            });
        if (q is not null)
        {
            (q.Answer, q.AnsweredAt) = (summary, DateTime.UtcNow);
            (q.WithdrawnAt, q.WithdrawnBecause) = (null, null);
            await StewardDue.MarkAsync(_db, projectKey, $"the owner answered {q.Key}");
        }
        else
        {
            if (n > 0) _db.StewardEntries.Add(new StewardEntry { ProjectKey = projectKey, Kind = StewardEntryKind.OwnerSaid, Text = summary });
            await StewardDue.MarkAsync(_db, projectKey, agree ? $"the owner agreed slice {unit}" : $"the owner decided {n} of slice {unit}'s decisions");
        }
        await _db.SaveChangesAsync(ct);
        var exported = n > 0 || q is not null ? await ExportDecisionsAsync(cfg, ct) : null;
        _heartbeat?.Wake();
        return new StewardReply(agree ? "agreed" : "decided", exported, new
        {
            file = u.File, commit = sha, decided = said,
            open = UnitDecisions.Open(text).Select(d => d.Number),
            renumbered = renumbered.OrderBy(r => r.Key).Select(r => new { from = r.Key, to = r.Value }),
            sliceBranch, sliceBranchRefused = sliceRefusal, builtOn = parent?.Unit,
        });
    }

    /// <summary>
    /// The open decisions of a slice's spec whose numbers are no longer its to keep, each with the
    /// number it takes instead: held by the register, or given by another slice's spec. The new
    /// numbers run on from the next free one, which already counts this spec's own.
    /// </summary>
    private async Task<IReadOnlyDictionary<int, int>> RenumberTakenAsync(string projectKey, PlanUnit u,
        IReadOnlyList<PlanUnit> plan, CancellationToken ct)
    {
        var open = UnitDecisions.Open(u.Text).Select(d => d.Number).Distinct().ToList();
        if (open.Count == 0) return new Dictionary<int, int>();
        var held = (await _db.StewardDecisions.Where(d => d.ProjectKey == projectKey && open.Contains(d.Number))
            .Select(d => d.Number).ToListAsync(ct)).ToHashSet();
        foreach (var other in plan.Where(x => x.Number != u.Number))
            held.UnionWith(UnitDecisions.Open(other.Text).Select(d => d.Number)
                .Concat(DecisionText.Decided(other.Text).Where(d => d.Number is not null).Select(d => d.Number!.Value)));
        var taken = open.Where(held.Contains).OrderBy(x => x).ToList();
        if (taken.Count == 0) return new Dictionary<int, int>();
        var next = await NextNumberAsync(projectKey, ct);
        return taken.Select((from, i) => (from, to: next + i)).ToDictionary(x => x.from, x => x.to);
    }

    /// <summary>
    /// The owner says a unit's work has been released, or takes that back.
    /// <para>
    /// Releasing is theirs in every sense - the merge that carries it out, and the push after, are
    /// made by hand and never by the board - so this only records that it happened. What it asks
    /// first is the reason notes for a release exist at all: every outcome built, and every note
    /// that is something to do (a migration, something to set up, something theirs) ticked off.
    /// What was only to know goes out with it and is ticked off here.
    /// </para>
    /// <para>
    /// On a project with slice branches, a slice that has one is the exception: the board makes
    /// the merge into the local base itself, on this press, and still never pushes
    /// (<see cref="ReleaseSliceAsync"/>). <paramref name="promote"/> is the slice's decisions the
    /// owner ticked to keep, appended to the conventions file in the release's own commit.
    /// </para>
    /// </summary>
    public async Task<StewardReply> OwnerReleasesUnitAsync(string projectKey, int unit, bool released,
        IReadOnlyList<int>? promote = null, CancellationToken ct = default)
    {
        var cfg = Config(projectKey);
        if (cfg is null) return Refuse("no-project", $"There is no enabled project '{projectKey}'.");
        var p = cfg.Steward.Plan;
        var plan = await _git.PlanAsync(projectKey, ct);
        var u = plan.FirstOrDefault(x => x.Number == unit);
        if (u is null || !u.Agreed) return Refuse("unit-not-agreed", $"Slice {unit} is not agreed.");

        var row = await UnitRowAsync(projectKey, unit, ct);
        if (!released)
        {
            // The board merged it: there is no record to take back, only a merge to revert by hand.
            if (row.ReleasedAt is not null && !string.IsNullOrWhiteSpace(row.Branch))
                return Refuse("merged", $"Slice {unit} was released by merging {row.Branch} into the base ({row.ReleasedSha?[..Math.Min(7, row.ReleasedSha.Length)]}). Taking that back is a revert, and it is yours to make by hand.");
            (row.ReleasedAt, row.ReleasedSha) = (null, null);
            await _db.SaveChangesAsync(ct);
            return new StewardReply("recorded");
        }
        if (row.ReleasedAt is not null) return Refuse("already-released", $"Slice {unit} was released on {row.ReleasedAt.Value.ToLocalTime():yyyy-MM-dd}.");

        var all = await _tickets.ListAsync(projectKey, null);
        var mine = all.ToList();
        var progress = StewardProgress.For(u, await StatesAsync(projectKey, ct), mine);
        if (progress.Outcomes == 0 || progress.Done < progress.Outcomes)
            return Refuse("not-built", $"{progress.Outcomes - progress.Done} of slice {unit}'s {progress.Outcomes} outcomes are not done.");

        var rows = await _db.StewardUnits.Where(x => x.ProjectKey == projectKey).ToListAsync(ct);
        var placed = await UnitNotesAsync(projectKey, plan, rows, all, track: true, ct);
        var notes = placed.Of(unit);
        var outstanding = notes.Count(Outstanding);
        var todos = placed.TasksOf(unit).Where(t => t.IsOpen).ToList();
        if (outstanding > 0 || todos.Count > 0)
            return Refuse("notes-outstanding", string.Join(" ", new[]
            {
                outstanding > 0 ? $"{outstanding} note{(outstanding == 1 ? "" : "s")} for this release - a migration, or terms a customer agrees to - {(outstanding == 1 ? "is" : "are")} not ticked off." : null,
                todos.Count > 0 ? $"{string.Join(", ", todos.Select(t => t.Ref))} on your to-do list {(todos.Count == 1 ? "holds" : "hold")} this release." : null,
            }.OfType<string>()), new { todos = todos.Select(t => new { @ref = t.Ref, t.Title }) });

        // What waited for this deploy is the owner's to do once it is out.
        var afterIds = placed.AfterOf(unit).Where(t => t.IsOpen).Select(t => t.Id).ToList();
        async Task<StewardReply> TellAfter(StewardReply r)
        {
            if (r.Answer == "released") await OwnerTasks.ReleasedAsync(projectKey, $"Slice {unit:00} ({TicketGitService.UnitTitle(u)})", afterIds, ct);
            return r;
        }

        // A slice with a branch of its own is released by the board's merge of it into the local base.
        if (SliceBranches.BaseFor(cfg, unit, row) is { } slice)
            return await TellAfter(await ReleaseSliceAsync(cfg, u, row, slice, notes, promote ?? Array.Empty<int>(), mine, ct));
        if (promote is { Count: > 0 })
            return Refuse("no-slice-branch", $"Slice {unit} has no branch of its own, so its release is not the board's merge and promotes nothing. Promote from the Steward page instead.");

        var now = DateTime.UtcNow;
        foreach (var n in notes.Where(n => n.HandledAt is null)) n.HandledAt = now;
        (row.ReleasedAt, row.ReleasedSha) = (now, await _git.BaseHeadAsync(projectKey, ct));
        await _db.SaveChangesAsync(ct);
        return await TellAfter(new StewardReply("released", null, new { at = row.ReleasedSha }));
    }

    private static string Head(string s, int max)
    {
        var line = s.Trim().Split('\n')[0].Trim();
        return line.Length > max ? line[..(max - 3)] + "..." : line;
    }
}

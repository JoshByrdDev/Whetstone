using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Whetstone.Services.Tracker;

namespace Whetstone.Api;

// ---- Request bodies ----
// Title is optional: required only when IssueKey is absent (a linked ticket's title comes from the tracker).
// MasterNotes is settable here (the REST API is the human's UI) but has no MCP tool — see Ticket.MasterNotes.
// Priority is a TicketPriority name ("High"); absent means Normal on create and unchanged on update.
public record CreateTicketRequest(string ProjectKey, string? Title, string? Description, string? IssueKey, string? IssueUrl, string? Phase,
    bool? RequiresSpeculationReview = null, bool? RequiresImplementationReview = null, string? MasterNotes = null,
    bool? SkipQaTesting = null, string? Priority = null,
    // Review track only. Track is fixed here and nowhere else: there is no endpoint that moves a
    // ticket between tracks, because one that did would leave the ticket in a phase its new track
    // does not have and every rule reading the pair would have to cope.
    string? Track = null, string? SourceBranch = null, string? TargetBranch = null,
    string? PrUrl = null, string? PrId = null, string? PrAuthor = null,
    // The repos their branch is in, on a project of several (Repo for one of them): optional, since
    // every writable repo with the branch on origin is found and joins anyway. Refused on a project of one.
    string? Repo = null,
    string[]? Repos = null,
    // Absent = the project's default (ProjectConfig.SkipClassroomAnalysisByDefault), so every way a
    // ticket gets created honours it, not only the form that knows to ask.
    bool? SkipClassroomAnalysis = null,
    // This ticket fixes a bug: when it lands, its fix is blamed back to the tickets that wrote it.
    bool? IsBug = null,
    // The branch the ticket forks from and is delivered into, when it is not the project's base: a
    // feature branch a set of tickets builds on (Ticket.BaseBranch). Blank or the project's base is
    // the project's base. Fixed once the ticket has a branch.
    string? BaseBranch = null,
    // The name its branch will have, instead of the board's default (BranchNaming). Blank is the
    // default. Refused when another open ticket of the project has it, or a writable repo already does.
    string? Branch = null,
    // The ticket of the same project whose run noticed what this one is about (a defect seen in
    // passing). With no BaseBranch of its own, it takes that ticket's base: its own base, else its
    // slice while the slice is open (SliceBranches.InheritedFromAsync) - so it is based where the
    // code it is about exists, not on a project base that may have none of it.
    int? FoundOn = null,
    // The Done ticket of the same project whose problem has come back as this one
    // (Ticket.RegressionOf), which makes its origin a regression.
    int? RegressionOf = null,
    // With FoundOn: the files what it is about lives in, as the run that saw it named them. When that
    // ticket's branch is not the project's base and changes none of them, the code is the base's, so
    // the new ticket is filed there instead (DefectBaseAsync). Absent, it inherits as before.
    string[]? FoundIn = null,
    // A discovery's route gate (Ticket.RequiresRouteReview). Absent = the project's
    // discovery.reviewRoute, off unless it says so. Refused on any other track.
    bool? RequiresRouteReview = null,
    // The Recon suggestion a discovery is filed from (Ticket.ReconFrom, docs/recon-tab-plan.md).
    // Here and nowhere else: the update route does not take it and no MCP tool does. Discovery only.
    string? ReconFrom = null,
    // The Recon draft its direction was picked from (Ticket.ReconDraftId): a draft of this project,
    // for the same area as ReconFrom. Discovery only, and only with ReconFrom.
    int? ReconDraftId = null);

/// <summary>The owner setting a ticket's own base before it has a branch. Blank is the project's base.</summary>
public record SetBaseBranchRequest(string? BaseBranch);

/// <summary>
/// The owner naming a ticket's branch: a plain record edit before a run has made it, a rename in
/// every repo after. Blank, before a run, goes back to the default.
/// </summary>
public record SetBranchNameRequest(string? Branch);

/// <summary>Staging one piece of feedback. Everything but the body has a sensible default.</summary>
public record AddReviewCommentRequest(string Body, string? FilePath = null, int? Line = null,
    string? Side = null, string? Severity = null, string? Repo = null);

/// <summary>What a review pass checked out on a project of several repos: their branch's commit in each.</summary>
public record SetReviewHeadsRequest(List<ReviewHeadRequest>? Heads);
public record ReviewHeadRequest(string? Dir, string? Sha);

/// <summary>Editing one. Every field is optional — an absent one is left alone.</summary>
public record UpdateReviewCommentRequest(string? Body = null, string? Severity = null, string? Status = null,
    int? QaShotOrder = null, bool ClearQaShot = false);

/// <summary>What the reviewer concluded, plus an optional note posted to the ticket's timeline.</summary>
public record SetVerdictRequest(string Verdict, string? Note = null);
public record UpdateTicketRequest(string? Title, string? Description, string? IssueKey, string? IssueUrl, string? Branch, string? ProjectKey,
    bool? RequiresSpeculationReview = null, bool? RequiresImplementationReview = null, string? MasterNotes = null,
    bool? SkipQaTesting = null, string? Priority = null, bool? ShortLoopReview = null,
    bool? SkipClassroomAnalysis = null, bool? FullQaRequired = null,
    // The whole list of what this ticket's testing needs whatever its branch changes; [] clears it.
    string[]? Needs = null,
    // A discovery's route gate; refused once its route has been walked, since there is nothing left to look at first.
    bool? RequiresRouteReview = null);
public record TransitionRequest(string ToPhase, string? Reason);

/// <summary>Close a ticket that needs no work (TicketResolution), keeping it in every count.</summary>
public record CloseUnneededRequest(string Resolution, string Reason, int? DuplicateOf = null);
public record SetBranchRequest(string? Branch, string? WorktreePath);
public record OrderRequest(double BoardOrder);
public record AddWorkItemRequest(string Text);
public record UpdateWorkItemRequest(string? Text, bool? Done, int? Order);
public record AddQaItemRequest(string Text);
public record UpdateQaItemRequest(string? Text, string? Status, string? Note, int? Order);
public record AddCommentRequest(string Body, string? Author);
/// <summary>
/// <c>Skills</c> narrows the claim to tickets whose next skill is on the list; <c>Host</c> names the
/// worker host the run is for, which must be one <c>workerHosts</c> configures and narrows the
/// projects to the ones that host has a clone of. Both absent for a board host claim, which then
/// behaves exactly as it always has. See docs/worker-hosts-plan.md.
/// </summary>
public record ClaimNextRequest(string[]? Projects, string[]? Priorities = null, string[]? Skills = null, string? Host = null);
public record ReleaseLeasesRequest(int TicketId, string? Reason);
public record ResetLeasesRequest(int[]? KeepTicketIds);
public record AddDependencyRequest(string? BlockerIssueKey, int? BlockerTicketId, string? Note);
public record SetDependencyOverrideRequest(bool? Override, string? Note);

/// <summary>
/// One finished worker run, as the heartbeat reports it. Everything from
/// <c>ApiDurationSeconds</c> on is optional because a run that timed out or crashed never produced
/// the result event those numbers come from — and recording that run is the whole point.
/// </summary>
public record CycleReportRequest(
    int TicketId, string? Project, string Phase, string? Skill, bool Resumed, string? Model,
    DateTime? StartedAt, double DurationSeconds, int Mutations, string Outcome,
    double? ApiDurationSeconds = null, int? NumTurns = null,
    int? InputTokens = null, int? OutputTokens = null,
    int? CacheReadTokens = null, int? CacheCreationTokens = null,
    int? PeakContextTokens = null, int? ToolResultChars = null,
    List<MetricsService.ToolResultSize>? LargestToolResults = null,
    MetricsService.CycleRunDetail? Detail = null,
    int? ContextWindowTokens = null, int? Compactions = null,
    MetricsService.ToolTimings? ToolTimings = null);

public static class TicketEndpoints
{
    /// <summary>
    /// Which repos a review ticket is of, from the ones its owner <paramref name="named"/> and the
    /// ones <paramref name="onOrigin"/> - every writable repo where their branch is on origin with
    /// commits of its own (<see cref="TicketGitService.ReviewReposOnOriginAsync"/>) - or the refusal.
    /// <para>
    /// One change is often a pull request in each of two repos, and a review of one of them, with
    /// the other at its base, judges half the change against code that will not ship beside it. So
    /// naming a repo is not needed and never narrows the review: what is found joins what is named.
    /// A named repo must be a writable one of this project - nobody's pull request is delivered into
    /// a repo this project never delivers from. <paramref name="repos"/> is the stored list, in
    /// config order; null on a project of one, which names none.
    /// </para>
    /// </summary>
    public static string? ReviewReposError(ProjectConfig cfg, string branch, IEnumerable<string?>? named,
        IEnumerable<string> onOrigin, out string? repos)
    {
        repos = null;
        var names = (named ?? Array.Empty<string?>()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).ToList();
        if (!cfg.IsMultiRepo)
            return names.Count == 0 ? null : $"{cfg.DisplayName} is one repo, with no repo named '{names[0]}' in it.";

        var dirs = string.Join(", ", cfg.Repos.Where(m => !m.ReadOnly).Select(m => m.Dir));
        var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var member = cfg.Repos.FirstOrDefault(m => string.Equals(m.Dir, name, StringComparison.OrdinalIgnoreCase));
            if (member is null)
                return $"{cfg.DisplayName} has no repo named '{name}'. The branch can be in {dirs}.";
            if (member.ReadOnly)
                return $"'{member.Dir}' is read-only in {cfg.DisplayName}: nothing is delivered from it, so there is no pull request in it to review. The branch can be in {dirs}.";
            chosen.Add(member.Dir);
        }
        foreach (var dir in onOrigin) chosen.Add(dir);

        repos = ReviewRepos.Format(cfg.Repos.Where(m => !m.ReadOnly && chosen.Contains(m.Dir)).Select(m => m.Dir));
        return repos is null
            ? $"'{branch}' is not on origin with commits of its own in any of {cfg.DisplayName}'s repos ({dirs}). Push it, or name the repo it will be in."
            : null;
    }

    /// <summary>
    /// The base a ticket of <paramref name="projectKey"/> is filed on when its owner names
    /// <paramref name="requested"/>: null for blank or the project's own base (so a ticket on the
    /// project's base is stored as one, and follows the project if its base changes), the trimmed
    /// name when every writable repo has it where the ticket's git will look
    /// (<see cref="TicketGitService.TicketBaseProblemAsync"/>), and the refusal otherwise.
    /// </summary>
    /// <summary>
    /// Where a ticket about something seen on <paramref name="source"/> is based: what it inherits from
    /// that ticket (<see cref="SliceBranches.InheritedFromAsync"/>), unless the files it names
    /// (<paramref name="foundIn"/>) are none of them changed by that ticket's branch - then the code
    /// is the project base's, and so is the ticket. A feature branch's runs walk through plenty of
    /// shared code, and every bug they noticed in it was filed on the feature, where its fix waits for
    /// the feature to ship and the next run on it, seeing more shared code, files the next one there.
    /// <para>
    /// No files named, none of them on the base (a path a model got slightly wrong), or git unable to
    /// say, keeps the inheritance: a defect in the branch's own code
    /// filed on the base blocks there, which is what inheriting was for. The third value is a line for
    /// the new ticket's description when it was moved, so whoever reads it knows why it is not where
    /// the run was.
    /// </para>
    /// </summary>
    /// <summary>
    /// Why a run's bug from a ticket on <paramref name="source"/>'s track was left as a comment rather
    /// than filed (ProjectConfig.BugFilingTracks), in the words the owner reads on that ticket.
    /// </summary>
    public static string NotFiledReason(ProjectConfig cfg, TicketTrack source)
    {
        static string Name(TicketTrack t) => t switch
        {
            TicketTrack.Review => "peer review",
            TicketTrack.Discovery => "discovery",
            _ => "delivery",
        };
        var allowed = cfg.BugFilingTracks.Count == 0 ? "no run's bugs as tickets"
            : "bugs from " + string.Join(" and ", cfg.BugFilingTracks.Select(Name)) + " runs only";
        return $"Not filed as a ticket: this project files {allowed}, and this was seen on a {Name(source)} ticket " +
            "(Settings, \"Spawn bug tickets from these pipelines\").";
    }

    /// <summary>
    /// Whether a ticket being filed is a run's bug about the project's base that
    /// <see cref="ProjectConfig.BaseBugsToBacklog"/> parks: found on another ticket, a bug, on the
    /// delivery track, with no base of its own and no slice - and not already headed for the Backlog.
    /// </summary>
    public static bool ParksAsBaseBug(ProjectConfig cfg, int? foundOn, bool isBug, TicketTrack track,
        string? ownBase, int? planUnit, TicketPhase phase) =>
        cfg.BaseBugsToBacklog && foundOn is not null && isBug && track == TicketTrack.Delivery
        && ownBase is null && planUnit is null && phase != TicketPhase.Backlog;

    public static async Task<(string? OwnBase, int? Unit, string? Why)> DefectBaseAsync(DashboardDbContext db,
        TicketGitService git, ProjectConfig cfg, Ticket source, IReadOnlyCollection<string>? foundIn,
        CancellationToken ct = default)
    {
        var (own, unit) = await SliceBranches.InheritedFromAsync(db, cfg, source, ct);
        if (own is null && unit is null) return (null, null, null);
        var files = (foundIn ?? Array.Empty<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).ToList();
        if (files.Count == 0) return (own, unit, null);

        var branch = own ?? await SliceBranches.ForTicketAsync(db, cfg, source, ct);
        if (branch is null) return (own, unit, null);
        if (await git.BranchChangesAnyAsync(cfg.Name, branch, files, ct) != false) return (own, unit, null);

        var named = string.Join(", ", files.Take(5).Select(f => $"`{f}`")) + (files.Count > 5 ? $" and {files.Count - 5} more" : "");
        return (null, null,
            $"Filed on the project's base, not on `{branch}` where ticket #{source.Id} is: that branch changes none of " +
            $"the files this is about ({named}), so the code is the base's and so is its fix.");
    }

    public static async Task<(string? Base, string? Error)> OwnBaseAsync(TicketGitService git, string projectKey, string? requested)
    {
        var name = requested?.Trim();
        if (string.IsNullOrEmpty(name)) return (null, null);
        if (name == await git.TicketBaseBranchAsync(projectKey, null)) return (null, null);
        var problem = await git.TicketBaseProblemAsync(projectKey, name);
        return problem is null ? (name, null) : (null, problem);
    }

    /// <summary>
    /// Why <paramref name="name"/> cannot be a new branch name for a ticket of <paramref name="projectKey"/>,
    /// or null when it can: another open ticket of the project has it, or git refuses it
    /// (<see cref="TicketGitService.NewBranchNameProblemAsync"/>).
    /// </summary>
    public static async Task<string?> BranchNameProblemAsync(TicketService svc, TicketGitService git,
        string projectKey, string name, int? except)
    {
        if (await svc.OpenTicketWithBranchAsync(projectKey, name, except) is { } other)
            return $"'{name}' is already ticket #{other}'s branch.";
        return await git.NewBranchNameProblemAsync(projectKey, name);
    }

    /// <summary>
    /// Why a run's branch must not be renamed now, or null when it may: a run holds the ticket (its
    /// worktree is in use, and the run would hand back or record the old name), its pull request is
    /// under review (the reviewer's threads are on the old name), or a worker host has run it (its
    /// clone keeps the branch and the ref it agreed with the board on under the old name, and a rename
    /// here would leave anything only that clone has under a name nothing looks for). Public for the tests.
    /// </summary>
    public static async Task<string?> RenameRefusalAsync(Ticket t, TicketService svc, ResourceLeaseService leases)
    {
        if (await leases.HolderOfAsync(ResourceLeaseService.TicketKey(t.Id)) is { } run)
            return $"A run holds this ticket right now ({run.HolderLabel ?? run.Skill ?? "a worker"}), working on '{t.Branch}'. Rename it once the run has finished.";
        if (t.UnderReview)
            return $"This ticket's pull request is under review ({t.ReviewedOn}), and its threads are on '{t.Branch}': a pull request cannot follow a renamed branch. "
                + "If it really has to change, take the ticket out of review on its drawer and rename it on origin yourself first.";
        if ((await svc.WorkerHostsRunOnAsync(t.Id)) is { Count: > 0 } hosts)
            return $"This ticket has run on worker host {string.Join(", ", hosts)}, whose clone keeps '{t.Branch}' under that name. "
                + "A rename here would leave that clone's copy behind under a name nothing looks for, so it is refused for a ticket that has been on a worker host.";
        return null;
    }

    /// <summary>
    /// Parse a priority name off a request body. Returns false only for a value that was supplied
    /// and is not one of the five — a missing one is legal and yields null (create: Normal;
    /// update: leave it alone). Enum.TryParse alone would not do: it happily accepts any number in
    /// range of the underlying int, so "9" would become a priority that outranks Critical.
    /// </summary>
    private static bool TryParsePriority(string? name, out TicketPriority? priority)
    {
        priority = null;
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (!Enum.TryParse<TicketPriority>(name.Trim(), true, out var p) || !Enum.IsDefined(p)) return false;
        priority = p;
        return true;
    }

    /// <summary>
    /// The build a person's move sends back, for a move that is an escape (<see cref="EscapeEvent"/>):
    /// the branch head in each repo, which is what a PR's reviewer saw when the send-back is theirs.
    /// Null for any other move - reading it costs a git call per repo - or when it cannot be read.
    /// Every route that sends work back records it, or a run classifying the send-back as found in
    /// PR review has nothing to put the ticket under review at.
    /// </summary>
    private static async Task<string?> EscapeBuildAsync(TicketService svc, TicketGitService git, int id, TicketPhase to)
    {
        if (await svc.GetAsync(id) is not { } current
            || !EscapeEvent.IsEscape(current.Track, current.Phase, to, TransitionActor.Human))
            return null;
        try { return QaCommits.Format(await git.BranchHeadsAsync(current.ProjectKey, current.Branch)); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Tidy a key a human typed, using the rules of the tracker that has to resolve it.
    /// <para>
    /// Returns false when the tracker will not recognise the value at all - which on Azure DevOps
    /// is any key that is not a bare work item id. Refusing beats storing: a ticket carrying a key
    /// its own tracker cannot look up is one that shows a title of "PROJ-123" on an Azure Boards
    /// project and resolves to nothing for the rest of its life.
    /// </para>
    /// </summary>
    private static bool TryNormalizeIssueKey(IIssueTracker tracker, string? raw, out string? key)
    {
        key = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;   // absent is legal; it means "unlinked"
        key = tracker.NormalizeKey(raw);
        return key is not null;
    }

    /// <summary>Build the canonical browse URL for an issue, the way its own tracker addresses one.</summary>
    private static string? DeriveIssueUrl(IIssueTracker tracker, string issueKey) => tracker.IssueUrl(issueKey);

    public static void MapTicketEndpoints(this WebApplication app)
    {
        // ---- Board metadata -------------------------------------------------

        app.MapGet("/api/phases", () =>
        {
            var phases = Enum.GetValues<TicketPhase>().Select(p => new
            {
                name = p.ToString(),
                kind = p == TicketPhase.Backlog ? "backlog"
                     : p == TicketPhase.Blocked ? "blocked"
                     : PhaseMachine.IsTerminal(p) ? "terminal"
                     : PhaseMachine.IsInProgress(p) ? "active"
                     : PhaseMachine.IsActionable(p) ? "queue"
                     : "gate",
                // Board metadata is track-agnostic: it describes the machine, not one ticket. The
                // union is what lets the client draw both tracks' columns from a single request;
                // per-ticket legality is answered by the ticket's own nextPhases, which IS filtered.
                nextPhases = PhaseMachine.AllNextPhases(p).Select(n => n.ToString()).ToArray(),
                track = PhaseMachine.TrackOf(p)?.ToString(),
            });
            return Results.Ok(phases);
        });

        // ---- Heartbeat --------------------------------------------------------

        // Atomically claim the next ticket for the one global heartbeat: most-progressed
        // workable ticket across all projects (or the given subset). Locks it into its "-ing"
        // phase and returns everything the orchestrator needs to launch the worker.
        app.MapPost("/api/heartbeat/claim-next", async (ClaimNextRequest? req, TicketService svc, DashboardPaths paths, ProjectRegistry registry, LinkedIssueResolver resolver, IssueSnapshotService snapshots, TicketDependencyService deps, TicketFileStore ticketFiles, IssueTrackerFactory trackers, CapacityMonitor capacity, ResourcePathGate resourcePaths, ExperimentService experiments, PrototypeCaptureQueue captures, DashboardDbContext db, TicketBranchNamer namer,
            WorkerHostService hosts, BoardDevices boardDevices, DeviceWaits deviceWaits) =>
        {
            bool SkillExists(string projectKey, string skill) => File.Exists(paths.SkillFile(projectKey, skill));

            var global = registry.GetGlobalConfig();

            // Reliability guard: block a ticket after this many no-progress resume attempts.
            var maxAttempts = global.TryGetValue("heartbeatMaxAttempts", out var ma) && ma.ValueKind == JsonValueKind.Number
                ? (int)ma.GetDouble() : 3;

            // Eligible-project filter: the request wins; otherwise fall back to the configured
            // set (chosen on the Heartbeat page). Empty/absent means all projects. Reading it
            // here per-call means changing the selection takes effect on the next cycle — no restart.
            var filter = req?.Projects;
            if ((filter is null || filter.Length == 0)
                && global.TryGetValue("heartbeatProjects", out var hp) && hp.ValueKind == JsonValueKind.Array)
            {
                filter = hp.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .ToArray();
            }

            // Eligible-band filter, read exactly like the project one and meaning the same thing:
            // the request wins, the stored set is the fallback, empty/absent is everything. An
            // unrecognised name is dropped rather than failing the claim — the alternative is a
            // typo in a hand-edited config stopping the fleet with a 400 nobody is watching for.
            // If every name is junk the set is empty, which reads as "all bands": a filter that
            // parsed to nothing should stand the fleet down no more than an unwritten one does.
            var priorityNames = req?.Priorities;
            if ((priorityNames is null || priorityNames.Length == 0)
                && global.TryGetValue("heartbeatPriorities", out var hpr) && hpr.ValueKind == JsonValueKind.Array)
            {
                priorityNames = hpr.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .ToArray();
            }
            var priorityFilter = priorityNames is null ? null : priorityNames
                .Select(n => Enum.TryParse<TicketPriority>(n, ignoreCase: true, out var p) ? (TicketPriority?)p : null)
                .Where(p => p is not null)
                .Select(p => p!.Value)
                .Distinct()
                .ToArray();

            // Re-read the blocking links before choosing, so a block cleared upstream a minute ago
            // lets its ticket through on this cycle rather than the next one. Best-effort by design:
            // an unreachable tracker leaves the last-known dependencies in place and the claim carries on.
            foreach (var depProject in (filter is { Length: > 0 } ? filter : registry.Projects.ToArray()))
            {
                try { await deps.RefreshFromTrackerAsync(depProject); }
                catch { /* dependencies are advisory; never fail a claim over them */ }
            }

            // How long a lease outlives its worker before anyone else may take the resource: the
            // configured worker timeout plus a margin for the cycle's own tidying (leftover commit,
            // squash, reflection). Short enough that a dead worker frees the QA stack on its own,
            // long enough that a slow but living one is never robbed of it mid-run.
            var timeoutMinutes = global.TryGetValue("heartbeatWorkerTimeoutMinutes", out var wt) && wt.ValueKind == JsonValueKind.Number
                ? wt.GetDouble() : 120;
            var leaseTtl = TimeSpan.FromMinutes(timeoutMinutes + 30);

            // A worker host's run takes that host's own copy of each resource (its stack, not the
            // board host's) - see WorkerHostConfig.HostResource. Set below when the claim names one.
            string? resourceHost = null;
            string[] ResourcesFor(string projectKey, string skill) =>
                registry.GetProjectConfig(projectKey).ResourcesFor(skill)
                    .Select(k => resourceHost is null ? k : WorkerHostConfig.HostResource(k, resourceHost))
                    .ToArray();

            // A worker host claims only what it is configured for: its skills, and the projects it
            // has a clone of, within whatever the board's own project filter already allows.
            string[]? skillFilter = req?.Skills is { Length: > 0 } s ? s : null;
            if (!string.IsNullOrWhiteSpace(req?.Host))
            {
                var host = WorkerHostConfig.Read(global).FirstOrDefault(h => h.Name.Equals(req.Host, StringComparison.OrdinalIgnoreCase));
                if (host is null || !host.Enabled || host.StopPending || !WorkerHostConfig.RemoteEnabled(global))
                    return Results.BadRequest(new { error = $"'{req.Host}' is not an enabled worker host, is stopping after its current runs, or remote work is switched off." });
                skillFilter = skillFilter is null ? host.Skills : skillFilter.Intersect(host.Skills).ToArray();
                resourceHost = host.Name;
                var allowed = filter is { Length: > 0 } ? filter : registry.Projects.ToArray();
                // A project of several repos never goes to a worker host in phase 1: the branch round
                // trip and the project kit are one repo each (docs/multi-repo-plan.md).
                filter = allowed
                    .Where(p => host.Projects.Contains(p, StringComparer.OrdinalIgnoreCase))
                    .Where(p => !registry.GetProjectConfig(p).IsMultiRepo)
                    .ToArray();
                // Nothing in common is "nothing to claim", not "everything": an empty filter means
                // every project to ClaimNextAsync, and an empty skill list every skill.
                if (filter.Length == 0 || skillFilter.Length == 0)
                {
                    capacity.RecordClaim(req.Host, false, new ClaimTrace { NothingHere = true });
                    return Results.Ok(new { claimed = (object?)null });
                }
            }
            // This computer switched off, or stopping after its current runs, takes nothing new -
            // checked here as well as by the orchestrator, so a claim already on its way when the
            // stop was pressed is not handed out. "Nothing to claim", never an error: the
            // orchestrator would hold its interval for a failed call.
            else if (!WorkerHostSettings.ReadBoard(global).Dispatchable)
            {
                capacity.RecordClaim(null, false, new ClaimTrace { NothingHere = true });
                return Results.Ok(new { claimed = (object?)null });
            }

            // A project whose code is not where a worktree can be made of it is passed over, not
            // blocked: the fault is its config, and the Setup check names it (RepoLayout).
            var candidates = filter is { Length: > 0 } ? filter : registry.Projects.ToArray();
            var claimable = RepoLayout.Claimable(candidates, registry.GetProjectConfig, RepoLayout.Disk);
            if (claimable.Length < candidates.Length)
            {
                // The same care as the worker host's filter: an empty list means every project.
                if (claimable.Length == 0)
                {
                    capacity.RecordClaim(req?.Host, false, new ClaimTrace { NothingHere = true });
                    return Results.Ok(new { claimed = (object?)null });
                }
                filter = claimable;
            }

            // What this claim saw is kept for the capacity meter: why each waiting ticket was passed
            // over is the answer to "why was that berth free", and only the claim knows it.
            var trace = new ClaimTrace();
            // The devices the machine claiming has: a worker host's from its check-in, this one's
            // worked out here. A run needing one it lacks is passed over for a machine that has it.
            var devicesHere = resourceHost is null ? boardDevices.Has() : hosts.DevicesOf(resourceHost);
            // What this machine takes last (ClaimPreferences): another machine's fresh ticket, and a
            // slice ticket whose plan collides with an unmerged sibling. Read every claim, like the
            // rest of this config, so turning either off needs no restart.
            var affinityMinutes = global.TryGetValue("claimAffinityMinutes", out var am) && am.ValueKind == JsonValueKind.Number
                ? Math.Max(0, am.GetDouble()) : ClaimAffinity.DefaultGrace.TotalMinutes;
            var deferOverlap = !(global.TryGetValue("claimDeferSliceOverlap", out var dso) && dso.ValueKind == JsonValueKind.False);
            var prefer = new ClaimPreferences(resourceHost ?? WorkerHostSettings.Board,
                TimeSpan.FromMinutes(affinityMinutes), deferOverlap, DateTime.UtcNow);
            var result = await svc.ClaimNextAsync(filter, SkillExists, maxAttempts, ResourcesFor, leaseTtl, priorityFilter, skillFilter, trace,
                resourcePaths.NeededAsync, keys => MachineDevices.Lacking(keys, devicesHere), prefer);
            capacity.RecordClaim(req?.Host, result is not null, trace);
            foreach (var (ticketId, device) in trace.DeviceTickets) deviceWaits.Note(ticketId, device);
            if (result is not null) deviceWaits.Clear(result.Ticket.Id);
            if (result is null)
                return Results.Ok(new { claimed = (object?)null });

            // Anything new in the ticket's links is photographed for the runs after this one. Not awaited:
            // the heartbeat gives a claim fifteen seconds, and a browser can take longer than that.
            captures.Enqueue(result.Ticket.Id);

            var key = result.Ticket.ProjectKey;
            var cfg = registry.GetProjectConfig(key);
            // The ticket's own base: the one its owner filed it on, else its open slice's branch on a
            // project with slice branches (SliceBranches.ForTicketAsync). Told to the worker rather than left for it to work out, so a worker host is told too.
            result = result with { BaseBranch = await SliceBranches.ForTicketAsync(db, cfg, result.Ticket) };
            var tracker = trackers.For(key);
            var r = await resolver.ResolveAsync(result.Ticket);

            // What moved in the linked issue since the plan was made, rendered ready to paste into
            // the prompt. Computed here rather than left to the worker to go and check: a phase that
            // has to remember to look for a change is a phase that will miss one.
            var issueChanges = IssueSnapshotService.Render(await snapshots.DiffAsync(result.Ticket), tracker.DisplayName);

            // The other half of the block loop: a worker asked a question, a human answered it by
            // unblocking, and this is the run that has to hear the answer. Injected into the prompt
            // like the master notes rather than left in the comment timeline for the worker to go and
            // find - a starting context that has to remember to look for an answer is one that will
            // ask the same question again.
            var blockNote = TicketService.RenderBlockEpisode(await svc.LastBlockEpisodeAsync(result.Ticket.Id));

            // What the ticket's owner has said that nobody has answered. Injected here, beside the
            // block answer, for exactly the same reason it is: a note left in the comment timeline is
            // a note the run has to remember to go and look for, and the runs that most need one are
            // the runs least likely to look. Delivering it also stamps it, so the drawer can tell the
            // owner their note reached a run rather than leaving them to guess.
            // Rendered first, stamped second. The block distinguishes a note a previous run already
            // saw from one arriving fresh, so stamping before rendering would tell every first run
            // that its note had been ignored once already.
            var outstanding = await svc.UnansweredOwnerNotesAsync(result.Ticket.Id);
            var ownerNotes = TicketService.RenderOwnerNotes(outstanding, ticketFiles);
            await svc.MarkOwnerNotesDeliveredAsync(outstanding);

            // The experiment arm this run is in, when the ticket is in one for this skill (2.3 and
            // 2.4 of docs/bugs-and-experiments-plan.md). Decided here, never by the worker, which
            // only applies it - and the variant file is named, not handed over as a path, because
            // a worker host reads the skills from its own copy of the project's folder.
            var arm = await experiments.ForClaimAsync(result.Ticket, result.Skill,
                (skill, name) => File.Exists(ExperimentEndpoints.VariantPath(paths, key, skill, name)));

            return Results.Ok(new
            {
                claimed = new
                {
                    experiment = arm is null ? null : new
                    {
                        id = arm.Id, arm = arm.Arm, applied = arm.Applied, skillVariant = arm.SkillVariant,
                        model = arm.Model, effort = arm.Effort, provider = arm.Provider, note = arm.Note,
                    },
                    ticket = TicketMapper.ToDetail(result.Ticket, r.Title, r.Description, r.Unavailable,
                        files: ticketFiles, tracker: tracker),
                    skill = result.Skill,
                    resumed = result.Resumed,
                    runId = result.RunId,
                    stackSlot = result.StackSlot,
                    // The branch this ticket is forked from and measured against when it is not the
                    // project's (an open slice's, docs/slice-branches.md); null means project.baseBranch,
                    // as every claim before slice branches meant.
                    baseBranch = result.BaseBranch,
                    leases = result.Leases,
                    // Each held resource's slot and the device that slot means (deviceSlots), so two
                    // runs sharing a device resource each drive their own.
                    held = result.Held,
                    issueChanges,
                    // How this project's tracker wants its issue named in a branch and in a commit
                    // subject. Resolved here rather than in the worker script because the difference
                    // is the tracker's, not the shell's: Jira reads "PROJ-123: ..." and Azure
                    // DevOps links a commit to a work item only on the literal form "AB#1234".
                    // Empty for an unlinked ticket, which is what the script already branches on.
                    issueBranchToken = result.Ticket.IssueKey is { Length: > 0 } bk ? tracker.BranchToken(bk) : "",
                    issueCommitRef = result.Ticket.IssueKey is { Length: > 0 } ck ? tracker.CommitRef(ck) : "",
                    // The ticket's branch, named once here (BranchNaming): the one recorded on it, else
                    // the default the project's prefix and branchNameStyle give. The worker takes it as
                    // it is (Get-TicketBranchName), so the name the form showed is the name made.
                    // Empty for a review ticket, which owns no branch.
                    branchName = result.Ticket.Track is TicketTrack.Review or TicketTrack.Discovery ? "" : await namer.ForTicketAsync(result.Ticket),
                    blockNote,
                    ownerNotes,
                    project = new
                    {
                        key,
                        displayName = cfg.DisplayName,
                        projectPath = cfg.ProjectPath,
                        baseBranch = cfg.BaseBranch,
                        branchPrefix = cfg.BranchPrefix,
                        // Decides which ref the worker treats as the base: origin's when work
                        // leaves by pull request, the local one when it is merged here instead.
                        mergeInsteadOfPr = cfg.MergeInsteadOfPr && !cfg.IsTfvc,
                        // Its open slices have branches of their own (docs/slice-branches.md): a
                        // worker host mirrors every one of them, not the base alone.
                        sliceBranches = cfg.SliceBranchesOn,
                        // Where the worker actually runs: its own worktree under this root, never
                        // projectPath itself (which is the human's checkout of the same repo).
                        worktreeRoot = cfg.ResolvedWorktreeRoot,
                        worktreeSetup = cfg.WorktreeSetup,
                        worktreeCopyFiles = cfg.WorktreeCopyFiles,
                        // What the refine hand-off re-runs once its rebase has moved the branch
                        // (Invoke-RebaseRecheck): the project's short check, the same list a slice's
                        // catch-up merge must pass. Empty: the hand-off trusts a clean replay, as before.
                        rebaseChecks = cfg.Steward.SyncChecks.Select(c => new
                        {
                            name = c.Name, run = c.Run, whenChanged = c.WhenChanged,
                            machineFault = c.MachineFault, timeoutMinutes = c.TimeoutMinutes,
                        }),
                        // The project's own environment for its workers, {machineCache} unexpanded:
                        // the machine the run lands on says where its cache is (Get-WorkerEnv).
                        workerEnv = cfg.WorkerEnv,
                        // Whether a worker host's turbo uses this board's cache for the project
                        // (TurboCache, Get-TurboRemoteEnv in worker.ps1). The board host ignores it.
                        sharedTurboCache = cfg.SharedTurboCache,
                        // Slot 0's ports and the step per slot, for the worker's check that this
                        // machine has not reserved them (Test-StackPortsFree). Null when unsaid.
                        stackPorts = cfg.StackPorts is { } sp ? new { ports = sp.Ports, slotStep = sp.SlotStep } : null,
                        // A project of several repos: each one's folder, hub, base and setup, in
                        // order (Get-RepoMembers in data/worker-repos.ps1). Empty for a project that
                        // is one repo, which the worker reads as the set of one built from the keys
                        // above - so a claim without it means exactly what a claim always meant.
                        repos = cfg.IsMultiRepo
                            ? cfg.Repos.Select(m => new
                            {
                                dir = m.Dir,
                                path = m.HubPath(cfg.ProjectPath),
                                baseBranch = m.BaseBranch,
                                worktreeSetup = m.WorktreeSetup,
                                worktreeCopyFiles = m.WorktreeCopyFiles,
                                readOnly = m.ReadOnly,
                            }).ToArray<object>()
                            : Array.Empty<object>(),
                        skillsDir = paths.SkillsDir(key),
                        dataDir = paths.ProjectDir(key),
                        skillFile = Path.Combine(paths.SkillsDir(key), result.Skill, "skill.md"),
                        // The repo-side notes store, in the HUB repo. The worker reads the copy that
                        // rode into its worktree; the orchestrator writes accepted facts back here.
                        memoryDir = cfg.ResolvedMemoryDir,
                        memoryIndex = cfg.ResolvedMemoryIndex,
                        // What the maintenance pass after reflection holds the index to.
                        notesIndexBudgetBytes = cfg.NotesIndexBudgetBytes,
                        // How a discovery's scout stands the product up and where it answers
                        // (DiscoveryConfig); null on any other track, which never reads it.
                        discovery = result.Ticket.Track != TicketTrack.Discovery ? null : new
                        {
                            siteUrl = cfg.Discovery.SiteUrl,
                            prepare = cfg.Discovery.Prepare,
                            teardown = cfg.Discovery.Teardown,
                            maxProposals = cfg.Discovery.MaxProposals,
                            areas = cfg.Discovery.Areas.Select(a => new { name = a.Name, pages = a.Pages, code = a.Code, about = a.About, roles = a.Roles }).ToArray(),
                        },
                    },
                },
            });
        });

        // A phase move the heartbeat's worker script makes itself - not its agent, which moves tickets
        // through the MCP server - such as sending back a branch that no longer merges. It used to
        // come through /api/tickets/{id}/transition, which records every move as a person's, so the
        // transition log counted those send-backs as reviewers asking for changes. Recorded as the
        // System's: like the board's other automatic moves it is not held to a worker's hand-off
        // requirements, and it is nobody's judgement.
        app.MapPost("/api/heartbeat/tickets/{id:int}/transition", async (int id, TransitionRequest req, TicketService svc) =>
        {
            if (!Enum.TryParse<TicketPhase>(req.ToPhase, true, out var to))
                return Results.BadRequest(new { error = $"Unknown phase '{req.ToPhase}'" });
            try
            {
                var t = await svc.TransitionAsync(id, to, req.Reason, TransitionActor.System);
                return t is null ? Results.NotFound() : Results.Ok(new { id = t.Id, phase = t.Phase.ToString() });
            }
            catch (InvalidTransitionException ex)
            {
                return Results.BadRequest(new { error = ex.Message, allowed = ex.Allowed.Select(p => p.ToString()) });
            }
        });

        // What a worker run actually spent, posted by the heartbeat once the run is over. Separate
        // from /api/events on purpose: events are a feed a human reads and are trimmed as they age,
        // while these rows are the arithmetic behind every metric and have to survive.
        //
        // Fire-and-forget from the heartbeat's side, so this never fails a cycle: an unparseable
        // phase or a ticket that has since been deleted is dropped with a 200-shaped answer rather
        // than reported as an error nobody is listening for.
        app.MapPost("/api/heartbeat/cycles", async (CycleReportRequest req, MetricsService metrics, ExperimentService experiments) =>
        {
            if (!Enum.TryParse<TicketPhase>(req.Phase, true, out var phase))
                return Results.BadRequest(new { error = $"Unknown phase '{req.Phase}'" });

            var outcome = Enum.TryParse<CycleOutcome>(req.Outcome, true, out var o) ? o : CycleOutcome.Completed;

            var run = await metrics.RecordCycleAsync(new MetricsService.CycleReport(
                req.TicketId, req.Project ?? "", phase, req.Skill ?? "", req.Resumed, req.Model,
                req.StartedAt ?? DateTime.UtcNow, req.DurationSeconds, req.Mutations, outcome,
                req.ApiDurationSeconds, req.NumTurns, req.InputTokens, req.OutputTokens,
                req.CacheReadTokens, req.CacheCreationTokens,
                req.PeakContextTokens, req.ToolResultChars, req.LargestToolResults, req.Detail,
                req.ContextWindowTokens, req.Compactions, req.ToolTimings));

            // Every recorded run is a new fact an experiment's guardrail may break on. Never fails
            // the report: the run is already stored, and the next one checks again.
            if (run is not null)
            {
                try { await experiments.CheckGuardrailsAsync(run.ProjectKey); }
                catch { /* advisory */ }
            }

            return run is null
                ? Results.Ok(new { recorded = false, reason = "ticket not found" })
                : Results.Ok(new { recorded = true, run.Id, phaseAfter = run.PhaseAfter?.ToString() });
        });

        app.MapGet("/api/projects", (ProjectRegistry registry) =>
        {
            var projects = registry.Projects.Select(key =>
            {
                var cfg = registry.GetProjectConfig(key);
                // Which lanes this project's board draws. Presentation only - a ticket carries its own
                // track, and this says which of them the reader is shown; see ProjectConfig.Tracks.
                return new
                {
                    key,
                    displayName = string.IsNullOrEmpty(cfg.DisplayName) ? key : cfg.DisplayName,
                    tracks = cfg.Tracks.Select(t => t.ToString()).ToArray(),
                    // "git" or "tfvc": whether this project's tickets are delivered by pull request or
                    // by TFVC check-in, which decides the board's git buttons and the dialog they open.
                    repoType = cfg.RepoType,
                    // What a new ticket's "skip classroom analysis" box starts as for this project.
                    skipClassroomAnalysisByDefault = cfg.SkipClassroomAnalysisByDefault,
                    // What a new discovery's route-review box starts as (discovery.reviewRoute).
                    reviewRouteByDefault = cfg.Discovery.ReviewRoute,
                    // What a ticket's testing can ask for whatever its branch changes (Ticket.NeedsResources):
                    // the resources this project takes only for some branches. Empty when there are none.
                    askableResources = cfg.AskableResources,
                    // A git project that delivers by merging to its base rather than by PR.
                    mergeInsteadOfPr = cfg.MergeInsteadOfPr && !cfg.IsTfvc,
                    // A project of several repos: their folders, in order, which the board's git
                    // buttons name one at a time (docs/multi-repo-plan.md). Null for a project of one.
                    repos = cfg.IsMultiRepo
                        ? cfg.Repos.Select(m => new { dir = m.Dir, readOnly = m.ReadOnly }).ToArray()
                        : null,
                };
            });
            return Results.Ok(new { projects });
        });

        // ---- Tickets --------------------------------------------------------

        app.MapGet("/api/tickets", async (TicketService svc, LinkedIssueResolver resolver,
            TicketDependencyService deps, AnalysisQueue analyses, DeviceWaits deviceWaits, BoardDevices boardDevices,
            WorkerHostService hosts, string? project, string? phase) =>
        {
            TicketPhase? ph = Enum.TryParse<TicketPhase>(phase, true, out var p) ? p : null;
            // Each card's fields only, and its notes counted rather than read: see ListForBoardAsync.
            var rows = await svc.ListForBoardAsync(project, ph);
            var tickets = rows.Select(r => r.Ticket).ToList();
            var resolved = await resolver.ResolveManyAsync(tickets);
            // One query for the whole board's blockers, not one per card. Same for the rework
            // bounces, which is what dates each ticket's QA evidence.
            var ids = tickets.Select(t => t.Id).ToList();
            var blockers = await deps.ResolveAsync(ids);
            var bounces = await svc.LastBackwardAtAsync(ids);
            // Which refinement tickets the claim is holding back for their analysis. Read off the
            // queue rather than worked out afresh, which would mean a git call per card: a ticket the
            // gate is waiting on is by construction one with an analysis queued or running.
            var (running, pending, _) = analyses.Snapshot();
            var analysing = pending.Where(q => q.WalkthroughOf is null).Select(q => q.TicketId)
                .Concat(running is { WalkthroughOf: null } c ? new[] { c.TicketId } : Array.Empty<int>())
                .ToHashSet();
            // Every device some machine that can take work has now: a ticket a claim passed over for
            // one of these will be taken by that machine, so it is not said to be waiting for it.
            var devicesAnywhere = boardDevices.Has()
                .Concat(hosts.Snapshot().Where(h => h.Dispatchable).SelectMany(h => h.Devices ?? Array.Empty<string>()))
                .ToHashSet(StringComparer.Ordinal);
            return Results.Ok(rows.Select(row =>
            {
                var t = row.Ticket;
                var r = resolved[t.Id];
                var b = blockers.TryGetValue(t.Id, out var list) ? TicketMapper.ToBlockers(list) : null;
                return TicketMapper.ToSummary(t, r.Title, r.Unavailable, b,
                    bounces.TryGetValue(t.Id, out var at) ? at : null,
                    awaitingAnalysis: ClassroomGate.Applies(t) && analysing.Contains(t.Id),
                    notes: (row.Comments, row.UnansweredNotes),
                    waitingForDevice: deviceWaits.Why(t.Id, devicesAnywhere));
            }));
        });

        // ---- Metrics --------------------------------------------------------

        app.MapGet("/api/metrics", async (MetricsService metrics, string? project, int? days) =>
            Results.Ok(await metrics.SummaryAsync(project, days ?? 30)));

        app.MapGet("/api/metrics/cycles", async (MetricsService metrics, string? project, int? limit) =>
            Results.Ok((await metrics.RecentCyclesAsync(project, limit ?? 25)).Select(c => new
            {
                c.Id, c.TicketId, c.ProjectKey, Phase = c.Phase.ToString(), c.Skill, c.Resumed, c.Model,
                c.StartedAt, c.DurationSeconds, c.ApiDurationSeconds, c.NumTurns,
                c.InputTokens, c.OutputTokens, c.CacheReadTokens, c.CacheCreationTokens,
                c.PeakContextTokens, c.ContextWindowTokens, c.Compactions, c.ToolResultChars,
                LargestToolResults = MetricsService.LargestToolResultsOf(c),
                c.Host, c.ToolSeconds, ToolTimings = MetricsService.ToolTimingsOf(c),
                c.Mutations, Outcome = c.Outcome.ToString(), PhaseAfter = c.PhaseAfter?.ToString(),
            })));

        // Why berths were free: slot-minutes by reason over the last few days, per machine and per
        // day, plus each machine as it is this minute. Read-only; the samples are CapacitySampler's.
        app.MapGet("/api/metrics/capacity", async (DashboardDbContext db, CapacitySnapshot snapshot, int? days) =>
        {
            var to = DateTime.UtcNow;
            var from = to.AddDays(-Math.Clamp(days ?? 7, 1, 30));
            var samples = await db.CapacitySamples.AsNoTracking().Where(s => s.At >= from).ToListAsync();
            var summary = CapacitySummary.Build(samples, from, to, at => DateOnly.FromDateTime(at.ToLocalTime()));
            var now = snapshot.Read().Select(p =>
            {
                var v = CapacityClassifier.Classify(p, to);
                return new { place = p.Place, slots = p.Slots, busy = Math.Min(p.Busy, p.Slots), reason = v.Reason, detail = v.Detail };
            });
            var latest = samples.Where(s => s.Reason == CapacityReasons.NothingReady && s.DetailJson != null)
                .OrderByDescending(s => s.At).FirstOrDefault();
            return Results.Ok(new { summary, now, offDuty = CapacityReasons.OffDuty, lastNothingReady = latest?.DetailJson });
        });

        // ---- Resource leases ------------------------------------------------

        // Give back whatever this ticket's run was holding. Keyed by ticket rather than by lease so
        // it is safe to call twice, and so a worker that died without reporting anything is still
        // cleaned up by whatever mentions the ticket next. The expiry is the backstop under both.
        app.MapPost("/api/heartbeat/leases/release", async (ReleaseLeasesRequest req, ResourceLeaseService leases) =>
            Results.Ok(new { released = await leases.ReleaseForTicketAsync(req.TicketId, req.Reason) }));

        // A run the provider refused before it could start (the session limit) gives its attempt
        // back, so a limit cannot walk a ticket into the attempt cap. See RefundAttemptAsync.
        app.MapPost("/api/heartbeat/refund-attempt", async (ReleaseLeasesRequest req, TicketService svc) =>
            await svc.RefundAttemptAsync(req.TicketId, req.Reason) is { } attempts
                ? Results.Ok(new { attempts })
                : Results.NotFound());

        // Wipe the board clean, minus whatever the caller says is still genuinely in use. The
        // orchestrator calls this as it starts, when almost nothing can legitimately be held: it has
        // just taken the singleton lock and has not launched an agent yet, so a live lease is
        // normally the residue of a run that was killed rather than finished. Without it, a hard stop
        // leaves each in-flight ticket behind its own lease for the length of the TTL, and the
        // restarted fleet looks like it is ignoring the front of its own queue.
        //
        // "Almost" nothing, because workers are separate processes: an orchestrator that died without
        // taking them with it leaves them running, and wiping their leases would hand a live worktree
        // to a second agent. The orchestrator scans for those survivors first and sends them here to
        // be spared - see KeepTicketIds and the adoption pass in heartbeat.ps1.
        app.MapPost("/api/heartbeat/leases/reset", async (ResetLeasesRequest? req, ResourceLeaseService leases) =>
            Results.Ok(new
            {
                released = await leases.ReleaseAllAsync(
                    "orchestrator restarted - no agent could still be holding this", req?.KeepTicketIds),
            }));

        // Who holds what right now - the answer to "why has nothing picked up that QA ticket".
        app.MapGet("/api/leases", async (ResourceLeaseService leases) =>
            Results.Ok((await leases.ActiveAsync()).Select(l => new
            {
                l.Id, l.ResourceKey, l.Slot, l.TicketId, l.Skill, l.AcquiredAt, l.ExpiresAt,
            })));

        // ---- Dependencies ---------------------------------------------------

        app.MapGet("/api/tickets/{id:int}/dependencies", async (int id, TicketDependencyService deps) =>
        {
            var resolved = await deps.ResolveAsync(new[] { id });
            return Results.Ok(resolved.TryGetValue(id, out var list)
                ? TicketMapper.ToBlockers(list) : new List<BlockerDto>());
        });

        // Record a block someone found while working. The tracker never has to know about it.
        app.MapPost("/api/tickets/{id:int}/dependencies", async (int id, AddDependencyRequest req, TicketDependencyService deps) =>
        {
            TicketDependency? dep;
            try { dep = await deps.AddLocalAsync(id, req.BlockerIssueKey, req.BlockerTicketId, req.Note); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            return dep is null
                ? Results.BadRequest(new { error = "Need a blocker (issue key or #ticket id) on a ticket that exists, and a ticket cannot wait on itself." })
                : Results.Ok(new { dep.Id });
        });

        // The human verdict that outranks the tracker. null = follow the tracker again.
        app.MapPut("/api/dependencies/{depId:int}", async (int depId, SetDependencyOverrideRequest req, TicketDependencyService deps) =>
        {
            try { return await deps.SetOverrideAsync(depId, req.Override, req.Note) ? Results.Ok(new { updated = true }) : Results.NotFound(); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapDelete("/api/dependencies/{depId:int}", async (int depId, TicketDependencyService deps) =>
            await deps.DeleteAsync(depId) ? Results.Ok(new { deleted = true }) : Results.NotFound());

        // Re-read one project's "is blocked by" links now, rather than waiting for the next claim.
        app.MapPost("/api/projects/{key}/dependencies/refresh", async (string key, TicketDependencyService deps) =>
            Results.Ok(new { changed = await deps.RefreshFromTrackerAsync(key) }));

        app.MapGet("/api/tickets/{id:int}", async (int id, TicketService svc, LinkedIssueResolver resolver,
            TicketDependencyService deps, ProjectRegistry registry, IssueTrackerFactory trackers) =>
        {
            var t = await svc.GetAsync(id);
            if (t is null) return Results.NotFound();
            var r = await resolver.ResolveAsync(t);
            var resolved = await deps.ResolveAsync(new[] { id });
            var blockers = resolved.TryGetValue(id, out var list) ? TicketMapper.ToBlockers(list) : null;
            // The drawer is the only place the learning brief is read, and it always loads from
            // here, so this is the one call site that needs the project's heading for it.
            var label = registry.GetProjectConfig(t.ProjectKey).ResolvedLearningLabel;
            return Results.Ok(TicketMapper.ToDetail(t, r.Title, r.Description, r.Unavailable, blockers, label,
                tracker: trackers.For(t.ProjectKey), lastBackwardAt: await svc.LastBackwardAtAsync(id)));
        });

        // The owner choosing a ticket's own base before it has a branch (Ticket.BaseBranch). A REST
        // route with no tool behind it, like master notes; refused once the ticket has a branch.
        app.MapPut("/api/tickets/{id:int}/base-branch", async (int id, SetBaseBranchRequest req, TicketService svc,
            TicketGitService git, LinkedIssueResolver resolver, IssueTrackerFactory trackers) =>
        {
            var cur = await svc.GetAsync(id);
            if (cur is null) return Results.NotFound();
            var (own, error) = await OwnBaseAsync(git, cur.ProjectKey, req.BaseBranch);
            if (error is not null) return Results.BadRequest(new { error });
            switch (await svc.SetBaseBranchAsync(id, own))
            {
                case TicketService.BaseBranchChange.NotFound: return Results.NotFound();
                case TicketService.BaseBranchChange.ReviewTrack:
                    return Results.BadRequest(new { error = "A peer review ticket is read against its pull request's target, not a base of its own." });
                case TicketService.BaseBranchChange.Started:
                    return Results.Conflict(new { error = $"This ticket already has a branch, forked from {cur.BaseBranch ?? "the project's base"}. "
                        + "Changing its base now would rebase that work onto another line; file a new ticket on the other base instead." });
            }
            var t = (await svc.GetAsync(id))!;
            var r = await resolver.ResolveAsync(t);
            return Results.Ok(TicketMapper.ToDetail(t, r.Title, r.Description, r.Unavailable, tracker: trackers.For(t.ProjectKey)));
        });

        // The owner naming the ticket's branch from the drawer. Before a run has made it, the name is
        // only recorded (blank goes back to the default) and the first run creates it. After, it is a
        // rename of the real branch in every writable repo that has it, then the record - all or
        // nothing - and refused where a rename would lose track of work (RenameRefusalAsync, and the
        // branch on origin). Never pushes. A REST route with no tool behind it, like the base.
        app.MapPut("/api/tickets/{id:int}/branch-name", async (int id, SetBranchNameRequest req, TicketService svc,
            TicketGitService git, ResourceLeaseService leases, LinkedIssueResolver resolver, IssueTrackerFactory trackers,
            CancellationToken ct) =>
        {
            var t = await svc.GetAsync(id);
            if (t is null) return Results.NotFound();
            if (t.Track == TicketTrack.Review)
                return Results.BadRequest(new { error = "A peer review ticket owns no branch: it reads the one its pull request is from." });
            var next = req.Branch?.Trim() ?? "";
            async Task<IResult> Detail()
            {
                var now = (await svc.GetAsync(id))!;
                var r = await resolver.ResolveAsync(now);
                return Results.Ok(TicketMapper.ToDetail(now, r.Title, r.Description, r.Unavailable, tracker: trackers.For(now.ProjectKey)));
            }
            if (string.Equals(next, t.Branch ?? "", StringComparison.Ordinal)) return await Detail();

            if (!t.BranchStarted)
            {
                if (next.Length > 0 && await BranchNameProblemAsync(svc, git, t.ProjectKey, next, id) is { } problem)
                    return Results.BadRequest(new { error = problem });
                await svc.UpdateAsync(id, null, null, null, null, next, null);
                return await Detail();
            }

            if (next.Length == 0)
                return Results.BadRequest(new { error = $"This ticket's branch exists as '{t.Branch}', so it can be renamed but not cleared." });
            if (!TicketGitService.IsBranchName(next))
                return Results.BadRequest(new { error = $"'{next}' is not a branch name git would take." });
            if (await svc.OpenTicketWithBranchAsync(t.ProjectKey, next, id) is { } other)
                return Results.Conflict(new { error = $"'{next}' is already ticket #{other}'s branch." });
            if (await RenameRefusalAsync(t, svc, leases) is { } refusal)
                return Results.Conflict(new { error = refusal });

            // Read before the record changes: the ticket is the tracked row UpdateAsync writes.
            var old = t.Branch ?? "";
            var oldPath = t.WorktreePath;
            var renamed = await git.RenameTicketBranchAsync(t.ProjectKey, old, next, ct);
            if (!renamed.Ok) return Results.Conflict(new { error = renamed.Error });
            // The recorded workspace follows the folder that moved - unless it named another, which
            // a person put somewhere of their own and the rename left where it was.
            var newPath = renamed.WorkspaceTo is { } moved
                && (string.IsNullOrWhiteSpace(oldPath) || TicketGitService.SamePath(oldPath, renamed.WorkspaceFrom!)) ? moved : null;
            try
            {
                await svc.UpdateAsync(id, null, null, null, null, next, null);
                if (newPath is not null) await svc.SetWorktreePathAsync(id, newPath);
            }
            catch
            {
                // The record is half of it: put the branches and the workspace back rather than leave
                // them under a name the ticket does not know.
                if (renamed.Renamed.Count > 0 || renamed.WorkspaceTo is not null)
                    await git.RenameTicketBranchAsync(t.ProjectKey, next, old, CancellationToken.None);
                throw;
            }
            var said = renamed.Renamed.Count > 0
                ? $"Branch renamed from `{old}` to `{next}` in {string.Join(", ", renamed.Renamed)}."
                : $"Branch recorded as `{next}` (was `{old}`); no repo here had `{old}` to rename.";
            if (renamed.WorkspaceTo is not null) said += $" Its workspace moved from `{renamed.WorkspaceFrom}` to `{renamed.WorkspaceTo}`.";
            await svc.AddCommentAsync(id, said + " Nothing was pushed.", AuthorKind.System);
            return await Detail();
        });

        // The name a ticket filed now would get, for the new-ticket form's placeholder. An unlinked
        // ticket's id is not known until it is filed, so its name is shown with "<id>" in its place.
        app.MapGet("/api/projects/{key}/default-branch", async (string key, string? issueKey, string? title,
            ProjectRegistry registry, TicketBranchNamer namer, IssueTrackerFactory trackers) =>
        {
            if (!registry.IsEnabled(key)) return Results.NotFound();
            var tracker = trackers.For(key);
            var linked = TryNormalizeIssueKey(tracker, issueKey, out var normalized) && normalized is not null;
            var name = await namer.DefaultForAsync(new Ticket
            {
                ProjectKey = key, IssueKey = linked ? normalized : null, Title = linked ? null : title,
            });
            return Results.Ok(new { branch = linked ? name : name.Replace("ticket-0", "ticket-<id>") });
        });

        // What the new-ticket form offers under "Based on": the project's base, and the bases open
        // tickets of the project already use - most used first - so a feature's twelfth ticket is
        // one pick, not a branch name typed right eleven times.
        app.MapGet("/api/projects/{key}/ticket-bases", async (string key, ProjectRegistry registry, TicketGitService git,
            DashboardDbContext db) =>
        {
            if (!registry.IsEnabled(key)) return Results.NotFound();
            var projectBase = await git.TicketBaseBranchAsync(key, null);
            var inUse = await db.Tickets.AsNoTracking()
                .Where(t => t.ProjectKey == key && t.BaseBranch != null && t.Phase != TicketPhase.Done)
                .GroupBy(t => t.BaseBranch!)
                .Select(g => new { branch = g.Key, tickets = g.Count() })
                .ToListAsync();
            return Results.Ok(new
            {
                projectBase,
                inUse = inUse.OrderByDescending(b => b.tickets).ThenBy(b => b.branch, StringComparer.Ordinal).ToList(),
            });
        });

        app.MapPost("/api/tickets", async (CreateTicketRequest req, TicketService svc, ProjectRegistry registry,
            LinkedIssueResolver resolver, IssueTrackerFactory trackers, PrototypeCaptureQueue captures, TicketGitService git,
            DashboardDbContext db, TicketDependencyService deps) =>
        {
            // Named, never inferred. A ticket carries its project for the rest of its life - it
            // decides the repo, the branch, the tracker and the skills - so a create that did not
            // say which one is a question, not a default.
            var projectKey = req.ProjectKey?.Trim() ?? "";
            if (!registry.IsEnabled(projectKey))
                return Results.BadRequest(new { error = $"Unknown or missing project '{projectKey}'" });

            // A bug filed without a phase goes straight into the queue, not Backlog: a bug is fixed,
            // not scheduled, and one parked in Backlog waits for a person who may not know it is there.
            var phase = req.IsBug == true && (req.Track is null || req.Track.Equals("Delivery", StringComparison.OrdinalIgnoreCase))
                ? TicketPhase.NeedsSpeculation : TicketPhase.Backlog;
            if (!string.IsNullOrEmpty(req.Phase) && !Enum.TryParse(req.Phase, true, out phase))
                return Results.BadRequest(new { error = $"Unknown phase '{req.Phase}'" });

            if (!TryParsePriority(req.Priority, out var priority))
                return Results.BadRequest(new { error = $"Unknown priority '{req.Priority}'" });

            var tracker = trackers.For(projectKey);
            if (!TryNormalizeIssueKey(tracker, req.IssueKey, out var issueKey))
                return Results.BadRequest(new { error = $"'{req.IssueKey}' is not a valid {tracker.DisplayName} {tracker.IssueNoun} id." });

            // Which pipeline. Fixed here and never afterwards — see CreateTicketRequest.
            var track = TicketTrack.Delivery;
            if (!string.IsNullOrWhiteSpace(req.Track)
                && !Enum.TryParse(req.Track, ignoreCase: true, out track))
                return Results.BadRequest(new { error = $"Unknown track '{req.Track}'" });

            // A ticket created straight into a phase its own track does not have would be unmovable
            // from the moment it existed - every edge out of it is filtered by the same rule.
            if (!PhaseMachine.IsOnTrack(phase, track))
                return Results.BadRequest(new { error = $"A {track} ticket cannot start in {phase}." });

            ReviewTarget? reviewTarget = null;
            var title = req.Title;
            if (track == TicketTrack.Review)
            {
                if (string.IsNullOrWhiteSpace(req.SourceBranch))
                    return Results.BadRequest(new { error = "A peer review ticket needs the branch it is reviewing." });
                // On a project of several repos the review is of every repo their branch is in -
                // one change, a pull request in each - found on origin, beside any the owner named.
                var reviewCfg = registry.GetProjectConfig(projectKey);
                var onOrigin = reviewCfg.IsMultiRepo
                    ? await git.ReviewReposOnOriginAsync(projectKey, req.SourceBranch.Trim())
                    : Array.Empty<string>();
                if (ReviewReposError(reviewCfg, req.SourceBranch.Trim(), (req.Repos ?? Array.Empty<string>()).Append(req.Repo),
                        onOrigin, out var reviewRepos) is { } repoError)
                    return Results.BadRequest(new { error = repoError });

                reviewTarget = new ReviewTarget
                {
                    SourceBranch = req.SourceBranch.Trim(),
                    Repos = reviewRepos,
                    TargetBranch = string.IsNullOrWhiteSpace(req.TargetBranch) ? null : req.TargetBranch.Trim(),
                    PrUrl = string.IsNullOrWhiteSpace(req.PrUrl) ? null : req.PrUrl.Trim(),
                    PrId = string.IsNullOrWhiteSpace(req.PrId) ? null : req.PrId.Trim(),
                    PrAuthor = string.IsNullOrWhiteSpace(req.PrAuthor) ? null : req.PrAuthor.Trim(),
                };

                // A review ticket always has SOMETHING to be called - the branch, at worst - so it
                // never needs to refuse over a missing title the way a standalone delivery ticket
                // does. Only applied when nothing better was given, and never over a linked issue,
                // whose own title stays the source of truth.
                if (issueKey is null && string.IsNullOrWhiteSpace(title))
                    title = $"Review: {reviewTarget.SourceBranch}";
            }

            // A discovery's description is its direction, and it owns no code: no branch, no base.
            if (track == TicketTrack.Discovery)
            {
                if (string.IsNullOrWhiteSpace(req.Description))
                    return Results.BadRequest(new { error = "A discovery needs a direction: who to be and what they came to do, written as a job." });
                if (!string.IsNullOrWhiteSpace(req.BaseBranch) || !string.IsNullOrWhiteSpace(req.Branch))
                    return Results.BadRequest(new { error = "A discovery owns no branch: it uses the product as the project's base has it." });
                if (!registry.GetProjectConfig(projectKey).Discovery.CanScout)
                    return Results.BadRequest(new { error = "This project has no discovery.siteUrl in its project.defaults.json, so a scout would have no product to use." });
            }
            else if (req.RequiresRouteReview == true)
                return Results.BadRequest(new { error = "Only a discovery has a route to review." });

            // Where a discovery came from on the Recon tab. A rerun names a discovery of this project.
            var reconFrom = ReconKey.Clean(req.ReconFrom);
            if (reconFrom is not null)
            {
                if (track != TicketTrack.Discovery)
                    return Results.BadRequest(new { error = "Only a discovery is filed from a Recon suggestion." });
                if (ReconKey.Problem(reconFrom) is { } keyError)
                    return Results.BadRequest(new { error = keyError });
                if (ReconKey.RerunOf(reconFrom) is { } rerunOf
                    && !await db.Tickets.AsNoTracking().AnyAsync(x => x.Id == rerunOf && x.ProjectKey == projectKey && x.Track == TicketTrack.Discovery))
                    return Results.BadRequest(new { error = $"Ticket #{rerunOf} is not a discovery of {projectKey}, so there is no direction to rerun." });
            }

            // Where its direction came from: a drafted candidate (as it was, or edited), a rerun's
            // direction word for word, or the owner's own (docs/recon-tab-plan.md, "Drafted directions").
            ReconDraft? draft = null;
            if (req.ReconDraftId is { } draftId)
            {
                if (reconFrom is null)
                    return Results.BadRequest(new { error = "A drafted direction is filed from the Recon suggestion it was drafted for." });
                draft = await db.ReconDrafts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == draftId && x.ProjectKey == projectKey);
                if (draft is null)
                    return Results.BadRequest(new { error = $"Draft {draftId} is not one of {projectKey}'s." });
                if (ReconDrafter.AreaOf(draft.SuggestionKey) != ReconDrafter.AreaOf(reconFrom))
                    return Results.BadRequest(new { error = $"Draft {draftId} was written for {draft.Area}, not for this suggestion." });
            }
            string? directionSource = null;
            if (track == TicketTrack.Discovery)
            {
                var rerunDirection = ReconKey.RerunOf(reconFrom) is { } rerunId
                    ? await db.Tickets.AsNoTracking().Where(x => x.Id == rerunId).Select(x => x.Description).FirstOrDefaultAsync()
                    : null;
                directionSource = ReconDrafter.SourceOf(req.Description,
                    draft is null ? null : ReconDrafter.ReadCandidates(draft.CandidatesJson), rerunDirection);
            }

            // Title required only for standalone tickets; a linked one pulls it from the tracker.
            if (issueKey is null && string.IsNullOrWhiteSpace(title))
                return Results.BadRequest(new { error = "Title is required when no issue is linked." });

            // Derive the browse URL from the project's own tracker when none was supplied.
            var issueUrl = req.IssueUrl;
            if (issueKey != null && string.IsNullOrWhiteSpace(issueUrl))
                issueUrl = DeriveIssueUrl(tracker, issueKey);

            // A base of its own: checked against every writable repo before anything is filed, so a
            // feature branch that was never pushed is refused here, naming the repo, rather than at
            // the first claim.
            if (track == TicketTrack.Review && !string.IsNullOrWhiteSpace(req.BaseBranch))
                return Results.BadRequest(new { error = "A peer review ticket is read against its pull request's target, not a base of its own." });
            // Found on another ticket: based where that ticket is, unless a base was named outright.
            string? inheritedBase = null;
            int? planUnit = null;
            var description = req.Description;
            Ticket? finder = null;
            if (req.FoundOn is { } foundOn && track == TicketTrack.Delivery)
            {
                var source = await db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == foundOn);
                if (source is null || source.ProjectKey != projectKey)
                    return Results.BadRequest(new { error = $"Ticket #{foundOn} is not a ticket of {projectKey}." });
                finder = source;
                // A run on a pipeline the owner does not take bugs from (ProjectConfig.BugFilingTracks):
                // no ticket, and what it saw is kept where the owner reads that run's work. Answered as
                // done rather than refused, so reflection keeps the finding's key claimed and the next
                // run that sees the same thing does not note it again.
                if (req.IsBug == true && !registry.GetProjectConfig(projectKey).FilesBugsFrom(source.Track))
                {
                    var notFiled = NotFiledReason(registry.GetProjectConfig(projectKey), source.Track);
                    await svc.AddCommentAsync(source.Id,
                        $"**Bug noticed in passing: {title}**\n\n{req.Description?.Trim()}\n\n{notFiled}", AuthorKind.System);
                    return Results.Ok(new { filed = false, notedOn = source.Id, reason = notFiled });
                }
                if (string.IsNullOrWhiteSpace(req.BaseBranch))
                {
                    string? why;
                    (inheritedBase, planUnit, why) = await DefectBaseAsync(db, git, registry.GetProjectConfig(projectKey), source, req.FoundIn);
                    if (why is not null) description = string.IsNullOrWhiteSpace(description) ? why : description.TrimEnd() + "\n\n" + why;
                }
            }
            if (req.RegressionOf is { } regressionOf)
            {
                var old = await db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == regressionOf);
                if (old is null || old.ProjectKey != projectKey)
                    return Results.BadRequest(new { error = $"Ticket #{regressionOf} is not a ticket of {projectKey}." });
                if (old.Phase != TicketPhase.Done)
                    return Results.BadRequest(new { error = $"Ticket #{regressionOf} is not Done, so its problem has not come back: it is still being worked." });
            }
            var (ownBase, baseError) = await OwnBaseAsync(git, projectKey, req.BaseBranch ?? inheritedBase);
            if (baseError is not null) return Results.BadRequest(new { error = baseError });

            // A run's bug about the project's base, while the owner is keeping the fleet off the base
            // (ProjectConfig.BaseBugsToBacklog): filed, so it is not lost, but parked rather than queued.
            if (ParksAsBaseBug(registry.GetProjectConfig(projectKey), req.FoundOn, req.IsBug == true, track, ownBase, planUnit, phase))
            {
                phase = TicketPhase.Backlog;
                const string parked = "Parked in the Backlog: it is a bug on the project's base, and this project files those there " +
                    "for now (Settings, \"Bugs on the base go to the Backlog\"). Move it to Needs Speculation when it is wanted.";
                description = string.IsNullOrWhiteSpace(description) ? parked : description.TrimEnd() + "\n\n" + parked;
            }

            // A branch name of its own, which the first run creates. A review ticket owns no branch.
            string? branch = string.IsNullOrWhiteSpace(req.Branch) ? null : req.Branch.Trim();
            if (branch is not null && track == TicketTrack.Review)
                return Results.BadRequest(new { error = "A peer review ticket owns no branch: it reads the one its pull request is from." });
            if (branch is not null && await BranchNameProblemAsync(svc, git, projectKey, branch, null) is { } branchError)
                return Results.BadRequest(new { error = branchError });

            var t = await svc.CreateAsync(projectKey, title, description, issueKey, issueUrl, phase,
                req.RequiresSpeculationReview ?? false, req.RequiresImplementationReview ?? false, req.MasterNotes,
                req.SkipQaTesting ?? false, priority ?? TicketPriority.Normal, track, reviewTarget,
                req.SkipClassroomAnalysis ?? registry.GetProjectConfig(projectKey).SkipClassroomAnalysisByDefault,
                ownBase, branch, planUnit,
                requiresRouteReview: req.RequiresRouteReview ?? registry.GetProjectConfig(projectKey).Discovery.ReviewRoute,
                reconFrom: reconFrom, reconDraftId: draft?.Id, directionSource: directionSource,
                filing: new TicketFiling(
                    FoundOn: track == TicketTrack.Delivery ? req.FoundOn : null,
                    RegressionOf: req.RegressionOf));
            if (req.IsBug == true) { await svc.SetBugAsync(t.Id, true); t.IsBug = true; }
            // Found on another open ticket of the same base: waits for it to merge, so the finder is
            // not rebased under its own spin-off (TicketDependencyService.HoldsForFinder).
            if (finder is not null)
            {
                var cfg = registry.GetProjectConfig(projectKey);
                await deps.HoldForFinderAsync(t, finder,
                    await SliceBranches.ForTicketAsync(db, cfg, t), await SliceBranches.ForTicketAsync(db, cfg, finder));
            }
            // Photographed now, while it waits in its queue, so the first run already has the pictures.
            captures.Enqueue(t.Id);
            var r = await resolver.ResolveAsync(t);
            return Results.Created($"/api/tickets/{t.Id}",
                TicketMapper.ToDetail(t, r.Title, r.Description, r.Unavailable, tracker: tracker));
        });

        app.MapPut("/api/tickets/{id:int}", async (int id, UpdateTicketRequest req, TicketService svc,
            ProjectRegistry registry, LinkedIssueResolver resolver, IssueTrackerFactory trackers) =>
        {
            if (req.ProjectKey is not null && !registry.Projects.Contains(req.ProjectKey))
                return Results.BadRequest(new { error = $"Unknown project '{req.ProjectKey}'" });
            if (!TryParsePriority(req.Priority, out var priority))
                return Results.BadRequest(new { error = $"Unknown priority '{req.Priority}'" });

            var cur = await svc.GetAsync(id);
            if (cur is null) return Results.NotFound();

            // A branch a run has made is renamed in git or not at all: rewriting only the record left
            // the next run looking for a branch that was not there, beside one nothing pointed at.
            if (req.Branch is not null && cur.BranchStarted
                && !string.Equals(req.Branch.Trim(), cur.Branch ?? "", StringComparison.Ordinal))
                return Results.Conflict(new { error = "This ticket's branch exists already, so a new name has to rename it in git too: "
                    + $"PUT /api/tickets/{id}/branch-name, which the drawer's branch chip uses." });

            // The tracker of the project the ticket will END UP on, since a move is legal here and
            // the two projects need not share one.
            var tracker = trackers.For(req.ProjectKey ?? cur.ProjectKey);

            // Resulting link: IssueKey null = unchanged, "" = unlink, value = (re)link.
            if (!TryNormalizeIssueKey(tracker, req.IssueKey, out var normalized))
                return Results.BadRequest(new { error = $"'{req.IssueKey}' is not a valid {tracker.DisplayName} {tracker.IssueNoun} id." });
            var resulting = req.IssueKey is null ? cur.IssueKey : normalized;

            // A standalone (unlinked) ticket must have a title.
            if (resulting is null && string.IsNullOrWhiteSpace(req.Title ?? cur.Title))
                return Results.BadRequest(new { error = "A title is required when the ticket is not linked to an issue." });

            // Keep the URL in sync with the link: derive on (re)link, clear on unlink.
            var issueUrl = req.IssueUrl;
            if (req.IssueKey is not null)
                issueUrl = resulting is null
                    ? ""  // unlink -> clear the stale URL (UpdateAsync maps "" to null)
                    : (string.IsNullOrWhiteSpace(issueUrl) ? DeriveIssueUrl(tracker, resulting) : issueUrl);

            string? needs = null;
            // The route gate decides whether the owner looks before a scout walks, so it is settable
            // only while there is still a walk ahead of the route.
            if (req.RequiresRouteReview is not null)
            {
                if (cur.Track != TicketTrack.Discovery)
                    return Results.BadRequest(new { error = "Only a discovery has a route to review." });
                if (cur.Phase is not (TicketPhase.Backlog or TicketPhase.NeedsCharting or TicketPhase.Charting or TicketPhase.NeedsRouteApproval))
                    return Results.BadRequest(new { error = "This discovery's route has already been walked; route review is set before the scout." });
            }

            if (req.Needs is not null)
            {
                var (v, err) = registry.GetProjectConfig(req.ProjectKey ?? cur.ProjectKey).NeedsFrom(req.Needs);
                if (err is not null) return Results.BadRequest(new { error = err });
                needs = v;
            }

            // Pass the NORMALISED key on, not the raw one - "" still means unlink, and anything else
            // has to reach the database in the form the resolver will later look it up by.
            Ticket? t;
            try
            {
                t = await svc.UpdateAsync(id, req.Title, req.Description,
                    req.IssueKey is null ? null : (normalized ?? ""),
                    issueUrl, req.Branch, req.ProjectKey,
                    req.RequiresSpeculationReview, req.RequiresImplementationReview, req.MasterNotes, req.SkipQaTesting,
                    priority, req.ShortLoopReview, req.SkipClassroomAnalysis, req.FullQaRequired, needs, req.RequiresRouteReview);
            }
            // A ticket of a slice does not move to another project (SliceBoundary).
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            if (t is null) return Results.NotFound();
            var r = await resolver.ResolveAsync(t);
            return Results.Ok(TicketMapper.ToDetail(t, r.Title, r.Description, r.Unavailable, tracker: tracker));
        });

        app.MapDelete("/api/tickets/{id:int}", async (int id, TicketService svc) =>
            await svc.DeleteAsync(id) ? Results.Ok(new { deleted = true }) : Results.NotFound());

        app.MapPost("/api/tickets/{id:int}/transition", async (int id, TransitionRequest req, TicketService svc, TicketGitService git) =>
        {
            if (!Enum.TryParse<TicketPhase>(req.ToPhase, true, out var to))
                return Results.BadRequest(new { error = $"Unknown phase '{req.ToPhase}'" });
            try
            {
                var build = await EscapeBuildAsync(svc, git, id, to);

                // Everything that reaches the REST API is a person on the board - the heartbeat's own
                // moves come through the MCP server or through TicketService directly.
                var t = await svc.TransitionAsync(id, to, req.Reason, TransitionActor.Human, build: build);
                return t is null ? Results.NotFound() : Results.Ok(TicketMapper.ToDetail(t));
            }
            catch (InvalidTransitionException ex)
            {
                return Results.BadRequest(new
                {
                    error = ex.Message,
                    allowed = ex.Allowed.Select(p => new NextPhaseDto(p.ToString(), PhaseMachine.Meaning(ex.From, p))),
                });
            }
        });

        // The owner closing a ticket that needs no work: not a bug, already fixed, a duplicate, not
        // needed. What deleting it used to be for, without taking its history out of the metrics.
        app.MapPost("/api/tickets/{id:int}/close", async (int id, CloseUnneededRequest req, TicketService svc) =>
        {
            if (!Enum.TryParse<TicketResolution>(req.Resolution, true, out var resolution) || !Enum.IsDefined(resolution))
                return Results.BadRequest(new { error = $"Unknown resolution '{req.Resolution}'. Use NotABug, AlreadyFixed, Duplicate or NotNeeded." });
            try
            {
                var t = await svc.CloseUnneededAsync(id, resolution, req.Reason, TransitionActor.Human, req.DuplicateOf);
                return t is null ? Results.NotFound() : Results.Ok(TicketMapper.ToDetail(t));
            }
            catch (InvalidTransitionException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPut("/api/tickets/{id:int}/order", async (int id, OrderRequest req, TicketService svc) =>
            await svc.SetOrderAsync(id, req.BoardOrder) ? Results.Ok(new { updated = true }) : Results.NotFound());

        // Record the ticket's feature branch and, optionally, the worktree it is checked out in.
        // Deliberately narrow (the branch half mirrors the set_branch MCP tool) so the heartbeat's
        // deterministic workspace setup can persist both without touching title/description/issue link.
        // A run's record, so it marks the branch as made (Ticket.BranchMadeAt): a rename from here on
        // goes through PUT .../branch-name, which renames it in git too.
        app.MapPost("/api/tickets/{id:int}/branch", async (int id, SetBranchRequest req, TicketService svc) =>
        {
            var t = req.Branch is null ? await svc.GetAsync(id)
                                       : await svc.RecordRunBranchAsync(id, req.Branch);
            if (t is null) return Results.NotFound();
            if (req.WorktreePath is not null) t = await svc.SetWorktreePathAsync(id, req.WorktreePath);
            return t is null ? Results.NotFound() : Results.Ok(new { t.Id, t.Branch, t.WorktreePath });
        });

        // ---- QA shots (screenshots streamed from disk) ----------------------

        // GET the stored screenshot bytes for a ticket's shot slot. Referenced by QaShotDto.ImageUrl,
        // which stamps a ?v= on it - see there for why the slot route alone is not enough.
        app.MapGet("/api/tickets/{id:int}/qa-shots/{order:int}", async (int id, int order, string? v,
            HttpContext ctx, TicketService svc, QaShotStore store) =>
        {
            var t = await svc.GetAsync(id);
            var shot = t?.QaShots.FirstOrDefault(s => s.Order == order);
            if (shot is null) return Results.NotFound();
            // Pruned by capture retention: say so in the picture's place (docs/capture-retention.md).
            if (shot.PrunedAt is { } prunedAt)
            {
                ctx.Response.Headers.CacheControl = "no-cache";
                return Results.Text(CaptureRetention.RemovedPlaceholderSvg(prunedAt), "image/svg+xml");
            }
            var disk = store.DiskPath(id, shot.ImageFile);
            if (disk is null) return Results.NotFound();

            // A stamped URL names one immutable set of bytes - replacing a ticket's shots mints new
            // stamps - so a cached copy under it can never go stale and is worth keeping for good.
            // An unstamped one carries no such promise (a page opened before this change, or the
            // route typed by hand), and must go back to the server every time rather than inherit
            // the browser's guess at a lifetime.
            ctx.Response.Headers.CacheControl = string.IsNullOrEmpty(v)
                ? "no-cache"
                : "public, max-age=31536000, immutable";
            return Results.File(disk, QaShotStore.ContentType(shot.ImageFile));
        });

        // ---- Work items -----------------------------------------------------

        app.MapPost("/api/tickets/{id:int}/workitems", async (int id, AddWorkItemRequest req, TicketService svc) =>
        {
            if (string.IsNullOrWhiteSpace(req.Text)) return Results.BadRequest(new { error = "Text is required" });
            var wi = await svc.AddWorkItemAsync(id, req.Text);
            return wi is null ? Results.NotFound() : Results.Ok(new WorkItemDto(wi.Id, wi.Text, wi.Done, wi.Order, wi.StartedAt, wi.Scope.ToString()));
        });

        app.MapPut("/api/workitems/{id:int}", async (int id, UpdateWorkItemRequest req, TicketService svc) =>
        {
            var wi = await svc.UpdateWorkItemAsync(id, req.Text, req.Done, req.Order);
            return wi is null ? Results.NotFound() : Results.Ok(new WorkItemDto(wi.Id, wi.Text, wi.Done, wi.Order, wi.StartedAt, wi.Scope.ToString()));
        });

        app.MapDelete("/api/workitems/{id:int}", async (int id, TicketService svc) =>
            await svc.DeleteWorkItemAsync(id) ? Results.Ok(new { deleted = true }) : Results.NotFound());

        // ---- QA items -------------------------------------------------------

        app.MapPost("/api/tickets/{id:int}/qaitems", async (int id, AddQaItemRequest req, TicketService svc) =>
        {
            if (string.IsNullOrWhiteSpace(req.Text)) return Results.BadRequest(new { error = "Text is required" });
            var qi = await svc.AddQaItemAsync(id, req.Text);
            return qi is null ? Results.NotFound() : Results.Ok(new QaItemDto(qi.Id, qi.Text, qi.Status.ToString(), qi.Note, qi.Order, qi.StartedAt));
        });

        app.MapPut("/api/qaitems/{id:int}", async (int id, UpdateQaItemRequest req, TicketService svc, TicketGitService git) =>
        {
            QaStatus? status = null;
            if (req.Status is not null)
            {
                if (!Enum.TryParse<QaStatus>(req.Status, true, out var st))
                    return Results.BadRequest(new { error = $"Unknown QA status '{req.Status}'" });
                status = st;
            }
            // A pass a person records by hand is a pass on the build in front of them, dated like a worker's.
            var verifiedOn = status is not null and not QaStatus.Todo ? await Whetstone.Mcp.TicketTools.VerifiedOnAsync(svc, git, id) : null;
            var qi = await svc.UpdateQaItemAsync(id, req.Text, status, req.Note, req.Order, verifiedOn: verifiedOn);
            return qi is null ? Results.NotFound() : Results.Ok(new QaItemDto(qi.Id, qi.Text, qi.Status.ToString(), qi.Note, qi.Order, qi.StartedAt));
        });

        app.MapDelete("/api/qaitems/{id:int}", async (int id, TicketService svc) =>
            await svc.DeleteQaItemAsync(id) ? Results.Ok(new { deleted = true }) : Results.NotFound());

        // ---- Comments -------------------------------------------------------

        app.MapPost("/api/tickets/{id:int}/comments", async (int id, AddCommentRequest req, TicketService svc) =>
        {
            if (string.IsNullOrWhiteSpace(req.Body)) return Results.BadRequest(new { error = "Body is required" });
            var author = AuthorKind.Human;
            if (!string.IsNullOrEmpty(req.Author) && !Enum.TryParse(req.Author, true, out author))
                return Results.BadRequest(new { error = $"Unknown author '{req.Author}'" });
            // A steward's note is an instruction a worker must answer, and it is written only by
            // the steward's own tools - not claimed through the open door by naming it here.
            if (author == AuthorKind.Steward)
                return Results.BadRequest(new { error = "A steward's note is written by the steward, not through this route." });

            var c = await svc.AddCommentAsync(id, req.Body, author);
            return c is null ? Results.NotFound() : Results.Ok(new CommentDto(c.Id, c.Author.ToString(), c.Body, c.Phase?.ToString(), c.CreatedAt));
        });

        // ---- Owner notes: the human → worker channel -------------------------
        //
        // Separate from the JSON /comments route above rather than replacing it, because they are
        // different things wearing the same word. That one posts a note; this one posts a note WITH
        // FILES, which has to be multipart and therefore cannot share a shape with it.

        // Post a note as the ticket's owner, with up to MaxPerNote files attached. Every note posted
        // through here is a directive: it is delivered to the next run that claims the ticket and
        // holds that run's hand-off until it is answered.
        app.MapPost("/api/tickets/{id:int}/notes", async (int id, HttpRequest http,
            TicketService svc, TicketFileStore files) =>
        {
            if (!http.HasFormContentType) return Results.BadRequest(new { error = "Expected a multipart form" });
            var form = await http.ReadFormAsync();

            var body = form["body"].ToString();
            if (string.IsNullOrWhiteSpace(body)) return Results.BadRequest(new { error = "Body is required" });

            var (saved, error) = await SaveUploads(form.Files, id, files);
            if (error is not null) return Results.BadRequest(new { error });

            var c = await svc.AddCommentAsync(id, body, AuthorKind.Human, saved);
            if (c is null)
            {
                // The ticket vanished between the upload and the write. Nothing references these
                // bytes now, and an orphaned file in a per-ticket folder is invisible forever.
                foreach (var a in saved) files.Delete(a);
                return Results.NotFound();
            }
            return Results.Ok(ToCommentDto(id, c));
        });

        // Attach files to a ticket without saying anything a worker must answer: the way a tool
        // outside the board (a screen capture, a script) hands over what it saw. Stored like a
        // note's files, under a System comment, so it rides along on get_ticket with each file's
        // path and holds no hand-off the way an owner note does. Same types and limits as a note;
        // more files than one carries is more than one call.
        app.MapPost("/api/tickets/{id:int}/attachments", async (int id, HttpRequest http,
            TicketService svc, TicketFileStore files) =>
        {
            if (!http.HasFormContentType) return Results.BadRequest(new { error = "Expected a multipart form" });
            var form = await http.ReadFormAsync();
            if (form.Files.Count == 0) return Results.BadRequest(new { error = "No files attached" });

            var (saved, error) = await SaveUploads(form.Files, id, files);
            if (error is not null) return Results.BadRequest(new { error });

            var body = form["body"].ToString();
            if (string.IsNullOrWhiteSpace(body)) body = saved.Count == 1 ? "Attached a file." : $"Attached {saved.Count} files.";
            var c = await svc.AddCommentAsync(id, body, AuthorKind.System, saved);
            if (c is null)
            {
                foreach (var a in saved) files.Delete(a);
                return Results.NotFound();
            }
            return Results.Ok(ToCommentDto(id, c));
        });

        // The stored bytes of one note attachment. Referenced by NoteAttachmentDto.Url.
        app.MapGet("/api/tickets/{id:int}/files/{fileId:int}", async (int id, int fileId,
            DashboardDbContext db, TicketFileStore files) =>
        {
            // Matched on the ticket as well as the id, so a URL cannot walk from one ticket's file
            // to another's by guessing a number.
            var a = await db.NoteAttachments.FirstOrDefaultAsync(x => x.Id == fileId && x.TicketId == id);
            if (a is null) return Results.NotFound();
            var path = files.PathFor(a);
            if (!File.Exists(path)) return Results.NotFound();
            // Inline so a screenshot renders in the drawer instead of downloading; the stored
            // content type is never the uploader's claim (see TicketFileStore.AllowedTypes).
            return Results.File(path, a.ContentType, enableRangeProcessing: true);
        });

        // The review gate's change request: the note, its files, the list of what to change and the
        // route home, in one call. See TicketService.RequestChangesAsync for why it is one call.
        app.MapPost("/api/tickets/{id:int}/request-changes", async (int id, HttpRequest http,
            TicketService svc, TicketFileStore files, LinkedIssueResolver resolver, TicketGitService git) =>
        {
            if (!http.HasFormContentType) return Results.BadRequest(new { error = "Expected a multipart form" });
            var form = await http.ReadFormAsync();

            var body = form["body"].ToString();
            if (string.IsNullOrWhiteSpace(body))
                return Results.BadRequest(new { error = "Say what you want changed — the note is what the next run works from." });

            var items = form["changeItems"].Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).ToList();
            var shortLoop = form["shortLoop"].ToString() is "true" or "on" or "1";
            var replan = form["replan"].ToString() is "true" or "on" or "1";
            // The owner's "re-run all of it": the next QA pass may carry nothing over.
            var fullQa = form["fullQa"].ToString() is "true" or "on" or "1";
            // Absent means "leave the band where it is" — the same shape as the update endpoint, so
            // a reviewer who says nothing about priority does not silently reset it to Normal.
            if (!TryParsePriority(form["priority"].ToString(), out var priority))
                return Results.BadRequest(new { error = $"Unknown priority '{form["priority"]}'" });

            var (saved, error) = await SaveUploads(form.Files, id, files);
            if (error is not null) return Results.BadRequest(new { error });

            try
            {
                // The same build the plain move records: without it, a run that classifies this
                // send-back as found in PR review has nothing to put the ticket under review at.
                var build = await EscapeBuildAsync(svc, git, id,
                    replan ? TicketPhase.NeedsSpeculation : TicketPhase.NeedsImplementation);
                var t = await svc.RequestChangesAsync(id, body, items, shortLoop, saved, priority, replan, fullQa: fullQa, build: build);
                if (t is null)
                {
                    foreach (var a in saved) files.Delete(a);
                    return Results.NotFound();
                }
                var r = await resolver.ResolveAsync(t);
                return Results.Ok(TicketMapper.ToDetail(t, r.Title, r.Description, r.Unavailable));
            }
            catch (InvalidTransitionException ex)
            {
                foreach (var a in saved) files.Delete(a);
                return Results.BadRequest(new { error = ex.Message, allowed = ex.Allowed.Select(p => p.ToString()) });
            }
            catch (InvalidOperationException ex)
            {
                foreach (var a in saved) files.Delete(a);
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // ---- Peer review: staging, curating, and sending the feedback ---------
        //
        // The MCP server can reach the first two of these and NOT the third. That asymmetry is the
        // whole safety story of this track: a worker stages drafts, and only a person sends them.

        app.MapPost("/api/tickets/{id:int}/review/comments", async (
            int id, AddReviewCommentRequest req, TicketService svc, TicketGitService git) =>
        {
            if (string.IsNullOrWhiteSpace(req.Body))
                return Results.BadRequest(new { error = "A review comment needs a body." });
            if (!TryParseEnum<ReviewSeverity>(req.Severity, ReviewSeverity.Question, out var severity))
                return Results.BadRequest(new { error = $"Unknown severity '{req.Severity}'" });
            if (!TryParseEnum<DiffSide>(req.Side, DiffSide.Head, out var side))
                return Results.BadRequest(new { error = $"Unknown side '{req.Side}'" });
            if (await svc.GetAsync(id) is { } t)
            {
                var target = await svc.GetReviewTargetAsync(id);
                if (TicketService.ReviewCommentRepoError(target, req.Repo, req.FilePath, out var repo, out var path) is { } repoError)
                    return Results.BadRequest(new { error = repoError });
                if (await git.ReviewAnchorProblemAsync(t.ProjectKey, repo, ReviewRepos.HeadOf(target?.ReviewedAtSha, repo),
                        path, req.Line, side) is { } badAnchor)
                    return Results.BadRequest(new { error = badAnchor });
            }

            var c = await svc.AddReviewCommentAsync(id, req.Body, severity, AuthorKind.Human,
                req.FilePath, req.Line, side, repo: req.Repo);
            return c is null ? Results.NotFound() : Results.Ok(new { c.Id });
        });

        app.MapPut("/api/tickets/{id:int}/review/comments/{commentId:int}", async (
            int id, int commentId, UpdateReviewCommentRequest req, TicketService svc) =>
        {
            ReviewSeverity? severity = null;
            if (req.Severity is not null)
            {
                if (!TryParseEnum<ReviewSeverity>(req.Severity, ReviewSeverity.Question, out var s))
                    return Results.BadRequest(new { error = $"Unknown severity '{req.Severity}'" });
                severity = s;
            }

            ReviewCommentStatus? status = null;
            if (req.Status is not null)
            {
                if (!TryParseEnum<ReviewCommentStatus>(req.Status, ReviewCommentStatus.Draft, out var st))
                    return Results.BadRequest(new { error = $"Unknown status '{req.Status}'" });
                // Submitted is recorded by the send, never chosen: setting it by hand would say
                // feedback reached the pull request when nothing had left this machine.
                if (st == ReviewCommentStatus.Submitted)
                    return Results.BadRequest(new { error = "Submitted is recorded by sending the review, not set directly." });
                status = st;
            }

            // Validated against the set that is actually attached: a citation naming a slot that is
            // not there draws as "the picture moved" in the drawer, which is a true thing to say
            // about a set QA later replaced and a misleading one to say about a typo.
            if (req.QaShotOrder is int slot && !req.ClearQaShot)
            {
                var ticket = await svc.GetAsync(id);
                if (ticket is null) return Results.NotFound();
                if (ticket.QaShots.All(s => s.Order != slot))
                    return Results.BadRequest(new
                    {
                        error = $"This ticket has no QA shot in slot {slot}.",
                        attached = ticket.QaShots.Select(s => s.Order).OrderBy(o => o).ToArray(),
                    });
            }

            var c = await svc.UpdateReviewCommentAsync(commentId, req.Body, severity, status,
                req.QaShotOrder, req.ClearQaShot);
            return c is null ? Results.NotFound() : Results.Ok(new { c.Id, status = c.Status.ToString(), c.QaShotOrder });
        });

        app.MapDelete("/api/tickets/{id:int}/review/comments/{commentId:int}", async (
            int id, int commentId, TicketService svc) =>
            await svc.DeleteReviewCommentAsync(commentId) ? Results.NoContent() : Results.NotFound());

        app.MapPost("/api/tickets/{id:int}/review/verdict", async (
            int id, SetVerdictRequest req, TicketService svc) =>
        {
            if (!TryParseEnum<ReviewVerdict>(req.Verdict, ReviewVerdict.ApproveWithComments, out var verdict)
                || string.IsNullOrWhiteSpace(req.Verdict))
                return Results.BadRequest(new { error = $"Unknown verdict '{req.Verdict}'" });

            var r = await svc.SetReviewVerdictAsync(id, verdict);
            if (r is null) return Results.NotFound();
            if (!string.IsNullOrWhiteSpace(req.Note))
                await svc.AddCommentAsync(id, req.Note.Trim(), AuthorKind.Human);
            return Results.Ok(new { verdict = verdict.ToString(), r.VerdictAt });
        });

        // Recording that the owner sent the feedback. In v1 the sending itself happens in their
        // browser - they copy the markdown below and paste it into the pull request - so this marks
        // what they did rather than doing it. When an Azure DevOps client lands, the posting goes
        // HERE, behind this same endpoint, and no worker gains a route to it.
        app.MapPost("/api/tickets/{id:int}/review/submit", async (int id, TicketService svc) =>
        {
            var t = await svc.GetAsync(id);
            if (t is null) return Results.NotFound();
            if (t.Track != TicketTrack.Review)
                return Results.BadRequest(new { error = "This is not a peer review ticket." });

            var r = await svc.MarkReviewSubmittedAsync(id);
            if (r is null) return Results.BadRequest(new { error = "This ticket has no review target." });
            return Results.Ok(new { r.SubmittedAt });
        });

        // The v1 send: the whole review as markdown, ready to paste into the pull request. Worth
        // having even once posting is automated - a reviewer who wants to reword something in the
        // host's own editor should not have to fight the tool for the text.
        // On a review of several repos, `?repo=` gives the paste for that repo's pull request: its
        // own comments and the ones about the whole change. Without it, every comment, each
        // location led by its repo.
        app.MapGet("/api/tickets/{id:int}/review/markdown", async (
            int id, string? repo, TicketService svc, LinkedIssueResolver resolver) =>
        {
            var t = await svc.GetAsync(id);
            if (t is null) return Results.NotFound();
            if (t.Track != TicketTrack.Review)
                return Results.BadRequest(new { error = "This is not a peer review ticket." });
            string? forRepo = null;
            if (!string.IsNullOrWhiteSpace(repo) && (forRepo = ReviewRepos.Find(t.ReviewTarget, repo)) is null)
                return Results.BadRequest(new { error = $"'{repo.Trim()}' is not under review here." });

            var r = await resolver.ResolveAsync(t);
            return Results.Ok(new { markdown = ReviewMarkdown.Compose(t, r.Title, forRepo) });
        });

        // What a pass on a project of several repos checked out, from the worker before its agent
        // starts (Resolve-ReviewWorkspace): their branch's commit in each repo it is in. Sets the
        // repos under review and the commits the pass's comments are anchored to.
        app.MapPut("/api/tickets/{id:int}/review/heads", async (
            int id, SetReviewHeadsRequest req, TicketService svc) =>
        {
            var heads = (req.Heads ?? new()).Where(h => !string.IsNullOrWhiteSpace(h.Dir) && !string.IsNullOrWhiteSpace(h.Sha))
                .Select(h => (h.Dir!.Trim(), h.Sha!.Trim())).ToList();
            if (heads.Count == 0) return Results.BadRequest(new { error = "No heads given: name each repo under review and its commit." });
            var r = await svc.SetReviewHeadsAsync(id, heads);
            return r is null ? Results.NotFound() : Results.Ok(new { repos = r.Repos, reviewedAt = r.ReviewedAtSha });
        });

        // Ask origin now where the branch under review is - the drawer's, when a review is opened -
        // rather than waiting for the watcher's next pass (ReviewHeadWatcher). Records HeadSha only;
        // whether a push is worth another pass stays the owner's move. Asked at most once in
        // CheckOriginEvery per ticket, so a drawer opened and closed repeatedly is one ls-remote.
        app.MapPost("/api/tickets/{id:int}/review/check-origin", async (
            int id, TicketService svc, ReviewHeadWatcher watcher, CancellationToken ct) =>
        {
            var target = await svc.GetReviewTargetAsync(id);
            if (target is null) return Results.NotFound(new { error = "This ticket reviews no branch." });
            var moved = false;
            if (target.HeadCheckedAt is not { } last || DateTime.UtcNow - last >= CheckOriginEvery)
            {
                if (await watcher.CheckAsync(id, svc, ct) is { } checkedNow)
                    (target, moved) = checkedNow;
            }
            return Results.Ok(new
            {
                moved,
                headSha = target.HeadSha,
                reviewedAtSha = target.ReviewedAtSha,
                headCheckedAt = target.HeadCheckedAt,
            });
        });
    }

    /// <summary>The shortest gap between two of the drawer's own asks of origin for one ticket.</summary>
    private static readonly TimeSpan CheckOriginEvery = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Parse an enum name, treating null/blank as <paramref name="fallback"/> rather than as an
    /// error — every one of these fields is optional and has a sensible default.
    /// </summary>
    private static bool TryParseEnum<T>(string? raw, T fallback, out T value) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(raw)) { value = fallback; return true; }
        return Enum.TryParse(raw, ignoreCase: true, out value);
    }

    /// <summary>
    /// Copy an upload set into the file store, or say why not. Nothing is written unless every file
    /// is acceptable: a note that half-arrived is worse than one that was refused, because the owner
    /// believes the pipeline has the screenshot it does not have.
    /// </summary>
    private static async Task<(List<NoteAttachment> Saved, string? Error)> SaveUploads(
        IFormFileCollection uploads, int ticketId, TicketFileStore files)
    {
        if (uploads.Count == 0) return (new List<NoteAttachment>(), null);
        if (uploads.Count > TicketFileStore.MaxPerNote)
            return (new List<NoteAttachment>(), $"{uploads.Count} files is more than one note can carry "
                                              + $"(limit {TicketFileStore.MaxPerNote}).");

        var saved = new List<NoteAttachment>();
        foreach (var f in uploads)
        {
            try
            {
                await using var stream = f.OpenReadStream();
                saved.Add(await files.SaveAsync(ticketId, f.FileName, stream, f.Length));
            }
            catch (Exception ex)
            {
                foreach (var a in saved) files.Delete(a);
                return (new List<NoteAttachment>(), ex.Message);
            }
        }
        return (saved, null);
    }

    internal static CommentDto ToCommentDto(int ticketId, Comment c) => new(
        c.Id, c.Author.ToString(), c.Body, c.Phase?.ToString(), c.CreatedAt,
        c.Attachments.OrderBy(a => a.Id).Select(a => new NoteAttachmentDto(
            a.Id, a.FileName, $"/api/tickets/{ticketId}/files/{a.Id}", "", a.Bytes, a.IsImage)).ToList(),
        c.AcknowledgedAt is not null, c.Acknowledgement, c.DeliveredAt, c.AcknowledgedAt);
}

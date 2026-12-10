using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;

namespace Whetstone.Api;

/// <summary>An answer, and which touched decisions it replaces; null Replaces takes the picked option's.</summary>
public record StewardAnswerRequest(string? Answer, IReadOnlyList<int>? Replaces = null, string? Story = null);
public record StewardModeRequest(string? Mode);
public record StewardEntryMark(bool? Handled, string? Release);
public record StewardUnitReleased(bool? Released, int[]? Promote = null);
/// <summary>What becomes of the slices built on an abandoned one: "recut" from the base, or "abandon" them too.</summary>
public record StewardUnitAbandoned(string? Children = null);
public record StewardUnitBuiltOn(int Parent);
public record StewardReverse(string? Because);
public record StewardPlaced(string? Where);
public record StewardDecide(IReadOnlyList<UnitDecisionChoice>? Decisions, bool? Agree, string? Answering);
public record StewardInstructionRequest(string? Text, string? Until);
public record StewardCloseRequest(string? Note);
/// <summary>A ticket's place in a slice. <c>Unit</c> null takes it out.</summary>
public record TicketPlanLink(int? Unit, IReadOnlyList<string>? Outcomes);

/// <summary>
/// The owner's side of a project's steward, and the two calls whatever launches a run needs.
/// <para>
/// Nothing here is a verb the steward itself uses - those are MCP tools (<c>StewardTools</c>).
/// These are how a person reads what their steward did and answers what it asked, which is why
/// answering a question lives on this side and has no tool: the steward can ask, and cannot reply
/// to itself.
/// </para>
/// </summary>
public static class StewardEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The skill a steward's run reads: <c>data/projects/&lt;key&gt;/skills/steward/skill.md</c>.</summary>
    public const string StewardSkill = "steward";

    public static void MapStewardEndpoints(this WebApplication app)
    {
        // Everything the Steward page draws for one project.
        app.MapGet("/api/steward", async (string? project, ProjectRegistry registry, DashboardDbContext db,
            StewardService steward, StewardRunner runner, CancellationToken ct) =>
        {
            if (!registry.IsEnabled(project)) return Results.BadRequest(new { error = "Name an enabled project with ?project=" });
            var cfg = registry.GetProjectConfig(project!);
            var s = await db.StewardStates.AsNoTracking().FirstOrDefaultAsync(x => x.ProjectKey == project, ct);
            var questions = await db.StewardQuestions.AsNoTracking()
                .Where(q => q.ProjectKey == project).OrderBy(q => q.AskedAt).ToListAsync(ct);
            var (due, dueReason) = await steward.DueAsync(project!, ct);
            // The decisions a waiting question touches, as the owner reads them beside it.
            var touched = questions.Where(q => q.Answer is null && q.WithdrawnAt is null).SelectMany(q => StewardService.Numbers(q.Touches)).Distinct().ToList();
            var rules = await db.StewardDecisions.AsNoTracking().Where(d => d.ProjectKey == project && touched.Contains(d.Number))
                .ToDictionaryAsync(d => d.Number, d => d.Rule, ct);

            return Results.Ok(new
            {
                project,
                displayName = cfg.DisplayName,
                mode = cfg.StewardMode.ToString().ToLowerInvariant(),
                modeSetting = cfg.StewardModeSetting.ToString().ToLowerInvariant(),
                // Why full is not on offer, when it is not: said here so the page does not have to know the rule.
                // Asked of the same rule that clamps the mode (ProjectConfig.StewardMode): a slice project merges
                // into the slice or the local base, a feature-branch project into the ticket's feature.
                fullUnavailable = cfg.SliceBranchesOn || cfg.StewardOnFeatures ? null
                    : "This project merges neither into slices nor into feature branches, so its steward never merges.",
                // Open, or started from this page and not yet opened: its lock is taken only once the
                // agent is up, and the page must not offer a second run in the seconds before that.
                running = await steward.RunOpenAsync(project!) || runner.RunningProject == project,
                due,
                dueReason,
                // A run that is owed but held by the gap between runs: "not due" to the heartbeat, which
                // the page must not read as "nothing to do". When it may start, and how long the gap is.
                heldUntil = await steward.RunHeldUntilAsync(project!, ct),
                gapMinutes = (int)Math.Round(steward.MinGapBetweenRuns.TotalMinutes),
                lastRunStartedAt = s?.LastRunStartedAt,
                lastRunEndedAt = s?.LastRunEndedAt,
                lastRunSummary = s?.LastRunSummary,
                resting = s?.RestingAtSha is not null,
                waiting = questions.Where(q => q.Answer is null && q.WithdrawnAt is null).Select(q => Question(q, rules)),
                // Taken back by the steward because nothing hangs on them now; the owner can ask for one back.
                withdrawn = questions.Where(q => q.Answer is null && q.WithdrawnAt is not null).OrderByDescending(q => q.WithdrawnAt).Select(q => Question(q, null)),
                answered = questions.Where(q => q.Answer is not null).OrderByDescending(q => q.AnsweredAt).Select(q => Question(q, null)),
            });
        });

        // The record: the calls it made, what to read before a release, what the owner told it.
        // With ?ticket=, one ticket's lines - which is how a ticket shows what was decided about it.
        app.MapGet("/api/steward/entries", async (string? project, string? kind, int? ticket, ProjectRegistry registry,
            DashboardDbContext db, StewardService steward, CancellationToken ct) =>
        {
            if (!registry.IsEnabled(project)) return Results.BadRequest(new { error = "Name an enabled project with ?project=" });
            var q = db.StewardEntries.AsNoTracking().Where(e => e.ProjectKey == project);
            if (Enum.TryParse<StewardEntryKind>(kind, true, out var k)) q = q.Where(e => e.Kind == k);
            if (ticket is { } only) q = q.Where(e => e.TicketId == only);
            var rows = await q.OrderByDescending(e => e.At).Take(5000).ToListAsync(ct);
            var ids = rows.Where(r => r.TicketId is not null).Select(r => r.TicketId!.Value).Distinct().ToList();
            var tickets = await db.Tickets.AsNoTracking().Where(t => ids.Contains(t.Id))
                .Select(t => new { t.Id, t.Title, t.PlanUnit }).ToDictionaryAsync(t => t.Id, ct);
            var goesOutWith = await steward.ReleaseUnitOfNotesAsync(project!, ct);
            var flagged = await steward.RulingFlagsAsync(project!, ct);
            var retiredRulings = await steward.RetiredRulingsAsync(project!, ct);
            // The slices that are over: a release note of one went out with it (or never will).
            var over = (await db.StewardUnits.AsNoTracking()
                .Where(u => u.ProjectKey == project && (u.ReleasedAt != null || u.AbandonedAt != null))
                .Select(u => u.Unit).ToListAsync(ct)).ToHashSet();
            return Results.Ok(rows.Select(e =>
            {
                var t = e.TicketId is { } id && tickets.TryGetValue(id, out var found) ? found : null;
                int? unit = goesOutWith.TryGetValue(e.Id, out var with) ? with : t?.PlanUnit;
                return new
                {
                    e.Id,
                    kind = e.Kind.ToString(),
                    e.TicketId,
                    ticketTitle = t?.Title,
                    // The slice the line belongs to, by way of its ticket.
                    // For a release note, the unit it will go out with - its ticket's, or the next
                    // to be released when it has none - so a unit's notes here are the ones its
                    // release is held for.
                    unit,
                    // Its slice is released or abandoned: nothing is held for it any more, so it is
                    // no longer outstanding, ticked or not.
                    gone = unit is { } u && over.Contains(u),
                    // A note from before notes had kinds is one to know, until its owner says otherwise.
                    release = e.Kind == StewardEntryKind.BeforeRelease ? (e.Release ?? StewardReleaseKind.Note).ToString() : null,
                    e.HandledAt,
                    e.Text,
                    e.At,
                    // A ruling's: what it rests on, and the owner's reversal of it.
                    e.Basis,
                    e.ReversedAt,
                    e.ReversedBecause,
                    // The decisions it reads, and whether one of them no longer holds.
                    reads = StewardService.Numbers(e.Reads),
                    flagged = flagged.TryGetValue(e.Id, out var flag) ? flag : null,
                    // A ruling that read only decisions retired with their slices: over with them.
                    retired = retiredRulings.Contains(e.Id),
                    // A learned fact's: where it went in the notes store, once placed.
                    e.Placed,
                };
            }));
        });

        // Tick a line off, or say what kind of release note it is. The owner's: there is no tool
        // for either, so a steward cannot clear its own notes out of the way of a release.
        // Every call read at once. Calls only: a release note is ticked one by one.
        app.MapPost("/api/steward/entries/calls/read", async (string? project, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerReadsAllCallsAsync(project ?? "", ct);
            return r.Answer == "recorded" ? Results.Ok(r) : Results.BadRequest(r);
        });

        app.MapPut("/api/steward/entries/{id:int}", async (int id, string? project, StewardEntryMark mark,
            StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerMarksEntryAsync(project ?? "", id, mark.Handled, mark.Release, ct);
            return r.Answer == "recorded" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // The owner keeps or reverses one of the steward's rulings. No tool behind either.
        app.MapPost("/api/steward/rulings/{id:int}/keep", async (int id, string? project, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerKeepsRulingAsync(project ?? "", id, ct);
            return r.Answer == "kept" ? Results.Ok(r) : Results.BadRequest(r);
        });

        app.MapPost("/api/steward/rulings/{id:int}/reverse", async (int id, string? project, StewardReverse body,
            StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerReversesRulingAsync(project ?? "", id, body.Because ?? "", ct);
            return r.Answer == "reversed" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // The facts a steward learned that are not in the notes store yet, and the launcher saying
        // where it put one. Both for steward.ps1 after a run; no tool behind either.
        app.MapGet("/api/steward/learned", async (string? project, StewardService steward, CancellationToken ct) =>
            Results.Ok((await steward.UnplacedAsync(project ?? "", ct)).Select(e => new { e.Id, e.Text, key = e.Placed })));

        app.MapPost("/api/steward/learned/{id:int}/placed", async (int id, string? project, StewardPlaced body,
            StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.PlacedAsync(project ?? "", id, body.Where ?? "", ct);
            return r.Answer is "placed" or "already-placed" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // Sort many release notes at once, { "<id>": "<kind>" }: for a record older than the kinds.
        app.MapPost("/api/steward/entries/sort", async (string? project, Dictionary<int, string> kinds,
            StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerSortsReleaseNotesAsync(project ?? "", kinds, ct);
            return r.Answer == "recorded" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // The slices as their owner reads them: each slice's spec, outcomes and stage.
        app.MapGet("/api/steward/plan", async (string? project, ProjectRegistry registry, StewardService steward, CancellationToken ct) =>
        {
            if (!registry.IsEnabled(project)) return Results.BadRequest(new { error = "Name an enabled project with ?project=" });
            var r = await steward.PlanViewAsync(project!, ct);
            return Results.Ok(new { r.Answer, r.Why, plan = r.Data });
        });

        // Agree a draft unit: the commit that has always been what agrees one, made from the board.
        // The owner's, like every route here that a steward's own tools have no counterpart to.
        app.MapPost("/api/steward/plan/units/{unit:int}/agree", async (int unit, string? project, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerAgreesUnitAsync(project ?? "", unit, ct);
            return r.Answer == "agreed" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // A unit's open decisions, and the owner's answers to them: written into its spec under
        // "Decided", with the unit agreed in the same commit when asked, and the question that
        // asked for them answered. The owner's alone: no steward tool settles a decision.
        app.MapGet("/api/steward/plan/units/{unit:int}/decisions", async (int unit, string? project, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.UnitDecisionsAsync(project ?? "", unit, ct);
            return r.Answer == "decisions" ? Results.Ok(r) : Results.BadRequest(r);
        });
        app.MapPost("/api/steward/plan/units/{unit:int}/decisions", async (int unit, string? project, StewardDecide body,
            StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerDecidesAsync(project ?? "", unit, body.Decisions ?? Array.Empty<UnitDecisionChoice>(),
                body.Agree ?? false, body.Answering, ct);
            return r.Answer is "agreed" or "decided" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // Run the steward now, rather than when the heartbeat finds it due. The owner's: there is
        // no tool for it. Wakes a running heartbeat, or starts the run itself while it is stopped.
        app.MapPost("/api/steward/run", async (string? project, StewardService steward, StewardRunner runner, CancellationToken ct) =>
        {
            var r = await runner.StartAsync(project ?? "", steward, ct);
            return r.Answer is "started" or "queued" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // Say a unit's work has been released, or take that back.
        app.MapPut("/api/steward/plan/units/{unit:int}/released", async (int unit, string? project, StewardUnitReleased body,
            StewardService steward, SliceReleases releases, CancellationToken ct) =>
        {
            // A release runs on its own, not on this request: a tab closed mid-check must not kill
            // the check, and a page that comes back asks after it below (SliceReleases).
            StewardReply r;
            if (body.Released ?? true)
            {
                try { r = await releases.ReleaseAsync(project ?? "", unit, body.Promote, wait: ct); }
                catch (OperationCanceledException) { return Results.Empty; }
            }
            else r = await steward.OwnerReleasesUnitAsync(project ?? "", unit, false, body.Promote, ct);
            return r.Answer is "released" or "recorded" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // The project's slice releases still going, and what those that finished lately answered:
        // a page left mid-release shows it is still going when it comes back.
        app.MapGet("/api/steward/plan/releasing", (string? project, SliceReleases releases) =>
            Results.Ok(releases.For(project ?? "")));

        // Abandon a slice unreleased; children says what becomes of the slices built on it. No tool behind it.
        app.MapPost("/api/steward/plan/units/{unit:int}/abandon", async (int unit, string? project, StewardUnitAbandoned body,
            StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerAbandonsUnitAsync(project ?? "", unit, body.Children, ct);
            return r.Answer == "abandoned" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // Build an agreed slice on another open one, before anything is built in it. No tool behind it.
        app.MapPost("/api/steward/plan/units/{unit:int}/built-on", async (int unit, string? project, StewardUnitBuiltOn body,
            StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerBuildsUnitOnAsync(project ?? "", unit, body.Parent, ct);
            return r.Answer == "built-on" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // The register of decisions: every decision with its status. Everything that changes it is the owner's, with no tool behind it.
        app.MapGet("/api/steward/decisions", async (string? project, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.RegisterViewAsync(project ?? "", ct);
            return r.Answer == "register" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // Record a decision directly; with replaces, it is a change to the ones it names.
        app.MapPost("/api/steward/decisions", async (string? project, StewardNewDecision body, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerRecordsDecisionAsync(project ?? "", body, ct);
            return r.Answer == "recorded" ? Results.Ok(r) : Results.BadRequest(r);
        });

        app.MapPost("/api/steward/decisions/{number:int}/withdraw", async (int number, string? project, StewardReverse body,
            StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerWithdrawsDecisionAsync(project ?? "", number, body.Because, ct);
            return r.Answer == "withdrawn" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // A provisional decision whose point has come: confirmed, so it holds like any other.
        app.MapPost("/api/steward/decisions/{number:int}/confirm", async (int number, string? project, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerConfirmsDecisionAsync(project ?? "", number, ct);
            return r.Answer == "confirmed" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // Instructions: something to do until a condition holds. Not decisions, never in the register.
        app.MapPost("/api/steward/instructions", async (string? project, StewardInstructionRequest body, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerInstructsAsync(project ?? "", body.Text, body.Until, ct);
            return r.Answer == "recorded" ? Results.Ok(r) : Results.BadRequest(r);
        });
        app.MapPost("/api/steward/instructions/{id:int}/close", async (int id, string? project, StewardCloseRequest body, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerClosesInstructionAsync(project ?? "", id, body.Note, ct);
            return r.Answer == "closed" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // A follow-up the owner says is nothing to take up.
        app.MapPost("/api/steward/followups/{id:int}/drop", async (int id, string? project, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerDropsFollowUpAsync(project ?? "", id, ct);
            return r.Answer == "dropped" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // The slices and how far they are, without a run: the same figures a run is shown.
        app.MapGet("/api/steward/status", async (string? project, StewardService steward, CancellationToken ct) =>
            Results.Ok(await steward.StatusAsync(project ?? "", ct)));

        app.MapPost("/api/steward/questions/{key}/answer", async (string key, string? project, StewardAnswerRequest req,
            StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerAnswersAsync(project ?? "", key, req.Answer ?? "", req.Replaces, req.Story, ct);
            return r.Answer == "recorded" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // The owner asking for a question the steward withdrew back. No tool behind it.
        app.MapPost("/api/steward/questions/{key}/reopen", async (string key, string? project, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerReopensQuestionAsync(project ?? "", key, ct);
            return r.Answer == "reopened" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // A ticket's flags that are the owner's, and clearing one so the steward may merge past it.
        // The owner's: there is no tool behind either, so a steward cannot clear its own way.
        app.MapGet("/api/steward/tickets/{id:int}/flags", async (int id, string? project, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerFlagsAsync(project ?? "", id, ct);
            return r.Answer == "flags" ? Results.Ok(r) : Results.BadRequest(r);
        });

        app.MapPost("/api/steward/tickets/{id:int}/flags/{flag}/clear", async (int id, string flag, string? project,
            StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.OwnerClearsFlagAsync(project ?? "", id, flag, ct);
            return r.Answer == "cleared" ? Results.Ok(r) : Results.BadRequest(r);
        });

        // The owner's link from a ticket to a unit of a plan: set it, change it, or (unit null)
        // take the ticket out of the plan. No tool behind it, like everything else that is the owner's.
        app.MapPut("/api/tickets/{id:int}/plan", async (int id, TicketPlanLink body, StewardService steward, CancellationToken ct) =>
        {
            var r = await steward.LinkTicketAsync(id, body.Unit, body.Outcomes, ct);
            return r.Answer is "linked" or "unchanged" ? Results.Ok(r)
                : r.Answer == "not-found" ? Results.NotFound(r) : Results.BadRequest(r);
        });

        // The mode: the one switch on a steward, and its owner's alone. Written to the project's
        // machine-local file, never its committed defaults - how far a steward is trusted is a fact
        // about this machine and this week, not about the project.
        app.MapPut("/api/steward/mode", async (string? project, StewardModeRequest req, ProjectRegistry registry,
            DashboardPaths paths, StewardService steward) =>
        {
            if (!registry.IsEnabled(project)) return Results.BadRequest(new { error = "Name an enabled project with ?project=" });
            var name = req.Mode?.Trim() ?? "";
            var mode = StewardConfig.ParseMode(name);
            if (!string.Equals(mode.ToString(), name, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "The mode is off, propose, manage or full." });

            var file = paths.ProjectConfig(project!);
            System.Text.Json.Nodes.JsonObject local;
            try
            {
                local = File.Exists(file)
                    ? System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(file)) as System.Text.Json.Nodes.JsonObject ?? new()
                    : new();
            }
            catch (JsonException) { return Results.BadRequest(new { error = $"{file} is not valid JSON, so it was left alone." }); }

            local["stewardMode"] = mode.ToString().ToLowerInvariant();
            await File.WriteAllTextAsync(file, local.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);

            // Switched on is a reason to look at the board; switched off needs nothing.
            var cfg = registry.GetProjectConfig(project!);
            if (cfg.StewardMode != StewardMode.Off) await steward.MarkDueAsync(project!, $"its mode was set to {cfg.StewardMode.ToString().ToLowerInvariant()}");
            return Results.Ok(new { mode = cfg.StewardMode.ToString().ToLowerInvariant(), modeSetting = cfg.StewardModeSetting.ToString().ToLowerInvariant() });
        });

        // ---- for whatever launches a run -------------------------------------------------

        // Which projects' stewards are owed a run right now. Costs a few reads and no agent.
        // Honours the same project filter the claim does (heartbeatProjects, empty = all): a project the
        // fleet is not working is not one whose steward should be filing tickets for it.
        app.MapGet("/api/steward/due", async (ProjectRegistry registry, StewardService steward, CancellationToken ct) =>
        {
            var only = registry.GetGlobalConfig().TryGetValue("heartbeatProjects", out var hp) && hp.ValueKind == JsonValueKind.Array
                ? hp.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray()
                : Array.Empty<string>();
            var due = new List<object>();
            foreach (var key in registry.Projects)
            {
                if (only.Length > 0 && !only.Contains(key)) continue;
                var (isDue, reason) = await steward.DueAsync(key, ct);
                if (isDue) due.Add(new { project = key, reason });
            }
            return Results.Ok(due);
        });

        // A run is about to be launched: stamp the attempt, and hand over what the launcher needs
        // to point an agent at this project. The skill is named whether or not it exists, so the
        // launcher can say which file is missing.
        app.MapPost("/api/steward/launching", async (string? project, ProjectRegistry registry, DashboardPaths paths,
            StewardService steward) =>
        {
            var r = await steward.LaunchingAsync(project ?? "");
            if (r.Answer != "launching") return Results.BadRequest(r);
            var cfg = registry.GetProjectConfig(project!);
            var skill = paths.SkillFile(project!, StewardSkill);
            return Results.Ok(new
            {
                project,
                displayName = cfg.DisplayName,
                mode = cfg.StewardMode.ToString().ToLowerInvariant(),
                projectPath = cfg.ProjectPath,
                skillFile = skill,
                skillExists = File.Exists(skill),
                memoryIndex = cfg.ResolvedMemoryIndex,
                // Where the facts it learns are placed after the run.
                memoryDir = cfg.ResolvedMemoryDir,
                planUnits = cfg.Steward.Plan.UnitsDir,
                // A draft's shape, for a first draft with no agreed slice before it to follow.
                draftTemplate = Path.Combine(paths.DataRoot, "slice-templates", "draft.md"),
                conventions = cfg.Steward.Conventions,
            });
        });

        // The process that held a run's lease is gone without ending it. With no project named,
        // every project's: an orchestrator starting up has no steward running, so any run still
        // marked open belongs to a process that died with the last one.
        app.MapPost("/api/steward/abandon", async (string? project, string? reason, ProjectRegistry registry, StewardService steward) =>
        {
            var why = reason ?? "the run's process ended without closing it";
            var released = new List<string>();
            foreach (var key in string.IsNullOrWhiteSpace(project) ? registry.Projects : new[] { project })
                if (await steward.AbandonRunAsync(key, why)) released.Add(key);
            return Results.Ok(new { released });
        });
    }

    private static object Question(StewardQuestion q, IReadOnlyDictionary<int, string>? rules) => new
    {
        q.Key,
        q.Question,
        q.Why,
        options = JsonSerializer.Deserialize<List<BlockOption>>(q.OptionsJson, Json) ?? new(),
        q.HeldUp,
        q.TicketId,
        // The unit and decisions it asks about, when it is answered on the spec's own decisions.
        unit = q.PlanUnit,
        // On a feature-branch project, the feature its answer decides for; such a project has no slices.
        feature = q.Feature,
        decisions = (q.Decisions ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(n => int.TryParse(n, out var i) ? i : 0).Where(i => i > 0),
        // What it bears on in the register, and which of those each option would change.
        touches = StewardService.Numbers(q.Touches).Select(n => new { number = n, rule = rules is not null && rules.TryGetValue(n, out var r) ? r : null }),
        changes = string.IsNullOrEmpty(q.OptionChangesJson) ? null
            : JsonSerializer.Deserialize<Dictionary<string, List<int>>>(q.OptionChangesJson, Json),
        // A proposed idea, committed as written on a yes.
        idea = q.ProposedFile is null ? null : new { file = q.ProposedFile, text = q.ProposedText },
        // The story sentence an answer changes, and its rewording under each option.
        story = q.StorySentence is null ? null : new
        {
            sentence = q.StorySentence,
            rewordings = string.IsNullOrEmpty(q.StoryRewordingsJson) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(q.StoryRewordingsJson, Json),
        },
        q.AskedAt,
        q.Answer,
        q.AnsweredAt,
        q.WithdrawnAt,
        q.WithdrawnBecause,
    };
}

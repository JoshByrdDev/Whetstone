using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Whetstone.Api;
using Whetstone.Models;
using Whetstone.Persistence;

namespace Whetstone.Services.UnitReports;

/// <summary>
/// Which slice of which project - or, with <see cref="Feature"/>, which feature branch, whose report
/// is the same document over the tickets filed on it (<see cref="ProjectConfig.FeatureOf"/>). A
/// feature's subject has <see cref="Unit"/> 0.
/// </summary>
public record UnitSubject(string Project, int Unit, string? Feature = null)
{
    public static UnitSubject OfFeature(string project, string feature) => new(project, 0, feature.Trim());

    public override string ToString() => Feature is null ? $"{Project} slice {Unit}" : $"{Project} feature {Feature}";
}

/// <summary>
/// What the queue is told about a unit whose turn has come.
/// </summary>
/// <param name="Verdict">Whether it may run, leaving the tickets' analyses aside.</param>
/// <param name="Analyse">Tickets whose analysis is missing or describes code that has moved, and
/// that can be studied now. The queue asks for each once; the report waits for them, and goes ahead
/// without any that came back with nothing.</param>
public record UnitGateVerdict(GateVerdict Verdict, IReadOnlyList<int> Analyse);

/// <summary>
/// Writes one unit report: gathers the unit's material, places its range on the base, copies its
/// screenshots, checks out the end of the range, runs the analysis provider over the prompt and
/// stores what comes back. The queue owns when, exactly as for a ticket's analysis.
/// </summary>
public class UnitReportRunner
{
    /// <summary>Longer than a ticket's: the material is several analyses, and the run reads across all of them.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(45);

    private readonly IServiceScopeFactory _scopes;
    private readonly ProjectRegistry _registry;
    private readonly TicketGitService _git;
    private readonly QaShotStore _shots;
    private readonly AgentProviderFactory _providers;
    private readonly ClaudeUsageService _usage;
    private readonly DashboardPaths _paths;
    private readonly ILogger<UnitReportRunner> _log;
    private readonly Tracker.IssueTrackerFactory? _trackers;

    public UnitReportRunner(IServiceScopeFactory scopes, ProjectRegistry registry, TicketGitService git,
        QaShotStore shots, AgentProviderFactory providers, ClaudeUsageService usage, DashboardPaths paths,
        ILogger<UnitReportRunner> log, Tracker.IssueTrackerFactory? trackers = null)
    {
        _trackers = trackers;
        _scopes = scopes;
        _registry = registry;
        _git = git;
        _shots = shots;
        _providers = providers;
        _usage = usage;
        _paths = paths;
        _log = log;
    }

    /// <summary>Everything the gate and the run both need, read once.</summary>
    private record Gathered(
        ProjectConfig Cfg, StewardPlan Plan, PlanUnit Unit, IReadOnlyList<PlanUnit> All,
        UnitMaterial.Result Material, UnitRange Range, IReadOnlyList<StewardOutcome> States,
        IReadOnlyDictionary<int, IReadOnlyList<string>> Bounces);

    private async Task<(Gathered? G, string? Error)> GatherAsync(UnitSubject s, CancellationToken ct)
    {
        var cfg = _registry.GetProjectConfig(s.Project);
        if (cfg.Steward.Plan is not { Configured: true } plan)
            return (null, $"{cfg.DisplayName} has no slices");

        var all = await _git.PlanAsync(s.Project, ct);
        if (all.FirstOrDefault(u => u.Number == s.Unit) is not { } unit)
            return (null, $"{cfg.DisplayName} has no slice {s.Unit}");

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DashboardDbContext>();

        var tickets = await db.Tickets.AsNoTracking().Include(t => t.QaShots)
            .Where(t => t.ProjectKey == s.Project && t.PlanUnit == s.Unit).ToListAsync(ct);
        var ids = tickets.Select(t => t.Id).ToList();

        var analyses = await db.TicketAnalyses.AsNoTracking().Where(a => ids.Contains(a.TicketId)).ToListAsync(ct);
        var states = await db.StewardOutcomes.AsNoTracking()
            .Where(o => o.ProjectKey == s.Project).ToListAsync(ct);
        var entries = await db.StewardEntries.AsNoTracking()
            .Where(e => e.ProjectKey == s.Project && e.Kind == StewardEntryKind.Call && e.TicketId != null && ids.Contains(e.TicketId.Value))
            .ToListAsync(ct);
        var doneAt = (await db.PhaseTransitions.AsNoTracking()
                .Where(p => ids.Contains(p.TicketId) && p.To == TicketPhase.Done)
                .Select(p => new { p.TicketId, p.At }).ToListAsync(ct))
            .GroupBy(p => p.TicketId).ToDictionary(g => g.Key, g => g.Max(p => p.At));
        var codedAt = (await db.PhaseTransitions.AsNoTracking()
                .Where(p => ids.Contains(p.TicketId) && p.From == TicketPhase.Implementing)
                .Select(p => new { p.TicketId, p.At }).ToListAsync(ct))
            .GroupBy(p => p.TicketId).ToDictionary(g => g.Key, g => g.Max(p => p.At));

        // The base before this unit is the last release before it, when the owner said there was one.
        var released = await db.StewardUnits.AsNoTracking()
            .Where(u => u.ProjectKey == s.Project && u.Unit < s.Unit && u.ReleasedSha != null)
            .OrderByDescending(u => u.Unit).Select(u => u.ReleasedSha).FirstOrDefaultAsync(ct);

        var newestHead = analyses.GroupBy(a => a.TicketId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.GeneratedAt).First().HeadSha);
        var (range, rangeError) = await _git.UnitRangeAsync(s.Project,
            tickets.Select(t => new UnitTicketRef(t.Id, t.Branch, t.MergeSha, newestHead.GetValueOrDefault(t.Id))).ToList(),
            released, ct);
        if (range is null) return (null, rangeError);

        var material = UnitMaterial.Build(new UnitMaterial.Input(unit,
            TicketGitService.UnitGroups(plan, unit), tickets, states, entries, analyses, range.Tips, doneAt, codedAt));

        var bounces = new Dictionary<int, IReadOnlyList<string>>();
        foreach (var id in ids)
        {
            var list = await TicketJourney.BouncesAsync(db, id);
            if (list.Count > 0)
                bounces[id] = list.Select(b => $"{b.From} -> {b.To}: {b.Reason ?? b.Why.FirstOrDefault()?.Body ?? "no reason recorded"}").ToList();
        }

        return (new Gathered(cfg, plan, unit, all, material, range, states, bounces), null);
    }

    /// <summary>What a feature's report is written from, read once.</summary>
    private sealed record GatheredFeature(
        ProjectConfig Cfg, FeatureStory.Story Story, UnitMaterial.Result Material,
        IReadOnlyList<FeatureRepoRange> Ranges, IReadOnlyDictionary<int, IReadOnlyList<string>> Bounces);

    /// <summary>
    /// A feature's material: the delivery tickets filed on the branch (the whole-feature review is
    /// about them, not one of them), their analyses and calls, the story the branch is named for, and
    /// the feature's range in each repo. <paramref name="readStory"/> is off for the gate, which needs
    /// only what is missing and should not ask the tracker every time an item comes up in the queue.
    /// </summary>
    private async Task<(GatheredFeature? G, string? Error)> GatherFeatureAsync(UnitSubject s, bool readStory, CancellationToken ct)
    {
        var cfg = _registry.GetProjectConfig(s.Project);
        var feature = s.Feature!;
        if (!cfg.FeatureMergeOn)
            return (null, $"{cfg.DisplayName} does not merge tickets into feature branches");

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DashboardDbContext>();

        var tickets = (await db.Tickets.AsNoTracking().Include(t => t.QaShots)
                .Where(t => t.ProjectKey == s.Project && t.Track == TicketTrack.Delivery && t.BaseBranch != null)
                .ToListAsync(ct))
            .Where(t => string.Equals(cfg.FeatureOf(t), feature, StringComparison.Ordinal))
            .ToList();
        var ids = tickets.Select(t => t.Id).ToList();

        var analyses = await db.TicketAnalyses.AsNoTracking().Where(a => ids.Contains(a.TicketId)).ToListAsync(ct);
        var entries = await db.StewardEntries.AsNoTracking()
            .Where(e => e.ProjectKey == s.Project && e.Kind == StewardEntryKind.Call && e.TicketId != null && ids.Contains(e.TicketId.Value))
            .ToListAsync(ct);
        var doneAt = (await db.PhaseTransitions.AsNoTracking()
                .Where(p => ids.Contains(p.TicketId) && p.To == TicketPhase.Done)
                .Select(p => new { p.TicketId, p.At }).ToListAsync(ct))
            .GroupBy(p => p.TicketId).ToDictionary(g => g.Key, g => g.Max(p => p.At));
        var codedAt = (await db.PhaseTransitions.AsNoTracking()
                .Where(p => ids.Contains(p.TicketId) && p.From == TicketPhase.Implementing)
                .Select(p => new { p.TicketId, p.At }).ToListAsync(ct))
            .GroupBy(p => p.TicketId).ToDictionary(g => g.Key, g => g.Max(p => p.At));

        // A ticket still being worked is pinned as its analysis pinned it; a merged one has no tip of
        // its own any more (its branch is inside the feature), and when its code last moved decides.
        var tips = new Dictionary<int, UnitMaterial.BranchTip>();
        foreach (var t in tickets.Where(t => t.Phase != TicketPhase.Done))
            if (AnalysisPin.Of(t, cfg) is { HeadSha: { } head } pin)
                tips[t.Id] = new UnitMaterial.BranchTip(head, pin.TreeSha);

        var story = readStory
            ? await FeatureStory.ReadAsync(_trackers?.For(s.Project), feature, tickets, _log, ct)
            : FeatureStory.FromTickets(feature, tickets);
        var material = UnitMaterial.BuildFeature(new UnitMaterial.FeatureInput(
            tickets, story.Lines, entries, analyses, tips, doneAt, codedAt));

        IReadOnlyList<FeatureRepoRange> ranges = Array.Empty<FeatureRepoRange>();
        if (readStory)
        {
            var merges = tickets.Select(t => t.MergeSha).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m!).ToList();
            var (found, rangeError) = await _git.FeatureRangesAsync(s.Project, feature, merges, ct);
            if (found is null) return (null, rangeError);
            ranges = found;
        }

        var bounces = new Dictionary<int, IReadOnlyList<string>>();
        foreach (var id in ids)
        {
            var list = await TicketJourney.BouncesAsync(db, id);
            if (list.Count > 0)
                bounces[id] = list.Select(b => $"{b.From} -> {b.To}: {b.Reason ?? b.Why.FirstOrDefault()?.Body ?? "no reason recorded"}").ToList();
        }

        return (new GatheredFeature(cfg, story, material, ranges, bounces), null);
    }

    /// <summary>
    /// Whether a unit may be written up now. Asked by the queue at the item's turn, never at the click.
    /// <para>
    /// A report asked for by a person runs over an unfinished unit and says what is unfinished: they
    /// asked, and an answer about part of a unit is still an answer. One asked for by the board itself
    /// waits until every ticket is Done, because a report it wrote early would be the one waiting for
    /// the owner when they came to release.
    /// </para>
    /// </summary>
    public async Task<UnitGateVerdict> CheckAsync(UnitSubject s, bool manual, CancellationToken ct = default)
    {
        static UnitGateVerdict V(GateVerdict v) => new(v, Array.Empty<int>());

        using (var scope = _scopes.CreateScope())
        {
            var leases = scope.ServiceProvider.GetRequiredService<ResourceLeaseService>();
            if (await leases.HolderOfAsync(StewardService.LeaseKey(s.Project)) is not null)
                return V(GateVerdict.Wait("the steward is at work on this project"));
        }

        UnitMaterial.Result material;
        if (s.Feature is not null)
        {
            var (fg, ferror) = await GatherFeatureAsync(s, readStory: false, ct);
            if (fg is null) return V(GateVerdict.Stop(ferror ?? "the feature could not be read"));
            material = fg.Material;
        }
        else
        {
            var (g, error) = await GatherAsync(s, ct);
            if (g is null) return V(GateVerdict.Stop(error ?? "the unit could not be read"));
            if (!g.Unit.Agreed) return V(GateVerdict.Stop("the unit is not agreed, so nothing has been built against it"));
            material = g.Material;
        }
        if (material.Tickets.Count == 0)
            return V(GateVerdict.Stop(s.Feature is null ? "no ticket has been filed against this unit" : "no ticket has been filed on this feature"));
        var gm = material;

        var analyse = gm.Missing
            .Where(m => m.Kind is UnitMaterial.MissingKind.NoAnalysis or UnitMaterial.MissingKind.StaleAnalysis)
            .Select(m => gm.Tickets.First(t => t.Ticket.Id == m.TicketId).Ticket)
            .Where(t => TicketAnalysisService.Eligibility(t).eligible)
            .Select(t => t.Id).ToList();

        var open = gm.Missing.Where(m => m.Kind == UnitMaterial.MissingKind.Open).ToList();
        return new UnitGateVerdict(
            !manual && open.Count > 0 ? GateVerdict.Wait(open[0].Why) : GateVerdict.Go,
            analyse);
    }

    /// <summary>
    /// What a report is written from, whichever kind: its material, how to check out the code it
    /// reads, how to word its prompt, and what its row records of where the code was.
    /// </summary>
    private sealed record Prepared(
        UnitMaterial.Result Material,
        Func<string, Task<(string? Dir, Func<Task> Release, string? Error)>> Checkout,
        Func<string, IReadOnlyDictionary<int, string>, IReadOnlyDictionary<int, string>, string> Prompt,
        IReadOnlyList<DescriptionSegmenter.Segment> RuledOn,
        Action<UnitReport> Where);

    /// <summary>Read the unit - or the feature - and write its report. The stored report's id, or why there isn't one.</summary>
    public async Task<(int? reportId, string? error)> RunAsync(UnitSubject s, IRunProgress progress, CancellationToken ct)
    {
        if (await _usage.EnsureSignedInAsync() is { } authError) return (null, authError);

        progress.Step(s.Feature is null ? "Gathering the unit's tickets and analyses" : "Gathering the feature's tickets, story and analyses");
        Prepared p;
        if (s.Feature is not null)
        {
            var (fg, ferror) = await GatherFeatureAsync(s, readStory: true, ct);
            if (fg is null) return (null, ferror);
            p = new Prepared(fg.Material,
                scratch => _git.CheckoutFeatureForReadingAsync(s.Project, fg.Ranges, scratch, ct),
                (dir, shots, analyses) => FeatureReportPrompt.Build(new FeatureReportPrompt.Context(
                    fg.Cfg.DisplayName, fg.Cfg.LearningLabel ?? "", s.Feature, fg.Story, fg.Material, fg.Ranges,
                    fg.Cfg.IsMultiRepo, dir, shots, fg.Bounces, analyses)),
                fg.Story.Lines,
                row =>
                {
                    var first = fg.Ranges[0];
                    row.Feature = s.Feature;
                    row.Spec = fg.Story.Spec;
                    row.BaseRef = first.BaseRef;
                    row.FromSha = first.From;
                    row.ToSha = first.To;
                    row.RangeCommits = fg.Ranges.Sum(r => r.RangeCommits);
                    row.OwnCommits = fg.Ranges.Sum(r => r.OwnCommits);
                    row.RangesJson = TicketGitService.RangesJson(fg.Ranges);
                });
        }
        else
        {
            var (g, error) = await GatherAsync(s, ct);
            if (g is null) return (null, error);
            p = new Prepared(g.Material,
                scratch => _git.CheckoutForReadingAsync(s.Project, g.Range.ToSha, scratch, ct),
                (dir, shots, analyses) =>
                {
                    var next = g.All.Where(u => u.Number > g.Unit.Number).OrderBy(u => u.Number).FirstOrDefault();
                    return UnitReportPrompt.Build(new UnitReportPrompt.Context(
                        g.Cfg.DisplayName, g.Cfg.LearningLabel ?? "", g.Unit, TicketGitService.UnitTitle(g.Unit),
                        g.Unit.Text, g.Material, g.States, g.Range, dir, shots, g.Bounces,
                        next is null ? null : $"slice {next.Number}, {TicketGitService.UnitTitle(next)} ({string.Join(", ", next.Outcomes)})",
                        analyses));
                },
                g.Material.Outcomes,
                row =>
                {
                    row.BaseRef = g.Range.BaseRef;
                    row.FromSha = g.Range.FromSha;
                    row.ToSha = g.Range.ToSha;
                    row.RangeCommits = g.Range.RangeCommits;
                    row.OwnCommits = g.Range.OwnCommits;
                });
        }
        return await WriteAsync(s, p, progress, ct);
    }

    private async Task<(int? reportId, string? error)> WriteAsync(UnitSubject s, Prepared p, IRunProgress progress, CancellationToken ct)
    {
        var g = new { p.Material };

        // The pictures, copied before anything else: a ticket re-QA'd while this runs would
        // otherwise delete a file the prompt has already named.
        var staging = Path.Combine(_paths.RunDir, "unit-report", "shots");
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        var shotPaths = new Dictionary<int, string>();
        foreach (var shot in g.Material.Shots)
            if (_shots.DiskPath(shot.TicketId, shot.ImageFile) is { } from && File.Exists(from))
            {
                var to = Path.Combine(staging, $"{shot.N}{Path.GetExtension(from)}");
                File.Copy(from, to, overwrite: true);
                shotPaths[shot.N] = to;
            }

        var scratch = Path.Combine(_paths.RunDir, "unit-report");

        // Each ticket's whole analysis, as a file the run opens when a digest leaves a question.
        var analysesDir = Path.Combine(scratch, "analyses");
        if (Directory.Exists(analysesDir)) Directory.Delete(analysesDir, recursive: true);
        Directory.CreateDirectory(analysesDir);
        var analysisPaths = new Dictionary<int, string>();
        foreach (var t in g.Material.Tickets.Where(t => t.Doc is not null))
        {
            var path = Path.Combine(analysesDir, $"{t.Ticket.Id}.json");
            await File.WriteAllTextAsync(path, AnalysisDocument.Serialize(t.Doc!), ct);
            analysisPaths[t.Ticket.Id] = path;
        }

        var (dir, release, checkoutError) = await p.Checkout(scratch);
        if (dir is null) return (null, checkoutError);

        try
        {
            var prompt = p.Prompt(dir, shotPaths, analysisPaths);

            var provider = _providers.For(AgentRoles.Analysis);
            var run = await AgentJsonRunner.RunAsync(provider, dir, Path.Combine(scratch, "run"), prompt,
                AnalysisDocument.JsonSchema, progress, Timeout, "unit report", _log, ct);
            if (run.Outcome is not { } outcome) return (null, run.Error);
            if (outcome.Error != null) return (null, outcome.Error);
            if (outcome.Structured is not { } structured) return (null, "the run finished without producing a document");

            var (doc, parseError) = AnalysisDocument.Parse(structured, p.RuledOn);
            if (doc is null) return (null, parseError ?? "the document was empty");
            doc = KeepPoolShots(doc, shotPaths.Keys.ToHashSet());

            var row = new UnitReport
            {
                ProjectKey = s.Project,
                Unit = s.Unit,
                ReadJson = JsonSerializer.Serialize(g.Material.Tickets.Select(t => new { ticketId = t.Ticket.Id, analysisId = t.Analysis?.Id })),
                ShotsJson = JsonSerializer.Serialize(g.Material.Shots.Where(x => shotPaths.ContainsKey(x.N)).Select(x =>
                    new UnitReportShot(x.N, x.TicketId, x.TicketOrder, x.Caption, Path.GetFileName(shotPaths[x.N]), x.Focus, x.LandedAt)).ToList()),
                GapsJson = JsonSerializer.Serialize(g.Material.Missing.Select(m => new { ticketId = m.TicketId, kind = m.Kind.ToString(), why = m.Why })),
                Headline = doc.Headline,
                BlocksJson = AnalysisDocument.Serialize(doc),
                InputTokens = outcome.InputTokens,
                OutputTokens = outcome.OutputTokens,
                CacheReadTokens = outcome.CacheReadTokens,
                CacheCreationTokens = outcome.CacheCreationTokens,
                Model = outcome.Model,
                DurationMs = run.DurationMs,
                StepCount = run.Steps,
            };

            p.Where(row);

            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DashboardDbContext>();
            db.UnitReports.Add(row);
            await db.SaveChangesAsync(CancellationToken.None);

            // The pictures move under the report they belong to, now that it has an id.
            var home = _paths.UnitReportShotsDir(row.Id);
            Directory.CreateDirectory(home);
            foreach (var path in shotPaths.Values)
                File.Move(path, Path.Combine(home, Path.GetFileName(path)), overwrite: true);

            return (row.Id, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "The report on {Unit} failed", s);
            return (null, ex.Message);
        }
        finally
        {
            await release();
        }
    }

    /// <summary>The shots a stored report kept. Empty for a row that cannot be read.</summary>
    public static IReadOnlyList<UnitReportShot> ShotsOf(UnitReport r)
    {
        try { return JsonSerializer.Deserialize<List<UnitReportShot>>(r.ShotsJson) ?? new(); }
        catch (JsonException) { return Array.Empty<UnitReportShot>(); }
    }

    /// <summary>
    /// The document with every shot it cites checked against the pool. A number the pool does not
    /// hold is dropped rather than drawn: a stop showing no picture is honest, and one showing the
    /// wrong picture teaches a screen that does not exist.
    /// </summary>
    public static AnalysisDocument.Doc KeepPoolShots(AnalysisDocument.Doc doc, IReadOnlySet<int> pool)
    {
        int? Keep(int? n) => n is int x && pool.Contains(x) ? x : null;
        return doc with
        {
            Sections = doc.Sections.Select(s => s with
            {
                Blocks = s.Blocks.Select(b => b with
                {
                    Nodes = b.Nodes?.Select(n => n with { Shot = Keep(n.Shot) }).ToList(),
                    Segments = b.Segments?.Select(x => x with { Shot = Keep(x.Shot) }).ToList(),
                }).ToList(),
            }).ToList(),
        };
    }
}

using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Persistence;

namespace Whetstone.Services;

/// <summary>
/// What the machine claiming should take last, all else equal. Two soft preferences, both of them
/// an ordering and never a refusal: a ticket put last here is still claimed when nothing else is
/// workable, so neither can leave a berth idle that the old order would have filled.
/// <list type="bullet">
/// <item><b>Elsewhere</b>: a ticket that has run on other machines and never on this one, while it
/// is still fresh from its last run. The first run of a ticket on a machine builds its worktree from
/// nothing (a full package install on a worker host - minutes, and on a slow one tens of minutes),
/// where a later one finds it ready; so a ticket is left a while for a machine that already has it.
/// After the grace it is anybody's, so a ticket whose machine is busy or gone waits no longer than that.</item>
/// <item><b>Overlap</b>: a ticket about to start implementing in a slice whose plan names a source
/// file that an unmerged sibling in the same slice is changing, or plans to. Two siblings that
/// change the same file while both are in flight are what most slice conflicts are - the second to
/// merge goes back for a rebase that is a run of its own - so the claim takes other work first and
/// lets the sibling merge.</item>
/// </list>
/// Both sit below priority, and below a ticket others are waiting on: a band the owner chose still
/// wins, and so does a blocker.
/// </summary>
public record ClaimPreferences(
    string? Place,
    TimeSpan AffinityGrace,
    bool DeferOverlap,
    DateTime Now)
{
    /// <summary>What a claim does when nobody says: the board host, and both preferences on.</summary>
    public static ClaimPreferences Default(string? place, DateTime now) =>
        new(place, ClaimAffinity.DefaultGrace, true, now);
}

/// <summary>The "elsewhere" half: pure, so the rule is what the tests read.</summary>
public static class ClaimAffinity
{
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromMinutes(15);

    /// <summary>One ticket's history on machines: every place it has run, and when its last run ended.</summary>
    public record History(IReadOnlySet<string> Places, DateTime LastEnded);

    /// <summary>
    /// Whether <paramref name="place"/> should leave this ticket for another machine for now: it has
    /// run somewhere known, never here, and its last run ended within the grace. A ticket that never
    /// ran, or ran only where nothing recorded the machine, belongs to nobody.
    /// </summary>
    public static bool Elsewhere(History? h, string place, TimeSpan grace, DateTime now) =>
        h is not null && grace > TimeSpan.Zero
        && h.Places.Count > 0
        && !h.Places.Contains(place)
        && now - h.LastEnded < grace;
}

/// <summary>The "overlap" half: which files a ticket touches or plans to, and when two collide.</summary>
public static partial class SliceOverlap
{
    /// <summary>
    /// A repository path as a plan writes one: at least one folder, then a file with a source
    /// extension. A bare file name is too ambiguous to hold a ticket back for.
    /// </summary>
    [GeneratedRegex(@"[A-Za-z0-9_\-\.\[\]\(\)@]+(?:/[A-Za-z0-9_\-\.\[\]\(\)@]+)+\.(?:ts|tsx|js|jsx|mjs|cjs|cs|py|go|rs|java|kt|swift|sql|ya?ml|json)\b")]
    private static partial Regex PathPattern();

    /// <summary>
    /// Files two branches can both change without a conflict a person or an agent has to settle:
    /// tests (each ticket adds its own cases), lockfiles and manifests, migration metadata and
    /// re-export barrels - the kinds a project's rebase resolver merges, or that merge on their own.
    /// Counting them would hold back nearly every pair of siblings and buy almost nothing.
    /// </summary>
    [GeneratedRegex(@"(\.test\.|\.spec\.|/__tests__/|/meta/|_journal\.json$|(^|/)index\.(ts|js|tsx)$|(^|/)package\.json$|(^|/)(pnpm-lock\.yaml|package-lock\.json|yarn\.lock)$)", RegexOptions.IgnoreCase)]
    private static partial Regex Mechanical();

    /// <summary>The source paths a piece of text names, mechanical ones left out.</summary>
    public static IEnumerable<string> PathsIn(string? text) =>
        string.IsNullOrEmpty(text)
            ? Enumerable.Empty<string>()
            : PathPattern().Matches(text).Select(m => m.Value.TrimStart('.', '/')).Where(IsSource);

    /// <summary>The source paths of a run's recorded changed files (a JSON array of paths).</summary>
    public static IEnumerable<string> PathsInChangedJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Enumerable.Empty<string>();
        try
        {
            return (JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p)).Where(IsSource);
        }
        catch (JsonException) { return Enumerable.Empty<string>(); }
    }

    public static bool IsSource(string path) => !Mechanical().IsMatch(path);

    /// <summary>The first file both sets name, or null when they share none.</summary>
    public static string? Shared(IReadOnlySet<string> mine, IEnumerable<IReadOnlySet<string>> theirs) =>
        theirs.SelectMany(s => s).FirstOrDefault(mine.Contains);

    /// <summary>
    /// Whether a ticket in this phase is one whose start the overlap rule may hold: about to begin
    /// implementing a slice ticket, with no code of its own yet. A ticket that already has a branch
    /// with work on it would only be delayed, not kept apart - its files are already changed. A
    /// catch-up and a walk-through are the board's own and do not wait.
    /// </summary>
    public static bool Holdable(Ticket t, bool hasImplemented) =>
        t.Phase == TicketPhase.NeedsImplementation && t.PlanUnit is not null
        && !t.IsCatchUp && !t.Walkthrough && !hasImplemented;
}

/// <summary>Reads what the two preferences need for one claim's workable set.</summary>
public static class ClaimPreferenceLoader
{
    /// <summary>
    /// The ids of the workable tickets the claiming machine should take last, each with why
    /// (for the log), or empty when nothing applies. One pass over the runs of the tickets
    /// concerned; the workable set is small.
    /// </summary>
    public static async Task<Dictionary<int, string>> LastAsync(
        DashboardDbContext db, IReadOnlyList<Ticket> workable, ClaimPreferences prefs)
    {
        var last = new Dictionary<int, string>();
        if (workable.Count == 0) return last;
        var ids = workable.Select(t => t.Id).ToList();

        var runs = await db.CycleRuns.AsNoTracking()
            .Where(r => ids.Contains(r.TicketId))
            .Select(r => new { r.TicketId, r.Host, r.EndedAt, r.Phase })
            .ToListAsync();

        if (prefs.Place is { } place && prefs.AffinityGrace > TimeSpan.Zero)
        {
            foreach (var g in runs.Where(r => !string.IsNullOrWhiteSpace(r.Host)).GroupBy(r => r.TicketId))
            {
                var h = new ClaimAffinity.History(
                    g.Select(r => r.Host!).ToHashSet(StringComparer.OrdinalIgnoreCase),
                    g.Max(r => r.EndedAt));
                if (ClaimAffinity.Elsewhere(h, place, prefs.AffinityGrace, prefs.Now))
                    last[g.Key] = $"its worktree is on {string.Join(", ", h.Places.OrderBy(p => p))}";
            }
        }

        if (!prefs.DeferOverlap) return last;

        var implemented = runs.Where(r => r.Phase == TicketPhase.Implementing).Select(r => r.TicketId).ToHashSet();
        var holdable = workable.Where(t => SliceOverlap.Holdable(t, implemented.Contains(t.Id))).ToList();
        if (holdable.Count == 0) return last;

        var projects = holdable.Select(t => t.ProjectKey).Distinct().ToList();
        var units = holdable.Select(t => t.PlanUnit!.Value).Distinct().ToList();
        var holdIds = holdable.Select(t => t.Id).ToList();

        // A sibling is in flight while it has code on its branch that has not merged: it has had an
        // implement run, and it is neither Done nor merged. Blocked counts - its code still lands.
        var siblings = await db.Tickets.AsNoTracking()
            .Where(s => s.PlanUnit != null && units.Contains(s.PlanUnit.Value) && projects.Contains(s.ProjectKey))
            .Where(s => !holdIds.Contains(s.Id) && s.Phase != TicketPhase.Done && s.MergedAt == null)
            .Where(s => db.CycleRuns.Any(r => r.TicketId == s.Id && r.Phase == TicketPhase.Implementing))
            .Select(s => new { s.Id, s.ProjectKey, Unit = s.PlanUnit!.Value })
            .ToListAsync();
        if (siblings.Count == 0) return last;

        var everyone = holdIds.Concat(siblings.Select(s => s.Id)).ToList();
        var files = await FilesAsync(db, everyone, siblings.Select(s => s.Id).ToHashSet());

        foreach (var t in holdable)
        {
            if (last.ContainsKey(t.Id)) continue;
            var mine = files.GetValueOrDefault(t.Id) ?? new HashSet<string>();
            if (mine.Count == 0) continue;
            var theirs = siblings.Where(s => s.ProjectKey == t.ProjectKey && s.Unit == t.PlanUnit)
                .Select(s => (s.Id, Files: (IReadOnlySet<string>)(files.GetValueOrDefault(s.Id) ?? new HashSet<string>())))
                .ToList();
            foreach (var (sid, f) in theirs)
            {
                if (SliceOverlap.Shared(mine, new[] { f }) is { } shared)
                {
                    last[t.Id] = $"#{sid} in the same slice is changing {shared}";
                    break;
                }
            }
        }
        return last;
    }

    /// <summary>
    /// Each ticket's source files: what its plan names (work items, and what it wrote while it was
    /// planned) and, for a sibling in flight, what its implement runs changed.
    /// </summary>
    private static async Task<Dictionary<int, HashSet<string>>> FilesAsync(
        DashboardDbContext db, List<int> ids, HashSet<int> changedFor)
    {
        var files = ids.ToDictionary(i => i, _ => new HashSet<string>(StringComparer.Ordinal));

        var items = await db.WorkItems.AsNoTracking()
            .Where(w => ids.Contains(w.TicketId)).Select(w => new { w.TicketId, w.Text }).ToListAsync();
        foreach (var w in items) files[w.TicketId].UnionWith(SliceOverlap.PathsIn(w.Text));

        var planned = await db.Comments.AsNoTracking()
            .Where(c => ids.Contains(c.TicketId) && c.Author == AuthorKind.Claude
                        && (c.Phase == TicketPhase.Speculating || c.Phase == TicketPhase.NeedsSpeculation))
            .Select(c => new { c.TicketId, c.Body }).ToListAsync();
        foreach (var c in planned) files[c.TicketId].UnionWith(SliceOverlap.PathsIn(c.Body));

        var changedIds = changedFor.ToList();
        var changed = await db.CycleRuns.AsNoTracking()
            .Where(r => changedIds.Contains(r.TicketId) && r.Phase == TicketPhase.Implementing && r.ChangedFilesJson != null)
            .Select(r => new { r.TicketId, r.ChangedFilesJson }).ToListAsync();
        foreach (var r in changed) files[r.TicketId].UnionWith(SliceOverlap.PathsInChangedJson(r.ChangedFilesJson));

        return files;
    }
}

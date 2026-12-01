using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Persistence;

namespace Whetstone.Services;

/// <summary>
/// A slice holds its own project's work and nothing else (docs/slice-branches.md, "The rule").
/// <para>
/// Its branch is in one repo, its tickets are filed by one project's steward, and its release is
/// one merge - so a ticket of it that waits on another project's ticket waits on work nothing in
/// the slice can file, merge or even see coming, and the slice's walk-through waits with it. This
/// is the one place that says so; the dependency, the link to a slice and the move to another
/// project each ask it. Two tickets that belong to no open slice may still wait on each other
/// across projects: nothing but the two of them is held, and the board shows both.
/// </para>
/// </summary>
public static class SliceBoundary
{
    /// <summary>The slice a ticket is in, while that slice is neither released nor abandoned.</summary>
    private static async Task<int?> OpenSliceOfAsync(DashboardDbContext db, Ticket t, CancellationToken ct)
    {
        if (t.PlanUnit is not { } unit) return null;
        var over = await db.StewardUnits.AsNoTracking().AnyAsync(u => u.ProjectKey == t.ProjectKey && u.Unit == unit
            && (u.ReleasedAt != null || u.AbandonedAt != null), ct);
        return over ? null : unit;
    }

    private const string Instead =
        "A slice holds only its own project's work: make the other project's part a slice or ticket of its own there, and prove this slice against a stand-in.";

    /// <summary>Why <paramref name="waiting"/> may not wait on <paramref name="blocker"/>, or null when it may.</summary>
    public static async Task<string?> DependencyRefusalAsync(DashboardDbContext db, Ticket waiting, Ticket blocker, CancellationToken ct = default)
    {
        if (waiting.ProjectKey == blocker.ProjectKey) return null;
        if (await OpenSliceOfAsync(db, waiting, ct) is { } mine)
            return $"Ticket #{waiting.Id} is in {waiting.ProjectKey}'s slice {mine}, and #{blocker.Id} is {blocker.ProjectKey}'s. {Instead}";
        if (await OpenSliceOfAsync(db, blocker, ct) is { } theirs)
            return $"Ticket #{blocker.Id} is in {blocker.ProjectKey}'s slice {theirs}, and #{waiting.Id} is {waiting.ProjectKey}'s. "
                + $"Work outside a slice's project cannot wait on one ticket of it: wait for the slice's release.";
        return null;
    }

    /// <summary>
    /// The tickets one ticket waits on or is waited on by, through dependencies that still count.
    /// A blocker named by issue key is matched to its ticket here, as resolving one does.
    /// </summary>
    private static async Task<List<(Ticket Waiting, Ticket Blocker)>> PairsAsync(DashboardDbContext db, Ticket t, CancellationToken ct)
    {
        var deps = await db.TicketDependencies.AsNoTracking()
            .Where(d => d.Override != false && (d.TicketId == t.Id || d.BlockerTicketId == t.Id
                || (d.BlockerTicketId == null && d.BlockerIssueKey != null && d.BlockerIssueKey == t.IssueKey)))
            .ToListAsync(ct);
        var pairs = new List<(Ticket, Ticket)>();
        foreach (var d in deps)
        {
            if (d.TicketId != t.Id)
            {
                if (await db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == d.TicketId, ct) is { } waiting) pairs.Add((waiting, t));
                continue;
            }
            var blocker = d.BlockerTicketId is { } id
                ? await db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct)
                : await db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.IssueKey == d.BlockerIssueKey, ct);
            if (blocker is not null) pairs.Add((t, blocker));
        }
        return pairs;
    }

    /// <summary>
    /// Why <paramref name="t"/> may not be in <paramref name="unit"/>, or be of <paramref name="project"/>,
    /// with the dependencies it already has - or null when it may. Nothing is changed.
    /// </summary>
    private static async Task<string?> AsIfAsync(DashboardDbContext db, Ticket t, string project, int? unit, CancellationToken ct)
    {
        var after = new Ticket { Id = t.Id, ProjectKey = project, PlanUnit = unit };
        foreach (var (waiting, blocker) in await PairsAsync(db, t, ct))
            if (await DependencyRefusalAsync(db, waiting.Id == t.Id ? after : waiting, blocker.Id == t.Id ? after : blocker, ct) is { } no)
                return no + " Switch that dependency off first.";
        return null;
    }

    /// <summary>Why a ticket may not be put in a slice of its project, or null when it may.</summary>
    public static Task<string?> LinkRefusalAsync(DashboardDbContext db, Ticket t, int unit, CancellationToken ct = default) =>
        AsIfAsync(db, t, t.ProjectKey, unit, ct);

    /// <summary>
    /// Why a ticket may not be moved to another project, or null when it may. A slice's number means
    /// nothing in another project, where it would name that project's own slice of the same number.
    /// </summary>
    public static async Task<string?> MoveRefusalAsync(DashboardDbContext db, Ticket t, string toProject, CancellationToken ct = default)
    {
        if (t.ProjectKey == toProject) return null;
        if (t.PlanUnit is { } unit)
            return $"Ticket #{t.Id} is in {t.ProjectKey}'s slice {unit}, and a slice holds only its own project's work. Take it out of the slice first.";
        return await AsIfAsync(db, t, toProject, null, ct);
    }
}

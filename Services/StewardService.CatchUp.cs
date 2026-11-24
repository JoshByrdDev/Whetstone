using Microsoft.EntityFrameworkCore;
using Whetstone.Models;

namespace Whetstone.Services;

/// <summary>
/// A slice's catch-up (docs/slice-branches.md, "Keeping up with the base"). When the board's own
/// merge of a slice's parent - or the base - into the slice conflicts past the project's resolver,
/// or merges clean and fails the sync checks, the board files a ticket for a worker to make that
/// merge by hand, rather than asking the owner to. The ticket is the slice's, so it forks from the
/// slice's branch; its work is one real merge commit; it goes through QA and refinement like any
/// ticket; and the steward reviews it and merges it into the slice as it merges every other.
/// <para>
/// The board files it, as it files a walk-through: the steward cannot, and it is never asked
/// whether to. What stays the owner's is what always was - a catch-up that blocks on a question
/// only a person can answer reaches the owner as any blocked ticket does.
/// </para>
/// </summary>
public partial class StewardService
{
    /// <summary>What became of a slice that could not take its parent's latest: the ticket that is bringing it up.</summary>
    private sealed record CatchUp(int TicketId, bool Filed, string Say);

    /// <summary>The project's base branch, in the order the board's git and the worker read it: the project's, the global one, main.</summary>
    private string ProjectBase(ProjectConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.BaseBranch)) return cfg.BaseBranch.Trim();
        var global = _registry.GetGlobalConfig();
        return global.TryGetValue("baseBranch", out var v) && v.GetString() is { Length: > 0 } s ? s.Trim() : "main";
    }

    /// <summary>The open catch-up of <paramref name="branch"/> on a slice, if there is one: one at a time per slice.</summary>
    private async Task<Ticket?> OpenCatchUpAsync(string projectKey, int unit, CancellationToken ct) =>
        await _db.Tickets.AsNoTracking()
            .Where(t => t.ProjectKey == projectKey && t.PlanUnit == unit && t.CatchUpFrom != null && t.Phase != TicketPhase.Done)
            .OrderBy(t => t.Id).FirstOrDefaultAsync(ct);

    /// <summary>
    /// File the catch-up of <paramref name="open"/> from what its merge said, or name the one already
    /// open. Null in propose mode, which only says.
    /// </summary>
    private async Task<CatchUp?> CatchUpAsync(ProjectConfig cfg, OpenSlice open, SliceSyncResult r, CancellationToken ct)
    {
        var projectKey = cfg.Name;
        var from = open.From ?? ProjectBase(cfg);
        if (await OpenCatchUpAsync(projectKey, open.Unit, ct) is { } had)
            return new(had.Id, false, $"#{had.Id} is bringing {open.Branch} up to {had.CatchUpFrom} (it is in {had.Phase}). Nothing to ask: leave it to the pipeline.");
        if (cfg.StewardMode == StewardMode.Propose) return null;

        var conflicted = r.Answer == "conflict";
        var files = r.Files.Count == 0 ? "(git named none)" : string.Join("\n", r.Files.Select(f => $"- `{f}`"));
        var what = conflicted
            ? $"The board's merge of `{from}` into `{open.Branch}` conflicts, and the project's resolver did not settle it ({r.Why}). The files git stopped on:\n\n{files}"
            : $"`{from}` merges into `{open.Branch}` without a conflict, but the merge fails the project's sync checks, so the board did not move the branch. What failed:\n\n```\n{r.Why}\n```";
        var description = string.Join("\n\n", new[]
        {
            $"Bring slice {open.Unit}'s branch, `{open.Branch}`, up to `{from}` ({r.Commits} commit(s) behind). Filed by the board, because it could not make the merge itself. "
                + "Both sides are finished, reviewed work: this ticket adds nothing of its own beyond what makes the two fit.",
            $"**Why it needs a person's kind of merge**\n\n{what}",
            "**Acceptance criteria**\n\n"
                + $"1. The branch holds `{from}` by a real merge: `git merge --no-ff {from}` in the ticket's worktree, resolved and committed as a merge commit. Never a rebase, a squash or a cherry-pick: the merge commit is how the slice records that it has `{from}`, and without it the next catch-up conflicts on the same lines.\n"
                + $"2. Every conflicted file keeps what both sides meant: `{from}`'s change and the slice's own. Read both sides' history for each one (`git log --oneline <merge-base>..{from} -- <file>` and the same for the slice) before choosing; where the two cannot both stand, block with the question rather than drop either.\n"
                + "3. Anything the project generates from its sources - a migration and its journal or snapshot, a lockfile, generated types - is generated again by the project's own tooling after the merge, not merged by hand: the slice's own generated files come after the parent's.\n"
                + "4. The project's tests and typecheck pass on the merged tree, and the slice's work and the parent's both still work where the conflict touched them.",
            "**Out of scope:** anything else. No refactor, no fix to either side's behaviour beyond what makes them fit; a defect found in either is reported, not fixed here.",
            $"**Slice**\n\nSlice {open.Unit}: a catch-up, no outcome of its own.",
        });
        var made = await _tickets.CreateAsync(projectKey, $"Catch up slice {open.Unit} with {from}", description, null, null,
            TicketPhase.NeedsImplementation, skipClassroomAnalysis: true, planUnit: open.Unit,
            filing: new TicketFiling(CreatedBy: TransitionActor.System));
        var ticket = await _db.Tickets.FirstAsync(t => t.Id == made.Id, ct);
        ticket.CatchUpFrom = from;
        await _db.SaveChangesAsync(ct);
        return new(made.Id, true, $"The board filed #{made.Id} to bring {open.Branch} up to {from}: a worker makes the merge, and you review and merge it into the slice like any of its tickets. Do not ask the owner to merge it by hand; if a question about this conflict is already with them, it is superseded by #{made.Id}.");
    }
}

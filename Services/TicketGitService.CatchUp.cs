namespace Whetstone.Services;

/// <summary>
/// The git of a slice's catch-up ticket (<see cref="Models.Ticket.CatchUpFrom"/>): a branch whose
/// work is one real merge commit of the slice's parent (or the base) into the slice. Nothing here
/// rewrites it. A catch-up that the slice moved past is brought up by merging the slice into it,
/// and what the catch-up itself did is read off its merge, not off its diff against the slice -
/// which is everything the parent did, already reviewed and merged there.
/// </summary>
public partial class TicketGitService
{
    /// <summary>
    /// Bring a catch-up's <paramref name="branch"/> up to its slice by a <c>merge --no-ff</c> of the
    /// slice into it - the catch-up's own rebase, because a rebase would flatten the merge commit
    /// that is the ticket's work. In the tree that holds the branch when one does (it must be clean),
    /// and otherwise without a checkout. A conflict changes nothing and names the files, for an
    /// implementation run to settle.
    /// </summary>
    public async Task<RebaseResult> MergeSliceIntoCatchUpAsync(string projectKey, string branch, CancellationToken ct = default)
    {
        var (_, repo, slice) = await TicketHubOfAsync(projectKey, branch, ct);
        var output = new List<string>();
        var none = Array.Empty<string>();
        RebaseResult Fail(string error, bool conflicted = false, IReadOnlyList<string>? files = null, string? dir = null) =>
            new(false, error, conflicted, files ?? none, branch, slice, null, null, dir ?? repo, output);

        if (string.IsNullOrWhiteSpace(branch)) return Fail("This ticket has no branch yet.");
        if (!IsGitRepo(repo)) return Fail($"There is no git repo at '{repo}'.");
        var tip = await TipAsync(repo, branch, ct);
        if (tip is null) return Fail($"Branch '{branch}' does not exist in {repo}.");
        if (await TipAsync(repo, slice, ct) is null) return Fail($"The slice's branch '{slice}' does not exist in {repo}.");
        var (behind, _) = await CountAsync(repo, $"refs/heads/{slice}", $"refs/heads/{branch}", ct);
        if (behind == 0) return Fail($"'{branch}' already has everything {slice} has: nothing to bring up.");

        var message = $"Merge {slice} into {branch}";
        var holders = _worktrees.List(repo).Where(w => w.Branch == branch).ToList();
        if (holders.Count > 1)
            return Fail($"'{branch}' is checked out in {holders.Count} worktrees at once; close one of them first.");
        if (holders.Count == 1)
        {
            var dir = holders[0].Path;
            if (!Directory.Exists(dir)) return Fail($"'{branch}' is checked out at '{dir}', which no longer exists. Run: git -C \"{repo}\" worktree prune");
            if ((await PendingChangesAsync(dir, ct)).Count > 0) return Fail($"There are uncommitted changes in {dir}.", dir: dir);
            if (await RebaseInProgressAsync(dir, ct)) return Fail($"A rebase is in progress in {dir}.", dir: dir);
            output.Add($"git -C \"{dir}\" merge --no-ff {slice}");
            var merge = await GitAsync(dir, ct, TimeSpan.FromMinutes(2), "-c", "core.editor=true", "merge", "--no-ff", "--no-edit", "-m", message, slice);
            AddLines(output, merge);
            if (!merge.Ok)
            {
                var conflicted = await ConflictedPathsAsync(dir, ct);
                await GitAsync(dir, ct, "merge", "--abort");
                return conflicted.Count > 0
                    ? Fail($"Merging {slice} into {branch} conflicts. Nothing was changed.", true, conflicted, dir)
                    : Fail(Explain(merge, $"could not merge {slice} into {branch}"), dir: dir);
            }
            var now = (await GitAsync(repo, ct, "rev-parse", $"refs/heads/{branch}")).Stdout.Trim();
            return new(true, null, false, none, branch, slice, tip, now, dir, output);
        }

        output.Add($"git merge --no-ff {slice} (into {branch}, without a checkout)");
        var made = await CommitMergeAsync(repo, branch, tip, $"refs/heads/{slice}", message, ct);
        AddLines(output, made.Said);
        if (made.Conflicted.Count > 0) return Fail($"Merging {slice} into {branch} conflicts. Nothing was changed.", true, made.Conflicted);
        if (made.Sha is null) return Fail(made.Error ?? $"could not merge {slice} into {branch}");
        return new(true, null, false, none, branch, slice, tip, made.Sha, repo, output);
    }

    /// <summary>
    /// The files a catch-up's own work decided: those whose content at the branch's tip is neither
    /// the slice's (where it forked) nor <paramref name="from"/>'s (as far as the branch holds it).
    /// A file only one side changed arrives as that side has it and is not here - it was reviewed and
    /// merged on that side already. What is left is every file both changed, and anything the run
    /// added of its own. Null when it cannot be told, which a caller reads as the whole change.
    /// </summary>
    public async Task<IReadOnlyList<string>?> CatchUpOwnFilesAsync(string projectKey, string branch, string from, CancellationToken ct = default)
    {
        var (_, repo, slice) = await TicketHubOfAsync(projectKey, branch, ct);
        if (!IsGitRepo(repo)) return null;
        var sliceSide = (await GitAsync(repo, ct, "merge-base", $"refs/heads/{slice}", $"refs/heads/{branch}")).Stdout.Trim();
        var fromSide = (await GitAsync(repo, ct, "merge-base", $"refs/heads/{from}", $"refs/heads/{branch}")).Stdout.Trim();
        if (sliceSide.Length == 0 || fromSide.Length == 0) return null;
        async Task<HashSet<string>?> ChangedSince(string sha)
        {
            var r = await GitAsync(repo, ct, "diff", "--name-only", "--no-renames", sha, $"refs/heads/{branch}");
            return r.Ok ? r.Stdout.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet(StringComparer.Ordinal) : null;
        }
        var vsSlice = await ChangedSince(sliceSide);
        var vsFrom = await ChangedSince(fromSide);
        if (vsSlice is null || vsFrom is null) return null;
        return vsSlice.Where(vsFrom.Contains).OrderBy(f => f, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// What a catch-up did, as a reviewer needs it: its own commits on top of the slice, first parent
    /// only, each merge shown as <c>--remerge-diff</c> - the difference between git's own merge, conflict
    /// markers and all, and the merge as committed. Exactly the resolution, and nothing either side
    /// brought. Cut at <paramref name="maxChars"/>.
    /// </summary>
    public async Task<(string Text, bool Cut, int Length)?> CatchUpDiffAsync(string projectKey, string branch, string? path, int maxChars,
        CancellationToken ct = default)
    {
        var (_, repo, slice) = await TicketHubOfAsync(projectKey, branch, ct);
        if (string.IsNullOrWhiteSpace(branch) || !IsGitRepo(repo)) return null;
        var args = new List<string> { "log", "--first-parent", "--remerge-diff", "-p", "--no-color", "--format=commit %H%n%s%n", $"refs/heads/{slice}..refs/heads/{branch}" };
        if (!string.IsNullOrWhiteSpace(path)) { args.Add("--"); args.Add(path.Trim()); }
        var r = await GitAsync(repo, ct, TimeSpan.FromSeconds(60), args.ToArray());
        if (!r.Ok) return null;
        return r.Stdout.Length > maxChars ? (r.Stdout[..maxChars], true, r.Stdout.Length) : (r.Stdout, false, r.Stdout.Length);
    }
}

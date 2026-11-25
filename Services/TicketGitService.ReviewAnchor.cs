using Whetstone.Models;

namespace Whetstone.Services;

/// <summary>
/// Whether a staged review comment's file and line exist in the commit it is anchored to.
/// <para>
/// A comment is a claim about exact line numbers at one commit (<see cref="Models.ReviewComment.AnchorSha"/>),
/// and a run supplies the line itself. Nothing used to hold it to the file, so a run could stage a
/// Blocking finding on line 706 of a 62-line file, and the owner was left to work out where it
/// meant before sending it to the author. Checked against the commit, not the workspace, because
/// that commit is the one the pull request shows.
/// </para>
/// </summary>
public partial class TicketGitService
{
    /// <summary>
    /// Why <paramref name="line"/> of <paramref name="filePath"/> cannot be anchored at
    /// <paramref name="sha"/> in the review's repo, or null when it can - or when this machine
    /// cannot tell (no anchor, no repo, a commit not fetched here). Not knowing is not a refusal:
    /// the anchor and the staleness flag still date the comment, as they always have.
    /// <para>
    /// Only the head side is checked. A <see cref="Models.DiffSide.Base"/> comment is about the
    /// base's copy of the file, which the anchor commit does not hold.
    /// </para>
    /// </summary>
    public async Task<string?> ReviewAnchorProblemAsync(string projectKey, string? repo, string? sha,
        string? filePath, int? line, Models.DiffSide side, CancellationToken ct = default)
    {
        if (line is null) return null;
        if (line < 1) return $"Line {line} is not a line: lines are numbered from 1.";
        if (string.IsNullOrWhiteSpace(filePath))
            return "A line needs a file. Name the file it is in, or leave the line out for a comment on the whole change.";
        if (side != Models.DiffSide.Head || string.IsNullOrWhiteSpace(sha)) return null;

        var cfg = _registry.GetProjectConfig(projectKey);
        if (TargetOf(cfg, repo, out _) is not { } target || !IsGitRepo(target.Path)) return null;
        var commit = sha.Trim();
        if ((await GitAsync(target.Path, ct, "cat-file", "-e", $"{commit}^{{commit}}")).ExitCode != 0) return null;

        var path = filePath.Trim().Replace('\\', '/');
        var at = Models.QaCommits.Short(commit);
        var blob = await GitAsync(target.Path, ct, "cat-file", "-p", $"{commit}:{path}");
        if (!blob.Ok)
            return $"'{path}' is not in the branch at {at}. Give the path relative to the repo under review, "
                 + "as the pull request shows it - or use side 'Base' for a file the change removed.";

        var lines = LineCount(blob.Stdout);
        return line > lines
            ? $"'{path}' has {lines} line{(lines == 1 ? "" : "s")} at {at}, so line {line} is past its end. "
              + "Read the file at that commit and anchor the comment to the line the finding is about."
            : null;
    }

    /// <summary>
    /// The writable repos of a project of several where <paramref name="branch"/> - someone else's,
    /// under peer review - is on origin with commits its base does not have, in config order: the
    /// repos a review of it is of (<see cref="Api.TicketEndpoints.ReviewReposError"/>). The same rule
    /// as <c>Resolve-ReviewWorkspace</c> applies each pass. Fetches that one branch first, so a
    /// branch pushed a minute ago is found. Empty on a project of one, and wherever git cannot say.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReviewReposOnOriginAsync(string projectKey, string branch,
        CancellationToken ct = default)
    {
        var cfg = _registry.GetProjectConfig(projectKey);
        var name = branch?.Trim() ?? "";
        if (!cfg.IsMultiRepo || !IsBranchName(name)) return Array.Empty<string>();

        var found = new List<string>();
        foreach (var target in TargetsOf(cfg).Where(t => !t.ReadOnly))
        {
            try
            {
                if (!IsGitRepo(target.Path)) continue;
                var tip = $"refs/remotes/origin/{name}";
                if (await HasOriginAsync(target.Path, ct))
                    await GitAsync(target.Path, ct, TimeSpan.FromSeconds(60), "fetch", "origin", name);
                if (!await HasRefAsync(target.Path, tip, ct)) continue;
                var baseRef = await BaseRefAsync(target.Path, cfg, target.BaseBranch, ct);
                // A base that cannot be found leaves the branch's own commits unknowable; the branch is
                // there, so it is reviewed rather than silently left out.
                if (baseRef is null || (await CountAsync(target.Path, baseRef, tip, ct)).Right > 0) found.Add(target.Dir);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not look for {Branch} in {Repo} of {Project}", name, target.Dir, projectKey);
            }
        }
        return found;
    }

    /// <summary>
    /// Where origin says <paramref name="target"/>'s branch is in each repo under review, by
    /// <c>git ls-remote</c>: no fetch, so nothing local moves, and a peer review's worktrees and
    /// tracking refs stay what the last pass made them. A repo whose origin does not answer, or has
    /// no such branch, is left out (<see cref="ReviewRepos.WithOriginHeads"/> keeps what it had).
    /// On a project of one, the one repo with an empty folder name.
    /// </summary>
    public async Task<IReadOnlyList<(string Dir, string Sha)>> ReviewHeadsOnOriginAsync(string projectKey,
        ReviewTarget target, CancellationToken ct = default)
    {
        var cfg = _registry.GetProjectConfig(projectKey);
        var name = target.SourceBranch?.Trim() ?? "";
        if (!IsBranchName(name)) return Array.Empty<(string, string)>();

        var under = ReviewRepos.Parse(target.Repos);
        var repos = TargetsOf(cfg).Where(t => !t.ReadOnly
            && (!cfg.IsMultiRepo || under.Count == 0 || under.Contains(t.Dir, StringComparer.OrdinalIgnoreCase)));

        var found = new List<(string Dir, string Sha)>();
        foreach (var repo in repos)
        {
            try
            {
                if (!IsGitRepo(repo.Path) || !await HasOriginAsync(repo.Path, ct)) continue;
                var r = await GitAsync(repo.Path, ct, TimeSpan.FromSeconds(30), "ls-remote", "--heads", "origin", $"refs/heads/{name}");
                if (!r.Ok) continue;
                var sha = r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => l.Split('\t', 2))
                    .FirstOrDefault(p => p.Length == 2 && p[1].Trim() == $"refs/heads/{name}")?[0].Trim();
                if (!string.IsNullOrEmpty(sha)) found.Add((cfg.IsMultiRepo ? repo.Dir : "", sha));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Could not ask origin for {Branch} in {Repo} of {Project}", name, repo.Dir, projectKey);
            }
        }
        return found;
    }

    /// <summary>Lines in a file's text as an editor numbers them: a final line without a newline still counts.</summary>
    public static int LineCount(string text) =>
        text.Length == 0 ? 0 : text.Count(c => c == '\n') + (text[^1] == '\n' ? 0 : 1);
}

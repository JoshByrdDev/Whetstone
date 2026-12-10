using System.Text.Json;

namespace Whetstone.Services;

/// <summary>
/// One repo's stretch of a feature branch, as a feature report reads it: from where the feature left
/// the project's base to the feature's tip on origin. <see cref="Dir"/> is empty on a project of one repo.
/// </summary>
/// <param name="BaseRef">The base the feature is measured against, resolved as every diff on the board is.</param>
/// <param name="FeatureRef">The ref the tip was read from: origin's feature branch, else the local one.</param>
/// <param name="From">Where the feature left the base: their merge base.</param>
/// <param name="To">The feature's tip.</param>
/// <param name="RangeCommits">Commits on the feature's first-parent line between the two.</param>
/// <param name="OwnCommits">How many of those are its tickets' merges, as stamped on the tickets.</param>
public record FeatureRepoRange(string Dir, string BaseRef, string FeatureRef, string From, string To,
    int RangeCommits, int OwnCommits);

public partial class TicketGitService
{
    /// <summary>
    /// Where <paramref name="feature"/> stands in each writable repo of the project: the repos it has
    /// commits in, each from its merge base with the project's base to its tip. A repo the feature
    /// never changed (no branch, or nothing ahead) is left out, as a ticket's untouched repos are.
    /// <para>
    /// Origin's copy first, fetched here: a feature's tickets are merged into it and pushed, so that
    /// is the feature as it is. Without a remote copy the local branch is read as it stands. A failed
    /// fetch is not an error - the tracking ref is as fresh as the board's last merge into it.
    /// </para>
    /// </summary>
    public async Task<(IReadOnlyList<FeatureRepoRange>? Ranges, string? Error)> FeatureRangesAsync(string projectKey,
        string feature, IReadOnlyCollection<string> mergeShas, CancellationToken ct = default)
    {
        var cfg = _registry.GetProjectConfig(projectKey);
        var ranges = new List<FeatureRepoRange>();
        foreach (var target in TargetsOf(cfg).Where(t => !t.ReadOnly))
        {
            var repo = target.Path;
            if (!IsGitRepo(repo)) continue;
            await GitAsync(repo, ct, TimeSpan.FromMinutes(2), "fetch", "--quiet", "origin",
                $"+refs/heads/{feature}:refs/remotes/origin/{feature}");

            var featureRef = await ShaAsync(repo, $"refs/remotes/origin/{feature}", ct) is not null ? $"origin/{feature}"
                : await ShaAsync(repo, $"refs/heads/{feature}", ct) is not null ? feature : null;
            if (featureRef is null) continue;
            if (await BaseRefAsync(repo, cfg, target.BaseBranch, ct) is not { } baseRef) continue;
            if (await ShaAsync(repo, featureRef, ct) is not { } to) continue;
            var mb = await GitAsync(repo, ct, "merge-base", baseRef, to);
            if (!mb.Ok || mb.Stdout.Trim() is not { Length: > 0 } from || from == to) continue;

            var line = (await GitAsync(repo, ct, "rev-list", "--first-parent", $"{from}..{to}")).Stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
            ranges.Add(new FeatureRepoRange(target.Dir, baseRef, featureRef, from, to, line.Count,
                mergeShas.Count(line.Contains)));
        }
        return ranges.Count > 0 ? (ranges, null)
            : (null, $"'{feature}' has no commits ahead of the base in any of {cfg.DisplayName}'s repos.");
    }

    /// <summary>
    /// How many commits the feature has gained since a report read it, across its repos: what tells a
    /// reader their report was written before another ticket landed. Read off the tracking refs as they
    /// are, without fetching, because it is asked every time the report is opened. Null when nothing
    /// could be read.
    /// </summary>
    public async Task<int?> FeatureSinceAsync(string projectKey, string feature, IReadOnlyList<FeatureRepoRange> ranges,
        CancellationToken ct = default)
    {
        var cfg = _registry.GetProjectConfig(projectKey);
        var targets = TargetsOf(cfg).ToDictionary(t => t.Dir, StringComparer.OrdinalIgnoreCase);
        int? total = null;
        foreach (var r in ranges)
        {
            if (!targets.TryGetValue(r.Dir, out var target) || !IsGitRepo(target.Path)) continue;
            var count = await GitAsync(target.Path, ct, "rev-list", "--count", $"{r.To}..{r.FeatureRef}");
            if (count.Ok && int.TryParse(count.Stdout.Trim(), out var n)) total = (total ?? 0) + n;
        }
        return total;
    }

    /// <summary>What a stored report keeps of its ranges, and reads back.</summary>
    public static string RangesJson(IReadOnlyList<FeatureRepoRange> ranges) => JsonSerializer.Serialize(ranges);

    public static IReadOnlyList<FeatureRepoRange> RangesFrom(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<FeatureRepoRange>();
        try { return JsonSerializer.Deserialize<List<FeatureRepoRange>>(json) ?? new(); }
        catch (JsonException) { return Array.Empty<FeatureRepoRange>(); }
    }

    /// <summary>
    /// The feature's code at its tips, to read a feature report from: on a project of one repo, a
    /// detached worktree of it; on a project of several, a folder laid out like the project's, holding
    /// a detached worktree of each repo in <paramref name="ranges"/>. The hubs' own checkouts never move.
    /// </summary>
    public async Task<(string? Dir, Func<Task> Release, string? Error)> CheckoutFeatureForReadingAsync(
        string projectKey, IReadOnlyList<FeatureRepoRange> ranges, string scratch, CancellationToken ct = default)
    {
        static Task None() => Task.CompletedTask;
        var cfg = _registry.GetProjectConfig(projectKey);
        var targets = TargetsOf(cfg).ToDictionary(t => t.Dir, StringComparer.OrdinalIgnoreCase);
        var root = Path.Combine(scratch, "feature");
        var made = new List<(string Repo, string Dir)>();

        async Task ReleaseAll()
        {
            foreach (var (repo, dir) in made)
                await GitAsync(repo, CancellationToken.None, "worktree", "remove", "--force", dir);
            try { if (cfg.IsMultiRepo && Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* scratch */ }
        }

        if (cfg.IsMultiRepo)
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            Directory.CreateDirectory(root);
        }
        foreach (var r in ranges)
        {
            if (!targets.TryGetValue(r.Dir, out var target)) { await ReleaseAll(); return (null, None, $"{cfg.DisplayName} has no repo '{r.Dir}'."); }
            var dir = cfg.IsMultiRepo ? Path.Combine(root, r.Dir) : root;
            if (Directory.Exists(dir)) await GitAsync(target.Path, ct, "worktree", "remove", "--force", dir);
            var add = await GitAsync(target.Path, ct, TimeSpan.FromMinutes(5), "worktree", "add", "--detach", dir, r.To);
            if (!add.Ok)
            {
                await ReleaseAll();
                return (null, None, Explain(add, $"Could not check out {r.To[..Math.Min(7, r.To.Length)]}{(r.Dir.Length > 0 ? $" in {r.Dir}" : "")} to read"));
            }
            made.Add((target.Path, dir));
        }
        return (root, ReleaseAll, null);
    }

    /// <summary>Every file the feature changed, each repo's from its own merge base, named with its repo first on a project of several.</summary>
    public async Task<(IReadOnlyList<(string Path, int Added, int Removed)> Files, string? Error)> FeatureChangedFilesAsync(
        string projectKey, IReadOnlyList<FeatureRepoRange> ranges, CancellationToken ct = default)
    {
        var cfg = _registry.GetProjectConfig(projectKey);
        var files = new List<(string, int, int)>();
        foreach (var r in ranges)
        {
            var (found, error) = await ChangedFilesAsync(projectKey, r.To, ct, fromRef: r.From,
                repoHeads: cfg.IsMultiRepo ? new Dictionary<string, string> { [r.Dir] = r.To } : null);
            if (error is not null) return (Array.Empty<(string, int, int)>(), error);
            // Asked per repo, the other repos answer only if the commit happens to be in them; keep this one's.
            files.AddRange(found.Where(f => !cfg.IsMultiRepo || f.Path.StartsWith(r.Dir + "/", StringComparison.OrdinalIgnoreCase)));
        }
        return (files, null);
    }

    /// <summary>One file's change across the feature, in the repo its path names.</summary>
    public Task<FileDiff> FeatureFileDiffAsync(string projectKey, IReadOnlyList<FeatureRepoRange> ranges, string path,
        CancellationToken ct = default)
    {
        if (RangeOf(projectKey, ranges, path) is not { } r)
            return Task.FromResult(new FileDiff(path, "", 0, 0, false, $"'{path}' is in no repo this feature changed."));
        return FileDiffAsync(projectKey, r.To, path, ct, fromRef: r.From, repoHeads: Heads(ranges));
    }

    /// <summary>One file's text at the feature's tip, in the repo its path names.</summary>
    public Task<(string? Text, string? Error)> FeatureFileAtAsync(string projectKey, IReadOnlyList<FeatureRepoRange> ranges,
        string path, CancellationToken ct = default)
    {
        if (RangeOf(projectKey, ranges, path) is not { } r)
            return Task.FromResult<(string?, string?)>((null, $"'{path}' is in no repo this feature changed."));
        return FileAtAsync(projectKey, r.To, path, ct, Heads(ranges));
    }

    private FeatureRepoRange? RangeOf(string projectKey, IReadOnlyList<FeatureRepoRange> ranges, string path)
    {
        if (!_registry.GetProjectConfig(projectKey).IsMultiRepo) return ranges.FirstOrDefault();
        var first = path.Replace('\\', '/').TrimStart('/').Split('/')[0];
        return ranges.FirstOrDefault(r => string.Equals(r.Dir, first, StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyDictionary<string, string> Heads(IReadOnlyList<FeatureRepoRange> ranges) =>
        ranges.Where(r => r.Dir.Length > 0).ToDictionary(r => r.Dir, r => r.To, StringComparer.OrdinalIgnoreCase);
}

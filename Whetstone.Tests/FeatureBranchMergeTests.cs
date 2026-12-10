using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// A ticket filed on a feature branch of its own, on a project that delivers by pull request, merged
/// straight into that feature branch and pushed (<see cref="ProjectConfig.MergeIntoFeatureBranches"/>,
/// <see cref="TicketGitService.MergeIntoFeatureBaseAsync"/>). The pull request stays the only way for
/// a ticket on the project's base; every repo is worked out before any is pushed; and the merge is
/// made on origin's feature branch, because that is what the next ticket of the feature forks from.
/// </summary>
public class FeatureBranchMergeTests : IDisposable
{
    private const string Feature = "feature/PROJ-123";
    private const string Fix = "jb/PROJ-124";
    private const string Plain = "jb/PROJ-125";

    private readonly string _root;
    private readonly string _project;
    private readonly string _data;
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<DashboardDbContext> _options;
    private readonly TicketGitService _svc;
    private readonly ProjectRegistry _registry;

    public FeatureBranchMergeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ccd-fmerge-" + Guid.NewGuid().ToString("N")[..8]);
        _project = Path.Combine(_root, "Alpha");
        _data = Path.Combine(_root, "data");
        foreach (var dir in new[] { "alpha-web", "alpha-api" }) NewRepo(dir);

        const string repos = """[ "alpha-web", "alpha-api" ]""";
        // alpha raises pull requests and lets a feature's tickets merge without one; bravo does not;
        // charlie merges every ticket locally already, so the switch has nothing to add there.
        WriteProject("alpha", $$"""{ "projectPath": {{Json(_project)}}, "baseBranch": "main", "repos": {{repos}}, "mergeIntoFeatureBranches": true }""");
        WriteProject("bravo", $$"""{ "projectPath": {{Json(_project)}}, "baseBranch": "main", "repos": {{repos}} }""");
        WriteProject("charlie", $$"""{ "projectPath": {{Json(_project)}}, "baseBranch": "main", "repos": {{repos}}, "mergeInsteadOfPr": true, "mergeIntoFeatureBranches": true }""");
        _registry = new ProjectRegistry(new DashboardPaths(_data));

        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        _options = new DbContextOptionsBuilder<DashboardDbContext>().UseSqlite(_conn).Options;
        using (var ctx = new DashboardDbContext(_options))
        {
            ctx.Database.EnsureCreated();
            foreach (var key in new[] { "alpha", "bravo", "charlie" })
            {
                ctx.Tickets.Add(new Ticket { ProjectKey = key, Title = "A fix on the feature", Branch = Fix, BaseBranch = Feature });
                ctx.Tickets.Add(new Ticket { ProjectKey = key, Title = "A fix on main", Branch = Plain });
            }
            ctx.SaveChanges();
        }

        _svc = new TicketGitService(_registry, new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            NullLogger<TicketGitService>.Instance, new DbBases(_options));
    }

    public void Dispose()
    {
        _conn.Dispose();
        try
        {
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch { /* best effort */ }
    }

    [Fact]
    public void The_switch_applies_only_where_tickets_otherwise_go_by_pull_request()
    {
        Assert.True(_registry.GetProjectConfig("alpha").FeatureMergeOn);
        Assert.False(_registry.GetProjectConfig("bravo").FeatureMergeOn);
        Assert.True(_registry.GetProjectConfig("charlie").MergeIntoFeatureBranches);
        Assert.False(_registry.GetProjectConfig("charlie").FeatureMergeOn);
    }

    [Fact]
    public async Task Every_touched_repo_is_merged_into_origins_feature_branch_and_the_local_one_follows()
    {
        OnBranch("alpha-web", Fix, "web.txt", "W: the fix's web half");
        OnBranch("alpha-api", Fix, "api.txt", "A: the fix's api half");
        // Someone else's ticket landed on the feature since this machine last fetched.
        PushFromElsewhere("alpha-api", "other.txt", "O: another ticket of the feature");

        Assert.Equal(Feature, await _svc.FeatureBaseOfAsync("alpha", Fix));
        var r = await _svc.MergeIntoFeatureBaseAsync("alpha", Fix, "Merge the fix", null);

        Assert.True(r.Ok, r.Error);
        Assert.Equal(Feature, r.BaseBranch);
        Assert.Equal(new[] { "merged", "merged" }, r.Repos.Select(x => x.Outcome));
        foreach (var dir in new[] { "alpha-web", "alpha-api" })
        {
            var origin = Origin(dir);
            var onOrigin = Out(origin, "rev-parse", $"refs/heads/{Feature}");
            Assert.Equal(r.Repos.Single(x => x.Dir == dir).MergeSha, onOrigin);
            Assert.Equal("Merge the fix", Out(origin, "log", "-1", "--format=%s", Feature));
            // A merge commit: origin's old tip first, the ticket second.
            Assert.Equal(Out(Hub(dir), "rev-parse", Fix), Out(origin, "rev-parse", $"{Feature}^2"));
            // The local feature branch was not checked out anywhere, so it followed.
            Assert.Equal(onOrigin, Out(Hub(dir), "rev-parse", $"refs/heads/{Feature}"));
        }
        // The merge sits on what the other ticket pushed, not on this machine's stale copy.
        Assert.Contains("other.txt", Out(Origin("alpha-api"), "ls-tree", "--name-only", Feature));

        // Pressing again has nothing left to do, and says so rather than making an empty merge.
        var again = await _svc.MergeIntoFeatureBaseAsync("alpha", Fix, null, null);
        Assert.False(again.Ok);
        Assert.Contains("nothing to merge", again.Error);
    }

    [Fact]
    public async Task A_repo_the_ticket_did_not_touch_is_left_alone()
    {
        OnBranch("alpha-web", Fix, "web.txt", "W: only the web repo");
        var apiBefore = Out(Origin("alpha-api"), "rev-parse", $"refs/heads/{Feature}");

        var r = await _svc.MergeIntoFeatureBaseAsync("alpha", Fix, null, null);

        Assert.True(r.Ok, r.Error);
        Assert.Equal("merged", r.Repos.Single(x => x.Dir == "alpha-web").Outcome);
        Assert.Equal("already", r.Repos.Single(x => x.Dir == "alpha-api").Outcome);
        Assert.Equal(apiBefore, Out(Origin("alpha-api"), "rev-parse", $"refs/heads/{Feature}"));
    }

    [Fact]
    public async Task A_conflict_in_one_repo_changes_nothing_in_any_of_them()
    {
        OnBranch("alpha-web", Fix, "web.txt", "W: clean on its own");
        OnBranch("alpha-api", Fix, "shared.txt", "A: the ticket's line");
        PushFromElsewhere("alpha-api", "shared.txt", "O: a different line in the same place");
        var before = new[] { "alpha-web", "alpha-api" }.ToDictionary(d => d, d => Out(Origin(d), "rev-parse", $"refs/heads/{Feature}"));

        var r = await _svc.MergeIntoFeatureBaseAsync("alpha", Fix, null, null);

        Assert.False(r.Ok);
        Assert.Contains("Nothing was changed in any repo", r.Error);
        Assert.Equal("ready", r.Repos.Single(x => x.Dir == "alpha-web").Outcome);
        var api = r.Repos.Single(x => x.Dir == "alpha-api");
        Assert.Equal("conflict", api.Outcome);
        Assert.Contains("shared.txt", api.ConflictedFiles);
        foreach (var (dir, sha) in before)
            Assert.Equal(sha, Out(Origin(dir), "rev-parse", $"refs/heads/{Feature}"));
    }

    [Fact]
    public async Task A_ticket_on_the_projects_base_still_goes_by_pull_request()
    {
        OnBranch("alpha-web", Plain, "web.txt", "W: a fix on main", from: "main");
        Assert.Null(await _svc.FeatureBaseOfAsync("alpha", Plain));

        var r = await _svc.MergeIntoFeatureBaseAsync("alpha", Plain, null, null);
        Assert.False(r.Ok);
        Assert.Contains("pull request", r.Error);
    }

    [Fact]
    public async Task Nothing_merges_where_the_owner_has_not_switched_it_on()
    {
        OnBranch("alpha-web", Fix, "web.txt", "W: the fix");
        var before = Out(Origin("alpha-web"), "rev-parse", $"refs/heads/{Feature}");

        Assert.Null(await _svc.FeatureBaseOfAsync("bravo", Fix));
        var r = await _svc.MergeIntoFeatureBaseAsync("bravo", Fix, null, null);
        Assert.False(r.Ok);
        Assert.Contains("Turn it on", r.Error);
        Assert.Equal(before, Out(Origin("alpha-web"), "rev-parse", $"refs/heads/{Feature}"));
    }

    [Fact]
    public async Task A_local_feature_branch_that_is_checked_out_is_left_where_it_was()
    {
        OnBranch("alpha-web", Fix, "web.txt", "W: the fix");
        var hub = Hub("alpha-web");
        var localBefore = Out(hub, "rev-parse", $"refs/heads/{Feature}");
        Git(hub, "checkout", "-q", Feature);

        var r = await _svc.MergeIntoFeatureBaseAsync("alpha", Fix, null, null);

        Assert.True(r.Ok, r.Error);
        var web = r.Repos.Single(x => x.Dir == "alpha-web");
        Assert.Equal(web.MergeSha, Out(Origin("alpha-web"), "rev-parse", $"refs/heads/{Feature}"));
        Assert.Equal(localBefore, Out(hub, "rev-parse", $"refs/heads/{Feature}"));
        Assert.Contains("checked out", web.LocalNote);
    }

    // ---- what a feature report reads: the feature in each repo, from where it left the base ----------

    [Fact]
    public async Task A_feature_report_reads_each_repo_from_where_the_feature_left_the_base_to_its_tip()
    {
        OnBranch("alpha-web", Fix, "web.txt", "W: the fix");
        var merged = await _svc.MergeIntoFeatureBaseAsync("alpha", Fix, null, null);
        Assert.True(merged.Ok, merged.Error);

        var (ranges, error) = await _svc.FeatureRangesAsync("alpha", Feature, new[] { merged.MergeSha! });
        Assert.Null(error);
        Assert.Equal(new[] { "alpha-web", "alpha-api" }, ranges!.Select(r => r.Dir));
        var web = ranges![0];
        Assert.Equal($"origin/{Feature}", web.FeatureRef);
        Assert.Equal(Out(Hub("alpha-web"), "rev-parse", "origin/main"), web.From);
        Assert.Equal(Out(Origin("alpha-web"), "rev-parse", $"refs/heads/{Feature}"), web.To);
        Assert.Equal(2, web.RangeCommits); // the feature's own commit, and the ticket's merge
        Assert.Equal(1, web.OwnCommits);

        var (files, filesError) = await _svc.FeatureChangedFilesAsync("alpha", ranges);
        Assert.Null(filesError);
        Assert.Equal(new[] { "alpha-api/feature.txt", "alpha-web/feature.txt", "alpha-web/web.txt" },
            files.Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal));

        var diff = await _svc.FeatureFileDiffAsync("alpha", ranges, "alpha-web/web.txt");
        Assert.Null(diff.Error);
        Assert.Contains("+W: the fix", diff.Patch);
        Assert.Equal("W: the fix", (await _svc.FeatureFileAtAsync("alpha", ranges, "alpha-web/web.txt")).Text!.Trim());
        Assert.NotNull((await _svc.FeatureFileDiffAsync("alpha", ranges, "alpha-other/x.txt")).Error);

        // Read from a folder laid out like the project's, each repo at the feature's tip; the hubs never move.
        var scratch = Path.Combine(_root, "scratch");
        var (dir, release, checkoutError) = await _svc.CheckoutFeatureForReadingAsync("alpha", ranges, scratch);
        Assert.Null(checkoutError);
        Assert.True(File.Exists(Path.Combine(dir!, "alpha-web", "web.txt")));
        Assert.True(File.Exists(Path.Combine(dir!, "alpha-api", "feature.txt")));
        Assert.Equal("main", Out(Hub("alpha-web"), "branch", "--show-current"));
        await release();
        Assert.False(Directory.Exists(Path.Combine(dir!, "alpha-web")));

        // Another ticket landing on the feature is what tells a reader their report is behind.
        Assert.Equal(0, await _svc.FeatureSinceAsync("alpha", Feature, ranges));
        PushFromElsewhere("alpha-api", "later.txt", "O: a later ticket of the feature");
        Git(Hub("alpha-api"), "fetch", "-q", "origin");
        Assert.Equal(1, await _svc.FeatureSinceAsync("alpha", Feature, ranges));
    }

    [Fact]
    public async Task A_feature_with_no_commits_ahead_anywhere_has_no_range()
    {
        var (ranges, error) = await _svc.FeatureRangesAsync("alpha", "feature/PROJ-999", Array.Empty<string>());
        Assert.Null(ranges);
        Assert.Contains("no commits ahead", error);
    }

    // ---- the hook between the merge commits and their push (what the steward checks) ----------------

    [Fact]
    public async Task A_hook_that_declines_pushes_nothing_and_one_that_accepts_pushes_exactly_what_it_saw()
    {
        OnBranch("alpha-web", Fix, "web.txt", "W: the fix");
        var before = Out(Origin("alpha-web"), "rev-parse", $"refs/heads/{Feature}");

        IReadOnlyList<FeatureMergeCommit>? seen = null;
        var held = await _svc.MergeIntoFeatureBaseAsync("alpha", Fix, null, null, c => { seen = c; return Task.FromResult(false); });
        Assert.False(held.Ok);
        Assert.True(held.Held);
        Assert.Equal(before, Out(Origin("alpha-web"), "rev-parse", $"refs/heads/{Feature}"));
        // Only the repo the ticket changed has a merge commit, and it merges into origin's feature.
        var web = Assert.Single(seen!);
        Assert.Equal("alpha-web", web.Dir);
        Assert.Equal($"origin/{Feature}", web.BaseRef);
        Assert.Equal(before, Out(Hub("alpha-web"), "rev-parse", $"{web.Sha}^1"));

        string? checkedSha = null;
        var merged = await _svc.MergeIntoFeatureBaseAsync("alpha", Fix, null, null, c => { checkedSha = c.Single().Sha; return Task.FromResult(true); });
        Assert.True(merged.Ok, merged.Error);
        Assert.Equal(checkedSha, Out(Origin("alpha-web"), "rev-parse", $"refs/heads/{Feature}"));
    }

    // ---- what a feature-branch steward reads of a ticket across repos (TicketGitService.Steward) ---

    [Fact]
    public async Task A_stewards_read_of_a_feature_ticket_spans_the_repos_it_has_commits_in()
    {
        OnBranch("alpha-web", Fix, "web.txt", "W: the fix");
        OnBranch("alpha-web", Fix, "web2.txt", "W: the rest of it");

        var change = await _svc.BranchChangeAsync("alpha", Fix);
        Assert.NotNull(change);
        // alpha-api holds the branch with nothing on it, so it is not in the ticket.
        Assert.Equal(new[] { "alpha-web/web.txt", "alpha-web/web2.txt" }, change!.Files.OrderBy(f => f));
        Assert.Equal(2, change.Ahead);
        Assert.Equal(0, change.Behind);
        Assert.StartsWith("alpha-web@", change.Tip);
        Assert.Equal($"alpha-web:origin/{Feature}", change.BaseRef);
        Assert.NotNull(change.ChangeId);

        var diff = await _svc.BranchDiffAsync("alpha", Fix, null, 100_000);
        Assert.Contains("+++ b/alpha-web/web.txt", diff!.Value.Text);
        var one = await _svc.BranchDiffAsync("alpha", Fix, "alpha-web/web2.txt", 100_000);
        Assert.Contains("web2.txt", one!.Value.Text);
        Assert.DoesNotContain("+++ b/alpha-web/web.txt", one.Value.Text);

        Assert.NotNull(await _svc.PathsChangeIdAsync("alpha", Fix, new[] { "alpha-web/web.txt" }));
        Assert.Null(await _svc.PathsChangeIdAsync("alpha", Fix, new[] { "alpha-api/nothing.txt" }));

        // The feature moving on origin under it - another ticket landing - is behind, not a different change.
        PushFromElsewhere("alpha-web", "other.txt", "F: another ticket of the feature");
        Git(Hub("alpha-web"), "fetch", "-q", "origin");
        var later = await _svc.BranchChangeAsync("alpha", Fix);
        Assert.Equal(1, later!.Behind);
        Assert.Equal(change.ChangeId, later.ChangeId);

        // A branch in no repo is no change at all.
        Assert.Null(await _svc.BranchChangeAsync("alpha", "jb/PROJ-999"));
    }

    // ---- the whole-feature review (FeatureReview, docs/feature-review-plan.md) ----------------------

    private FeatureReview FeatureReviewOn(DashboardDbContext ctx) => new(ctx, new TicketService(ctx), _svc, _registry);

    [Fact]
    public async Task The_feature_review_is_filed_once_its_last_open_ticket_has_merged_and_only_once()
    {
        using var ctx = new DashboardDbContext(_options);
        var reviews = FeatureReviewOn(ctx);

        // A ticket on the feature is still open: nothing is filed, and nothing is said.
        var quiet = await reviews.AfterMergeAsync("alpha", Feature);
        Assert.Null(quiet.TicketId);
        Assert.Null(quiet.Note);

        var fix = ctx.Tickets.Single(t => t.ProjectKey == "alpha" && t.BaseBranch == Feature);
        fix.Phase = TicketPhase.Done;
        ctx.SaveChanges();

        var filed = await reviews.AfterMergeAsync("alpha", Feature);
        Assert.True(filed.Created);
        var review = ctx.Tickets.AsNoTracking().Include(t => t.ReviewTarget).Single(t => t.Id == filed.TicketId);
        Assert.Equal(TicketTrack.Review, review.Track);
        // Queued, not parked in the Backlog: the drain is the sign the feature's work has landed.
        Assert.Equal(TicketPhase.NeedsPeerReview, review.Phase);
        Assert.Equal(FeatureReview.TitlePrefix + Feature, review.Title);
        Assert.Equal(Feature, review.ReviewTarget!.SourceBranch);
        // Read against the project's base, which is what its pull request will target.
        Assert.Null(review.ReviewTarget.TargetBranch);
        Assert.Equal(new[] { "alpha-web", "alpha-api" }, ReviewRepos.Parse(review.ReviewTarget.Repos));
        Assert.Contains($"#{fix.Id} A fix on the feature - merged", review.Description);
        Assert.Contains($"main...{Feature}", review.Description);

        // A second drain, or a press by hand, finds the open review rather than filing another.
        var again = await reviews.FileAsync("alpha", Feature);
        Assert.False(again.Created);
        Assert.Equal(filed.TicketId, again.TicketId);
        Assert.Single(ctx.Tickets.AsNoTracking().Where(t => t.ProjectKey == "alpha" && t.Track == TicketTrack.Review));
    }

    [Fact]
    public async Task A_feature_review_is_refused_where_there_is_no_feature_of_the_boards_to_review()
    {
        using var ctx = new DashboardDbContext(_options);
        var reviews = FeatureReviewOn(ctx);

        Assert.Contains("own base", (await reviews.FileAsync("alpha", "main")).Note);
        Assert.Contains("No ticket", (await reviews.FileAsync("alpha", "feature/PROJ-999")).Note);
        // A project that merges every ticket locally has no pull request into its base to get ahead of.
        Assert.Contains("merges every ticket", (await reviews.FileAsync("charlie", Feature)).Note);
        Assert.Empty(ctx.Tickets.AsNoTracking().Where(t => t.Track == TicketTrack.Review));
    }

    // ---- fixture ---------------------------------------------------------------------------------

    private string Hub(string dir) => Path.Combine(_project, dir);
    private string Origin(string dir) => Path.Combine(_root, "origins", dir + ".git");

    /// <summary>A repo with an origin, main and the feature branch on both, and the ticket's branch off the feature.</summary>
    private void NewRepo(string dir)
    {
        var origin = Origin(dir);
        Directory.CreateDirectory(origin);
        Git(origin, "init", "-q", "--bare", "-b", "main");
        var hub = Hub(dir);
        Directory.CreateDirectory(hub);
        Init(hub);
        Git(hub, "remote", "add", "origin", origin);
        Commit(hub, "README.md", "init");
        Git(hub, "push", "-q", "-u", "origin", "main");
        Git(hub, "branch", Feature, "main");
        OnBranch(dir, Feature, "feature.txt", "F: the feature so far", from: null);
        Git(hub, "push", "-q", "origin", Feature);
        Git(hub, "fetch", "-q", "origin");
        Git(hub, "branch", Fix, Feature);
    }

    /// <summary>A commit on <paramref name="branch"/> in <paramref name="dir"/>, made in a throwaway worktree.</summary>
    private void OnBranch(string dir, string branch, string file, string subject, string? from = Feature)
    {
        var hub = Hub(dir);
        if (from is not null && Run(hub, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}").Code != 0)
            Git(hub, "branch", branch, from);
        var wt = Path.Combine(_root, "wt-" + Guid.NewGuid().ToString("N")[..6]);
        Git(hub, "worktree", "add", "-q", wt, branch);
        Commit(wt, file, subject);
        Git(hub, "worktree", "remove", "--force", wt);
    }

    /// <summary>Another machine pushing to origin's feature branch, which this one has not fetched.</summary>
    private void PushFromElsewhere(string dir, string file, string subject)
    {
        var other = Path.Combine(_root, "elsewhere-" + Guid.NewGuid().ToString("N")[..6]);
        Git(_root, "clone", "-q", "-b", Feature, Origin(dir), other);
        Init(other, initRepo: false);
        Commit(other, file, subject);
        Git(other, "push", "-q", "origin", Feature);
    }

    private void WriteProject(string key, string json)
    {
        Directory.CreateDirectory(Path.Combine(_data, "projects", key));
        File.WriteAllText(Path.Combine(_data, "projects", key, "project.defaults.json"), json);
    }

    private sealed class DbBases(DbContextOptions<DashboardDbContext> options) : ITicketBases
    {
        public async Task<string?> BaseOfBranchAsync(ProjectConfig cfg, string branch, CancellationToken ct = default)
        {
            await using var db = new DashboardDbContext(options);
            return await SliceBranches.ForBranchAsync(db, cfg, branch, ct);
        }
    }

    private static string Json(string s) => System.Text.Json.JsonSerializer.Serialize(s);

    private static void Init(string dir, bool initRepo = true)
    {
        if (initRepo) Git(dir, "init", "-q", "-b", "main");
        Git(dir, "config", "user.email", "test@example.com");
        Git(dir, "config", "user.name", "Test");
        Git(dir, "config", "commit.gpgsign", "false");
    }

    private static void Commit(string dir, string file, string subject)
    {
        File.AppendAllText(Path.Combine(dir, file), subject + "\n");
        Git(dir, "add", "-A");
        Git(dir, "commit", "-q", "-m", subject);
    }

    private static string Out(string dir, params string[] args)
    {
        var (code, output) = Run(dir, args);
        Assert.True(code == 0, $"git {string.Join(' ', args)} failed in {dir}: {output}");
        return output.Trim();
    }

    private static void Git(string dir, params string[] args) => Out(dir, args);

    private static (int Code, string Output) Run(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, p.ExitCode == 0 ? stdout : stdout + stderr);
    }
}

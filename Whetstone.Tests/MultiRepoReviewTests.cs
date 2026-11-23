using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Whetstone.Api;
using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// The Review track on a project of several repos (docs/multi-repo-plan.md, phase 2): a review is of
/// every repo its branch is in - one change, a pull request in each - its comments each say which
/// repo they are about, and the board shows it those repos. The workspace itself is the worker's,
/// tested in data/worker-repos.tests.ps1.
/// </summary>
public class MultiRepoReviewTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<DashboardDbContext> _options;

    public MultiRepoReviewTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        _options = new DbContextOptionsBuilder<DashboardDbContext>().UseSqlite(_conn).Options;
        using var ctx = new DashboardDbContext(_options);
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private DashboardDbContext NewCtx() => new(_options);

    private static ProjectConfig Several() => new()
    {
        Name = "alpha", DisplayName = "Alpha", ProjectPath = Path.Combine(Path.GetTempPath(), "Alpha"),
        ConfiguredRepos = new[] { Member("alpha-web"), Member("alpha-api"), Member("alpha-infra", readOnly: true) },
    };

    private static ProjectConfig One() => new() { Name = "alpha", DisplayName = "Alpha", ProjectPath = Path.Combine(Path.GetTempPath(), "Alpha") };

    private static RepoMember Member(string dir, bool readOnly = false) =>
        new(dir, "", Array.Empty<string>(), Array.Empty<string>(), readOnly);

    private static Ticket Review(string? repos, string? reviewedAt = null) => new()
    {
        ProjectKey = "alpha", Title = "Review: someone/theirs", Track = TicketTrack.Review, Phase = TicketPhase.NeedsPeerReview,
        ReviewTarget = new ReviewTarget { SourceBranch = "someone/theirs", Repos = repos, ReviewedAtSha = reviewedAt, HeadSha = reviewedAt },
    };

    private const string Web1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Api1 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Api2 = "cccccccccccccccccccccccccccccccccccccccc";
    private static readonly string Both = $"alpha-web@{Web1}, alpha-api@{Api1}";

    private async Task<int> SaveAsync(Ticket t)
    {
        await using var ctx = NewCtx();
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t.Id;
    }

    // ---- Which repos a review is of -------------------------------------------------------------

    [Fact]
    public void A_project_of_several_takes_every_repo_the_branch_has_work_in_without_being_told()
    {
        Assert.Null(TicketEndpoints.ReviewReposError(Several(), "someone/theirs", null, new[] { "alpha-api", "alpha-web" }, out var repos));
        Assert.Equal("alpha-web, alpha-api", repos);
    }

    [Fact]
    public void A_named_repo_joins_what_is_found_and_never_narrows_it()
    {
        Assert.Null(TicketEndpoints.ReviewReposError(Several(), "someone/theirs", new[] { " ALPHA-API " }, new[] { "alpha-web" }, out var repos));
        Assert.Equal("alpha-web, alpha-api", repos);
    }

    [Fact]
    public void A_named_repo_is_kept_when_the_branch_is_not_on_origin_yet()
    {
        Assert.Null(TicketEndpoints.ReviewReposError(Several(), "someone/theirs", new[] { "alpha-api" }, Array.Empty<string>(), out var repos));
        Assert.Equal("alpha-api", repos);
    }

    [Fact]
    public void A_branch_found_nowhere_and_naming_nothing_is_refused()
    {
        var error = TicketEndpoints.ReviewReposError(Several(), "someone/theirs", null, Array.Empty<string>(), out var repos);
        Assert.Null(repos);
        Assert.Contains("'someone/theirs' is not on origin with commits of its own in any of Alpha's repos (alpha-web, alpha-api)", error);
    }

    [Fact]
    public void It_refuses_a_repo_the_project_does_not_have()
    {
        var error = TicketEndpoints.ReviewReposError(Several(), "someone/theirs", new[] { "alpha-nope" }, new[] { "alpha-api" }, out var repos);
        Assert.Null(repos);
        Assert.Contains("has no repo named 'alpha-nope'", error);
    }

    [Fact]
    public void It_refuses_a_read_only_repo_which_has_no_pull_requests()
    {
        var error = TicketEndpoints.ReviewReposError(Several(), "someone/theirs", new[] { "alpha-infra" }, Array.Empty<string>(), out var repos);
        Assert.Null(repos);
        Assert.Contains("read-only", error);
    }

    [Fact]
    public void A_project_of_one_names_no_repo_and_refuses_one_named()
    {
        Assert.Null(TicketEndpoints.ReviewReposError(One(), "someone/theirs", null, Array.Empty<string>(), out var none));
        Assert.Null(none);
        Assert.Contains("is one repo", TicketEndpoints.ReviewReposError(One(), "someone/theirs", new[] { "alpha-api" }, Array.Empty<string>(), out _));
    }

    [Fact]
    public async Task The_repos_are_kept_on_the_target_and_shown_on_the_row_and_the_detail()
    {
        var id = await SaveAsync(Review("alpha-web, alpha-api"));

        await using var readCtx = NewCtx();
        var read = (await new TicketService(readCtx).GetAsync(id))!;
        Assert.Equal("alpha-web, alpha-api", read.ReviewTarget!.Repos);
        Assert.Equal(new[] { "alpha-web", "alpha-api" }, TicketMapper.ToSummary(read).ReviewRepos);
        Assert.Equal(new[] { "alpha-web", "alpha-api" }, TicketMapper.ToDetail(read).Review!.Repos);
    }

    [Fact]
    public async Task What_a_pass_checked_out_replaces_the_repos_and_the_commits_it_reads()
    {
        var id = await SaveAsync(Review("alpha-api", Api1));

        await using var ctx = NewCtx();
        var r = await new TicketService(ctx).SetReviewHeadsAsync(id, new[] { ("alpha-web", Web1), ("alpha-api", Api2) });
        Assert.Equal("alpha-web, alpha-api", r!.Repos);
        Assert.Equal($"alpha-web@{Web1}, alpha-api@{Api2}", r.ReviewedAtSha);
        Assert.Equal(r.ReviewedAtSha, r.HeadSha);
    }

    // ---- What its comments are about ------------------------------------------------------------

    [Theory]
    [InlineData("alpha-api/src/Foo.cs", "src/Foo.cs")]
    [InlineData(@"alpha-api\src\Foo.cs", "src/Foo.cs")]
    [InlineData("ALPHA-API/src/Foo.cs", "src/Foo.cs")]
    [InlineData("src/Foo.cs", "src/Foo.cs")]
    [InlineData("alpha-apiary/src/Foo.cs", "alpha-apiary/src/Foo.cs")]
    [InlineData("alpha-web/src/api.ts", "alpha-web/src/api.ts")]
    public void A_comment_path_is_relative_to_its_repo(string written, string kept)
        => Assert.Equal(kept, TicketService.ReviewFilePath(written, "alpha-api"));

    [Fact]
    public void On_a_project_of_one_a_comment_path_is_only_tidied()
    {
        Assert.Null(TicketService.ReviewCommentRepoError(Review(null).ReviewTarget, null, @" alpha-api\src\Foo.cs ", out var repo, out var path));
        Assert.Null(repo);
        Assert.Equal("alpha-api/src/Foo.cs", path);
        Assert.Null(TicketService.ReviewFilePath("  ", "alpha-api"));
    }

    [Theory]
    [InlineData("alpha-web/src/screen.tsx", null, "alpha-web", "src/screen.tsx")]
    [InlineData("ALPHA-API/src/Foo.cs", null, "alpha-api", "src/Foo.cs")]
    [InlineData("src/screen.tsx", "Alpha-Web", "alpha-web", "src/screen.tsx")]
    [InlineData("alpha-web/src/screen.tsx", "alpha-web", "alpha-web", "src/screen.tsx")]
    public void On_a_review_of_several_a_comment_takes_its_repo_from_the_path_or_the_name(
        string file, string? named, string repo, string path)
    {
        Assert.Null(TicketService.ReviewCommentRepoError(Review("alpha-web, alpha-api").ReviewTarget, named, file, out var r, out var p));
        Assert.Equal(repo, r);
        Assert.Equal(path, p);
    }

    [Fact]
    public void A_file_that_names_no_repo_of_several_is_refused_rather_than_guessed()
    {
        var error = TicketService.ReviewCommentRepoError(Review("alpha-web, alpha-api").ReviewTarget, null, "src/Foo.cs", out _, out _);
        Assert.Contains("This review is of alpha-web, alpha-api: say which one 'src/Foo.cs' is in", error);
    }

    [Fact]
    public void A_repo_not_under_review_is_refused()
    {
        var error = TicketService.ReviewCommentRepoError(Review("alpha-api").ReviewTarget, "alpha-web", "src/x.ts", out _, out _);
        Assert.Contains("'alpha-web' is not under review here", error);
    }

    [Fact]
    public void A_comment_on_the_whole_change_belongs_to_no_repo()
    {
        Assert.Null(TicketService.ReviewCommentRepoError(Review("alpha-web, alpha-api").ReviewTarget, null, null, out var repo, out var path));
        Assert.Null(repo);
        Assert.Null(path);
    }

    [Fact]
    public void A_review_of_one_repo_of_several_still_takes_a_bare_path_as_that_repo()
    {
        Assert.Null(TicketService.ReviewCommentRepoError(Review("alpha-api").ReviewTarget, null, "src/Foo.cs", out var repo, out var path));
        Assert.Equal("alpha-api", repo);
        Assert.Equal("src/Foo.cs", path);
    }

    [Fact]
    public async Task A_staged_comment_is_anchored_to_its_own_repos_commit()
    {
        var id = await SaveAsync(Review("alpha-web, alpha-api", Both));

        await using var svcCtx = NewCtx();
        var svc = new TicketService(svcCtx);
        var web = await svc.AddReviewCommentAsync(id, "this calls a field the API no longer sends", ReviewSeverity.Blocking,
            AuthorKind.Claude, "alpha-web/src/screen.tsx", 12);
        var whole = await svc.AddReviewCommentAsync(id, "no migration", ReviewSeverity.Question, AuthorKind.Claude);

        Assert.Equal("alpha-web", web!.Repo);
        Assert.Equal("src/screen.tsx", web.FilePath);
        Assert.Equal(Web1, web.AnchorSha);
        Assert.Null(whole!.Repo);
        Assert.Equal(Both, whole.AnchorSha);
    }

    [Fact]
    public async Task A_push_to_one_repo_stales_its_comments_and_the_whole_change_but_not_the_other_repos()
    {
        var t = Review("alpha-web, alpha-api", Both);
        t.ReviewTarget!.HeadSha = $"alpha-web@{Web1}, alpha-api@{Api2}";
        t.ReviewComments.Add(new ReviewComment { Body = "web", Repo = "alpha-web", FilePath = "a.ts", AnchorSha = Web1 });
        t.ReviewComments.Add(new ReviewComment { Body = "api", Repo = "alpha-api", FilePath = "A.cs", AnchorSha = Api1, Order = 1 });
        t.ReviewComments.Add(new ReviewComment { Body = "all", AnchorSha = Both, Order = 2 });
        var id = await SaveAsync(t);

        await using var readCtx = NewCtx();
        var detail = TicketMapper.ToDetail((await new TicketService(readCtx).GetAsync(id))!);
        Assert.Equal(new[] { ("web", false), ("api", true), ("all", true) },
            detail.ReviewComments.OrderBy(c => c.Order).Select(c => (c.Body, c.Stale)));
        Assert.Equal("alpha-web", detail.ReviewComments.First(c => c.Body == "web").Repo);
    }

    [Fact]
    public void A_commit_recorded_before_a_review_knew_its_repos_is_that_one_repos()
    {
        Assert.Equal(Api1, ReviewRepos.HeadOf(Api1, "alpha-api"));
        Assert.Equal(Api1, ReviewRepos.HeadOf(Both, "alpha-api"));
        Assert.Null(ReviewRepos.HeadOf(Both, "alpha-infra"));
        Assert.Equal(Both, ReviewRepos.HeadOf(Both, null));
    }

    // ---- What is pasted into each pull request --------------------------------------------------

    private static Ticket WithComments()
    {
        var t = Review("alpha-web, alpha-api", Both);
        t.ReviewComments.Add(new ReviewComment { Body = "web finding", Repo = "alpha-web", FilePath = "src/screen.tsx", Line = 4, Severity = ReviewSeverity.Blocking });
        t.ReviewComments.Add(new ReviewComment { Body = "api finding", Repo = "alpha-api", FilePath = "src/Foo.cs", Line = 9, Severity = ReviewSeverity.Blocking, Order = 1 });
        t.ReviewComments.Add(new ReviewComment { Body = "whole change", Severity = ReviewSeverity.Question, Order = 2 });
        return t;
    }

    [Fact]
    public void One_repos_paste_holds_its_own_comments_and_the_whole_change_and_names_the_other()
    {
        var md = ReviewMarkdown.Compose(WithComments(), null, "alpha-web");
        Assert.Contains("`src/screen.tsx:4`** — web finding", md);
        Assert.Contains("whole change", md);
        Assert.DoesNotContain("api finding", md);
        Assert.Contains("*Reviewed at `aaaaaaaaaaaa` on `someone/theirs`.*", md);
        Assert.Contains("Reviewed together with the same branch in alpha-api.", md);
    }

    [Fact]
    public void The_whole_paste_leads_each_location_with_its_repo()
    {
        var md = ReviewMarkdown.Compose(WithComments());
        Assert.Contains("`alpha-web/src/screen.tsx:4`** — web finding", md);
        Assert.Contains("`alpha-api/src/Foo.cs:9`** — api finding", md);
        Assert.Contains("`aaaaaaaaaaaa` in alpha-web, `bbbbbbbbbbbb` in alpha-api", md);
    }

    // ---- What the board shows it ----------------------------------------------------------------

    private static readonly RepoTouch[] Touches =
    {
        new("alpha-web", false, true, 1, 0, "origin/main", null),
        new("alpha-api", false, true, 2, 0, "origin/main", null),
        new("alpha-infra", true, false, 0, 0, null, null),
    };

    [Fact]
    public void A_review_is_shown_the_repos_under_review()
    {
        Assert.Equal(new[] { "alpha-api" }, GitEndpoints.OnlyTheReviewedRepo(Review("alpha-api"), Touches).Select(t => t.Dir));
        Assert.Equal(new[] { "alpha-web", "alpha-api" }, GitEndpoints.OnlyTheReviewedRepo(Review("alpha-web, alpha-api"), Touches).Select(t => t.Dir));
    }

    [Fact]
    public void A_delivery_ticket_and_a_review_of_one_repo_see_every_repo_as_before()
    {
        Assert.Equal(3, GitEndpoints.OnlyTheReviewedRepo(Review(null), Touches).Count);
        var delivery = new Ticket { ProjectKey = "alpha", Track = TicketTrack.Delivery, Branch = "jb/PROJ-1" };
        Assert.Equal(3, GitEndpoints.OnlyTheReviewedRepo(delivery, Touches).Count);
    }

    [Fact]
    public void A_review_refuses_a_read_or_checkout_of_a_repo_not_under_review()
    {
        Assert.NotNull(GitEndpoints.NotTheReviewedRepo(Review("alpha-api"), "alpha-web"));
        Assert.NotNull(GitEndpoints.NotTheReviewedRepo(Review("alpha-api"), null));
        Assert.Null(GitEndpoints.NotTheReviewedRepo(Review("alpha-api"), "Alpha-Api"));
        Assert.Null(GitEndpoints.NotTheReviewedRepo(Review("alpha-web, alpha-api"), "alpha-web"));
        Assert.NotNull(GitEndpoints.NotTheReviewedRepo(Review("alpha-web, alpha-api"), "alpha-infra"));
        Assert.Null(GitEndpoints.NotTheReviewedRepo(Review(null), null));
    }
}

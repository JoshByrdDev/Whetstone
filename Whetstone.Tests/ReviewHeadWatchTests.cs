using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Whetstone.Api;
using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// A peer review that notices the author's pushes between passes (ReviewHeadWatcher), and a pass
/// that knows what the last one read (ReviewTarget.PreviousReviewedAtSha) - so "what changed since"
/// is never a diff of HEAD with itself, and a rewritten branch can be told from a push on top.
/// </summary>
public class ReviewHeadWatchTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<DashboardDbContext> _options;

    public ReviewHeadWatchTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        _options = new DbContextOptionsBuilder<DashboardDbContext>().UseSqlite(_conn).Options;
        using var ctx = new DashboardDbContext(_options);
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private DashboardDbContext NewCtx() => new(_options);

    private const string A1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string A2 = "a2a2a2a2a2a2a2a2a2a2a2a2a2a2a2a2a2a2a2a2";
    private const string B1 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string B2 = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";

    private async Task<int> SaveAsync(TicketPhase phase, string? repos, string? reviewedAt)
    {
        await using var ctx = NewCtx();
        var t = new Ticket
        {
            ProjectKey = "alpha", Title = "Review: someone/theirs", Track = TicketTrack.Review, Phase = phase,
            ReviewTarget = new ReviewTarget { SourceBranch = "someone/theirs", Repos = repos, ReviewedAtSha = reviewedAt, HeadSha = reviewedAt },
        };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t.Id;
    }

    // ---- Where origin is, in the shape the review stores ----------------------------------------

    [Fact]
    public void On_a_project_of_one_origin_s_head_is_the_bare_sha() =>
        Assert.Equal(A2, ReviewRepos.WithOriginHeads(A1, null, new[] { ("", A2) }, multiRepo: false));

    [Fact]
    public void An_origin_that_said_nothing_keeps_the_head_it_had()
    {
        Assert.Equal(A1, ReviewRepos.WithOriginHeads(A1, null, Array.Empty<(string, string)>(), multiRepo: false));
        Assert.Equal($"alpha-web@{A1}, alpha-api@{B1}",
            ReviewRepos.WithOriginHeads($"alpha-web@{A1}, alpha-api@{B1}", "alpha-web, alpha-api",
                Array.Empty<(string, string)>(), multiRepo: true));
    }

    [Fact]
    public void On_a_project_of_several_each_repo_under_review_takes_its_own_answer_in_the_review_s_order()
    {
        // The api moved; the web's origin did not answer, so it keeps what it had.
        var heads = ReviewRepos.WithOriginHeads($"alpha-web@{A1}, alpha-api@{B1}", "alpha-web, alpha-api",
            new[] { ("alpha-api", B2) }, multiRepo: true);
        Assert.Equal($"alpha-web@{A1}, alpha-api@{B2}", heads);
    }

    [Fact]
    public void A_repo_not_under_review_is_left_for_the_next_pass_to_find()
    {
        var heads = ReviewRepos.WithOriginHeads($"alpha-api@{B1}", "alpha-api",
            new[] { ("alpha-web", A1), ("alpha-api", B1) }, multiRepo: true);
        Assert.Equal($"alpha-api@{B1}", heads);
    }

    // ---- Recording it ---------------------------------------------------------------------------

    [Fact]
    public async Task A_push_moves_the_head_but_never_what_the_pass_read_and_is_said_once()
    {
        var id = await SaveAsync(TicketPhase.NeedsReview, "alpha-api", $"alpha-api@{B1}");
        var at = new DateTime(2026, 11, 25, 15, 0, 0, DateTimeKind.Utc);

        await using (var ctx = NewCtx())
        {
            var r = await new TicketService(ctx).RecordOriginHeadsAsync(id, new[] { ("alpha-api", B2) }, multiRepo: true, now: at);
            Assert.True(r!.Value.Moved);
            Assert.Equal($"alpha-api@{B2}", r.Value.Target.HeadSha);
            Assert.Equal($"alpha-api@{B1}", r.Value.Target.ReviewedAtSha);
            Assert.Equal(at, r.Value.Target.HeadCheckedAt);
        }
        // Asked again with nothing new: checked, not moved, and no second note.
        await using (var ctx = NewCtx())
        {
            var r = await new TicketService(ctx).RecordOriginHeadsAsync(id, new[] { ("alpha-api", B2) }, multiRepo: true, now: at.AddMinutes(10));
            Assert.False(r!.Value.Moved);
            Assert.Equal(at.AddMinutes(10), r.Value.Target.HeadCheckedAt);
        }

        await using var read = NewCtx();
        var t = (await new TicketService(read).GetAsync(id))!;
        var notes = t.Comments.Where(c => c.Body.StartsWith("The author pushed")).ToList();
        Assert.Single(notes);
        Assert.Contains("alpha-api@b2b2b2b", notes[0].Body);
        Assert.Contains("alpha-api@bbbbbbb", notes[0].Body);

        // And the board says so: the drawer's notice, and the row's "author pushed".
        Assert.True(TicketMapper.ToDetail(t).Review!.Stale);
        Assert.True(TicketMapper.ToSummary(t).ReviewMoved);

        // The board's own query loads each card's fields only; the heads have to be among them.
        await using var board = NewCtx();
        var row = (await new TicketService(board).ListForBoardAsync("alpha", null)).Single(r => r.Ticket.Id == id);
        Assert.True(TicketMapper.ToSummary(row.Ticket).ReviewMoved);
    }

    [Fact]
    public async Task Origin_coming_back_to_the_reviewed_commit_is_recorded_without_a_note()
    {
        var id = await SaveAsync(TicketPhase.NeedsReview, null, A1);
        await using (var ctx = NewCtx())
            await new TicketService(ctx).RecordOriginHeadsAsync(id, new[] { ("", A2) }, multiRepo: false);
        await using (var ctx = NewCtx())
        {
            var r = await new TicketService(ctx).RecordOriginHeadsAsync(id, new[] { ("", A1) }, multiRepo: false);
            Assert.True(r!.Value.Moved);
            Assert.Equal(A1, r.Value.Target.HeadSha);
        }

        await using var read = NewCtx();
        var t = (await new TicketService(read).GetAsync(id))!;
        Assert.Single(t.Comments, c => c.Body.StartsWith("The author pushed"));
        Assert.False(TicketMapper.ToSummary(t).ReviewMoved);
    }

    [Fact]
    public async Task A_first_look_before_any_pass_records_the_head_without_calling_it_a_push()
    {
        var id = await SaveAsync(TicketPhase.PeerReviewing, null, null);
        await using (var ctx = NewCtx())
        {
            var r = await new TicketService(ctx).RecordOriginHeadsAsync(id, new[] { ("", A1) }, multiRepo: false);
            Assert.Equal(A1, r!.Value.Target.HeadSha);
        }

        await using var read = NewCtx();
        var t = (await new TicketService(read).GetAsync(id))!;
        Assert.DoesNotContain(t.Comments, c => c.Body.StartsWith("The author pushed"));
        Assert.False(TicketMapper.ToSummary(t).ReviewMoved);
    }

    // ---- What the last pass read ----------------------------------------------------------------

    [Fact]
    public async Task A_claimed_pass_keeps_what_the_last_one_read_before_recording_its_own()
    {
        var id = await SaveAsync(TicketPhase.NeedsReview, "alpha-api", $"alpha-api@{B1}");

        await using (var ctx = NewCtx())
        {
            var svc = new TicketService(ctx);
            await svc.TransitionAsync(id, TicketPhase.NeedsPeerReview, "the author pushed", TransitionActor.Human);
            await svc.TransitionAsync(id, TicketPhase.PeerReviewing, "claimed by heartbeat");
        }
        // The worker records what this pass checked out over ReviewedAtSha, as it always has.
        await using (var ctx = NewCtx())
            await new TicketService(ctx).SetReviewHeadsAsync(id, new[] { ("alpha-api", B2) });

        await using var read = NewCtx();
        var review = TicketMapper.ToDetail((await new TicketService(read).GetAsync(id))!).Review!;
        Assert.Equal($"alpha-api@{B1}", review.PreviousReviewedAtSha);
        Assert.Equal($"alpha-api@{B2}", review.ReviewedAtSha);
    }

    [Fact]
    public async Task A_first_pass_has_nothing_before_it()
    {
        var id = await SaveAsync(TicketPhase.NeedsPeerReview, null, null);
        await using (var ctx = NewCtx())
            await new TicketService(ctx).TransitionAsync(id, TicketPhase.PeerReviewing, "claimed by heartbeat");

        await using var read = NewCtx();
        Assert.Null((await new TicketService(read).GetAsync(id))!.ReviewTarget!.PreviousReviewedAtSha);
    }
}

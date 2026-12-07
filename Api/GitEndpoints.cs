using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Whetstone.Services.Tracker;

namespace Whetstone.Api;

/// <summary>What the PR button was asked to raise. Both fields default to the ticket's own words.</summary>
public record CreatePrRequest(string? Title, string? Description);
public record FeatureReviewRequest(string? Branch);

/// <summary>
/// Put a ticket under PR review, or take it out. <paramref name="ReviewedOn"/> names what the reviewer
/// saw; left out, the branch head in each touched repo is taken.
/// </summary>
public record UnderReviewRequest(bool On, string? ReviewedOn = null);

/// <summary>The changeset Team Explorer reported for a ticket's check-in.</summary>
public record RecordCheckinRequest(int? Changeset);

/// <summary>The files the human was shown as the server's, and the commit message they settled on.</summary>
public record TfvcSyncRequest(string[]? Paths, string? Message);

/// <summary>
/// The human's git actions on one ticket: check its branch out here, and raise its PR.
///
/// <para>
/// Ticket-scoped rather than project-scoped on purpose. The board never asks "check out branch X" —
/// it asks "put me on ticket 8025", and the branch is whatever the ticket records. Resolving that
/// here means the browser never gets to name a branch, so a bad ticket id is a 404 rather than a
/// checkout of something arbitrary.
/// </para>
/// </summary>
public static class GitEndpoints
{
    public static void MapGitEndpoints(this WebApplication app)
    {
        // 409 on refusal, because the only refusal that matters — a dirty working tree — is a
        // conflict with the user's own uncommitted work, and the UI has to say exactly that.
        app.MapPost("/api/tickets/{id:int}/git/checkout", async (
            int id, string? repo, TicketService tickets, TicketGitService git, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            if ((UnnamedRepo(git, registry, t, repo) ?? NotTheReviewedRepo(t, repo)) is { } which) return which;

            // On a TFVC project the hub IS the workspace, so putting it on a ticket branch shows TFVC
            // the whole branch as pending edits. The board hides the button there; this is the rule.
            var cfg = registry.GetProjectConfig(t.ProjectKey);
            if (cfg.IsTfvc)
                return Results.Json(new CheckoutResult(false,
                    $"{cfg.DisplayName}'s hub is also its TFVC workspace, so this will not check a ticket branch out there - " +
                    "TFVC would see the whole branch as pending edits. Read the diff in the check-in dialog, or open the agent's worktree.",
                    BranchOf(t), cfg.ProjectPath, false, null, false, Array.Empty<GitChange>()), statusCode: 409);

            var result = await git.CheckoutAsync(t.ProjectKey, BranchOf(t), ct, repo);
            return result.Ok ? Results.Ok(result) : Results.Json(result, statusCode: 409);
        });

        // The owner's switch for "this branch is in a pull request someone is reviewing"
        // (Ticket.ReviewedOn). A REST route with no tool behind it: a run turns it on only by
        // classifying a send-back as found in PR review. `on` with no `reviewedOn` takes each repo's
        // branch head as it stands - which is also how the owner re-takes it after pushing a round -
        // and a `reviewedOn` they name (`sha`, or `dir@sha, ...` on a project of several) is checked
        // to be on the branch before it is recorded. `on: false` ends it.
        app.MapPut("/api/tickets/{id:int}/under-review", async (
            int id, UnderReviewRequest req, TicketService tickets, TicketGitService git, LinkedIssueResolver resolver,
            IssueTrackerFactory trackers, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();

            string? point = null;
            if (req.On)
            {
                if (RefuseWriteOnReview(t, "put it under review") is { } peer)
                    return Results.BadRequest(new { error = peer });
                var given = string.IsNullOrWhiteSpace(req.ReviewedOn) ? null : req.ReviewedOn;
                var (resolved, error) = await git.ReviewedPointAsync(t.ProjectKey, t.Branch, given, ct);
                if (resolved is null) return Results.BadRequest(new { error });
                point = resolved;
            }

            var (updated, problem) = await tickets.SetReviewedOnAsync(id, point);
            if (problem is not null) return Results.BadRequest(new { error = problem });
            if (updated is null) return Results.NotFound();
            var r = await resolver.ResolveAsync(updated);
            return Results.Ok(TicketMapper.ToDetail(updated, r.Title, r.Description, r.Unavailable,
                tracker: trackers.For(updated.ProjectKey)));
        });

        // What the dialog opens on: local reads only, so it is on screen while the base check below
        // is still talking to origin. The two are separate GETs rather than one streamed response
        // because they answer separate questions — this one is "what is on this branch", and it is
        // the same answer whether or not the remote can be reached.
        //
        // It answers for the whole ticket, which on a project of several repos is one entry per repo
        // in `repos` (docs/multi-repo-plan.md, piece 4): whether the ticket touched it, and the
        // preflight and draft description of each one it did. A project of one repo gets a list of
        // one. `preflight` and `suggestedDescription` at the top are the first touched repo's, so a
        // dialog that reads only those still draws something true.
        app.MapGet("/api/tickets/{id:int}/git/pr", async (
            int id, TicketService tickets, TicketGitService git, LinkedIssueResolver resolver,
            IssueTrackerFactory trackers, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();

            var r = await resolver.ResolveAsync(t);
            var issueRef = IssueRefFor(trackers, t);
            var cfg = registry.GetProjectConfig(t.ProjectKey);
            var branch = BranchOf(t);

            // On a project of one the preflight is wanted whatever the touch says, so the two reads
            // start together rather than one after the other on the path the dialog waits for.
            var touchRead = git.TouchedAsync(t.ProjectKey, branch, ct);
            var soloRead = cfg.IsMultiRepo ? null : git.LocalPreflightAsync(t.ProjectKey, branch, ct);
            var touches = OnlyTheReviewedRepo(t, await touchRead);
            var touched = touches.Where(x => x.Touched).Select(x => x.Dir).ToList();
            var repos = new List<object>();
            PrPreflight? lead = null;
            string? leadDescription = null;
            var leadTouched = false;
            foreach (var touch in touches)
            {
                PrPreflight? pre = null;
                PrPreflight? sinceReviewed = null;
                string? description = null;
                // A read-only repo has no branch to preflight; an untouched one of several is listed
                // so the dialog can say it was left alone, without paying for a diff that is empty.
                if (!touch.ReadOnly && (touch.Touched || !cfg.IsMultiRepo))
                {
                    pre = soloRead is not null ? await soloRead : await git.LocalPreflightAsync(t.ProjectKey, branch, ct, touch.Dir);
                    var alsoIn = touched.Where(d => d != touch.Dir).ToList();
                    description = PrDescription.Compose(t, pre.CommitBody, r.Description, issueRef, alsoIn);
                    // Under review, what is new since the reviewer last looked - the round's commits
                    // and their diff - beside the whole branch.
                    if (TicketGitService.ReviewedShaFor(t.ReviewedOn, touch.Dir) is { } seen)
                        sinceReviewed = await git.LocalPreflightAsync(t.ProjectKey, branch, ct,
                            cfg.IsMultiRepo ? touch.Dir : null, seen);
                    if (lead is null || (!leadTouched && touch.Touched))
                    {
                        lead = pre;
                        leadDescription = description;
                        leadTouched = touch.Touched;
                    }
                }
                repos.Add(new
                {
                    dir = touch.Dir,
                    readOnly = touch.ReadOnly,
                    touched = touch.Touched,
                    ahead = touch.Ahead,
                    behind = touch.Behind,
                    dirty = touch.Dirty,
                    preflight = pre,
                    suggestedDescription = description,
                    reviewedSha = TicketGitService.ReviewedShaFor(t.ReviewedOn, touch.Dir),
                    sinceReviewed,
                });
            }

            return Results.Ok(new
            {
                // Which dialog this diff belongs in - "git" raises a PR, "tfvc" checks in.
                repoType = cfg.RepoType,
                // A git project that delivers by merging into its base: the dialog's last button merges.
                mergeInsteadOfPr = cfg.MergeInsteadOfPr && !cfg.IsTfvc,
                // The feature branch this ticket may also be merged into without a pull request
                // (ProjectConfig.MergeIntoFeatureBranches), or null. Never under PR review: a pull
                // request someone has read is finished through that pull request.
                featureMerge = t.Track != TicketTrack.Review && !t.UnderReview
                    ? await git.FeatureBaseOfAsync(t.ProjectKey, branch, ct) : null,
                multiRepo = cfg.IsMultiRepo,
                // Under PR review: what the reviewer last saw. The dialog then offers the diff since
                // it, does not ask for a rebase, and says the push is a fast-forward.
                reviewedOn = t.ReviewedOn,
                preflight = lead,
                suggestedTitle = SuggestTitle(t, r, issueRef),
                suggestedDescription = leadDescription ?? PrDescription.Compose(t, null, r.Description, issueRef),
                repos,
            });
        });

        // Where the ticket stands in each of its repos - touched or not, ahead and behind, uncommitted
        // files - from local reads only, as of the last fetch. Small enough for a card to ask on its
        // own; the PR dialog, which needs the diffs too, reads the same through /git/pr.
        app.MapGet("/api/tickets/{id:int}/git/repos", async (
            int id, TicketService tickets, TicketGitService git, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            return Results.Ok(OnlyTheReviewedRepo(t, await git.TouchedAsync(t.ProjectKey, BranchOf(t), ct)));
        });

        // The other half, and the slow one: it fetches from origin, so it is seconds rather than
        // milliseconds. Every gate on raising the PR reads these numbers, so the dialog must wait
        // for this before it lets the button through — it just no longer waits to draw. One repo per
        // call: `?repo=` on a project of several.
        app.MapGet("/api/tickets/{id:int}/git/pr/base", async (
            int id, string? repo, TicketService tickets, TicketGitService git, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            if ((UnnamedRepo(git, registry, t, repo) ?? NotTheReviewedRepo(t, repo)) is { } which) return which;

            return Results.Ok(await git.BaseCheckAsync(t.ProjectKey, BranchOf(t), ct, repo));
        });

        // 409 again on refusal, and a conflicted rebase is a refusal: the body carries the files that
        // clashed, and that list is the answer the user came for. Nothing moved either way.
        app.MapPost("/api/tickets/{id:int}/git/rebase", async (
            int id, string? repo, TicketService tickets, TicketGitService git, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            if (UnnamedRepo(git, registry, t, repo) is { } which) return which;

            if ((RefuseWriteOnReview(t, "rebase it") ?? RefuseRewriteUnderReview(t, "rebase it")
                 ?? RefuseOnTfvc(registry, t, "rebase it against a remote")) is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);

            // A catch-up's work is its merge commit: it is brought up by merging its slice into it.
            var result = t.IsCatchUp
                ? await git.MergeSliceIntoCatchUpAsync(t.ProjectKey, BranchOf(t), ct)
                : await git.RebaseAsync(t.ProjectKey, BranchOf(t), ct, repo);
            return result.Ok ? Results.Ok(result) : Results.Json(result, statusCode: 409);
        });

        // Separate from creating the PR on purpose — see TicketGitService.ForcePushAsync. The PR
        // endpoint must never reach for this when its own push is rejected.
        app.MapPost("/api/tickets/{id:int}/git/force-push", async (
            int id, string? repo, TicketService tickets, TicketGitService git, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            if (UnnamedRepo(git, registry, t, repo) is { } which) return which;

            if ((RefuseWriteOnReview(t, "force push it") ?? RefuseRewriteUnderReview(t, "force push it") ?? RefuseRewriteCatchUp(t, "force push it")
                 ?? RefuseOnTfvc(registry, t, "force push it")) is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);

            var result = await git.ForcePushAsync(t.ProjectKey, BranchOf(t), ct, repo);
            return result.Ok ? Results.Ok(result) : Results.Json(result, statusCode: 409);
        });

        // A round of a ticket under PR review: its pull request exists already, so this only pushes -
        // a plain push, which origin takes as a fast-forward or refuses. Refused for a ticket not
        // under review, whose first push goes with raising the PR.
        app.MapPost("/api/tickets/{id:int}/git/push", async (
            int id, string? repo, TicketService tickets, TicketGitService git, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            if (UnnamedRepo(git, registry, t, repo) is { } which) return which;
            if ((RefuseWriteOnReview(t, "push it") ?? RefuseOnTfvc(registry, t, "push it")) is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);
            if (!t.UnderReview)
                return Results.Json(new { ok = false, error = "This ticket is not under PR review: raise its pull request instead, which pushes it." }, statusCode: 409);

            var result = await git.PushRoundAsync(t.ProjectKey, BranchOf(t), ct, repo);
            return result.Ok ? Results.Ok(result) : Results.Json(result, statusCode: 409);
        });

        // One PR per call, in the repo `?repo=` names on a project of several. The dialog raises one
        // for each repo the ticket touched; each description already names the others.
        app.MapPost("/api/tickets/{id:int}/git/pr", async (
            int id, string? repo, CreatePrRequest? req, TicketService tickets, TicketGitService git,
            LinkedIssueResolver resolver, IssueTrackerFactory trackers, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            if (UnnamedRepo(git, registry, t, repo) is { } which) return which;

            if ((RefuseWriteOnReview(t, "push it or raise a pull request for it")
                 ?? RefuseOnTfvc(registry, t, "push it or raise a pull request for it")) is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);

            var title = string.IsNullOrWhiteSpace(req?.Title)
                ? SuggestTitle(t, await resolver.ResolveAsync(t), IssueRefFor(trackers, t))
                : req!.Title!.Trim();

            var result = await git.CreateAsync(t.ProjectKey, BranchOf(t), title, req?.Description, ct, repo);
            return result.Ok ? Results.Ok(result) : Results.BadRequest(result);
        });

        // The PR's counterpart on a project that merges to its base instead (mergeInsteadOfPr). 409 on
        // refusal like rebase: a conflicted merge is rolled back and the body names the files.
        app.MapPost("/api/tickets/{id:int}/git/merge", async (
            int id, CreatePrRequest? req, TicketService tickets, TicketGitService git, ProjectRegistry registry,
            CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();

            if ((RefuseWriteOnReview(t, "merge it")
                 ?? RefuseOnTfvc(registry, t, "merge it into its base")
                 ?? RefuseOnMultiRepo(registry, t.ProjectKey, "merge it into its base")) is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);

            var cfg = registry.GetProjectConfig(t.ProjectKey);
            if (!cfg.MergeInsteadOfPr)
                return Results.Json(new
                {
                    ok = false,
                    error = $"{cfg.DisplayName} delivers by pull request. Turn on \"Merge instead of pull request\" in its settings to merge from here.",
                }, statusCode: 409);

            var result = await git.MergeAsync(t.ProjectKey, BranchOf(t), req?.Title, req?.Description, ct);
            if (!result.Ok) return Results.Json(result, statusCode: 409);
            await tickets.SetMergedAsync(id, result.MergeSha);

            // The ticket follows the code, exactly as a TFVC check-in does: only NeedsReview can be
            // signed off to Done, and anything else is said rather than forced.
            if (t.Phase == TicketPhase.Done)
                result = result with { PhaseNote = "The ticket was already Done." };
            else if (PhaseMachine.CanTransition(t.Phase, TicketPhase.Done, t.Track))
            {
                try
                {
                    await tickets.TransitionAsync(id, TicketPhase.Done,
                        $"Merged into {result.BaseBranch} at {result.MergeSha?[..Math.Min(7, result.MergeSha.Length)]}",
                        TransitionActor.Human);
                    result = result with { MovedToDone = true };
                }
                catch (InvalidTransitionException ex) { result = result with { PhaseNote = ex.Message }; }
            }
            else
                result = result with
                {
                    PhaseNote = $"The ticket was left in {t.Phase}: only a ticket at NeedsReview can be signed off to Done, so move it by hand.",
                };

            return Results.Ok(result);
        });

        // The second way out for a ticket on a feature branch of its own, on a project that otherwise
        // raises pull requests (ProjectConfig.MergeIntoFeatureBranches): merged into that branch in
        // every repo it touched and pushed, with no pull request. 409 on refusal; a conflict in any
        // repo changes nothing in all of them, and the body names the files.
        app.MapPost("/api/tickets/{id:int}/git/merge-feature", async (
            int id, CreatePrRequest? req, TicketService tickets, TicketGitService git, ProjectRegistry registry,
            FeatureReview featureReview, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();

            if ((RefuseWriteOnReview(t, "merge it")
                 ?? RefuseOnTfvc(registry, t, "merge it into its feature branch")) is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);
            if (t.UnderReview)
                return Results.Json(new
                {
                    ok = false,
                    error = "This ticket is under PR review: someone has read its pull request, so it is finished through that pull request.",
                }, statusCode: 409);

            var result = await git.MergeIntoFeatureBaseAsync(t.ProjectKey, BranchOf(t), req?.Title, req?.Description, ct);
            if (!result.Ok) return Results.Json(result, statusCode: 409);
            await tickets.SetMergedAsync(id, result.MergeSha);

            // As the local merge does: only NeedsReview is signed off to Done, anything else is said.
            if (t.Phase == TicketPhase.Done)
                result = result with { PhaseNote = "The ticket was already Done." };
            else if (PhaseMachine.CanTransition(t.Phase, TicketPhase.Done, t.Track))
            {
                try
                {
                    await tickets.TransitionAsync(id, TicketPhase.Done,
                        $"Merged into {result.BaseBranch} without a pull request, and pushed", TransitionActor.Human);
                    result = result with { MovedToDone = true };
                }
                catch (InvalidTransitionException ex) { result = result with { PhaseNote = ex.Message }; }
            }
            else
                result = result with
                {
                    PhaseNote = $"The ticket was left in {t.Phase}: only a ticket at NeedsReview can be signed off to Done, so move it by hand.",
                };

            // The last open ticket of the feature has landed: nobody has read the tickets together, and
            // the next reader would be whoever reviews the pull request into the base. A review of the
            // whole branch is filed into the Backlog, for the owner to start when the feature is finished.
            if (result.MovedToDone)
            {
                var filed = await featureReview.AfterMergeAsync(t.ProjectKey, result.BaseBranch, ct);
                if (filed is { Created: true, TicketId: { } reviewId })
                {
                    await tickets.AddCommentAsync(id,
                        $"Every ticket on `{result.BaseBranch}` is now merged, so #{reviewId} was filed in the Backlog: a review of the whole "
                        + "feature branch against the base, to run before its pull request is raised.", AuthorKind.System);
                    result = result with { FeatureReviewTicketId = reviewId };
                }
            }

            return Results.Ok(result);
        });

        // A review of a whole feature branch, filed by hand (docs/feature-review-plan.md): the same
        // filing the last merge into the feature makes, for a feature the owner calls finished sooner,
        // or whose review was closed and wants another pass. Answers the open one when there is one.
        app.MapPost("/api/projects/{key}/feature-review", async (
            string key, FeatureReviewRequest req, ProjectRegistry registry, FeatureReview featureReview, CancellationToken ct) =>
        {
            if (!registry.IsEnabled(key)) return Results.NotFound();
            var filed = await featureReview.FileAsync(key, req.Branch ?? "", ct);
            return filed.TicketId is null
                ? Results.BadRequest(new { error = filed.Note })
                : Results.Ok(new { ticketId = filed.TicketId, created = filed.Created, note = filed.Note });
        });

        // ---- TFVC check-in --------------------------------------------------
        // The PR flow's counterpart on a project whose real source control is TFVC; see
        // TicketGitService.Checkin. Stage, abort and record answer 409 on refusal like the rest.

        app.MapGet("/api/tickets/{id:int}/git/checkin", async (
            int id, TicketService tickets, TicketGitService git, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            if (RefuseOnMultiRepo(registry, t.ProjectKey, "check it in to TFVC") is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);
            return Results.Ok(await git.CheckinStatusAsync(t.ProjectKey, BranchOf(t), ct));
        });

        app.MapPost("/api/tickets/{id:int}/git/checkin/stage", async (
            int id, TicketService tickets, TicketGitService git, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            if ((RefuseWriteOnReview(t, "merge it for a check-in")
                 ?? RefuseOnMultiRepo(registry, t.ProjectKey, "merge it for a check-in")) is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);

            var result = await git.StageCheckinAsync(t.ProjectKey, BranchOf(t), ct);
            return result.Ok ? Results.Ok(result) : Results.Json(result, statusCode: 409);
        });

        app.MapPost("/api/tickets/{id:int}/git/checkin/abort", async (
            int id, TicketService tickets, TicketGitService git, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            if ((RefuseWriteOnReview(t, "abort a merge for it")
                 ?? RefuseOnMultiRepo(registry, t.ProjectKey, "abort a check-in merge for it")) is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);

            var result = await git.AbortCheckinAsync(t.ProjectKey, BranchOf(t), ct);
            return result.Ok ? Results.Ok(result) : Results.Json(result, statusCode: 409);
        });

        app.MapPost("/api/tickets/{id:int}/git/checkin/record", async (
            int id, RecordCheckinRequest? req, TicketService tickets, TicketGitService git,
            LinkedIssueResolver resolver, IssueTrackerFactory trackers, ProjectRegistry registry, CancellationToken ct) =>
        {
            var t = await tickets.GetAsync(id);
            if (t is null) return Results.NotFound();
            if ((RefuseWriteOnReview(t, "record a check-in for it")
                 ?? RefuseOnMultiRepo(registry, t.ProjectKey, "record a check-in for it")) is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);
            if (req?.Changeset is not > 0)
                return Results.Json(new { ok = false, error = "Enter the changeset number Team Explorer reported." }, statusCode: 400);

            var changeset = req.Changeset.Value;
            var title = SuggestTitle(t, await resolver.ResolveAsync(t), IssueRefFor(trackers, t));
            var result = await git.RecordCheckinAsync(t.ProjectKey, BranchOf(t), changeset, title, ct);
            if (!result.Ok) return Results.Json(result, statusCode: 409);

            // The ticket follows the code. Only NeedsReview can be signed off to Done, and that is
            // where a finished ticket waits; anywhere else is said rather than forced, because the
            // commit has already happened and the phase is the one part a person can fix by hand.
            if (t.Phase == TicketPhase.Done)
                result = result with { PhaseNote = "The ticket was already Done." };
            else if (PhaseMachine.CanTransition(t.Phase, TicketPhase.Done, t.Track))
            {
                try
                {
                    await tickets.TransitionAsync(id, TicketPhase.Done,
                        $"Checked in to TFVC as changeset {changeset}", TransitionActor.Human);
                    result = result with { MovedToDone = true };
                }
                catch (InvalidTransitionException ex) { result = result with { PhaseNote = ex.Message }; }
            }
            else
                result = result with
                {
                    PhaseNote = $"The ticket was left in {t.Phase}: only a ticket at NeedsReview can be signed off to Done, so move it by hand.",
                };

            return Results.Ok(result);
        });

        // ---- Sync with TFVC -------------------------------------------------
        // Project-scoped rather than ticket-scoped: a Get Latest lands in the hub whatever ticket is
        // on the board. See TicketGitService.Sync. The POST names the files it was shown and is
        // refused (409) unless they are still exactly what would be committed.

        app.MapGet("/api/projects/{key}/tfvc/sync", async (
            string key, ProjectRegistry registry, TicketGitService git, CancellationToken ct) =>
        {
            if (!registry.IsEnabled(key)) return Results.NotFound(new { error = $"Unknown project '{key}'." });
            if (RefuseOnMultiRepo(registry, key, "sync it with TFVC") is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);
            return Results.Ok(await git.TfvcSyncPreviewAsync(key, ct));
        });

        app.MapPost("/api/projects/{key}/tfvc/sync", async (
            string key, TfvcSyncRequest? req, ProjectRegistry registry, TicketGitService git, CancellationToken ct) =>
        {
            if (!registry.IsEnabled(key)) return Results.NotFound(new { error = $"Unknown project '{key}'." });
            if (RefuseOnMultiRepo(registry, key, "sync it with TFVC") is { } no)
                return Results.Json(new { ok = false, error = no }, statusCode: 409);
            var result = await git.TfvcSyncAsync(key, req?.Paths ?? Array.Empty<string>(), req?.Message, ct);
            return result.Ok ? Results.Ok(result) : Results.Json(result, statusCode: 409);
        });
    }

    /// <summary>
    /// Why a remote-facing git action must not run on this ticket's project, or null when it may.
    /// A TFVC project has no remote to push to and delivers by check-in; its dialog never offers
    /// these, and this is what keeps an old bundle or a hand-made request from finding out otherwise.
    /// </summary>
    private static string? RefuseOnTfvc(ProjectRegistry registry, Models.Ticket t, string action)
    {
        var cfg = registry.GetProjectConfig(t.ProjectKey);
        return cfg.IsTfvc
            ? $"{cfg.DisplayName} delivers by TFVC check-in, so this dashboard will not {action}. Use the check-in dialog."
            : null;
    }

    /// <summary>
    /// Why a delivery mode that a project of several repos does not have must not run on this one,
    /// or null when it may. The config already refuses <c>mergeInsteadOfPr</c> and TFVC on such a
    /// project (RepoLayout), so reaching one of these routes for it is a bug, said as a refusal.
    /// </summary>
    public static string? RefuseOnMultiRepo(ProjectRegistry registry, string projectKey, string action)
    {
        var cfg = registry.GetProjectConfig(projectKey);
        return cfg.IsMultiRepo
            ? $"{cfg.DisplayName} is several repos and delivers by a pull request in each, so this dashboard will not {action}."
            : null;
    }

    /// <summary>
    /// A 400 when <paramref name="repo"/> does not name one of this ticket's repos: missing on a
    /// project of several, unknown, or given at all on a project that is one repo. Null when it is fine.
    /// </summary>
    public static IResult? UnnamedRepo(TicketGitService git, ProjectRegistry registry, Models.Ticket t, string? repo) =>
        git.TargetOf(registry.GetProjectConfig(t.ProjectKey), repo, out var error) is null
            ? Results.BadRequest(new { ok = false, error })
            : null;

    /// <summary>
    /// A review ticket on a project of several repos is about the ones its branch, and so its pull
    /// requests, are in (<see cref="Models.ReviewTarget.Repos"/>). A read or checkout naming another
    /// is refused with that said, rather than left to fail as a branch that does not exist there.
    /// Null when it may go ahead.
    /// </summary>
    public static IResult? NotTheReviewedRepo(Models.Ticket t, string? repo) =>
        t.Track == Models.TicketTrack.Review && t.ReviewTarget?.Repos is { Length: > 0 } reviewed
            && Models.ReviewRepos.Find(t.ReviewTarget, repo) is null
            ? Results.BadRequest(new { ok = false, error = $"This review is of '{t.ReviewTarget.SourceBranch}' in {reviewed}: name one of those." })
            : null;

    /// <summary>
    /// What a review ticket is shown of its project's repos: the ones under review. The others are in
    /// its workspace only to be read, and a review touches none of them.
    /// </summary>
    public static IReadOnlyList<RepoTouch> OnlyTheReviewedRepo(Models.Ticket t, IReadOnlyList<RepoTouch> touches) =>
        t.Track == Models.TicketTrack.Review && t.ReviewTarget?.Repos is { Length: > 0 }
            ? touches.Where(x => Models.ReviewRepos.Find(t.ReviewTarget, x.Dir) is not null).ToList()
            : touches;

    /// <summary>
    /// The branch this ticket's git actions operate on: its own on the Delivery track, and the
    /// branch under review on the Review track — which is recorded on the ReviewTarget rather than
    /// in <see cref="Models.Ticket.Branch"/>, because a review ticket never owns a branch.
    /// </summary>
    private static string BranchOf(Models.Ticket t) =>
        t.Track == Models.TicketTrack.Review
            ? t.ReviewTarget?.SourceBranch ?? ""
            : t.Branch ?? "";

    /// <summary>
    /// Why this git action must not run on this ticket, or null when it may.
    /// <para>
    /// The three operations that WRITE to origin — raising the pull request, rebasing, force-pushing
    /// — are refused outright on a review ticket, and this is deliberately a server-side refusal
    /// rather than a hidden button. The branch belongs to someone else: a force push to it destroys
    /// work this machine never had a copy of, and no amount of UI care makes an endpoint that would
    /// do it safe to leave reachable. Reading is untouched — checkout, the ranked diff and the base
    /// check are exactly what a reviewer came for.
    /// </para>
    /// </summary>
    private static string? RefuseWriteOnReview(Models.Ticket t, string action) =>
        t.Track == Models.TicketTrack.Review
            ? $"This is a peer review ticket: the branch belongs to someone else, so this dashboard will not {action}. "
            + "Read the diff, stage your feedback, and send it from the review panel."
            : null;

    /// <summary>
    /// Why a rewrite of this ticket's branch - a rebase, a force push - must not run, or null when it
    /// may: its pull request is under review (<see cref="Models.Ticket.ReviewedOn"/>), and both would
    /// replace the commits the reviewer read, losing their threads. Its rounds go on top and push as a
    /// fast-forward. Taking the ticket out of review on the drawer is how a person who means it does
    /// it anyway. Public for the tests.
    /// </summary>
    public static string? RefuseRewriteUnderReview(Models.Ticket t, string action) =>
        t.UnderReview
            ? $"This ticket's pull request is under review, so this will not {action}: that would replace the commits "
            + $"the reviewer read ({t.ReviewedOn}) and lose their comment threads. Each round goes on top of them and pushes "
            + "as a fast-forward. If the branch really must be rewritten, take the ticket out of review on its drawer first."
            : null;

    /// <summary>
    /// Why a rewrite of a catch-up's branch must not run (<see cref="Models.Ticket.CatchUpFrom"/>): its
    /// work is one merge commit, and a rewrite makes it a plain commit, so the slice never records
    /// that it holds the branch it caught up with. Public for the tests.
    /// </summary>
    public static string? RefuseRewriteCatchUp(Models.Ticket t, string action) =>
        t.IsCatchUp
            ? $"This ticket is a catch-up of {t.CatchUpFrom}, so this will not {action}: its work is a merge commit, which a rewrite "
            + "would flatten into a plain one. It is brought up by merging its slice into it, never rebased."
            : null;

    /// <summary>How this ticket's issue should be cited in prose that leaves this machine, or null
    /// when there is no issue to cite.</summary>
    private static string? IssueRefFor(IssueTrackerFactory trackers, Models.Ticket t)
        => string.IsNullOrWhiteSpace(t.IssueKey) ? null : trackers.For(t.ProjectKey).CommitRef(t.IssueKey);

    /// <summary>
    /// The PR's first draft title: <c>PROJ-123: what it is</c> — the issue's reference, then its
    /// own summary, which is the shape every branch on these repos is already named after.
    /// <para>
    /// The title has to come through the <see cref="LinkedIssueResolver"/> rather than off the
    /// ticket, because a linked ticket deliberately stores none: the tracker owns it and it is
    /// resolved live (see <see cref="Models.Ticket.Title"/>). Reading the empty local field was
    /// what put "Ticket #28" on real pull requests — our own row id, which means nothing to anyone
    /// outside this dashboard and is nobody else's business. Nothing here may fall back to it.
    /// </para>
    /// <para>
    /// When the tracker cannot be reached the resolver hands back the key itself as the title, so
    /// the draft is the bare reference rather than a stuttered "PROJ-123: PROJ-123". Thin, but
    /// true, and the dialog lets it be edited — which is what the whole draft is for.
    /// </para>
    /// </summary>
    /// <param name="issueRef">How this project's tracker wants its issue cited in a subject line -
    /// <c>PROJ-123</c> on Jira, <c>AB#1234</c> on Azure DevOps, where that exact form is what
    /// makes the pull request link back to the work item at all. Null falls back to the raw key,
    /// which is what an unlinked ticket and the tests both want.</param>
    public static string SuggestTitle(Models.Ticket t, LinkedIssueResolver.Resolved resolved, string? issueRef = null)
    {
        var key = t.IssueKey?.Trim() ?? "";
        var reference = string.IsNullOrWhiteSpace(issueRef) ? key : issueRef.Trim();
        var title = resolved.Title?.Trim() ?? "";

        if (key.Length == 0)
            // A local ticket always carries its own title; the branch is the last resort, never the id.
            return title.Length > 0 ? title : (t.Branch?.Trim() is { Length: > 0 } b ? b : "Pull request");

        return title.Length == 0 || title == key ? reference : $"{reference}: {title}";
    }
}

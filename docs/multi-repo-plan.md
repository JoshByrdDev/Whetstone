# Multi-repo projects: one project, several repos

Implementation plan, phase 1. A **multi-repo project** is one project, with one tracker and one
board, whose code lives in several git repos side by side under a folder that is not itself a
repo. Each of those repos is a **member**. A ticket can change any of them. What it delivers is
one pull request per member it changed, all on the same branch name.

Phase 1 covers the Delivery track on the board host, for projects that deliver by pull request.
Phase 2 began with the Review track (see "The Review track - phase 2, built"). The steward, worker
hosts, `mergeInsteadOfPr`, TFVC and a slice's walk-through are each refused for a multi-repo
project until a later phase designs them (see "Refused in phase 1").

## What it is for

Some products are split across repos that only make sense together: a web client, the API it
calls, and the infrastructure both run on. A ticket for a feature in that product reads the API to
know what the client can ask for, and often changes both. Pointing Whetstone at one of the repos
hides the others from the agent. Pointing it at three separate projects imports the same tracker
three times and splits one feature into tickets that cannot see each other.

Pointing a project at the parent folder today is worse than either. `Resolve-Worktree` finds no
`.git` there, returns `deferred`, and the worker runs **directly in the human's own checkouts**,
with no worktree, no branch and no isolation. Phase 1 closes that hole as well as opening the
intended path.

## What stays exactly as it is

Every project that exists today. A project with no `repos` key is a set of one member, whose
folder is `projectPath` itself and whose worktree *is* the ticket's workspace, at the same path as
now. The single-repo case is not a second code path. It is the loop below, run once, and the tests
for it are today's tests, unchanged.

Also unchanged: claims, leases, phases, the MCP tools, the tracker, the stack lease, the local-only
rule and the guard. A multi-repo run reaches nothing a single-repo run could not.

## Shape of the solution

```
projectPath (not a repo)               worktreeRoot/<branch-dir>/  = the ticket's workspace
-----------------------------          ------------------------------------------------------
C:\Projects\Alpha\                     C:\Projects\.worktrees\alpha\jb-PROJ-123\
  alpha-web\    (repo, hub)  -------->   alpha-web\    worktree of alpha-web,   branch jb/PROJ-123
  alpha-api\    (repo, hub)  -------->   alpha-api\    worktree of alpha-api,   branch jb/PROJ-123
  alpha-infra\  (repo, hub)  -------->   alpha-infra\  worktree of alpha-infra, branch jb/PROJ-123
                                         CLAUDE.md     copied from data/projects/alpha/workspace/
```

**The workspace has the parent folder's layout.** The agent starts at the workspace root and finds
each member under the same folder name the human sees. A path written in a note, a skill or a
comment (`alpha-api/src/...`) means the same thing in both places.

**The workspace root is a plain folder, not a repo.** No superproject and no submodules. Git
worktrees handle submodules poorly. A superproject would also be a repo nobody else on the
project's team has, and the delivery would still have to be split into one PR per member at the
end.

**A member is in the ticket once it is touched.** Touched means the member's branch has commits
ahead of its base ref, or its worktree has uncommitted changes. A member nobody touched gets no
leftover commit, no squash, no rebase, no push and no PR. It exists in the workspace only so the
agent can read it.

## The pieces

### 1. Config (`Services/ProjectRegistry.cs`)

`repos` in `project.defaults.json` (shared) or `project.json` (machine-local). *As built:* the
merge is top level, as for every key, so a `repos` in `project.json` replaces the committed list
whole. An entry can be a bare folder name when it needs nothing else:

```json
"repos": [
  { "dir": "alpha-web",   "worktreeSetup": ["pnpm install --frozen-lockfile"], "worktreeCopyFiles": [".env.local"] },
  { "dir": "alpha-api",   "worktreeSetup": ["dotnet restore"] },
  { "dir": "alpha-infra", "baseBranch": "main" }
]
```

| Field | Per member | Falls back to |
|---|---|---|
| `dir` | required, a folder directly under `projectPath` | - |
| `baseBranch` | yes | the project's `baseBranch`, then the global one |
| `worktreeSetup`, `worktreeCopyFiles` | yes | nothing (the project-level keys belong to the set-of-one case) |
| `readOnly` | yes: in the workspace for reading, never changed (piece 2) | `false` |
| `branchPrefix`, `mergeInsteadOfPr`, `repoType` | **no**: one branch name, one way of delivering | - |

`ProjectConfig` gains `Repos` (`IReadOnlyList<RepoMember>`), always at least one entry, and
`IsMultiRepo`. With no `repos` key, the single member has `Dir = ""` and the project-level base,
setup and copy keys. Order is config order, and everything below that lists members uses it.

**Config errors are refusals, not warnings.** A multi-repo project with `repoType: tfvc` or
`mergeInsteadOfPr: true`, a `dir` that is not a git repo, two members naming one folder, or every
member `readOnly` is reported as misconfigured by the Setup check, and nothing is claimed for it.

**The silent fallback is closed for every project.** A `projectPath` that exists but is not a git
repo, with no `repos` key, is refused: the Setup check reports it, and no claim is made for it.
When it has git repos directly beneath it, the report says "this looks like a multi-repo project"
and names them. Either way the worker no longer runs in a folder it could not make a worktree
for (open question 6). This is the one change in phase 1 that reaches a single-repo project, and
it only reaches one that was misconfigured.

`ResolvedWorktreeRoot` is unchanged: a sibling of `projectPath`, which is now the parent folder.
`Stack.WorkingDir` already resolves against `projectPath`, so a stack in one member is
`"workingDir": "alpha-api"`.

Tests (`Whetstone.Tests`, filter `MultiRepo`): set-of-one equivalence for every existing key,
per-member fallbacks, each refusal, and the "looks like multi-repo" detection.

### 2. The member loop (`data/worker-repos.ps1`, dot-sourced by `worker.ps1`)

Built and tested first, against temporary repos and with no fleet involved:
`data/worker-repos.tests.ps1`, in the style of `worker-board.tests.ps1`.

- `Get-RepoMembers` reads the claim's `project.repos` and returns each member's hub path, worktree
  path, base branch, setup and copy lists. A claim with no `repos` returns the set of one.
- `Resolve-Workspace` creates the workspace folder, then calls today's `Resolve-Worktree` once per
  member, with that member's hub as `-RepoDir` and the workspace folder as `-WorktreeRoot`, so each
  member's worktree is `<workspace>\<dir>`. A member's own `dir` is used for the folder name, not
  the branch. Each call takes that hub's own `hub-<path>` mutex, one at a time and never nested.
- **Every member gets the branch, at speculate.** Creating a branch costs nothing, and an agent that
  had to ask for a member before it could edit it would ask in the middle of a change. Each member
  forks from its own `Resolve-BaseRef`.
- **A later phase that finds a member without the branch creates it from that member's base**,
  rather than failing as a single-repo project does. That happens when a member is added to `repos`
  mid-ticket, and an untouched member's branch is the base anyway. At least one member must have
  the branch outside speculate, or it is still the upstream error it is today.
- **A `readOnly` member gets no branch.** Its worktree is detached at its base ref, as the Review
  track's is at somebody else's branch, and moved to the current base at the start of every phase
  while it is clean. It is never touched, by definition: the agent cannot commit to a detached
  worktree it does not own, and the prompt tells it not to try. A read-only member with changes in
  it is a fault, reported on the ticket the way a review run that edited code is. Nothing in it is
  committed or delivered, and the next phase refuses to start until a person cleans it.
- **Untouched members are brought up to their base at the start of every phase**, with
  `Update-MergedBranch`. A member with nothing of its own has nothing to lose, and the agent should
  read the API as it is now, not as it was when the ticket was speculated.
- `Get-TouchedMembers` returns the members with commits ahead of their base ref or a dirty
  worktree. This rule is written twice, here and in `TicketGitService` (piece 4), and the two must
  agree, the same way the base-ref rule does. The tests check both sides against the same repos.
- A member whose setup fails blocks the ticket, naming the member. The worktrees already made stay,
  and the next run re-enters them, as `Resolve-Worktree` already does for one.

**Setup runs for every member at once** (open question 1). The worktrees are made one by one,
under each hub's mutex, because that is the part that races. `Resolve-Worktree` gains a
`-NoSetup` switch so it hands back a worktree without preparing it. Then each new or unfinished member's
`Initialize-Worktree` runs in a background job of its own, so a ticket waits for its slowest
member's install rather than for the sum. That is safe because each member's setup already runs
in its own folder, in its own processes. Each job's log lines carry its member's name. The worker
waits for every job, even after one fails, so no install is left running behind a blocked ticket.
The block reason names every member that failed, with each one's output tail.
`WorktreeSetupTimeoutMinutes` applies to each member separately.

`worker-base.tests.ps1` gains cases with two members on different bases, to prove `Resolve-BaseRef`
is asked per member and that no member's answer leaks into another's.

### 3. Worker (`data/worker.ps1`)

- `$workDir` is the workspace root. `Set-TicketBranch` records the one branch name and the
  workspace path, so `Ticket.WorktreePath` keeps meaning "where the agent ran".
- The hand-off steps run once per touched member, in config order: `Save-WorkerLeftovers`,
  `Compress-TicketCommits` (one ticket, one commit **per member**), `Update-BranchFromBase`. A
  conflict in one member is reported and undone for that member only. The others' clean rebases
  stand, because they are separate PRs. Refinement's existing rule for a conflicted hand-off
  applies if any member conflicted.
- Every comment these steps write names the member: "`alpha-api` was 3 commits behind
  origin/main ...". A comment that says "the branch" on a multi-repo ticket is a bug.
- A touched member with uncommitted changes at the start of a phase blocks, as today. A dirty
  untouched member cannot exist, because dirty is one of the two ways to be touched. The one
  exception is a dirty read-only member, which is the fault described in piece 2.
- `Get-ConventionsFile` is asked against the workspace root, where the copied workspace file
  (piece 6) sits. Each member's own `CLAUDE.md` / `AGENTS.md` stays in its member, where the
  providers already find it when the agent works in that folder.
- auggie's `-w` is the workspace root, so semantic search covers every member.
- The prompt gains `{{REPOS_NOTE}}` (piece 5). `{{BASE_REF}}` becomes one line per member on a
  multi-repo run (`alpha-api: origin/main`), and stays the bare ref on a single-repo run.

A claim with no `repos` takes the set-of-one path, which is today's code. That is what
`worker-repos.tests.ps1` proves first.

### 4. API (`Services/TicketGitService*.cs`, `Api/GitEndpoints.cs`, `Api/TicketEndpoints.cs`)

**The claim** carries `project.repos`: each member's `dir`, `path`, `baseBranch`, `worktreeSetup`
and `worktreeCopyFiles`. The project-level `baseBranch`, `worktreeSetup` and `worktreeCopyFiles`
stay in the claim for the set of one.

**One repo per call, chosen by `?repo=<dir>`.** Each public method in `TicketGitService` that
starts from `cfg.ProjectPath` takes the member instead: checkout, preflight, base check, rebase,
force-push and PR create. With no `repo` on a single-repo project it means the one member, so the
routes stay the same for every existing caller. On a multi-repo project a missing `repo` is a 400.

**The PR preflight answers for the whole ticket.** `GET /git/pr` returns `repos: [...]`, one entry
per member, each with `touched` and its own preflight, base check, commits and files. A single-repo
project returns a list of one, which is the shape the client reads for both.

**Files are named with their member as the first segment** (`alpha-api/src/Foo.cs`), in
`ChangedFilesAsync`, `FileDiffAsync` and `FileAtAsync`. That is also the path a review comment is
anchored to, so comments, the diff list and the steward's later file checks need no schema change.
`FileDiffAsync` splits off the first segment to find the member. On a single-repo project there is
no prefix, so every stored comment keeps its path.

**PR create stays one PR per call.** The dialog (piece 7) calls it once per touched member. Each
description ends with a block naming the other touched members and the shared branch, so a
reviewer opening one PR knows the others exist. Azure DevOps creation stays the prefilled web form
it is today, so the dialog opens one form per member. A real `az repos pr create`, which could link
the PRs to each other and to the work item, is open question 3.

**`BaseRefAsync` and the touched rule** are asked per member. Their agreement with piece 2 is
tested from both sides.

Refused with a clear error on a multi-repo project: `/git/merge`, every `/git/checkin*` route and
`/tfvc/sync`. Each belongs to a delivery mode the config already refuses, so reaching one is a bug.

Tests (`Whetstone.Tests`, filter `MultiRepo`): preflight over two members with one touched, the
prefixed diff and file reads, rebase and push choosing the right member, the 400 for a missing
`repo`, the refused routes, and the set-of-one case returning today's answers.

### 5. Prompt and skills

- `data/heartbeat-prompt.md` gains `{{REPOS_NOTE}}`. On a single-repo run it says nothing. On a
  multi-repo run it says: this workspace holds these repos, each its own git repo, all on branch
  `<branch>` except the ones it lists as read-only, which are there to be read and must not be
  changed. Run git inside a member (`git -C alpha-api ...`), never at the root, which is not a
  repo. Commit in every member you change. A member you did not change is delivered as nothing,
  so do not commit to it to "keep it in step".
- The rule "commit at the end, one ticket one commit" says "per repo you changed" where it appears.
  That is in the prompt and in the implement and refine skills, the same three places the
  attribution rule lives, and they stay in step.
- **The skills get one shared paragraph, "Several repos".** It is a pipeline rule, so it goes into
  every template and every project copy verbatim (see "A skill exists more than once" in
  `CLAUDE.md`). It is conditional ("when `{{REPOS_NOTE}}` lists more than one repo") so a
  single-repo project reads past it. It says: `<base-ref>` is per member; diff, log and test each
  member you touched; name the member in every outcome and comment.
- What order the members' PRs should merge in (an API change before the client that calls it) is
  the project's, and goes in that project's skills, never here.

### 6. Around the edges

- **`WorktreeReaper`** removes each member's worktree from its own hub, then deletes the workspace
  folder once it is empty. A member it cannot remove keeps the folder and the recorded path, as a
  single worktree does today.
- **`AnalysisRunner`**: the "Repo root" line becomes "Workspace root" with the member list, and
  the run's directory is the workspace, which it already is through `WorktreePath`.
- **`QaIsolation`** checks every member's path against the data root, not only `projectPath`.
- **`data/qa-copy.ps1`** gains a third placeholder project, `charlie`, with two members and one
  read-only member, so the PR dialog and the diff can be exercised on the QA copy. It delivers by
  pull request, because `alpha` and `bravo` merge locally, which a multi-repo project refuses.
  Each member gets a bare repo inside the data root as its `origin`, so "the base" is origin's as
  on a real pull-request project. The copy still refuses every push.
- **The workspace file.** `data/projects/<key>/workspace/` is copied into the root of every new
  workspace: a `CLAUDE.md` (or `AGENTS.md`) that maps the members for the agent. It lives in the
  project's folder because what the members are, and how they talk to each other, is the
  project's.
- **The notes store.** There is no repo at the root to hold `.claude/memory`, so a multi-repo
  project sets an absolute `memoryDir` in its own project folder, the same as a project that is
  this repository does. Reflection commits there. A human working from the parent folder can
  junction the Claude Code auto-memory path for that folder to the same store, so interactive
  sessions read the same notes as the fleet.
- **`docs/setup.md` and `SetupCheck`** get no new install row: nothing here needs a tool a fresh
  clone lacks. The Setup check gains the per-member rows from piece 1.

### 7. UI

- **`PrModal`** draws one section per member, touched first, with untouched members collapsed under
  "not changed" and read-only members named under it as "read-only". Each touched section has its own base check, rebase, force-push and Create PR,
  and a "Create all" button runs them in config order.
- **`DiffReviewList`** is drawn once per touched member, inside that member's section, from that
  member's own preflight. Its paths are relative to the member, as built in step 3.
- **`TicketGitActions` and `ProjectGitBar`** show each member's ahead/behind count on a multi-repo
  ticket, and today's single line on a single-repo one.
- Every new surface uses the motion layer's classes (`orbit-pick` for a member row, `orbit-swap`
  for the collapse) and passes the 390px check in `CLAUDE.md`.

### 8. `CLAUDE.md`

A short section, "A project can be several repos", beside "The base is not always origin's". It
says that the touched rule is written twice (`Get-TouchedMembers` and `TicketGitService`) and must
agree, that a file path on a multi-repo ticket starts with its member, and which tests to run.

## Analysis pins - built after the first live runs

A Classroom analysis records which code it read, in `TicketAnalysis.HeadSha` and `TreeSha`, so
the refinement gate can find an analysis of the code as it is and the board can call one stale.
On a workspace there was no HEAD to record, so the gate always went ahead with a note.

- **The pin is `AnalysisPin`.** A project of one is pinned exactly as before, to the HEAD and tree
  of the directory the analysis reads. A project of several is pinned to each repo the ticket
  changed (commits ahead of that repo's base): its commit and tree, stored as JSON in the new
  `RepoHeadsJson`. A repo the ticket left alone is not in it, so bringing it up to its base each
  phase does not make an analysis stale.
- **`HeadSha` and `TreeSha` hold fingerprints of that list** - forty hex characters, a hash of
  each repo's commit and of each repo's tree. Every existing comparison on those two fields (the
  gate, `TicketAnalysisService.IsStale`, the tree match a squash keeps) works on them unchanged.
- **A fingerprint is not a commit.** The analysis diff route and the walkthrough pass the
  per-repo commits (`repoHeads`) to `FileDiffAsync`, `FileAtAsync` and `ChangedFilesAsync`, which
  read each repo at its own pinned commit, found by the path's first segment.
- The runner, the gate and both analysis routes all ask `AnalysisPin.Of`, which replaced
  `AnalysisRunner.HeadSha` and `TreeSha`. Tests: `MultiRepoAnalysisPinTests`, against real repos.

## The Review track - phase 2, built

The first of phase 2 (open question 7). A pull request lives in one repo, but a change often does
not: the API and the screen that calls it are a pull request in each, under one story, on a branch
of the same name. It was first built as one review per pull request, with the other repos at their
bases, and that reviewed half of every such change against code that would not ship beside it -
findings asking the author for "the other pull request" that was sitting on origin, and the checks
that crossed the two marked Blocked. So a review is of the change, not of a pull request.

- **`ReviewTarget.Repos`** names the repos under review, comma separated in config order
  (`ReviewRepos`): every writable repo where `origin/<their branch>` has commits its base does not
  have, found when the ticket is filed (`TicketGitService.ReviewReposOnOriginAsync`), together with
  any the owner names (`TicketEndpoints.ReviewReposError`). Naming one is optional and never
  narrows the review; a read-only repo is refused, and a branch found nowhere and naming nothing
  is refused. Null on a project of one.
- **The workspace** (`Resolve-ReviewWorkspace` in `data/worker-repos.ps1`) finds them again each
  pass by the same rule (`Test-ReviewBranchHasWork`; the two must agree), so a pull request the
  author opens in a second repo later joins the review. Each is detached at `origin/<their branch>`
  through the same review path a project of one takes, and every other repo is detached at its base
  through `Resolve-ReadOnlyWorktree`. It is named after the branch (`review-<branch>`) and reused
  across passes, set up once like any workspace. A changed repo - theirs or a neighbour - stops the
  next pass, and the run that changed it is reported per repo on the ticket.
- **The worker records what it checked out** before the agent starts (`Set-ReviewHeads`,
  `PUT /api/tickets/{id}/review/heads`): the repos and `dir@sha` per repo into `ReviewedAtSha` and
  `HeadSha`, which then hold one commit per repo the way `QaItem.VerifiedOn` does. A run that cannot
  record them does not start; `set_reviewed_commit` is not called on a review of several.
- **The prompt's Repos note** marks each repo under review with its commit, says when several are
  reviewed together, and says the rest are context; the review-pr skill has a section of its own
  after "Several repos", since that one is about building.
- **A comment says which repo it is about** (`ReviewComment.Repo`), from `repo` or the folder its
  path starts with (`TicketService.ReviewCommentRepoError`), and its path is relative to that repo,
  because it is read in that repo's pull request. A file that names neither on a review of several
  is refused rather than guessed. A comment with no file is about the whole change and has no repo.
  Each is anchored to its own repo's commit (`ReviewRepos.HeadOf`), so a push to one repo stales
  that repo's comments and the whole-change ones, and not the other repo's.
- **The paste** (`ReviewMarkdown`, `?repo=`) is one per pull request: that repo's comments and the
  whole-change ones, its commit, and a line naming the other repos reviewed with it.
- **The board** shows a review its repos under review (`GitEndpoints.OnlyTheReviewedRepo`) and
  refuses a checkout or base check naming another; the row's checkout offers each, and the
  new-ticket form asks only when the owner wants to name one.

## Refused in phase 1

Each refusal names itself where it fires, so nothing is silently skipped.

| What | Why not yet | Where it is refused |
|---|---|---|
| A slice's walk-through | It runs on the base with no branch; a workspace of bases is `Resolve-ReadOnlyWorktree` per repo plus setup, not designed yet | the worker's workspace (`Resolve-Workspace`) - nothing upstream, so such a ticket blocks with the reason |
| Steward | Its checks read one worktree and one base (`StewardService`, `TicketGitService.Steward`) | the mode reads as `off` |
| Worker hosts | The branch round trip and the project kit are one repo each | a `Host` claim skips the project |
| `mergeInsteadOfPr` | A local merge across members is not atomic: one could land and another refuse | config (piece 1) |
| TFVC | Out of scope | config (piece 1) |

## Order of work

Each step is its own commit, and steps 1 to 4 change nothing for an existing project:

1. Config, refusals and Setup check rows + tests (piece 1) - done. *As built:* the refusals of
   the Review track, the steward and worker hosts landed here too, since each is one line on the
   config. So did a temporary one: a well-formed project of several repos is passed over by every
   claim (`RepoLayout.NotYetRunnable`) until step 4 teaches the worker to run it, because until
   then a claim would run in its `projectPath`. Step 4 removed it.
2. Member loop + `worker-repos.tests.ps1`, and the two-member cases in `worker-base.tests.ps1`
   (piece 2) - done. *As built:* `Resolve-Worktree` gained `-WorktreeName` and `-MayCreate` as
   well as `-NoSetup`, and its branch naming moved into `Get-TicketBranchName` so the workspace
   names the branch the same way. Every repo's origin is fetched at the start of each phase,
   so "brought up to its base" means the base as it is now. Each parallel setup job logs through
   the information stream, because anything written to output inside `Invoke-SetupCommand` would
   land in the result it returns. `worker.ps1` does not dot-source `worker-repos.ps1` yet; step 4
   wires it in.
3. Board side: claim, per-member routes, prefixed paths + tests (piece 4) - done. *As built:*
   which repo a call means is `TicketGitService.TargetOf` (`TicketGitService.Repos.cs`), and the
   service methods take it as a trailing `member`. A path is prefixed with its repo only where it
   stands on its own (`ChangedFilesAsync`, `FileDiffAsync`, `FileAtAsync`). Inside one repo's
   preflight it stays relative to that repo, so the dialog's open-in-editor root keeps working as
   it is. `GET /git/pr` keeps its top-level `preflight` and `suggestedDescription` (the first
   touched repo's) beside the new `repos` list, so today's dialog reads it unchanged. The touched
   rule is `TouchedAsync`, and `MultiRepoGitTests` repeats `worker-repos.tests.ps1`'s cases
   against it. An analysis pins one commit, which is in one repo only, so an analysis across
   several repos needs a commit per repo - built afterwards, see "Analysis pins" below.
4. Worker wiring (piece 3) - done. *As built:* a project of one still calls `Resolve-Worktree`
   directly, exactly as before. The hand-off steps moved into `Invoke-HandOffNets`, whose
   parameters take the names of the script variables they read, so a project of one runs them
   on the very same values. A project of several runs them once per writable repo, each comment
   starting with the repo's name. The second repo whose rebase conflicts says another repo already
   sent the ticket back, rather than blaming refinement. A read-only repo with changes is reported
   on the run that made them. The prompt's base-ref line now takes its backticks from the worker,
   and `{{REPOS_NOTE}}` (`Format-ReposNote`) is appended to the end of that line, so on a project
   of one the prompt is unchanged. The workspace files of piece 6 landed here too
   (`Copy-WorkspaceFiles`), since the conventions file at the workspace root comes from them.
   **From this step on, a project of several repos is claimed.** That includes the live fleet once
   the app is restarted onto it, ahead of the reaper (step 5) and the skills (step 7). Until
   step 5, a multi-repo ticket's worktrees are not reaped when it reaches Done: the reaper asks the
   parent folder, which is not a repo, and keeps the workspace.
5. Reaper, analysis, QaIsolation, the QA copy's placeholder project (piece 6) - done. *As built:*
   the reaper asks every repo for changes before it removes any, so one dirty repo keeps the
   whole workspace instead of whatever came after it in the list. Files left at the workspace
   root, outside every repo, go with the folder and are named in the log. The analysis is told
   it reads a workspace, with each repo's base, `git -C <repo>` for its reading, and files named
   with their repo first. On a project of one its prompt is the same text as before. The
   analysis's commit pin degrades rather than breaks: `HeadSha` of a workspace is null, so the
   refinement gate goes ahead with a note, and the analysis diff route falls back to the
   ticket's branch, which every writable repo has. Pinning an analysis per repo came after, below.
   `charlie` seeds a `qa/two-repos` branch with a commit in two of its repos. A QA copy refuses
   every push, so its origins only make "the base" origin's.
6. UI (piece 7), proven on the QA copy against the placeholder project - done. *As built:* the
   multi-repo dialog is its own component, `MultiRepoPrModal`, and `PrModal` is unchanged apart
   from exporting its small parts. A project of one opens exactly the dialog it always did. The
   board learns a project's repos from `/api/projects` (`repos`). A row's badge (`2/2 repos`,
   with each repo's ahead and behind in its title) comes from a new local-reads route,
   `GET /git/repos`, read once per multi-repo ticket and again when its dialog closes, not on
   every poll. Checkout runs per writable repo. `ProjectGitBar` reads each repo's own checkout.
   On the QA copy, `charlie`'s ticket on `qa/two-repos` opened with both repos ready and the
   read-only one listed as not changed. "Create all" showed the copy's refusal in each repo's
   section. A refusal body that carried no transcript first crashed the board; the copy found it
   and the dialog no longer assumes one. At 390px the page and the dialog have no sideways
   scroll, and the git bar wraps repo by repo.
7. Prompt, skill templates, every project's skill copies, `CLAUDE.md` (pieces 5 and 8) - done.
   *As built:* the "Several repos" section sits just above "Ticket state" in the five worker-phase
   templates and in every project's copy of them, word for word. The steward's template does not
   get it: the steward is off for a project of several. Implement's commit step, refine's "one
   ticket, one commit" and its final check, and the prompt's "Leave the worktree clean" rule
   each say how the rule works on several repos. Each project's template baseline is moved to
   the new templates as `ported`, so the Skills page does not report as drift a change every
   copy already has.
8. First live run: a ticket that touches one member, then one that touches two. Its PRs are
   created by hand from the dialog, and the untouched member is checked to have nothing pushed.

Step 8 is the only step that cannot be proven on the QA copy, which refuses agent runs by design.

## Open questions (the owner's)

All seven were answered by the owner on 2026-10-26, before anything was built. Each can still be
changed.

1. **When each member's setup runs.** Answered: every member, **in parallel**, when its worktree is
   made (piece 2). Setting up one member one after another made a ticket that only changes the API
   wait for the web client's package install as well. Setting a member up only once it is touched
   would need the agent to be able to ask for setup mid-run, and was not chosen.
2. **Should a member be able to sit out a project?** Answered: yes, with `readOnly` (pieces 1 and
   2). A read-only member is in every workspace for reading, as a detached worktree with no
   branch, and cannot be delivered.
3. **Real PRs on Azure DevOps.** Answered: the prefilled web form, one per member, as today.
   `az repos pr create`, which would make real PRs linked to each other and to the work item, is
   left for phase 2. It is a new CLI to install and sign in, so it brings a `docs/setup.md` row and
   a Setup check row with it.
4. **Merge order between members.** Answered: the board lists members in config order and says
   nothing about order. The project's skills tell the agent, and the PR description tells the
   reviewer.
5. **A ticket that touches no member.** Answered: the same as a single-repo branch with no commits
   today, with the same refinement rule. Its comment says that no repo was changed, rather than
   "the branch has no commits".
6. **A `projectPath` that is not a repo.** Answered: refused, whether or not it has repos beneath
   it (piece 1). Running the worker in the folder itself is gone for every project.
7. **Phase 2 order.** Answered: the Review track first, because reviewing colleagues' PRs in one
   member is everyday work on a project like this, then the steward, then worker hosts.

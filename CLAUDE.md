# Whetstone — house conventions

A local ticketing board and heartbeat runner. .NET 9 API + SignalR, React/Vite client in `ClientApp`.

This file is what a new session — human or worker — reads before it writes anything. Keep it to the
things that are *not* discoverable from the code in front of you.

## Build and run

- A new machine, or a new dependency: `docs/setup.md` is the install list, and the System page's
  Setup check (`Services/SetupCheck.cs`) is the same list checked live. A change that adds something
  a fresh clone would not have (a CLI, an `npm install`, a config key) adds a row to both, rather
  than failing quietly where nobody looks.
- Build with `-c Release`. `bin\Debug` is held open by the running instance.
- Restarting the app kills in-flight heartbeat workers. Verify against an isolated QA copy, started
  from a worktree with `pwsh -File data/qa-copy.ps1` (`-Stop` to stop it): this checkout's
  Release build on 5340, its Vite dev server on 5341, over a throwaway data folder with placeholder
  projects. It runs with `WHETSTONE_QA_ISOLATION=1` and refuses everything that would reach past
  that folder - heartbeat, steward, agent runs, tracker, notifications, the Claude login, docker,
  pushes - so a new route that does any of those belongs in `QaIsolation`'s table. The Vite dev
  server on 5173 proxies to the live API on 5338: reading through it is fine, changing anything is not.
- Never host the live instance (5338) as a Claude preview server. `dotnet run` holds the app, the
  heartbeat and every worker in one kill-on-close job, so when the app reaps that session's preview,
  the whole fleet dies silently mid-run. Relaunch it with `explorer.exe <repo>\Start-Whetstone.bat`,
  which no session owns. To do that without killing anything, the header's menu beside the
  pending-stop button has *Stop, restart Whetstone, resume* (`POST /api/heartbeat/restart-after-drain`):
  a pending stop, then `data/restart-board.ps1` - launched through explorer for the same reason -
  waits for the drain, restarts the board through the .bat and starts the heartbeat again. The two
  hand off through `data/board.restart` (`BoardRestart`); its log is `data/logs/restart-board.log`.
  An interactive session may run *Stop, restart Whetstone, resume* itself whenever a change it
  merged needs the board restarted to take effect - it drains, kills nothing, and resumes the
  heartbeat. Ask the owner first only when there is a real reason to: a run you know should not be
  cut short by the pause, or a restart that would land something not yet meant to go live. A worker
  is never this session: the fleet's rule for the board it runs on stands.
  On a Mac the launcher is `Start-Whetstone.command` (`open` it, or double-click it in Finder, which
  hands it to Terminal), and the restart script is started under `nohup` rather than explorer.
- Editing `ClientApp/tailwind.config.js` needs a Vite restart; a reload silently serves the old CSS.
- The fleet runs on PowerShell 7 (`pwsh`) only, on Windows and macOS, and a worker host may also
  be Linux (WSL's Ubuntu, `docs/worker-host-setup.md`); 5.1 is not a fallback
  (`PowerShellHost`, `Get-PsHost`). Linux is in addition to the others, never instead: worker-host
  code splits Windows from not-Windows, so a change made for a Mac reaches Linux, and is tested there
  by running the `data/*.tests.ps1` suites under the distro's `pwsh`. `.ps1` files under `data/` still stay pure ASCII: a TFVC repo's
  own hook and an older runner supervisor may still start one on 5.1, which parses them as cp1252.
- Classroom walkthroughs are voiced by Kokoro under Node from `data/narrator/`. Run `npm install` there
  once per machine (its first run also downloads the ~90MB voice model); without it a walkthrough is
  still written but plays as captions only, and says so. A deck is voiced as it is written only on a
  project whose `narration` is `always`; by default (`onDemand`) it is voiced when someone presses
  Generate in the Classroom (`WalkthroughVoicing`). "Not set up" and "not generated yet" are two notices.

## Whetstone knows no project

This repository is the platform. It runs any project it is pointed at and names none of them: not
in code, not in a comment, not in a test fixture, not in this file. Everything that is true of only
one project lives in that project's folder, `data/projects/<key>/`, which is gitignored here and is
its own nested git repo with its own remote:

| What is specific | Where it goes |
|---|---|
| What a worker is told to do in each phase | `data/projects/<key>/skills/<phase>/skill.md` |
| Paths, ports, tracker, credentials, stack commands | `project.json` / `project.defaults.json` there |
| A command only that repo makes dangerous | `data/projects/<key>/guard.ps1`, tested by a `guard.tests.ps1` beside it |
| How the narrator says its product names and key prefix | `data/projects/<key>/pronounce.json` |
| A rebase conflict that repo's tooling makes mechanical (two branches taking the same migration number) | `data/projects/<key>/rebase-resolve.ps1`, handed each stopped step of the board's rebase and of the heartbeat's start and hand-off rebases (`Update-BranchFromBase`); it resolves and stages, or declines and the rebase aborts as before. What it stages must not change what the change does - the owner's clearances ride over it |

If a rule cannot be written without naming a repo, a script in it, or one of its hosts, it is not a
rule for this repository. When the shared code needs an example, it uses a placeholder: `PROJ-123`
for a tracker key, `alpha` and `bravo` for project keys in tests, `app-` for a stack's containers.
An incident that explains why something exists is told without the ticket's key - the lesson is
the platform's, the ticket is the project's.

The check before a commit:

```bash
git grep -niE '<each project key and display name on this machine>' -- . ':!wwwroot'
```

The one exception is a project that *is* this repository, pointed at its own fleet. Its display name
is this repository's name and matches every file, so the check greps it by its key alone. Everything
about it still lives in its folder - including the rules a worker on it needs most: never stop,
start, signal or write to the live board and the checkout it runs from, and prove a change on the QA
copy instead.

## The fleet never leaves this machine

Whetstone is local end to end, and every agent it runs is confined to that: a git worktree, the
docker stack, a database on `localhost`. Nothing in the pipeline may touch production, UAT, staging,
shared dev or CI — in either direction, reads included.

This is not a preference a ticket can override. It is the one rule that outranks a ticket's master
notes, and it is written in three places that have to stay in step:

| Layer | Where | What it does |
|---|---|---|
| The rule | `data/heartbeat-prompt.md`, first of the HARD RULES | Binds every provider, every phase |
| The routing | every `skill.md` — the shared "Local only" section, plus that phase's own part of it | Says what to build *instead* |
| The wall | `data/worker-guard.ps1`, a `PreToolUse` hook wired in `providers.ps1` | Denies the obvious commands outright |
| A project's own bricks | `data/projects/<key>/guard.ps1`, dot-sourced last by the wall | Denies what only that repo makes dangerous |

**The guard is a backstop, not the rule.** It is claude-only — codex has no hook system and gemini's
is not equivalent — and all three providers run with approvals switched off (`bypassPermissions`,
`--dangerously-bypass-approvals-and-sandbox`, `--approval-mode yolo`), so on two of the three the
prompt is the entire enforcement. Widening the guard does not close that gap; only the prompt reaches
there.

**A worker host is the one exception, and it is one address wide.** A second machine running this
board's workers (see "Worker hosts" below) reaches the board host's API and nothing else on it. The
prompt says so beside the rule. The guard allows that host and port exactly, named by
`WHETSTONE_BOARD_HOST`, which `worker.ps1` sets only on a worker host, and denies the same host on
any other port. The branch round trip is not a second exception: it is `worker.ps1`'s own git,
outside the agent's session, into the board host's repo, and never to origin.

**Intake is the other exception, and it is one queue wide** (`docs/intake-plan.md`). The board may
read one queue in a project's own cloud account - the outbox the project's half fills with its error
tracker's issues and its alarms - and file each report as a ticket. The board, never an agent: the
poller is board code (`IntakePoller`), no worker, steward or MCP tool reaches the queue, the tracker
or the cloud console, and nothing an agent is given carries the credential, which lives only in the
machine-local `project.json`. The credential can receive, delete and read the attributes of that one
queue; the board calls no tracker API, follows no link in a report, and writes nothing in the
project's account but the deletes that acknowledge a message. The worker guard and
`data/heartbeat-prompt.md` do not change: their rule is about agents, and it still holds. A QA copy
never reads a real queue (`QaIsolation`); intake's tests and the copy use the stand-in transport.

**A prototype is the third, and it is the project's host list wide.** The board photographs a
ticket's design for the fleet (`prototypeCapture` in the machine-local `project.json`): the links a
ticket carries, as each first loads (`PrototypeCaptureService`), and the screens a phase asks for by
what they show (`request_prototype_screens`, `PrototypeScreenService`). A screen is found by an
agent, the one agent in the pipeline that leaves this machine, and it is the board's, not a
worker's: launched by the board, on claude only, with no built-in tool at all (`--tools ""` - no
shell, no editor, no Read), no ticket tools and no ticket text, only a browser whose navigation
`data/capture-guard.ps1` holds to the listed `hosts` and which the browser's own origin list holds
to those plus `requestOrigins` (what the pages call and the agent never opens: fonts, and the
backend a demo login signs in through). It starts at `home` and is told the owner's `guide` - which demo login
shows what. A worker still opens nothing off the machine and asks; the prompt's rule is unchanged,
and so is the worker guard.

The same host list is the whole permission for the second thing the board reads there: the
prototype's own front-end code (`read_prototype_source`, `PrototypeSourceService`), for the screen a
run cannot reach because it appears only after a step that writes. No agent fetches it. The board
does, from `home`: plain GETs, no cookies, no credentials, a redirect followed only to a listed
host, the scripts the page names and the chunks they import on the listed `hosts` only (not
`requestOrigins`, which are what the pages call), capped in files, bytes and time, and kept under
`prototype-source/<key>/` until the page names other entry scripts. A worker is handed search
results - each hit's code as text - never a path or the bundle. Code is structure and copy, not
looks: it is the fallback after screenshots, never in place of them. A public bundle carries the
prototype's public client keys (an analytics id, a backend's anon key), so a worker will see them;
it cannot use them, because nothing it runs reaches the prototype's backend - the worker guard
keeps it local, and the prompt's rule is unchanged. A QA copy reads no real prototype: its
transport is a stand-in served from `prototype-standin/<host>/` in its own data folder.

Changing the capture guard? Run its tests:

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File data/capture-guard.tests.ps1
```

Changing the guard? Run its tests. They encode the commands a fleet legitimately runs every day —
`docker compose down`, `sqlcmd -S localhost,1433`, a single-label docker host in a connection
string — and a false positive here stops every worker at once:

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File data/worker-guard.tests.ps1
```

**A project's rules ride on the shared ones and can only narrow them.** `providers.ps1` starts the
guard with `-Project <key>`, and `guard.ps1` in that project's folder is dot-sourced after every
shared rule has cleared the command - so it can refuse what would otherwise pass and can never
allow what the wall denies. Started without `-Project`, the guard applies every project's file: told
nothing about who it is working for, it takes the strictest reading. A file that will not load
denies the call. It is handed the browser's target (`$url`) as well as the command (`$c`), and - for
a project that sets `guardEdits: true` - the file an edit tool is about to write (`$path`); the edit
tools reach the guard only for those projects, because every call through it starts a PowerShell.
Changing one? Run the `guard.tests.ps1` beside it, which drives the real guard the way that
project's workers do.

**TFVC has one writer, and it is the human.** Where a project's source control is TFVC
(`repoType: tfvc`), the fleet works in the git mirror that shares its working tree, and the human checks in from Visual Studio. The rule
lives in `data/tfvc-guard.ps1`: `worker-guard.ps1` dot-sources it for workers, and a TFVC repo's own
`.claude/settings.json` can run it as a hook for interactive sessions — the one hook that reaches a
human's session, and it names the script by absolute path, so moving or renaming it disarms that
hook without a sound. It denies local verbs too (`tf add`, `undo`, `get`, `checkout`): the
server is already out of reach, and what they would rewrite is the human's pending changes. The
tests above cover both callers.

**A ticket asking for production work is planned, not blocked.** The action belongs to a human; the
pipeline's job is the investigation plus a locally-proven artifact — the exact statements, a rollback,
a verification query, committed to the branch, with a runbook comment telling the human what to run
and what they should see. That routing is why the rule does not simply deadlock such a ticket, and it
is the half most likely to be dropped by whoever next rewrites the rule shorter.

## "The base" is not always origin's

A ticket's branch is forked from, rebased onto and squashed against one ref, and which ref depends
on how the project delivers. By pull request: `origin/<base>`, because the local ref is only as
fresh as the human's last pull. With `mergeInsteadOfPr`: the **local** `<base>`, because that is
where the board merges every finished ticket and nothing pushes it - on a project where a push is
a production deploy, local `main` can sit dozens of commits ahead of origin.

The rule is written twice and the two must agree: `Resolve-BaseRef` in `data/worker.ps1` (the
fork, the hand-off rebase, the squash net) and `BaseRefAsync` in `Services/TicketGitService.cs`
(the diff a person reviews, the board's rebase). Workers are not left to work it out - the prompt
names it as `{{BASE_REF}}` and the skills say `<base-ref>`. A skill that spells out `origin/<base>`
or bare `<base>` in a git command has reintroduced the bug for one kind of project or the other.

**On a project with slice branches the base is the ticket's, not the project's**
(`docs/slice-branches.md`, `ProjectConfig.SliceBranchesOn`: `mergeInsteadOfPr`, one git repo). A ticket of an open slice is
based on that slice's branch, `slice/<NN>-<name>`, which is local only; any other ticket on the
project's base. Both functions above are handed that branch rather than finding it: the claim
carries it (`baseBranch`, read by `Resolve-TicketBase`) and the board asks `SliceBranches.BaseFor`.
A place that reads `baseBranch` straight off the project for a ticket's git is wrong on such a
project, however right it is on every other.

**Any ticket can also have a base of its own** (`Ticket.BaseBranch`), on any project: a feature
built on a long-lived branch, whose tickets fork from it and open their pull requests into it
while the project's other tickets stay on its base. The owner sets it when filing, or from the
drawer until the ticket has a branch, and never after - no tool writes it. The order is written
once, in `SliceBranches.ForTicketAsync`: the ticket's own, else its open slice's, else the
project's - and the claim and `TicketGitService.ForTicketAsync` both ask it, so the rule above
is the same rule. By pull request the branch has to be on origin in every writable repo: filing
refuses one that is not (`TicketBaseProblemAsync`), and so does the claim (`Test-TicketBaseOnOrigin`).
The project's own Base Branch setting writes the committed `project.defaults.json` and moves every
ticket, so it is not the way to put one feature on its branch.

By pull request, such a ticket can also skip its pull request where the owner allows it
(`mergeIntoFeatureBranches`, `MergeIntoFeatureBaseAsync`): merged into `origin/<feature>` in every
repo it touched, or none if one conflicts, and **pushed**. That is the one merge the board pushes,
because the next ticket of the feature forks from origin's copy; a merge left local would be
invisible to it. Never for a ticket on the project's base, and never under PR review.
Because no pull request reads such a ticket, nothing reads the feature's tickets together until the
feature's own pull request into the base: the merge of the feature's last open ticket files a
peer-review ticket over the whole branch, queued at NeedsPeerReview (`FeatureReview`,
`docs/feature-review-plan.md`), so it has run before the owner raises that pull request - and
queues the feature's report beside it: a slice's unit report pointed at the branch, ruled against
the tracker item the branch is named for, with the feature's code a range per repo (`UnitReport.Feature`).

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File data/worker-base.tests.ps1
```

## A branch under PR review is not rewritten

Before anyone has reviewed a pull request, a ticket's branch is one commit per repo, squashed and
rebased freely. Once someone has commented on it, rewriting what they read loses their threads and
makes every push a force push, so a ticket can be **under PR review** (`Ticket.ReviewedOn`, the
commits the reviewer last saw, `dir@sha` like `QaItem.VerifiedOn`). Then the reviewed commits stay,
each round is one commit on top, a bounce inside the round amends that commit, and nothing rebases -
the hand-off only asks whether the branch still merges and says so if not. It is turned on by the
owner from the drawer (`PUT /api/tickets/{id}/under-review`, no tool behind it) or by a run
classifying its send-back as `PrReview`, which records the build that was sent back; Done or a
merge ends it. Not the review track's `ReviewTarget`, which is someone else's branch read here.

Every place that squashes or rebases has to ask first: the worker's nets and start rebase
(`Compress-ReviewRound`, `Test-ReviewBranchMerges` in `data/worker.ps1`), the board's rebase and
force-push routes (`RefuseRewriteUnderReview`), and the implement and refine skills' **Under PR
review** section, which is a pipeline rule in every copy. A new rewrite of a ticket's branch that
does not ask is how the reviewer's threads get lost.

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File data/worker-review.tests.ps1
```

```bash
dotnet test Whetstone.Tests -c Release --filter "FullyQualifiedName~UnderReview"
```

A slice's **catch-up** ticket (`Ticket.CatchUpFrom`, docs/slice-branches.md) is the other branch
nothing rewrites: its work is one real merge commit of another branch into its slice, which a
squash or a rebase would flatten into a plain one. The same places ask - the worker's nets
(`Test-CatchUpBranch`), the board's rebase (which merges the slice in instead) and force push
(`RefuseRewriteCatchUp`), and every skill's **A slice's catch-up** section, a pipeline rule.

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File data/worker-catchup.tests.ps1
```

## A project can be several repos

A project's `projectPath` is either a git repo or, with `repos`, a folder of repos side by side that
is not one itself (`docs/multi-repo-plan.md`). Anything that does git for a project loops over
`ProjectConfig.Repos`, which is a set of one for a project without `repos` - so the single repo is
the same code run once, never a second path. A path that is not a repo and has no `repos` is
refused, not run in.

A ticket's branch has the same name in every writable repo, and its worktree is a workspace folder
laid out like `projectPath`, one worktree per repo. A repo is in the ticket only once it is
**touched**: commits ahead of its own base ref, or uncommitted changes. That rule is written twice,
and the two must agree, the same way the base ref is: `Get-TouchedMembers` in
`data/worker-repos.ps1` (what is squashed, rebased and delivered) and `TouchedAsync` in
`Services/TicketGitService.Repos.cs` (what a person is shown). A `readOnly` repo is never touched.

A path that stands on its own - one a model wrote, or one listed across the ticket - starts with
its repo's folder on a project of several (`alpha-api/src/Foo.cs`). A path inside one repo's own
answer, like its preflight, is relative to that repo - and so is a review comment's, because a
review is of one repo (`ReviewTarget.Repo`) and its comments are read in that repo's pull request.

The prompt says which repos a run has through `{{REPOS_NOTE}}`, which is empty on a project of one.
The skills' "Several repos" section is conditional on it, and it is a pipeline rule: it goes into
every template and every project's copy, word for word.

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File data/worker-repos.tests.ps1
```

```bash
dotnet test Whetstone.Tests -c Release --filter "FullyQualifiedName~MultiRepo"
```

## The look is a system, not a per-page decision

Nothing in the client picks its own colours, corners, faces or timings. Three files hold all of it,
and a new page's job is to *name* what it is rather than describe how it should look:

| What | Where | What a page does |
|---|---|---|
| Colour, tier, corner shape | `src/theme/` + `src/components/orbit.ts` | `tierToken(phase, kind)`, `chamfer(r)` — never a literal hex or radius |
| Tailwind class names | `ClientApp/tailwind.config.js` | `bg-gray-900`, `border-hair` — already pointed at the theme |
| Motion | the motion layer at the top of `src/index.css` | add `orbit-pick` / `orbit-tap` / `orbit-flank` / `orbit-swap` / `orbit-veil` / `orbit-pop` |

### Motion: name the behaviour, do not hand-roll the transition

Every interactive surface answers the pointer, and it answers the same way everywhere. That is a
class, not a habit:

- **`orbit-pick`** — one item in a list of things you can choose (a ticket row, a queue entry, a
  file in a diff). Nudges toward whatever it is about to open; does not grow. Mark the current one
  with `aria-current="true"` and it stays put — the same attribute a screen reader needs, so the
  two can never disagree. `pick-lift` for a list that runs across the page rather than down it.
- **`orbit-tap`** — a control rather than a choice: a toggle, a chip, a small button. Lifts.
- **`orbit-primary`** — the one filled amber action on a page.
- **`orbit-flank`** — on the *grid container* whose side column opens and shuts. The width lives in
  `grid-template-columns`, so that is the only property that can carry the animation; both
  templates need the same number of tracks or the browser cannot interpolate them.
- **`orbit-swap`** — content replacing other content in the same slot. Give it a React `key` that
  changes with the state, or React reconciles the two into one element and the animation never
  re-runs.
- **`orbit-veil`** — anything that opens over the page: a dialog, a form, a lightbox. Goes on the
  fixed container, with `data-fx` from `useVeil(onClose)`; every direct child that is not the
  dimming sheet rises, and that sheet must be marked `orbit-dim` when it is a child rather than the
  container's own background. An exit only exists if the overlay outlives its own dismissal, which
  is what the hook's timer buys — so an overlay that stays mounted while hidden has to become a
  component rendered only while open, or it re-opens already faded out.
- **`orbit-pop`** — an anchored panel: a menu, a suggestion list, a filter's bands. `data-fx` from
  `usePop(open)`, which keeps the panel mounted a little past its own close so none of the existing
  ways of closing it need intercepting. `data-side` names where it sits relative to its control
  (`above` / `left` / `right`; below is the default) so it arrives from the edge it hangs off — a
  panel that flips when there is no room below must set it from the same state that flipped it. A
  list whose open-ness *is* its contents also wants `useHeld`, or it spends its exit empty.
- **`orbit-spot`** — a part of a picture that a narration is pointing at: a stop on a diagram, a
  quoted line, a card, a range of code. `data-spot` says where it stands in the telling: `lit` (now),
  `seen` (already), `dim` (not yet), `off` (not appeared). A lit shape on a dark canvas glows; add
  `spot-flat` to a picture, paragraph or code line, where a glow would blur the thing pointed at.
  First used by the Classroom walkthrough; `UserFlow` takes a `spot` prop that applies it per stop.
- **`orbit-pan`** — a camera move on a picture: a screenshot zooming to the row that proves the point.
  Its own, slower speed (`--w-dur-pan`), because the eye follows it rather than the hand causing it.
- **`orbit-morph`** — a part of a narrated picture moving to where it now belongs: a box sliding to
  make room, re-colouring from unchanged to new. The page only sets where each part should be
  (`transform`, `width`, `height`, colours); `data-morph="enter"` / `"exit"` cover a part arriving and
  one kept mounted while it leaves. Its own speed, `--w-dur-morph`. The Classroom walkthrough's
  `picture` scene (`WalkthroughPicture.tsx`) is its first user: the deck says what is on screen at
  each beat, by id, and the move is worked out from the difference - so a new kind of explanation
  needs a new picture, never a new scene kind.
- **`orbit-row`** — the board's own row shell, which additionally carries its tier's skin.

Durations and travel are `--w-dur-1/2/3` (plus `--w-dur-pan` for `orbit-pan` and `--w-dur-morph` for `orbit-morph`) and `--w-nudge`; the curve for anything that *moves* is
`--w-ease`. Reduced motion is handled once, in the layer, for every class above.

**The check before you commit a new surface:** does every hovering, opening, or swapping thing on it
carry one of these classes? If you typed `transition-` or `duration-` into a `className`, you have
almost certainly re-implemented one of them slightly differently — that is how the app drifted into
five spellings of the same 150ms fade. `transition-colors` on a bare text or icon colour change is
the one fair exception.

### The phone view is the same components, arranged for a thumb

The client is also read on a phone, over a private network address that proxies to 5338. There is
no second UI: a page folds to one column below one width, `NARROW_PX` in `src/hooks/useNarrow.ts`,
which is Tailwind's `sm`. Say it in a class where a class can reach (`max-sm:`, `sm:`); ask
`useNarrow()` where the layout is an inline style, which is most of the board.

Two things a new surface gets wrong on a phone without ever looking wrong at a desk: anything that
only appears on hover (there is no hover - show it, or leave it to the drawer), and a `flex-1`
input or text run with no `min-w-0`, which refuses to shrink and scrolls the whole page sideways.
The check is the page at 390px wide with `document.documentElement.scrollWidth` equal to the
viewport's.

## A skill exists more than once. Change all of it.

`data/skill-templates/<phase>/skill.md` is the template; `data/projects/<project>/skills/<phase>/skill.md`
is what a worker on that project actually reads. The scaffolder only ever does `CopyIfMissing`, so a
project's copy is written once and never updated again — **editing the template changes nothing for
any project that already exists.**

How many projects have copies is a fact about this machine, not about this repository - take it
from the `ls` below. The one that gets missed is a project absent from `heartbeatProjects`: nothing
the fleet runs on a schedule ever reads its copies, and a rule left stale there stays invisible
until somebody points a run at it.

Each project folder is its own git repo, so a change that goes everywhere is one commit here and
one more in every project folder it touched.

So a change to a skill is a change to a *set* of files. Before you edit one, list them:

```bash
ls data/skill-templates/*/skill.md data/projects/*/skills/*/skill.md
```

Then decide, per project copy, which of three things this change is:

- **A pipeline rule** — anything about phases, hand-offs, MCP tools, what an outcome claims. It goes
  everywhere, verbatim. This is most changes.
- **A rule with a local example** — the same rule, worth grounding in what this project's notes store
  or history already knows. Port it, then add the local detail.
- **Genuinely project-specific** — a compose command, a credential, a CI quirk. Template gets the
  general shape; only that project's copy gets the specifics.

**Check for drift in the other direction too.** A fix written into one project's copy is a fix the
template never got, and the next project inherits the bug. It has happened the other way round as
well: a commit that expired a stale QA pass - written because a regression shipped under a green
checklist - landed in the template and in nothing else, so the project the incident came from kept
running the superseded heuristic for two days. To find that class of gap, read the difference:

```bash
diff data/skill-templates/qa-test/skill.md data/projects/<key>/skills/qa-test/skill.md
```

What is left should be only what is genuinely that project's: its compose commands, its ports, its
local examples. A pipeline rule on one side and not the other is drift, whichever side it is on.

**Other people's projects get the same change through the Skills page.** Whoever pulls a template
change has project copies this repository never sees, so each copy records the template text it was
last in step with - its baseline - in `data/projects/<key>/template-base/` (`SkillDriftService`).
When a template no longer matches a copy's baseline, the Skills tab shows a count, and the page shows
the template's own diff since then, the commits that made it, and a three-way merge into the copy
when it is clean. That is by text, not by date, on purpose: a pull stamps every template "now", and
a local edit would make a stale copy look current. It also makes a template commit's message
something the people porting it read - say what the change is for, and which of the three kinds
above it is.

## A project can have a steward, and its limits are code

A steward stands in for a ticket's owner between worker runs: it files the next tickets from the slices
the owner agreed, answers blocked tickets from decisions already made, reviews and merges finished
work, and asks the owner only what is the owner's. It is per project, off unless its owner switches
it on, and it is the one thing in the pipeline that moves a ticket to Done without a person.

That last sentence used to be false by design, and the comments that said "only a human signs a
ticket off" were the design. What replaced it is narrower than it sounds, and every part of the
narrowing is enforced in `StewardService`, not asked for in a prompt:

| The limit | Where |
|---|---|
| The mode - `off`, `propose` (says what it would do), `manage` (never merges), `full` | `stewardMode` in the project's machine-local `project.json`; set only from the Steward page. No tool changes it |
| Full means merging only into a branch the board owns | `ProjectConfig.StewardMode`: a slice project's tickets into the slice or the local base; a feature-branch project's into their feature, pushed by the board as the owner's press is (`MergeFeatureTicketAsync`). In manage a feature ticket is marked ready for the owner's merge instead (`ReadyForOwnerAsync`). The pull request into the base is never the steward's |
| A feature-branch steward touches only a feature's tickets | `ProjectConfig.StewardCovers`, asked by `TicketOfAsync` for every verb and by the status: a ticket on the base, or under PR review, is refused `not-yours` and wakes no run |
| A change needs a run, and one run at a time | the `steward:<key>` lease, taken by `steward_begin` |
| Tickets only against a slice its owner agreed | the spec's status line, read from git **as committed** - nothing a steward can run commits one. The owner can, from the Steward page: a REST route with no tool behind it, that makes the same commit |
| A slice is released when its owner says so | `StewardUnit.ReleasedAt`, set by a REST route with no tool behind it, and refused while an outcome is not done or a note that is something to do is not ticked off. The same press is the merge of the slice's branch into the local base, which the board makes and never pushes |
| What a merge must prove, and may never carry | shared flags + the project's `steward-flags.ps1` + its `mergeChecks`, all inside `MergeAsync` |
| A review gate the owner put a ticket on by hand is the owner's | `steward_approve` and `steward_send_back` pass a plan or a build only where a hand-off stopped it; the last move onto the gate being a person's refuses both (`OwnerPlacedAsync`). A declined expansion item is deleted from the ticket's plan, and every approval is a `Call` on the owner's record |
| A ticket that needs no work is closed, never deleted | `steward_close_not_needed` (`CloseNotNeededAsync`): full mode only, never a ticket the owner filed, never one with commits or a run on it, `limits.closedPerDay` a day. It closes with a `Ticket.Resolution` (not a bug, already fixed, a duplicate, not needed) through `TicketService.CloseUnneededAsync`, the owner's drawer route too - because a delete cascades the ticket's transitions and runs away, and a bug filed and thrown away would vanish from `mart_bugs_by_origin` |
| A wait it lifts is only the board's own, and only to undo a deadlock | `steward_put_found_first` (`PutFoundFirstAsync`) switches off one `FoundOn` hold - a found ticket waiting for its finder - and only while that finder is at NeedsReview with a merge check failed on the record, so each would wait on the other. Switched off, not deleted, as the drawer's "put it first" does; a wait a person or the tracker made is out of its reach |
| What it asks, it cannot answer | answering a question is a REST route with no tool behind it. It can withdraw one nothing hangs on any more (`steward_withdraw_question`), which decides nothing and leaves the register alone; asking for it back is a REST route with no tool behind it, and an answer stands over a withdrawal |
| A flag that is the owner's stops every merge until the owner clears it | `StewardClearance`, set by a REST route with no tool behind it, for one flag on one ticket's change as it stands - a rework lets it lapse, except that a flag which says what it is about - its own `about` (a project's flag script can send one: the packages and versions, say), or the diff of the files it names - is cleared for that and holds while it is the same; a rebase whose only conflicts the project's resolver settled is not rework, and carries it (`CarryClearancesAsync`, recorded as a call). A merge answers `behind` before it raises any flag, so the owner is asked about the tip that merges. An answer to a question is prose and lifts nothing |
| What it notes for a release, it cannot clear | ticking a note off, or re-sorting it, is a REST route with no tool behind it |
| What only the owner can do, it can put on their list and never take off | the owner's to-do list (`OwnerTask`, docs/owner-todo-plan.md): workers and stewards find, add, append and suggest through `owner_todo_*`, shown on both doors; done, drop, wait and reopen are REST routes with no tool behind them. A `config` or `action` release note is one of its items, holding that release - or, said to be for after the deploy, linked to it and holding nothing |
| What is decided, and whether it still is | the register (`StewardDecision`, docs/slice-branches.md section 6). Recording, replacing and withdrawing are REST routes with no tool behind them; `steward_decisions` only reads. A replacing is stored on the newer decision only, and a number is the project's for good. A decision is one slice's or a convention - on a feature-branch project one feature's (`StewardDecision.Feature`, from the ticket a question was asked about) or a convention - a slice's retire when it is released and a feature's once none of its tickets is open (both derived, never written), and only the owner promotes one into the conventions file |
| A slice holds only its own project's work | `SliceBoundary`: no dependency, link or move crosses an open slice's edge; `steward_status` lists `stalled` slices (docs/slice-branches.md, section 8). A spec's words are the template's and the skill's: no check reads them |
| Ideas are the owner's; a building slice's story changes only with an answer | committing a proposed idea, and rewording a story sentence, happen only on the owner's answer to a question; `steward_draft_unit` refuses a draft no idea stands for, and a story that does not check |
| A slice's walk-through is the board's | the board files it (`Ticket.Walkthrough`, straight to NeedsQa on the slice's branch) and calls it done on a pass; the steward can do neither |

**The words are taken.** "Orchestrator" is `heartbeat.ps1` and "owner" is the human whose ticket it
is - both everywhere in this code. The stand-in is the *steward*, and a new name for it in one file
is how the next reader ends up looking for two things.

**Its tools are a second door on the one MCP server.** A worker's session connects to `/mcp` and is
never shown a steward tool; a steward's connects to `/mcp/steward` and is shown nothing else. That
is separation by absence, the same kind "there is no tool that signs a ticket off" always was. It
is not authentication - nothing on this machine is - so do not describe it as a security boundary.

**It runs in a berth of its own.** The orchestrator asks `GET /api/steward/due` each pass and
starts `data/steward.ps1` in slot 99, beside the worker slots and never counted against them.
A run is started by something happening (a ticket reached review or blocked, the owner answered,
the base moved), not by a clock, and at most once per project in five minutes. The owner can
also ask for one from the Steward page (`POST /api/steward/run`, `StewardRunner`): it wakes a
running heartbeat so the heartbeat stays the one launcher, and only while the heartbeat is stopped
does the board start `steward.ps1` itself, in the same slot - a heartbeat started later adopts it.

**A steward changes no file.** On claude that is a fact: the run is launched with no shell and no
editor (`--tools Read,Grep,Glob`) and does everything through its MCP tools. On codex and gemini it
is the prompt's rule alone - the same gap, for the same reason, as the local-only guard.

**What is one project's stays in that project's folder**, as with everything else here:

| What is specific | Where it goes |
|---|---|
| Limits, never-merged paths, merge checks, the conventions file | `steward` in `project.defaults.json` |
| Where the slices live, and how their files are spelled when not the default | `steward.slices` there, and `steward.sliceFormat` |
| What only that repo makes worth holding a merge for | `data/projects/<key>/steward-flags.ps1`, which like `guard.ps1` can only add a reason to wait |
| The order of work and the judgment behind it | `data/projects/<key>/skills/steward/skill.md` (template: `data/skill-templates/steward/skill.md`) |

**A steward comes in two shapes, and the code says which** (`scope` in its begin and status). In
**slices** where a slice's branch merges on this machine (`ProjectConfig.SliceBranchesOn`:
`mergeInsteadOfPr`, not TFVC, one repo), and on **features** where a project delivers by pull
request and lets a feature's tickets merge into the feature's branch (`StewardOnFeatures`:
`mergeIntoFeatureBranches`, git, one repo or several). Anywhere else its mode reads `off` however it
is set. A feature-branch steward works only the tickets filed on a feature (`StewardCovers`): it
passes their gates, answers their blocks, sends work back, reviews it and - in full - merges it
into its feature, and files, drafts and rebases nothing; the whole-feature review and the pull
request into the base stay the owner's. Its merge is the board's feature merge with a hook between
writing the merge commits and pushing them (`MergeIntoFeatureBaseAsync`'s `beforePush`): the
project's merge checks run on those exact commits, each in the repo it names (`StewardCheck.Repo`,
required on a project of several), and a push origin refuses as a non-fast-forward is "behind" and
merged again - the push is the lock, not `MergeGates`. That push is the one the board already
makes for the owner's press, and it is still the board's: the steward reaches git only through its
tools. What it reads of a ticket on a project of several repos spans every repo the branch has
commits in, each path named with its repo first (`TicketGitService.Steward`). Its rules are the prompt's rule 10 and the skill's **Feature
branches** section, a pipeline rule in every copy.

**Slices are the top level of a slice project: there is no plan around them** (`docs/slice-branches.md`).
A slice is numbered for good by its number alone (`Ticket.PlanUnit`, `StewardOutcome.Unit`), an
idea, a draft or an agreed spec in the `steward.slices` folder, built on `slice/<NN>-<name>` and
released into the local base. What it keeps across slices is `steward.conventions`, the owner's
file; at most `slicesInFlight` are open at once. A draft's shape is `data/slice-templates/draft.md`.
Plans, charters, past plans, a synced-in branch and the decisions import were all removed, columns
included; nothing reads a plan key, so do not bring one back for a second kind of project.

The rules that outrank that skill are `data/steward-prompt.md`. Changing what a steward may do?
The tests are the specification of the limits:

```bash
dotnet test Whetstone.Tests -c Release --filter "FullyQualifiedName~Steward"
```

## A run that is only waiting lends its berth

A run can sit for half an hour waiting on something a machine has one of - a project that allows one
whole test suite at a time makes the second wait for the first. Ending it would free the berth and
lose everything its agent knows, so it keeps the berth and the orchestrator **lends** it:
`worker.ps1` hands each run on the board host `WHETSTONE_WAIT_FILE` (`data/run/waiting-<slot>.json`),
the project's own waiting script writes `{ pid, what, since }` there while it waits, and
`Start-LentFill` (`data/heartbeat-lend.ps1`) starts one short run (`$LendableSkills`: speculate,
refine) per waiting run, in a berth number past the count. A lent run is not counted as a worker,
and when the wait ends it finishes where it is - one over the count for a few minutes, never a stop.
A marker is believed only while its process is alive and the file is fresh, so a killed waiter lends
nothing. Board host only: a worker host's runs are given no wait file. The heartbeat reads its
scripts once, so a change here needs the heartbeat restarted, not only the board.

The other side of the same queue: a merge check's commands carry `WHETSTONE_MERGE_CHECK=1`
(`MergeCheckRuns.MergeCheckVariable`), and nothing else's does, so a project's own queue can let it
go next. A ticket reaches Done only through one, and behind every worker's suite a merge once waited
long enough that the steward's run ended first, twice, and the merge was thrown away both times.

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File data/heartbeat-lend.tests.ps1
```

## Worker hosts

A board can borrow berths on a second machine on the LAN: a **worker host**, which runs workers and
hands their branches back. There is still one orchestrator, on the board host. The design is
`docs/worker-hosts-plan.md`, and setting a machine up is `docs/worker-host-setup.md`. What is not
discoverable from the code:

- **The runner pulls.** `data/runner.ps1` checks in with `/api/hosts/<name>/checkin` and gets its
  orders back in the response; nothing listens on a worker host. Like the live instance, it is never
  started from a Claude session, because whatever owns its tree can kill every worker under it.
- **A worker host follows the board host's commit by itself.** It gets work only on the exact same
  commit, and any commit here - docs included - takes it out of rotation until its runner, once
  idle, fast-forwards to it and restarts on the new code. A board history that was rewritten (a
  rebase, a reset) is followed too, the host's old commit kept as a `runner-backup/*` branch: that
  checkout is a follower and has no commits of its own. Started normally, `runner.ps1` is a small
  supervisor around the runner (`-Inner`); a change to the supervisor's own lines needs the task
  started again on that machine, which `Update-Runner.bat` there does (`data/update-runner.ps1`).
- **A slot's tens digit names the machine.** The board host's workers are 1..`MaxWorkers` (10),
  and each worker host gets a block of ten after them in config order: the first from 11, the next
  from 21. The steward is 99, outside every block, so it never interrupts that numbering. Changing
  any of it renumbers berths under runs that are out, so it is done with the fleet stopped. This is
  written twice and the two must agree: `WorkerHostConfig.FirstRemoteSlot` / `HostBlock` /
  `StewardSlot` in C# and `$StewardSlot` in `heartbeat-common.ps1`.
- **Where work goes first is read every pass, never at start.** `dispatchOrder` (worker host names
  and `@board` for this machine) and `dispatchMode` (`fill` by default, or `spread`) reach the
  orchestrator through `GET /api/hosts/dispatch`, because applying a setting by restarting it would
  kill every worker it has out. The order is its own list, not the order of `workerHosts`: that
  order numbers the berths, and reordering it renumbers them under runs that are out.
- **A run is named by its ticket lease.** `ClaimResult.RunId` is the ticket lease's own id. The
  branch accept route refuses a run whose lease has gone, and a runner kills such a run, so a run
  the orchestrator gave up on can never overwrite the next one's work.
- **What is handed back is the branch, and a stopped rebase is never committed over.** A run that
  ends mid-rebase has a detached HEAD, and a commit there moves no branch: once the hand-back sent
  that HEAD and the clone recorded it as agreed, the clone's own branch disagreed with both for
  good, and every later run there blocked as a divergence no answer could clear. So the leftover
  net, `Resolve-Worktree` and the levelling all keep a stopped operation under
  `refs/whetstone/stopped/` and abort it (`Undo-StoppedGitOperation`) - or, when the branch has
  moved since the rebase began, drop it with `rebase --quit`, because an abort moves the branch back
  to where the rebase found it and that is a rewind past every hand-back since. The board host does
  the same for a rebase a killed run left in its own worktree (`ClearStoppedRebasesAsync`, from the
  hand-back route and the steward's rebase), which `git worktree list` shows as detached, so nothing
  that looks for the branch's worktree finds it. The hand-back sends
  `refs/heads/<branch>`, and a divergence resets when the board host has had the local tip before
  (`Test-BoardHadCommit`, from the tracking ref's reflog).
- **The worker host's clone calls the board host's repo `board`.** Not `hub`, which in `worker.ps1`
  means a project's main checkout. Its local base is a mirror of the board host's, so
  `Resolve-BaseRef` stays the same on both machines.
- **A worker host's worktree path never reaches the board.** The board reads a ticket's worktree
  path as one of its own (analysis, the steward's checks, the reaper), so a worker host reports the
  branch and nothing else. Anything here that needs that branch's files makes its own detached
  worktree from the branch, as the steward's merge does for its checks (`CheckTreeAsync`), rather
  than asking a person to restore one that was never on this machine.
- **The project kit is an allowlist**: skills, `guard.ps1`, a read-only copy of the notes. Never
  `project.json`. Its missing `reflect-prompt.md` is part of what keeps reflection off a worker host.
- **A worker host's resources are its own.** Its claim takes `alpha:app-stack@bravo-host`, never the
  board host's `alpha:app-stack`. More than one at once needs both the host's `stackCopies` ("Stacks at once", once
  `qaLeases`, still read) and the
  project's `parallelStacks`, and what stack slot N means in ports is written in the project's
  folder, never here.
- **A run that needs a device is claimed only by a machine that has one.** `ios:simulator` is leased
  like any resource, but a lease is only ever waited for, and a Windows machine would wait forever:
  so a claim from a machine without the device passes the run over, before anything is taken, and
  the board says why it waits when no machine has one (docs/ios-simulator-plan.md). Which resources
  are such devices, and what counts as having one, is written twice and the two must agree:
  `MachineDevices` / `IosToolchain` (the board host, for itself) and `Get-MachineDevices` in
  `data/machine-info.ps1` (a worker host, sent on its check-in), held to the same fixtures. A freed
  simulator lease shuts down only what its run booted - on the board host `SimulatorReset`, on a
  worker host its runner - because a Mac board host is also its owner's Mac.
- **With the smart switch on, the board chooses a worker host's Claude account.** A usage limit is
  the account's, not the machine's, so the board's reading of an account already counts every
  machine spending it. A host reports who its logins are, by account id, never a folder or a token;
  each start order names the first account on the switch's list that the host has and that is
  under its limits (`ClaudeSmartSwitch.ChooseForHost`), and with none it takes no Claude phase.
  Accounts are matched by id because each machine's names are its own. Where a login's profile
  lives (`~/.claude.json` for the CLI's own, beside the credentials otherwise) is written twice and
  the two must agree: `ClaudeAccounts.ProfileOf` and `Get-ClaudeProfilePath` in `heartbeat-common.ps1`.
  So is where its token is: `.credentials.json` on Windows, and on a Mac the keychain item the CLI
  names after the config folder, falling back to that file - `ClaudeCredentialStore` and
  `Get-ClaudeKeychainService` / `Test-ClaudeLogin`. And so is whether a login still counts: one
  whose tokens have both run out is no login (`ClaudeCredentialStore.CanSignIn` /
  `Test-ClaudeCredentialsAlive`), and one a run found unable to sign in ("Failed to authenticate")
  is marked dead on that machine for an hour or until it is signed in again (`Set-ClaudeLoginDead`),
  its attempt given back and the sign-in put on the owner's to-do list - a host that kept reporting
  a dead login once cost every ticket it was given three empty runs and a block.
- **A worker host's turbo cache is the board's, through the board's API.** With a project's
  machine-local `sharedTurboCache` on, `worker.ps1` on a worker host points `TURBO_API` at
  `/api/turbo/<key>` on the board's own address (`Get-TurboRemoteEnv`), and the board serves the
  folder its own workers already use as their local turbo cache (`TurboCache`), storing an upload
  as the same two files turbo writes locally - so the board host's workers need no change and see the
  worker hosts' results. Nothing new is reachable: it is the one address. The `TURBO_API` family is
  the platform's, refused in a project's `workerEnv`, and a QA copy serves a stand-in folder.
- **A ticket's files sit at the same path under each machine's data root** (`HostDataMirror`).
  Attachments go to the worker host when a run starts, and QA captures come back as they land. A
  route or tool that hands an agent a path under the data root has to keep to that, or a worker
  host's agent is handed a file it cannot open.

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File data/worker-board.tests.ps1
```

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File data/heartbeat-hosts.tests.ps1
```

```bash
pwsh -NoProfile -ExecutionPolicy Bypass -File data/runner.tests.ps1
```

```bash
dotnet test Whetstone.Tests -c Release --filter "FullyQualifiedName~WorkerHost|FullyQualifiedName~WorkerBranch|FullyQualifiedName~HostDataMirror|FullyQualifiedName~HostClaudeAccount"
```

## Knowledge

Whetstone's *managed* projects keep their notes in the repo at `.claude/memory`, junctioned from
the Claude Code auto-memory path so unattended workers and interactive sessions read the same
files. Whetstone itself is the exception: it has no `.claude/memory`, and its notes live only at
`~/.claude/projects/C--Projects-Whetstone/memory/`. Anything a *human* would also be wrong
without belongs there — or, if it is a convention rather than a fact, here, where it is read
without being asked for.

When the fleet works on this repository, that project's notes store is a third place: a
`memory/` folder in its own project folder, named by an absolute `memoryDir`. Not
`.claude/memory`, which would put a nested repo in the main checkout, and not the human's folder
above - reflection writes, folds and commits into whatever store it is given, and the human's
notes are theirs. A fact both need is copied into both by hand.

## Git

Commit at the end of every change. Never push.

**No commit ever carries an AI attribution trailer** - not this repo's, not the fleet's. Claude Code
adds a `Co-Authored-By:` line by default and instructs the model to write one in a message of its
own, which a ticket prompt cannot outrank; One ticket landed one past both a prompt rule and a
project note that forbade it. The switch that actually reaches that instruction is
`includeCoAuthoredBy: false`, and it is set in two places: the per-run settings file
`providers.ps1` writes for every claude worker, and the human's own `~/.claude/settings.json`.
Codex and gemini have no equivalent switch, so for them the wording in `data/heartbeat-prompt.md`
and in the implement and refine skills is the whole of the rule - keep all three in step.

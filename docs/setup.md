# Setting up Whetstone on a new machine

Read this once, top to bottom, before the first run. It is written for a person or an agent doing the
install: every step says how to check it worked, because several of the things below fail
**silently** when they are missing.

Whetstone runs on Windows. macOS is being brought up: the scripts find and stop their processes
on either, and run a project's setup commands, stack commands and merge checks in that machine's
shell (cmd on Windows, sh on a Mac), so a project worked on a Mac has sh commands in its
`project.json`. The Claude login is read where macOS keeps it, the login keychain, and renewed
there (`ClaudeCredentialStore`). The board starts from `Start-Whetstone.command` (double-click it in
Finder), which keeps the Mac awake while it runs, and the header's restart menu works the same as on
Windows. What is not there yet on a Mac: the Sign in buttons, so a login there is made with
`claude auth login` in a terminal. A Mac checkout lives at a path without spaces, because
`ps` prints a command line unquoted and the heartbeat finds its own workers by theirs.

Once it is running, **System → Setup check** checks most of this list for you: the agent CLIs your
roles use, git and its identity in each project's repo, Node and npx, QA's browser server, the narrator, a discovery's video, Xcode for an iPhone simulator, a device for each slot of a device two runs share, and why the
heartbeat last refused to start, and whether each project folder has a remote. Press **Check again** after installing something, and restart Whetstone
first, because neither it nor the heartbeat sees a program installed after it started.

## 1. Required

| What | Why | Check |
|---|---|---|
| **.NET 9 SDK** | Runs the app | `dotnet --list-sdks` shows a `9.` line |
| **PowerShell 7** (`pwsh`) | The heartbeat, every worker, the steward, the runner, the guard hook and the `.bat` launchers all run on it, on Windows and macOS alike. Windows PowerShell 5.1 is not a fallback. Windows: `winget install --id Microsoft.PowerShell --installer-type wix` - the MSI, in `C:\Program Files\PowerShell\7`, not the Microsoft Store build winget may pick without `--installer-type`, which runs in an app sandbox. macOS: `brew install powershell`. Restart Whetstone after installing | `pwsh -NoProfile -Command '$PSVersionTable.PSVersion'` shows `7.` |
| **Git for Windows** | Worktrees, branches, diffs | `git --version` |
| **A git identity** | Workers commit in their worktrees. Nothing checks this up front: without it the first implement run fails with git's "tell me who you are" | `git config --global user.name` and `user.email` both print something |
| **At least one agent CLI, signed in**: `claude` (the default for every role), `codex` or `gemini` | Every pipeline phase, the steward, Classroom analyses | `claude --version`, then `claude auth login` once |
| **Node.js (with `npx`)** | QA and PR review drive a browser through `@playwright/mcp`. Without Node, QA tickets go to **Blocked** after two failed tries, and nothing warns you sooner | `node --version`, `npx --version` |

The PowerShell scripts are all started with `-ExecutionPolicy Bypass`, so you do not need to change the
execution policy, unless Group Policy enforces one on this machine.

Long paths: worktrees nest deep. If a checkout fails with "Filename too long", run
`git config --global core.longpaths true`.

## 2. Optional, by feature

| Feature | Needs | Without it |
|---|---|---|
| **QA browser server** | `npm install` once in `data/playwright-mcp/`. QA then starts its browser in seconds | QA falls back to `npx @playwright/mcp@latest`, which asks the npm registry at every launch - 25-70s on a quiet machine, and past the 90s connect timeout on a busy one, which blocks QA tickets on a healthy browser |
| **Prototype screenshots** (per project, off until it names hosts) | `prototypeCapture.hosts` in the project's `project.json`, and the same `npm install` in `data/playwright-mcp/` as the QA browser server, plus Chrome or Edge. The board then opens the prototype and design links in a ticket's description, its comments and its parent chain - only on those hosts - and files a full-page screenshot of each with the ticket's attachments, where workers (and worker hosts) read it | Workers may not open a link off this machine, so a ticket that links a prototype blocks and asks its owner for screenshots. With hosts set and no install, the Setup check says so and every capture is reported as failed, with the reason |
| **Discovery video** (only for a project with `discovery.siteUrl`) | Two ffmpegs. The browser records a Scout or Recheck run with **Playwright's own**: `node node_modules/playwright/cli.js install ffmpeg` once in `data/playwright-mcp/` (it goes beside Playwright's browsers, in the user's cache). The board cuts each proposal's clip with **this machine's**: `brew install ffmpeg` / `winget install Gyan.FFmpeg`, on the PATH Whetstone starts with, or `ffmpegPath` in `data/config.json` | Without Playwright's, runs are not recorded; without this machine's, there are recordings but no clips. Either way the screenshots stand, and the drawer says which is missing. Recordings, clips and shots live in `data/discovery/<ticket>/` and are pruned by `docs/discovery-track-plan.md`'s rules (`discovery.storageBudgetMb`, default 2048, per project) |
| **Classroom walkthrough and Discovery recording voice-over** | `npm install` once in `data/narrator/`. The first voiced walkthrough also downloads a ~90MB voice model (Kokoro), so the first one is slow and needs internet | Walkthroughs play with captions only. The Classroom shows a "Voice-over is not set up" notice above each walkthrough. Once installed, a silent walkthrough's **Generate voice-over** voices it. Each project's `narration` (in `project.defaults.json`, or Settings → *Voice every walkthrough as it is written*) says whether a deck is voiced as it is written (`always`) or only when someone presses Generate (`onDemand`, the default). Clips live in `data/walkthrough-clips/`, named by content; one that is missing - say, after a move to another machine - plays as captions and Generate voices it again. A discovery's recordings use the same narrator and folder, from the drawer's own **Generate voice-over**, always on demand |
| **Dashboard runs on API credits** (Settings → API Credits, off by default) | `npm install` once in `data/agent-sdk/`, and a Console API key from an organization your Max or Ultra plan is linked to. Keep that organization's auto-reload off and purchased balance at zero, and it can only ever spend the plan's monthly credit | The Classroom and the improvement applier run on plan usage, as they always have. Switched on without the install or a key, they still do, and the Setup check says why |
| **iPhone simulator** (only for a project whose `phaseResources` or `resourcePaths` name `ios:simulator`) | macOS with Xcode from the App Store, selected (`sudo xcode-select -s /Applications/Xcode.app/Contents/Developer`), its licence accepted and first-launch tasks run (`sudo xcodebuild -license accept`, `sudo xcodebuild -runFirstLaunch`), and at least one iOS runtime (`xcodebuild -downloadPlatform iOS`). Those need the owner's password, so the Setup check says them rather than running them. A worker host checks the same and says so at check-in. To drive it, [AXe](https://github.com/cameroncooke/AXe) on the fleet's PATH (`brew trust --formula cameroncooke/axe/axe`, which Homebrew asks for because the tap is not its own, then `brew install cameroncooke/axe/axe`): `simctl` boots, installs and screenshots, and AXe taps, types and reads the screen's elements | A run that leases `ios:simulator` is never claimed by a machine without one - a Windows machine never takes it - and goes to a Mac that has one. With none, it waits, and the board says "waiting for an iPhone simulator, which only a Mac has" on the ticket and in the capacity strip. Check: `xcode-select -p`, `xcodebuild -license check` and `xcodebuild -checkFirstLaunchStatus` exit 0, and `xcrun simctl list runtimes` lists an iOS runtime. Without AXe the row warns that nothing can drive the simulator, and a QA run that needs to tap in the app stops as Blocked. Store builds, TestFlight and real devices stay the owner's, through EAS |
| **Two phone QA runs at once** (only on a machine you want to run more than one run that leases a device; one is the default) | A device such as `ios:simulator` or `android:emulator` is one lease per machine, so every run that needs it waits for the one before. Give it more slots in `data/config.json` - `"resourceCapacity": { "ios:simulator": 2, "android:emulator": 2 }` - and only once every project that leases it names a device for each slot, under `deviceSlots` in its `project.defaults.json` (`"deviceSlots": { "ios:simulator": ["<slot 0 simulator>", "<slot 1 simulator>"], "android:emulator": ["<slot 0 AVD>", "<slot 1 AVD>"] }`). Then create each named device by hand: a simulator with `xcrun simctl create "<name>" "<device type>"` (`xcrun simctl list devicetypes` lists the types), an emulator as a second AVD of the same profile (`avdmanager create avd -n <name> -k "<system image>" -d <device>`, the image and device read from the first AVD's `config.ini`), because two emulators cannot run one AVD. Which port or serial slot N's emulator uses is the project skill's to say, as stack slot N's ports are. A stack still needs its own copies (`stackCopies` and the project's `parallelStacks`), or the second run waits for the stack instead | A run is told the slot and device it holds on its prompt's Stack slot line, and a freed simulator lease of more than one slot shuts down only its own slot's simulator. A slot with no device named makes the run block if it needs one, rather than drive the other run's. Check: the Setup check's **Device slots** row lists each device of more than one slot with the devices each project names, and warns on a slot with none or a simulator name this Mac does not have |
| Semantic code search for workers | `auggie` (Augment CLI) on `PATH`, signed in | Workers fall back to grep. Nothing is logged |
| Codex or Gemini as an agent | That CLI on `PATH` and signed in (`~/.codex/auth.json`; gemini login or `GEMINI_API_KEY`) | The heartbeat refuses to start (see §5). A missing login only shows up in the heartbeat log |
| "Create PR" on a GitHub remote | `gh` on `PATH`, signed in | Falls back to opening GitHub's compare page, and says so |
| TFVC projects | `tf.exe` (Visual Studio Team Explorer), or `tfPath` in `data/config.json` | Check-in fails with a clear "TF.exe was not found" |
| A project's local stack (Start/Stop, QA) | Whatever that project's `stack` commands call, usually Docker Desktop | The stack chip shows the failing command's output |
| Slack / ntfy notifications | A webhook URL or topic in `data/config.json` | No notifications. Settings → Notifications has a **Send test** button |
| Jira / Azure Boards links | A token in that project's `project.json` | The issue picker says the tracker is not configured |
| **Intake** (per project, off until set up; `docs/intake-plan.md`) | An `intake` block in that project's machine-local `project.json` (Settings → the project → Intake writes it): a source of kind `sqs` with the queue URL, region and the one-queue credential the project's own half made, and `enabled: true`. Nothing to install: the AWS SDK comes in through NuGet. **Test connection** reads the queue's attributes and nothing else | Nothing is read and no intake ticket is filed. Set up with a wrong credential or URL, the Setup check's *Intake* row says the last poll failed, and says when the queue is backing up |
| Editing the client | `npm ci` in `ClientApp/` | Nothing breaks: the built client is committed in `wwwroot/` |
| **Metrics page analytics** (phase time split, rework by cause, tool time, skill and prompt versions; `docs/analytics.md`) | `uv` on `PATH` (`winget install astral-sh.uv`). The first refresh installs dbt and DuckDB into `analytics/.venv` from `analytics/uv.lock`, so it needs internet once, and reads every worker transcript, so it takes a few minutes | The Metrics page shows the board's own simple numbers and says the analytics are not set up. Check: `uv --version`, then `uv run --project analytics python analytics/refresh.py` ends with `done` |

## 3. First run

```bash
dotnet run --project Whetstone.csproj
```

Or double-click `Start-Whetstone.bat` (`Start-Whetstone.command` on a Mac), which also opens the
browser. The app listens on
http://localhost:5338. The database (`data/dashboard.db`) is created and migrated on first start.

Then:

1. **Settings → Projects → Add**: a name and the path to a git repo. This creates
   `data/projects/<key>/` with its config and skills copied from `data/skill-templates/`.
   A project whose code is several repos side by side takes the folder they are in as its path,
   and lists them under `repos` in `project.defaults.json` (see `docs/multi-repo-plan.md`). A path
   that is not a git repo and has no `repos` is refused: none of its tickets are claimed.
2. Give that folder a private remote and push it. Adding the project already made the folder a git
   repo, so this is the one step left. See [§4](#4-each-project-folder-is-its-own-repo).
3. Hand-edit `project.defaults.json` for what the form does not cover: `stack`, `phaseResources`,
   `memoryDir`. Also in `data/README.md`.
4. Optional: copy `data/config.example.json` to `data/config.json` for notifications, extra Claude
   accounts, `tfPath`. Every key you leave out falls back to `data/config.defaults.json`.
5. Write a ticket, then start the heartbeat from the header.

## 4. Each project folder is its own repo

`data/projects/<key>/` holds everything Whetstone knows about one project: the skill files that tell
each phase's worker what to do, the project's settings, and its own guard rules. You will edit the
skills as you learn what the project needs, and they are worth keeping.

They are deliberately **not** in the Whetstone repository. Whetstone's `.gitignore` excludes
`data/projects/*/`, because a project folder describes one machine's repos, paths and infrastructure,
and nobody else's clone should receive it. So each folder is a git repo of its own, nested inside the
Whetstone checkout, where the parent repo cannot see it: no submodule, and nothing shows up in
Whetstone's `git status`.

**What Add project does for you.** It writes a `.gitignore` into the folder, runs `git init`, and
commits everything as a baseline. The `.gitignore` keeps out `project.json` (your repo path, tracker
token and QA credentials) and the files the fleet writes at runtime. The commit uses your git identity,
or a stand-in if you have none. The Settings page shows **No remote** on the project until the next
step is done.

**What you do: give it a private remote.** Create an **empty, private** repository wherever you keep
code (GitHub, Azure Repos, a bare repo on another disk). Name it something like `<key>-whetstone`, and
don't let the host add a README, so the first push is not refused. Then:

```bash
git -C data/projects/<key> remote add origin <the empty repo's URL>
```

```bash
git -C data/projects/<key> push -u origin HEAD
```

After that, commit and push the folder as you would any repo. Whetstone makes no commits there after
the baseline. When you edit a skill, or merge a template change into one from the Skills page, the
files change and committing them is up to you. The Setup check on the System page flags a folder with
no history or no remote.

**On a second computer**, these repos are not cloned back into `data/projects/`. Paths and stacks
differ between machines, so each computer adds its own projects and gets its own folders. Copying
skills across is a deliberate edit, not a sync.

**A project folder made before this existed** may have no repo, or may still be tracked by an older
Whetstone commit. `data/migrate-projects-to-nested-repos.ps1` handles the second case, on the
machine that owns the folder (run it with `-DryRun` first). For the first, create the repo by hand.
The `.gitignore` must be in place **before** the first `git add`:

```bash
git -C data/projects/<key> init
```

Then copy the ignore list from [`Services/ProjectRepo.cs`](../Services/ProjectRepo.cs) (`GitIgnore`)
into `data/projects/<key>/.gitignore`, run `git add -A` and commit there, and add the remote as above.

## 5. Ports

| Port | What |
|---|---|
| 5338 | The app |
| 5173 | Vite dev server, proxying to 5338 (only when editing the client) |
| 5340 / 5341 | An isolated QA copy (`data/qa-copy.ps1`), for proving changes to Whetstone itself |

The API has no authentication. Reaching it from another device (the phone view, a worker host) is done
through a private network or a firewall rule scoped to that one address. Never open 5338 to the LAN as a
whole. Worker hosts have their own guide: [`worker-host-setup.md`](worker-host-setup.md).

## 6. Checking it works

| Check | Where |
|---|---|
| The app bar's usage meter shows numbers, not "no credentials" or "expired" | The Claude login is good |
| System → **Setup check** shows nothing missing | Agent CLIs, git identity, Node, the narrator, project folders backed up, each project's path a git repo or a set of them |
| The heartbeat stays **Running** after you start it | If it flips back to Stopped, the reason is shown beside the Start button on the Heartbeat page and at the top of the Setup check. Usually it is an agent CLI missing from `PATH` |
| Settings → Notifications → **Send test** | Notifications |
| A first small ticket gets through QA, not Blocked | Node and Playwright |

## 7. What never leaves this machine

`data/config.json`, every `project.json`, and `data/projects/*/` are gitignored and are this machine's
alone. Each project folder is its own nested repo with its own private remote. A second computer gets
its own projects, set up again from [§3](#3-first-run).

The exception is moving a board to another machine, where the data folder goes with it. The
database, `config.json` and each `project.json` then still name the old machine's folders: a
ticket's worktree, a project's `projectPath`, a Claude login's `configDir`. With the board stopped
on the new machine, rewrite them from a map of old folder to new, listing first and writing second:

```bash
dotnet run -c Release -- move-paths --map "C:\Projects=/Users/me/Projects" --map "C:\Users\me=/Users/me"
```

```bash
dotnet run -c Release -- move-paths --map "C:\Projects=/Users/me/Projects" --map "C:\Users\me=/Users/me" --apply
```

It works in either direction and between drives, and rewrites only values that are paths - prose
that mentions one stays as written. `--apply` refuses while a board answers on the folder's own
address, and keeps a copy of each file it writes (`*.premove-<stamp>.bak`, the database's in
`backups/`). Commands in a `project.json` (a stack's `up`, a setup step) are not paths, and a
project worked on a Mac needs sh ones in place of cmd.

# Exercises the base-ref half of data/worker.ps1 against real throwaway repositories: which ref a
# ticket's branch is forked from, rebased onto and squashed against, for a project that delivers by
# pull request and for one that merges into its local base instead (mergeInsteadOfPr).
#
# worker.ps1 cannot be dot-sourced - it is a script that works a claim - so its functions are lifted
# out of its syntax tree and defined here, with the two things they borrow from
# heartbeat-common.ps1 stubbed.
#
#   pwsh -NoProfile -ExecutionPolicy Bypass -File data/worker-base.tests.ps1
#
# ASCII ONLY - see heartbeat-common.ps1.

$ErrorActionPreference = 'Continue'
$worker = Join-Path $PSScriptRoot 'worker.ps1'

function Write-Log { param([string]$Message) }
function Invoke-WithMutex { param([string]$Name, [scriptblock]$Body, [int]$TimeoutMs) return & $Body }
# What worker.ps1 gets from heartbeat-common.ps1, which the lifted functions do not load: the
# PowerShell running these tests starts the project's rebase resolver.
$PsHost = (Get-Process -Id $PID).Path
. (Join-Path $PSScriptRoot 'process-table.ps1')

$tree = [System.Management.Automation.Language.Parser]::ParseFile($worker, [ref]$null, [ref]$null)
foreach ($fn in $tree.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
    . ([scriptblock]::Create($fn.Extent.Text))
}
. (Join-Path $PSScriptRoot 'worker-repos.ps1')
. (Join-Path $PSScriptRoot 'worker-board.ps1')

$env:GIT_TERMINAL_PROMPT = '0'
$root = Join-Path ([IO.Path]::GetTempPath()) ("whetstone-base-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
$script:fail = 0
$script:total = 0

function Check {
    param([string]$What, $Got, $Want)
    $script:total++
    if ("$Got" -eq "$Want") { Write-Host "ok    $What" -ForegroundColor DarkGray }
    else { $script:fail++; Write-Host "FAIL  $What - expected '$Want', got '$Got'" -ForegroundColor Red }
}

function Add-Commit {
    param([string]$Dir, [string]$File, [string]$Subject)
    Add-Content -Path (Join-Path $Dir $File) -Value $Subject -Encoding ascii
    git -C $Dir add -A *> $null
    git -C $Dir commit -m $Subject *> $null
}

# A hub with one pushed commit on main, a bare origin beside it, and a worktree root.
function New-Hub {
    param([string]$Name, [switch]$NoOrigin)
    $dir = Join-Path $root $Name
    $hub = Join-Path $dir 'hub'
    New-Item -ItemType Directory -Path $hub -Force | Out-Null
    git -C $hub init -b main *> $null
    git -C $hub config user.email 'test@example.com'
    git -C $hub config user.name 'Test'
    git -C $hub config commit.gpgsign false
    Add-Commit -Dir $hub -File 'README.md' -Subject 'init'
    if (-not $NoOrigin) {
        $origin = Join-Path $dir 'origin.git'
        git init --bare -b main $origin *> $null
        git -C $hub remote add origin $origin *> $null
        git -C $hub push -u origin main *> $null
    }
    return @{ hub = $hub; wt = (Join-Path $dir 'wt') }
}

function Get-Sha { param([string]$Dir, [string]$Ref) return (git -C $Dir rev-parse $Ref 2>$null) }

function New-TicketWorktree {
    param($Repo, [string]$Branch, [bool]$MergeLocally, [string]$Skill = 'speculate', [string]$Base = 'main')
    return Resolve-Worktree -RepoDir $Repo.hub -WorktreeRoot $Repo.wt -Skill $Skill -TicketId '1' `
        -RecordedBranch $Branch -IssueBranchToken '' -BaseBranch $Base -BranchPrefix '' `
        -CopyFiles @() -Setup @() -ReviewBranch '' -MergeLocally $MergeLocally
}

# What the board's merge does: a --no-ff merge commit on local main in the hub, nothing pushed.
function Merge-Ticket {
    param($Repo, [string]$Branch)
    git -C $Repo.hub merge --no-ff --no-edit -m "Merge $Branch" $Branch *> $null
}

try {
    # ---- Resolve-BaseRef ------------------------------------------------------
    Write-Host "== Resolve-BaseRef"
    $r = New-Hub 'ref'
    Check 'PR project, local level with origin -> origin' (Resolve-BaseRef -RepoDir $r.hub -BaseBranch main -MergeLocally $false) 'origin/main'
    Check 'merge project, local level with origin -> local' (Resolve-BaseRef -RepoDir $r.hub -BaseBranch main -MergeLocally $true) 'main'

    Add-Commit -Dir $r.hub -File 'a.txt' -Subject 'unpushed'
    Check 'PR project, local ahead -> still origin' (Resolve-BaseRef -RepoDir $r.hub -BaseBranch main -MergeLocally $false) 'origin/main'
    Check 'merge project, local ahead -> local' (Resolve-BaseRef -RepoDir $r.hub -BaseBranch main -MergeLocally $true) 'main'

    # Local strictly behind: push the commit, then wind local back.
    git -C $r.hub push origin main *> $null
    git -C $r.hub reset --hard HEAD~1 *> $null
    Check 'merge project, local strictly behind -> origin' (Resolve-BaseRef -RepoDir $r.hub -BaseBranch main -MergeLocally $true) 'origin/main'

    Add-Commit -Dir $r.hub -File 'b.txt' -Subject 'diverged'
    Check 'merge project, diverged -> local' (Resolve-BaseRef -RepoDir $r.hub -BaseBranch main -MergeLocally $true) 'main'

    $n = New-Hub 'noorigin' -NoOrigin
    Check 'no origin -> local' (Resolve-BaseRef -RepoDir $n.hub -BaseBranch main -MergeLocally $false) 'main'
    Check 'no such base -> null' (Resolve-BaseRef -RepoDir $n.hub -BaseBranch nope -MergeLocally $true) ''

    # ---- Resolve-Worktree: where a new ticket forks from ----------------------
    Write-Host "== Resolve-Worktree"
    $m = New-Hub 'fork-merge'
    Add-Commit -Dir $m.hub -File 'earlier.txt' -Subject 'an earlier ticket, merged locally and never pushed'
    $wt = New-TicketWorktree -Repo $m -Branch 't-1' -MergeLocally $true
    Check 'merge project: worktree is created' $wt.ok $true
    Check 'merge project: new branch starts at local main' (Get-Sha $wt.path HEAD) (Get-Sha $m.hub main)
    Check 'merge project: the unpushed work is in the worktree' (Test-Path (Join-Path $wt.path 'earlier.txt')) $true
    Check 'merge project: branch has no upstream' (git -C $wt.path rev-parse --abbrev-ref --symbolic-full-name '@{u}' 2>$null) ''

    $p = New-Hub 'fork-pr'
    Add-Commit -Dir $p.hub -File 'local.txt' -Subject 'the human, mid-work on main'
    $wt = New-TicketWorktree -Repo $p -Branch 't-1' -MergeLocally $false
    Check 'PR project: new branch starts at origin/main' (Get-Sha $wt.path HEAD) (Get-Sha $p.hub origin/main)

    # ---- A merged ticket sent back --------------------------------------------
    Write-Host "== a ticket merged locally, then sent back"
    $s = New-Hub 'sentback'
    $wt = New-TicketWorktree -Repo $s -Branch 't-1' -MergeLocally $true
    Add-Commit -Dir $wt.path -File 'feature.txt' -Subject 'T1: the feature'
    $merged = Get-Sha $wt.path HEAD
    Merge-Ticket -Repo $s -Branch 't-1'
    Add-Commit -Dir $s.hub -File 'other.txt' -Subject 'another ticket lands after it'

    $again = New-TicketWorktree -Repo $s -Branch 't-1' -MergeLocally $true
    Check 're-speculation: same worktree' (Get-FullPathKey $again.path) (Get-FullPathKey $wt.path)
    Check 're-speculation: branch fast-forwarded to local main' (Get-Sha $wt.path HEAD) (Get-Sha $s.hub main)

    Add-Commit -Dir $wt.path -File 'feature.txt' -Subject 'T1: follow-up'
    Add-Commit -Dir $wt.path -File 'feature.txt' -Subject 'T1: fix-up'
    $squash = Compress-TicketCommits -WorkDir $wt.path -TicketId '1' -Title 'The follow-up' -IssueRef '' `
        -BaseBranch 'main' -Summary 'Does the follow-up.' -MergeLocally $true
    Check 'squash: folds only the two new commits' $squash.from 2
    Check 'squash: one commit past local main' (git -C $wt.path rev-list --count main..HEAD) 1
    Check 'squash: the merged commit is untouched' $(git -C $wt.path merge-base --is-ancestor $merged HEAD; $LASTEXITCODE) 0

    # The same history without the fast-forward: follow-up commits made straight on the old
    # branch, as a ticket already mid-flight when this change landed would have them.
    $o = New-Hub 'sentback-old'
    $wt = New-TicketWorktree -Repo $o -Branch 't-1' -MergeLocally $true
    Add-Commit -Dir $wt.path -File 'feature.txt' -Subject 'T1: the feature'
    $merged = Get-Sha $wt.path HEAD
    Merge-Ticket -Repo $o -Branch 't-1'
    Add-Commit -Dir $o.hub -File 'other.txt' -Subject 'another ticket lands after it'
    Add-Commit -Dir $wt.path -File 'feature.txt' -Subject 'T1: follow-up'
    Add-Commit -Dir $wt.path -File 'feature.txt' -Subject 'T1: fix-up'

    # Measured against origin, the squash range is all three of this ticket's commits, one of them
    # already in main. That is the bug this file exists for.
    Check 'against origin the range holds the merged commit too' (git -C $wt.path rev-list --count origin/main..HEAD) 3
    Check 'against local main it holds only what is new' (git -C $wt.path rev-list --count main..HEAD) 2

    $notPlanning = New-TicketWorktree -Repo $o -Branch 't-1' -MergeLocally $true -Skill 'refine'
    Check 'a branch with commits of its own is not moved' (git -C $wt.path log -1 --format=%s) 'T1: fix-up'

    $squash = Compress-TicketCommits -WorkDir $wt.path -TicketId '1' -Title 'The follow-up' -IssueRef '' `
        -BaseBranch 'main' -Summary 'Does the follow-up.' -MergeLocally $true
    Check 'squash (no ff): folds only the two new commits' $squash.from 2
    Check 'squash (no ff): parent is the merged commit' (Get-Sha $wt.path 'HEAD~1') $merged

    $rebase = Update-BranchFromBase -WorkDir $wt.path -BaseBranch 'main' -RepoDir $o.hub -MergeLocally $true
    Check 'rebase: measured against local main' $rebase.base 'main'
    Check 'rebase: replayed' $rebase.rebased $true
    Check 'rebase: now directly on local main' (Get-Sha $wt.path 'HEAD~1') (Get-Sha $o.hub main)
    Check 'rebase: later local work is in the worktree' (Test-Path (Join-Path $wt.path 'other.txt')) $true

    # ---- Update-BranchFromBase on the two kinds of project --------------------
    Write-Host "== Update-BranchFromBase"
    $u = New-Hub 'rebase-merge'
    $wt = New-TicketWorktree -Repo $u -Branch 't-2' -MergeLocally $true
    Add-Commit -Dir $wt.path -File 'mine.txt' -Subject 'T2: work'
    Add-Commit -Dir $u.hub -File 'landed.txt' -Subject 'merged locally while T2 was in flight'
    $rebase = Update-BranchFromBase -WorkDir $wt.path -BaseBranch 'main' -RepoDir $u.hub -MergeLocally $true
    Check 'merge project: rebased onto local main' "$($rebase.rebased) $($rebase.base) $($rebase.behind)" 'True main 1'
    Check 'merge project: local work arrived' (Test-Path (Join-Path $wt.path 'landed.txt')) $true

    # ---- Invoke-RebaseRecheck: the project's short check, after a rebase that moved the branch ----
    Write-Host "== Invoke-RebaseRecheck"
    $mb = "$($rebase.mergeBase)"
    Check 'the rebase names the merge base it left' ([bool]$mb) $true
    $none = Invoke-RebaseRecheck -WorkDir $wt.path -Checks @() -Setup @() -BaseRef 'main' -MergeBase $mb
    Check 'no checks: nothing to run' ($null -eq $none) $true

    $envCheck = if ($IsWindows) { 'if "%WHETSTONE_BASE_REF%"=="main" (exit 0) else (exit 4)' } else { 'test "$WHETSTONE_BASE_REF" = main' }
    $pass = Invoke-RebaseRecheck -WorkDir $wt.path -Checks @(@{ name = 'typecheck'; run = $envCheck; timeoutMinutes = 1 }) `
        -Setup @() -BaseRef 'main' -MergeBase $mb
    Check 'a passing check: ok, named, handed the base ref' "$($pass.ok) $($pass.ran -join ',')" 'True typecheck'

    $failing = Invoke-RebaseRecheck -WorkDir $wt.path -Checks @(@{ name = 'typecheck'; run = 'echo error TS2304 && exit 3'; timeoutMinutes = 1 }) `
        -Setup @() -BaseRef 'main' -MergeBase $mb
    Check 'a failing check: names it, and is not a fault' "$($failing.ok) $($failing.failed) $([bool]$failing.fault)" 'False typecheck False'
    Check '... with what it printed' ($failing.tail -match 'TS2304') $true

    $machine = Invoke-RebaseRecheck -WorkDir $wt.path -Setup @() -BaseRef 'main' -MergeBase $mb `
        -Checks @(@{ name = 'db tests'; run = 'echo Postgres is down && exit 1'; machineFault = 'Postgres is down'; timeoutMinutes = 1 })
    Check 'the machine''s fault proves nothing either way' "$($machine.ok) $([bool]$machine.fault) $([bool]$machine.failed)" 'False True False'

    $badSetup = Invoke-RebaseRecheck -WorkDir $wt.path -Setup @('exit 2') -BaseRef 'main' -MergeBase $mb `
        -Checks @(@{ name = 'typecheck'; run = 'exit 0'; timeoutMinutes = 1 })
    Check 'a setup that fails is a fault, not the ticket''s' "$($badSetup.ok) $([bool]$badSetup.fault)" 'False True'

    $elsewhere = Invoke-RebaseRecheck -WorkDir $wt.path -Setup @() -BaseRef 'main' -MergeBase $mb `
        -Checks @(@{ name = 'api'; run = 'exit 3'; whenChanged = @('api/'); timeoutMinutes = 1 })
    Check 'a check whose paths neither side touched does not run' ($null -eq $elsewhere) $true
    $byBase = Invoke-RebaseRecheck -WorkDir $wt.path -Setup @() -BaseRef 'main' -MergeBase $mb `
        -Checks @(@{ name = 'landed'; run = 'exit 3'; whenChanged = @('landed'); timeoutMinutes = 1 })
    Check '... and one whose paths the base brought in does' $byBase.failed 'landed'
    $byTicket = Invoke-RebaseRecheck -WorkDir $wt.path -Setup @() -BaseRef 'main' -MergeBase $mb `
        -Checks @(@{ name = 'mine'; run = 'exit 3'; whenChanged = @('mine.txt'); timeoutMinutes = 1 })
    Check '... as does one whose paths the ticket changed' $byTicket.failed 'mine'

    $messy = Invoke-RebaseRecheck -WorkDir $wt.path -Setup @() -BaseRef 'main' -MergeBase $mb `
        -Checks @(@{ name = 'writes'; run = 'echo x> left-behind.txt && echo y>> mine.txt'; timeoutMinutes = 1 })
    Check 'a check that writes files still passes' $messy.ok $true
    Check '... and leaves the tree as clean as it found it' ([string](git -C $wt.path status --porcelain)) ''

    $l = New-Hub 'rebase-noorigin' -NoOrigin
    $wt = New-TicketWorktree -Repo $l -Branch 't-2' -MergeLocally $true
    Add-Commit -Dir $wt.path -File 'mine.txt' -Subject 'T2: work'
    Add-Commit -Dir $l.hub -File 'landed.txt' -Subject 'merged locally'
    $rebase = Update-BranchFromBase -WorkDir $wt.path -BaseBranch 'main' -RepoDir $l.hub -MergeLocally $true
    Check 'merge project with no origin: still rebased' $rebase.rebased $true

    $q = New-Hub 'rebase-pr'
    $wt = New-TicketWorktree -Repo $q -Branch 't-2' -MergeLocally $false
    Add-Commit -Dir $wt.path -File 'mine.txt' -Subject 'T2: work'
    Add-Commit -Dir $q.hub -File 'local.txt' -Subject 'the human, unpushed'
    $rebase = Update-BranchFromBase -WorkDir $wt.path -BaseBranch 'main' -RepoDir $q.hub -MergeLocally $false
    Check 'PR project: unpushed local main is ignored' "$($rebase.rebased) $($rebase.base)" 'False origin/main'

    $conflict = New-Hub 'rebase-conflict'
    $wt = New-TicketWorktree -Repo $conflict -Branch 't-3' -MergeLocally $true
    Add-Commit -Dir $wt.path -File 'README.md' -Subject 'T3: edits the readme'
    $before = Get-Sha $wt.path HEAD
    Add-Commit -Dir $conflict.hub -File 'README.md' -Subject 'so did a ticket merged first'
    $rebase = Update-BranchFromBase -WorkDir $wt.path -BaseBranch 'main' -RepoDir $conflict.hub -MergeLocally $true
    Check 'conflict with local main is reported' "$($rebase.ok) $($rebase.conflicts -join ',')" 'False README.md'
    Check 'conflict: branch left as it was' (Get-Sha $wt.path HEAD) $before

    # ---- The project's rebase resolver, handed each stop ------------------------
    # Stand-ins for a project's rebase-resolve.ps1: one settles a conflict by keeping the base's side
    # (as the real one keeps the base's migration bookkeeping), one declines.
    $resolvers = Join-Path $root 'resolvers'
    New-Item -ItemType Directory -Path $resolvers -Force | Out-Null
    $settles = Join-Path $resolvers 'settles.ps1'
    Set-Content -Path $settles -Encoding ascii -Value @'
$in = [Console]::In.ReadToEnd() | ConvertFrom-Json
foreach ($f in @($in.conflicted)) { git checkout --ours -- $f 2>$null; git add -- $f 2>$null }
New-Item -ItemType File -Path 'made-by-resolver.tmp' -Force | Out-Null
Remove-Item 'made-by-resolver.tmp'
[Console]::Out.WriteLine("kept the base's side of $(@($in.conflicted) -join ',') onto $($in.baseRef)")
exit 0
'@
    $declines = Join-Path $resolvers 'declines.ps1'
    Set-Content -Path $declines -Encoding ascii -Value @'
$null = [Console]::In.ReadToEnd()
Set-Content -Path 'left-behind.tmp' -Value 'x'
[Console]::Error.WriteLine('not only migration bookkeeping conflicts')
exit 1
'@

    Write-Host "== Update-BranchFromBase with a resolver"
    $res = New-Hub 'rebase-resolved'
    $rw = New-TicketWorktree -Repo $res -Branch 't-6' -MergeLocally $true
    Add-Commit -Dir $rw.path -File 'README.md' -Subject 'T6: takes the next number'
    Add-Commit -Dir $rw.path -File 'own.txt' -Subject 'T6: its own work'
    Add-Commit -Dir $res.hub -File 'README.md' -Subject 'a ticket merged first took it'
    $rebase = Update-BranchFromBase -WorkDir $rw.path -BaseBranch 'main' -RepoDir $res.hub -MergeLocally $true -Resolver $settles
    Check 'a stop the resolver settles is continued' "$($rebase.ok) $($rebase.rebased) $(@($rebase.resolved) -join ',')" 'True True README.md'
    Check '... and what it said comes back' ((@($rebase.resolverSaid) -join ' ') -match "kept the base's side of README.md onto main") $true
    Check '... and the rest of the branch replayed' (Test-Path (Join-Path $rw.path 'own.txt')) $true
    git -C $rw.path merge-base --is-ancestor main HEAD; Check '... onto the base' $LASTEXITCODE 0
    Check '... with nothing left mid-rebase' ((git -C $rw.path status --porcelain) -join '') ''

    $dec = New-Hub 'rebase-declined'
    $rw = New-TicketWorktree -Repo $dec -Branch 't-7' -MergeLocally $true
    Add-Commit -Dir $rw.path -File 'README.md' -Subject 'T7: edits the readme'
    $rbefore = Get-Sha $rw.path HEAD
    Add-Commit -Dir $dec.hub -File 'README.md' -Subject 'so did a ticket merged first'
    $rebase = Update-BranchFromBase -WorkDir $rw.path -BaseBranch 'main' -RepoDir $dec.hub -MergeLocally $true -Resolver $declines
    Check 'a declined stop is a conflict' "$($rebase.ok) $($rebase.conflicts -join ',')" 'False README.md'
    Check '... that says the resolver declined, and why' ($rebase.reason -match 'declined: not only migration bookkeeping') $true
    Check '... with the branch as it was' (Get-Sha $rw.path HEAD) $rbefore
    Check '... and nothing the resolver left behind' ((git -C $rw.path status --porcelain) -join '') ''

    $none = New-Hub 'rebase-no-resolver'
    $rw = New-TicketWorktree -Repo $none -Branch 't-8' -MergeLocally $true
    Add-Commit -Dir $rw.path -File 'README.md' -Subject 'T8: edits the readme'
    Add-Commit -Dir $none.hub -File 'README.md' -Subject 'so did a ticket merged first'
    $rebase = Update-BranchFromBase -WorkDir $rw.path -BaseBranch 'main' -RepoDir $none.hub -MergeLocally $true `
        -Resolver (Get-RebaseResolver -ProjectDir (Join-Path $root 'no-such-project'))
    Check 'a project with no resolver conflicts as before' "$($rebase.ok) $($rebase.reason)" 'False conflicts with main'

    # ---- The rebase as an implement or QA run starts -----------------------------
    Write-Host "== Update-BranchAtStart"
    $start = Update-BranchAtStart -WorkDir $wt.path -BaseBranch 'main' -RepoDir $conflict.hub -MergeLocally $true
    Check 'a real conflict names its files' "$($start.rebased) $($start.conflicts -join ',')" 'False README.md'
    Check '... and leaves the branch as it was' (Get-Sha $wt.path HEAD) $before

    $clean = New-Hub 'start-clean'
    $wt = New-TicketWorktree -Repo $clean -Branch 't-5' -MergeLocally $true
    Add-Commit -Dir $wt.path -File 'mine.txt' -Subject 'T5: its own file'
    Add-Commit -Dir $clean.hub -File 'theirs.txt' -Subject 'landed meanwhile'
    $start = Update-BranchAtStart -WorkDir $wt.path -BaseBranch 'main' -RepoDir $clean.hub -MergeLocally $true
    Check 'a clean branch is rebased' "$($start.rebased) $($start.behind) $($start.conflicts.Count)" 'True 1 0'
    Check '... and now has what landed' (Test-Path (Join-Path $wt.path 'theirs.txt')) $true
    $start = Update-BranchAtStart -WorkDir $wt.path -BaseBranch 'main' -RepoDir $clean.hub -MergeLocally $true
    Check 'up to date: nothing to do' "$($start.rebased) $($start.conflicts.Count)" 'False 0'

    # A first commit that conflicts and a second that takes it back: rebasing stops on the first,
    # but the branch as a whole merges cleanly, so it is no reason to send anything back.
    $mid = New-Hub 'start-intermediate'
    $wt = New-TicketWorktree -Repo $mid -Branch 't-6' -MergeLocally $true
    $cut = Get-Sha $wt.path HEAD
    Add-Commit -Dir $wt.path -File 'README.md' -Subject 'T6: a readme edit it later drops'
    git -C $wt.path checkout $cut -- README.md *> $null
    Add-Commit -Dir $wt.path -File 'kept.txt' -Subject 'T6: the change it keeps'
    $before = Get-Sha $wt.path HEAD
    Add-Commit -Dir $mid.hub -File 'README.md' -Subject 'a readme edit that landed'
    $start = Update-BranchAtStart -WorkDir $wt.path -BaseBranch 'main' -RepoDir $mid.hub -MergeLocally $true
    Check 'an intermediate-only conflict is not a conflict' "$($start.rebased) $($start.conflicts.Count)" 'False 0'
    Check '... says why it did not rebase' ($start.reason -match 'intermediate') $true
    Check '... and leaves the branch as it was' (Get-Sha $wt.path HEAD) $before
    Check 'Get-MergeConflicts agrees: the whole merges' "$((Get-MergeConflicts -WorkDir $wt.path -BaseRef 'main').conflicts.Count)" '0'

    # ---- Two repos, two bases (docs/multi-repo-plan.md) -------------------------
    # A project of several repos asks Resolve-BaseRef once per repo, and each answer is that repo's
    # alone. A works off main and has a human's unpushed commit on it; B works off develop. A also
    # has a develop of its own holding something else, so an answer that leaked from one repo to the
    # other would fork from the wrong commit. Both have an origin: a project of several delivers by
    # pull request, and a pull request needs one.
    Write-Host "== two repos, two bases"
    $a = New-Hub 'pair-a'
    git -C $a.hub branch develop *> $null
    git -C $a.hub checkout -q develop *> $null
    Add-Commit -Dir $a.hub -File 'a-develop.txt' -Subject "A's develop, which is not A's base"
    git -C $a.hub checkout -q main *> $null
    Add-Commit -Dir $a.hub -File 'unpushed.txt' -Subject 'the human, unpushed'
    $b = New-Hub 'pair-b'
    git -C $b.hub checkout -q -b develop *> $null
    Add-Commit -Dir $b.hub -File 'b-develop.txt' -Subject "B's develop, which is B's base"
    git -C $b.hub push -q -u origin develop *> $null
    git -C $b.hub checkout -q main *> $null

    $memberA = @{ dir = 'a'; hub = $a.hub; baseBranch = 'main'; setup = @(); copy = @(); readOnly = $false }
    $memberB = @{ dir = 'b'; hub = $b.hub; baseBranch = 'develop'; setup = @(); copy = @(); readOnly = $false }
    foreach ($order in @(@($memberA, $memberB), @($memberB, $memberA))) {
        $label = (($order | ForEach-Object { $_.dir }) -join ',')
        $ws = Resolve-Workspace -Members $order -WorktreeRoot (Join-Path $root 'pair-wt') -Skill 'speculate' -TicketId '9' `
            -RecordedBranch "t-pair-$($label -replace ',', '')" -IssueBranchToken '' -BranchPrefix '' -ReviewBranch '' -MergeLocally $false
        Check "[$label] workspace: ok" $ws.ok $true
        $wa = (@($ws.members | Where-Object { $_.dir -eq 'a' })[0]).path
        $wb = (@($ws.members | Where-Object { $_.dir -eq 'b' })[0]).path
        Check "[$label] A's base is origin/main" (Resolve-BaseRef -RepoDir $wa -BaseBranch 'main' -MergeLocally $false) 'origin/main'
        Check "[$label] B's base is origin/develop" (Resolve-BaseRef -RepoDir $wb -BaseBranch 'develop' -MergeLocally $false) 'origin/develop'
        Check "[$label] A forked from origin/main, not its unpushed main" (Get-Sha $wa HEAD) (Get-Sha $a.hub origin/main)
        Check "[$label] B forked from its own develop" (Get-Sha $wb HEAD) (Get-Sha $b.hub origin/develop)
        Check "[$label] neither has the other's develop" ((Test-Path (Join-Path $wa 'b-develop.txt')) -or (Test-Path (Join-Path $wa 'a-develop.txt')) -or (Test-Path (Join-Path $wb 'a-develop.txt'))) $false
    }

    # The hand-off rebase is per repo too: each is measured against its own base.
    Add-Commit -Dir $wa -File 'mine.txt' -Subject 'A: work'
    Add-Commit -Dir $wb -File 'mine.txt' -Subject 'B: work'
    git -C $b.hub checkout -q develop *> $null
    Add-Commit -Dir $b.hub -File 'b-landed.txt' -Subject "landed on B's develop meanwhile"
    git -C $b.hub push -q origin develop *> $null
    git -C $b.hub checkout -q main *> $null
    $ra = Update-BranchFromBase -WorkDir $wa -BaseBranch 'main' -RepoDir $a.hub -MergeLocally $false
    $rb = Update-BranchFromBase -WorkDir $wb -BaseBranch 'develop' -RepoDir $b.hub -MergeLocally $false
    Check "A's rebase: against origin/main, nothing to do" "$($ra.ok) $($ra.rebased) $($ra.base)" 'True False origin/main'
    Check "B's rebase: against origin/develop, replayed" "$($rb.ok) $($rb.rebased) $($rb.base) $($rb.behind)" 'True True origin/develop 1'
    Check "B's rebase brought only B's base" ((Test-Path (Join-Path $wb 'b-landed.txt')) -and -not (Test-Path (Join-Path $wa 'b-landed.txt'))) $true

    # ---- A worktree left dirty by a run that never reached its nets ------------
    # Refusing it blocked the ticket on every retry: "discard and retry" was an instruction to the
    # next agent, and the next agent never started. The fleet's own worktree is set aside instead.
    Write-Host "== a worktree left dirty by a killed run"
    $d = New-Hub 'dirty'
    $wt = New-TicketWorktree -Repo $d -Branch 't-1' -MergeLocally $false
    Add-Commit -Dir $wt.path -File 'done.txt' -Subject 'the run got this far'
    $last = Get-Sha $wt.path HEAD
    Add-Content -Path (Join-Path $wt.path 'done.txt') -Value 'half-finished' -Encoding ascii
    Set-Content -Path (Join-Path $wt.path 'new.test.txt') -Value 'untracked' -Encoding ascii
    $again = New-TicketWorktree -Repo $d -Branch 't-1' -MergeLocally $false -Skill 'implement'
    Check 'dirty fleet worktree: the phase starts' "$($again.ok) $((Get-FullPathKey $again.path) -eq (Get-FullPathKey $wt.path))" 'True True'
    Check '... on the last commit' (Get-Sha $wt.path HEAD) $last
    Check '... with a clean tree' "$(git -C $wt.path status --porcelain)" ''
    Check '... saying what it set aside' ((@($again.stash.files) | Sort-Object) -join ',') 'done.txt,new.test.txt'
    Check '... as the newest stash' $again.stash.sha (Get-Sha $d.hub refs/stash)
    Check '... with the edit in it' ("$(git -C $wt.path show "$($again.stash.sha):done.txt")" -match 'half-finished') $true
    Check '... and the untracked file' "$(git -C $wt.path show "$($again.stash.sha)^3:new.test.txt")".Trim() 'untracked'
    Check '... named for the branch' ("$(git -C $wt.path stash list)" -match 'left uncommitted on t-1, set aside before a new phase') $true
    $clean = New-TicketWorktree -Repo $d -Branch 't-1' -MergeLocally $false -Skill 'implement'
    Check 'a clean worktree: nothing set aside' "$($clean.ok) $([bool]$clean.stash)" 'True False'

    # A worktree a person made elsewhere is theirs: refused, as it always was, and left alone.
    $o = New-Hub 'dirty-outside'
    $mine = Join-Path $root 'dirty-outside\mine'
    git -C $o.hub branch t-2 *> $null
    git -C $o.hub worktree add $mine t-2 *> $null
    Add-Content -Path (Join-Path $mine 'README.md') -Value 'mine, mid-edit' -Encoding ascii
    $theirs = New-TicketWorktree -Repo $o -Branch 't-2' -MergeLocally $false -Skill 'implement'
    Check "a dirty worktree outside the root: refused" "$($theirs.ok) $($theirs.reason -match 'outside this project''s worktree root')" 'False True'
    Check '... and its edits left where they are' ("$(git -C $mine status --porcelain)" -match 'README.md') $true

    # ---- A setup command that fails says why ----------------------------------
    # Its output was only ever in the log of whichever machine ran it; on a worker host that is
    # another computer, and "exit 1" on the ticket is all anyone saw.
    Write-Host "== a failed setup command carries its output"
    # A setup command runs in this machine's own shell (Get-SetupShell): cmd on Windows, sh elsewhere.
    # Each case is the same command in both, and is checked as that machine's shell spells it.
    function Sh([string]$Cmd, [string]$Sh) { if ($OnWindows) { $Cmd } else { $Sh } }
    $sf = New-Hub 'setup-fail'
    $wt = New-TicketWorktree -Repo $sf -Branch 't-4' -MergeLocally $true
    $failing = Sh 'echo resolving packages& echo ERR_PNPM_LOCKFILE the lockfile is out of date 1>&2& exit /b 1' 'echo resolving packages; echo ERR_PNPM_LOCKFILE the lockfile is out of date 1>&2; exit 1'
    $why = Initialize-Worktree -Path $wt.path -RepoDir $sf.hub -CopyFiles @() -Setup @($failing)
    $first = ($why -split "`n")[0]
    Check 'first line: the command and its exit code' $first "worktree setup command failed (exit 1): $failing"
    Check 'its standard output is in the reason' ($why -match 'resolving packages') $true
    Check 'and its error output' ($why -match 'ERR_PNPM_LOCKFILE the lockfile is out of date') $true
    Check 'fenced, so it reads as output' ([regex]::Matches($why, '```').Count) 2

    $silent = Sh 'exit /b 3' 'exit 3'
    $quiet = Initialize-Worktree -Path $wt.path -RepoDir $sf.hub -CopyFiles @() -Setup @($silent)
    Check 'a command that printed nothing reads as before' $quiet "worktree setup command failed (exit 3): $silent"
    Check 'a setup that passes is still no reason at all' "[$(Initialize-Worktree -Path $wt.path -RepoDir $sf.hub -CopyFiles @() -Setup @('echo fine'))]" '[]'

    # ---- A setup command cannot hang its run ------------------------------------
    Write-Host "== a setup command has a time limit and no stdin"
    $marker = Sh 'ping -n 47 127.0.0.1' 'sleep 47'
    $long = Sh "echo installing& $marker" "echo installing; $marker"
    $started = Get-Date
    $why = Initialize-Worktree -Path $wt.path -RepoDir $sf.hub -CopyFiles @() -Setup @($long) -TimeoutMinutes 0.05
    $took = ((Get-Date) - $started).TotalSeconds
    Check 'a command past its limit is stopped and says so' (($why -split "`n")[0]) "worktree setup command timed out after 0.05 min and was stopped: $long"
    Check '... promptly, not when it would have finished' ($took -lt 25) $true
    Check '... with what it printed before then' ($why -match 'installing') $true
    Start-Sleep -Milliseconds 500
    $left = if ($OnWindows) {
        @(Get-CimInstance Win32_Process -Filter "Name='PING.EXE' OR Name='ping.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -like '*-n 47 127.0.0.1*' })
    } else {
        @(Get-ProcessTable | Where-Object { $_.CommandLine -match '^sleep 47$' })
    }
    Check '... and the process it started is gone too' $left.Count 0

    # Silence is what stops an install; a slow one that keeps printing runs on to the ceiling.
    Write-Host "== a setup command that goes quiet is stopped; one that keeps printing is not"
    $quiet = Sh "echo installing& ping -n 47 127.0.0.1 >nul" "echo installing; sleep 47"
    $started = Get-Date
    $why = Initialize-Worktree -Path $wt.path -RepoDir $sf.hub -CopyFiles @() -Setup @($quiet) -TimeoutMinutes 5 -StallMinutes 0.05
    Check 'a command that prints nothing for the stall limit is stopped and says so' (($why -split "`n")[0]) "worktree setup command printed nothing for 0.05 min and was stopped: $quiet"
    Check '... long before its ceiling' (((Get-Date) - $started).TotalSeconds -lt 25) $true
    Check '... with what it printed before it went quiet' ($why -match 'installing') $true
    $chatty = Sh 'for /l %i in (1,1,6) do @(echo step %i& ping -n 2 127.0.0.1 >nul)' 'for i in 1 2 3 4 5 6; do echo step $i; sleep 1; done'
    $why = Initialize-Worktree -Path $wt.path -RepoDir $sf.hub -CopyFiles @() -Setup @($chatty) -TimeoutMinutes 5 -StallMinutes 0.05
    Check 'a command that keeps printing outlasts the stall limit and finishes' "[$why]" '[]'

    $prompt = Sh 'set /p answer=Download pnpm? [Y/n] & if not defined answer exit /b 7' 'printf "Download pnpm? [Y/n] "; read answer; [ -n "$answer" ] || exit 7'
    $started = Get-Date
    $why = Initialize-Worktree -Path $wt.path -RepoDir $sf.hub -CopyFiles @() -Setup @($prompt) -TimeoutMinutes 1
    Check 'a prompt gets end-of-input and fails at once' (($why -split "`n")[0]) "worktree setup command failed (exit 7): $prompt"
    Check '... long before the limit' (((Get-Date) - $started).TotalSeconds -lt 15) $true
    Check '... with its question in the reason' ($why -match 'Download pnpm\?') $true

    $why = Initialize-Worktree -Path $wt.path -RepoDir $sf.hub -CopyFiles @() -Setup @((Sh 'echo first&& echo second 1>&2&& exit /b 4' 'echo first && echo second 1>&2 && exit 4'))
    Check "every step of an '&&' command is captured, error output too" (($why -match 'first') -and ($why -match 'second')) $true
    Check '... and the exit code is the last step''s' (($why -split "`n")[0] -match 'exit 4') $true
    $why = Initialize-Worktree -Path $wt.path -RepoDir $sf.hub -CopyFiles @() -Setup @((Sh 'echo "a quoted value"& exit /b 2' 'echo "a quoted value"; exit 2'))
    Check 'a quoted argument survives the wrapping' ($why -match '"a quoted value"') $true
    Check 'it runs in the worktree' "[$(Initialize-Worktree -Path $wt.path -RepoDir $sf.hub -CopyFiles @() -Setup @((Sh 'if not exist README.md exit /b 9' '[ -f README.md ] || exit 9')))]" '[]'

    $many = New-Object System.Collections.Generic.List[string]
    1..40 | ForEach-Object { [void]$many.Add("line $_") }
    [void]$many.Add('')
    [void]$many.Add("$([char]27)[31mred error$([char]27)[0m")
    [void]$many.Add('a ``` fence inside')
    [void]$many.Add('x' * 400)
    $tail = Format-OutputTail -Lines $many
    Check 'only the last 15 lines' ([regex]::Matches($tail, 'line \d+').Count) 12
    Check 'the earliest of them is the right one' ($tail -match 'line 29' -and $tail -notmatch 'line 28\b') $true
    Check 'colour codes stripped' ($tail -match "red error" -and $tail -notmatch [char]27) $true
    Check 'a fence in the output cannot close the block early' ([regex]::Matches($tail, '```').Count) 2
    Check 'a very long line is cut' ($tail -match ('x' * 300 + ' \.\.\.')) $true
    Check 'no output, no block' (Format-OutputTail -Lines (New-Object System.Collections.Generic.List[string])) ''

    # ---- git worktree add failing says what git said ---------------------------
    # A worker host whose disk filled blocked every ticket on "could not create branch" and nothing
    # more. The worktree root is a file here, so git cannot make the folder - and says so.
    Write-Host "== git worktree add failures carry git's own words"
    $fa = New-Hub 'add-fails'
    Set-Content -LiteralPath $fa.wt -Value 'not a folder' -Encoding ascii
    $new = New-TicketWorktree -Repo $fa -Branch 'tk-new' -MergeLocally $true
    Check 'a new branch that cannot get a worktree is refused' "$($new.ok)" 'False'
    Check '... with the headline as before' ($new.reason -like "could not create branch 'tk-new' off 'main'*") $true
    Check "... and git's output after it" ($new.reason -match 'Last lines of its output' -and $new.reason -match '(?i)fatal|could not|not a directory') $true
    git -C $fa.hub branch tk-old *> $null
    $old = New-TicketWorktree -Repo $fa -Branch 'tk-old' -MergeLocally $true -Skill 'implement'
    Check 'an existing branch that cannot get a worktree is refused' "$($old.ok)" 'False'
    Check "... with git's output too" ($old.reason -like "could not create a worktree for existing branch 'tk-old'*" -and $old.reason -match 'Last lines of its output') $true

    # ---- Speculate installs beside its agent -------------------------------------
    Write-Host "== speculate's setup runs in the background"
    function Resolve-Bg {
        param($Repo, [string]$Id, [string]$Skill, [string[]]$Setup, [switch]$Background)
        return Resolve-Worktree -RepoDir $Repo.hub -WorktreeRoot $Repo.wt -Skill $Skill -TicketId $Id `
            -RecordedBranch "t-$Id" -IssueBranchToken '' -BaseBranch 'main' -BranchPrefix '' `
            -CopyFiles @() -Setup $Setup -ReviewBranch '' -MergeLocally $true -BackgroundSetup:$Background
    }
    $bg = New-Hub 'setup-bg'
    $res = Resolve-Bg $bg '9' 'speculate' @((Sh 'ping -n 8 127.0.0.1 >nul' 'sleep 8'), 'echo done> installed.txt') -Background
    Check 'the worktree is handed back before the install ends' ($res.setupJob -and -not $res.setupJob.process.HasExited) $true
    Check '... with the install to wait for' ([bool]$res.setupJob) $true
    $bgMarker = Get-SetupFailedMarker -Path $res.path
    Check '... and the marker up while it runs, naming its process' ((Get-Content $bgMarker -Raw) -match 'background pid=\d+') $true
    Check 'waiting for it succeeds' (Wait-BackgroundSetup -Job $res.setupJob) $true
    Check '... every command ran, in order' (Test-Path (Join-Path $res.path 'installed.txt')) $true
    Check '... and the marker is gone' (Test-Path $bgMarker) $false
    $again = Resolve-Bg $bg '9' 'implement' @((Sh 'exit /b 5' 'exit 5'))
    Check 'the next phase finds it set up and runs nothing' "$($again.ok)" 'True'

    $bf = New-Hub 'setup-bg-fail'
    $res = Resolve-Bg $bf '10' 'speculate' @((Sh 'exit /b 6' 'exit 6'), 'echo never> second.txt') -Background
    Check 'a failed background install reports false' (Wait-BackgroundSetup -Job $res.setupJob) $false
    Check '... stops at the failing command' (Test-Path (Join-Path $res.path 'second.txt')) $false
    Check '... and leaves the marker for the next phase' (Test-Path (Get-SetupFailedMarker -Path $res.path)) $true
    $retry = Resolve-Bg $bf '10' 'implement' @('echo ok> retried.txt')
    Check 'the next phase sets it up again, in the foreground' "$($retry.ok) $(Test-Path (Join-Path $retry.path 'retried.txt'))" 'True True'

    $bo = New-Hub 'setup-bg-orphan'
    $null = Resolve-Bg $bo '11' 'speculate' @((Sh 'ping -n 5 127.0.0.1 >nul' 'sleep 5'), 'echo first> orphan.txt') -Background
    # Its run exits without waiting, and the next phase is claimed at once.
    $next = Resolve-Bg $bo '11' 'implement' @((Sh 'if not exist orphan.txt exit /b 8' '[ -f orphan.txt ] || exit 8'))
    Check 'an install left running is waited for before setting up again' "$($next.ok)" 'True'

    $bn = New-Hub 'setup-bg-none'
    $none = Resolve-Bg $bn '12' 'speculate' @() -Background
    Check 'nothing to install, nothing to wait for' "$($none.ok) $([bool]$none.setupJob)" 'True False'

    # ---- The skill rides in the prompt --------------------------------------------
    Write-Host "== the skill's text"
    $skillPath = Join-Path $root 'skill.md'
    [IO.File]::WriteAllText($skillPath, "# Skill`n`nUse <base-ref> - not {{TICKET_ID}} " + [char]0x2014 + " ever.`n", (New-Object System.Text.UTF8Encoding($false)))
    $text = Get-SkillText -Path $skillPath
    Check 'read as UTF-8, dashes intact' ($text.Contains([string][char]0x2014)) $true
    Check '... trimmed' ($text.EndsWith('ever.')) $true
    Check 'a missing skill says to open the file' ((Get-SkillText -Path (Join-Path $root 'nope.md')) -match 'could not be included.*nope\.md') $true
    $template = Get-Content -Path (Join-Path $PSScriptRoot 'heartbeat-prompt.md') -Raw
    Check 'the template ends with the skill' ($template.TrimEnd().EndsWith('{{SKILL_TEXT}}')) $true
    Check '... and the worktree note sits on the working-directory line' ($template -match 'git switch` here\.\{\{WORKTREE_NOTE\}\}\r?\n') $true

    # ---- A ticket's base is its slice's (docs/slice-branches.md, section 2) -------
    # The board decides which branch (SliceBranches.BaseFor) and names it on the claim; the worker
    # takes it from there, and every git action below already asks Resolve-BaseRef of whatever
    # branch it is handed. A slice branch is local only, so it resolves to the local ref.
    Write-Host "== the ticket's base"
    $proj = [pscustomobject]@{ baseBranch = 'main' }
    Check 'open slice: the claim names its branch' `
        (Resolve-TicketBase -Claim ([pscustomobject]@{ baseBranch = 'slice/13-cards'; project = $proj }) -DefaultBase 'trunk') 'slice/13-cards'
    Check 'no slice: the claim names none, so the project base' `
        (Resolve-TicketBase -Claim ([pscustomobject]@{ baseBranch = $null; project = $proj }) -DefaultBase 'trunk') 'main'
    Check 'released slice: the claim names none, so the project base' `
        (Resolve-TicketBase -Claim ([pscustomobject]@{ baseBranch = ''; project = $proj }) -DefaultBase 'trunk') 'main'
    Check 'a claim from before slice branches: the project base' `
        (Resolve-TicketBase -Claim ([pscustomobject]@{ project = $proj }) -DefaultBase 'trunk') 'main'
    Check 'no project base either: the global one' `
        (Resolve-TicketBase -Claim ([pscustomobject]@{ project = [pscustomobject]@{} }) -DefaultBase 'trunk') 'trunk'

    $sl = New-Hub 'slice'
    Add-Commit -Dir $sl.hub -File 'agreed.md' -Subject 'Unit 13 of the plan, agreed by its owner'
    git -C $sl.hub branch --no-track slice/13-cards main *> $null
    # An earlier ticket of the slice, merged into the slice branch and not the base. The hub stays
    # on main, as a person's checkout would.
    $sw = Join-Path $root 'slice-merge-wt'
    git -C $sl.hub worktree add $sw slice/13-cards *> $null
    Add-Commit -Dir $sw -File 'cards.txt' -Subject 'an earlier ticket of slice 13'
    git -C $sl.hub worktree remove --force $sw *> $null
    git -C $sl.hub push origin main *> $null

    Check 'slice branch, merge project with origin -> the local slice branch' `
        (Resolve-BaseRef -RepoDir $sl.hub -BaseBranch 'slice/13-cards' -MergeLocally $true) 'slice/13-cards'
    Check 'slice branch has no origin ref, so even a PR reading resolves local' `
        (Resolve-BaseRef -RepoDir $sl.hub -BaseBranch 'slice/13-cards' -MergeLocally $false) 'slice/13-cards'

    $wt = New-TicketWorktree -Repo $sl -Branch 't-13a' -MergeLocally $true -Base 'slice/13-cards'
    Check 'open slice: worktree is created' $wt.ok $true
    Check 'open slice: forks from the slice tip' (Get-Sha $wt.path HEAD) (Get-Sha $sl.hub 'slice/13-cards')
    Check 'open slice: the slice''s earlier work is in the worktree' (Test-Path (Join-Path $wt.path 'cards.txt')) $true

    Add-Commit -Dir $wt.path -File 'mine.txt' -Subject 'T13a: first'
    Add-Commit -Dir $wt.path -File 'mine.txt' -Subject 'T13a: second'
    $squash = Compress-TicketCommits -WorkDir $wt.path -TicketId '1' -Title 'Cards' -IssueRef '' `
        -BaseBranch 'slice/13-cards' -Summary 'Adds cards.' -MergeLocally $true
    Check 'open slice: the squash folds only the ticket''s own commits' $squash.from 2
    Check 'open slice: one commit past the slice branch' (git -C $wt.path rev-list --count slice/13-cards..HEAD) 1

    # The base moves (a ticket of no slice lands) and so does the slice (another of its tickets).
    Add-Commit -Dir $sl.hub -File 'base-only.txt' -Subject 'a fix to released work, on the base'
    $sw2 = Join-Path $root 'slice-merge-wt2'
    git -C $sl.hub worktree add $sw2 slice/13-cards *> $null
    Add-Commit -Dir $sw2 -File 'more-cards.txt' -Subject 'another ticket of slice 13'
    git -C $sl.hub worktree remove --force $sw2 *> $null
    $rebase = Update-BranchFromBase -WorkDir $wt.path -BaseBranch 'slice/13-cards' -RepoDir $sl.hub -MergeLocally $true
    Check 'open slice: the hand-off rebase is onto the slice branch' "$($rebase.rebased) $($rebase.base) $($rebase.behind)" 'True slice/13-cards 1'
    Check 'open slice: the slice''s new work arrived' (Test-Path (Join-Path $wt.path 'more-cards.txt')) $true
    Check 'open slice: the base''s own work did not (it reaches the slice by its sync)' (Test-Path (Join-Path $wt.path 'base-only.txt')) $false

    $plain = New-TicketWorktree -Repo $sl -Branch 't-14' -MergeLocally $true
    Check 'no slice, same project: forks from the base' (Get-Sha $plain.path HEAD) (Get-Sha $sl.hub main)
    Check 'no slice: none of the slice''s work is in it' (Test-Path (Join-Path $plain.path 'cards.txt')) $false

    # ---- A ticket's own base, on a project with no slice branches ------------------------
    # The owner filed it on a feature branch (Ticket.BaseBranch); the board names that branch on the
    # claim exactly as it names a slice's, and every step below already takes whatever it is handed.
    # By pull request it resolves to origin's copy, so the ticket's pull request goes into it.
    Write-Host "== a ticket's own base"
    $prProj = [pscustomobject]@{ baseBranch = 'main'; projectPath = '' }
    Check 'a claim naming a feature base: that base' `
        (Resolve-TicketBase -Claim ([pscustomobject]@{ baseBranch = 'feature/PROJ-123'; project = $prProj }) -DefaultBase 'trunk') 'feature/PROJ-123'
    $members = @(Get-RepoMembers -Project $prProj -DefaultBase 'trunk' -TicketBase 'feature/PROJ-123')
    Check 'a project of one: its one member is based on it' $members[0].baseBranch 'feature/PROJ-123'
    $multiProj = [pscustomobject]@{ baseBranch = 'main'; projectPath = 'C:\x'; repos = @(
        [pscustomobject]@{ dir = 'alpha-api' }, [pscustomobject]@{ dir = 'alpha-docs'; readOnly = $true }) }
    $mm = @(Get-RepoMembers -Project $multiProj -DefaultBase 'trunk' -TicketBase 'feature/PROJ-123')
    Check 'several repos: a writable one is based on it' $mm[0].baseBranch 'feature/PROJ-123'
    Check 'several repos: a read-only one stays at its own base' $mm[1].baseBranch 'main'

    $fb = New-Hub 'feature'
    git -C $fb.hub branch --no-track feature/PROJ-123 main *> $null
    $fw = Join-Path $root 'feature-wt'
    git -C $fb.hub worktree add $fw feature/PROJ-123 *> $null
    Add-Commit -Dir $fw -File 'feature.txt' -Subject 'an earlier story of the feature, merged by its PR'
    git -C $fb.hub worktree remove --force $fw *> $null
    $one = @(@{ dir = ''; hub = $fb.hub; baseBranch = 'feature/PROJ-123'; readOnly = $false })

    Check 'PR project, base only local: the claim is refused' `
        ([bool](Test-TicketBaseOnOrigin -Members $one -TicketBase 'feature/PROJ-123' -MergeLocally $false)) $true
    Check '... and the reason says origin' `
        ((Test-TicketBaseOnOrigin -Members $one -TicketBase 'feature/PROJ-123' -MergeLocally $false) -match 'not on origin') $true
    Check 'merge-locally project, base only local: allowed' `
        (Test-TicketBaseOnOrigin -Members $one -TicketBase 'feature/PROJ-123' -MergeLocally $true) $null
    Check 'no base of its own: nothing to check' `
        (Test-TicketBaseOnOrigin -Members $one -TicketBase '' -MergeLocally $false) $null
    Check 'a slice branch is local by design: not checked' `
        (Test-TicketBaseOnOrigin -Members $one -TicketBase 'slice/13-cards' -MergeLocally $false) $null
    $ro = @(@{ dir = 'alpha-docs'; hub = $fb.hub; baseBranch = 'main'; readOnly = $true })
    Check 'a read-only member is not asked' `
        (Test-TicketBaseOnOrigin -Members $ro -TicketBase 'feature/PROJ-123' -MergeLocally $false) $null

    # Pushed from somewhere else since this hub last fetched: the check fetches it and lets it through.
    $other = Join-Path $root 'feature-other'
    git clone -q (Join-Path (Split-Path $fb.hub) 'origin.git') $other *> $null
    git -C $fb.hub push origin feature/PROJ-123 *> $null
    git -C $fb.hub update-ref -d refs/remotes/origin/feature/PROJ-123 *> $null
    Check 'pushed but not yet fetched, -NoFetch (a worker host): still refused' `
        ([bool](Test-TicketBaseOnOrigin -Members $one -TicketBase 'feature/PROJ-123' -MergeLocally $false -NoFetch)) $true
    Check 'pushed but not yet fetched: the check fetches it and allows it' `
        (Test-TicketBaseOnOrigin -Members $one -TicketBase 'feature/PROJ-123' -MergeLocally $false) $null

    Add-Commit -Dir $fb.hub -File 'main-only.txt' -Subject 'unrelated work on main'
    git -C $fb.hub push origin main *> $null
    Check 'PR project: the feature base resolves to origin''s copy' `
        (Resolve-BaseRef -RepoDir $fb.hub -BaseBranch 'feature/PROJ-123' -MergeLocally $false) 'origin/feature/PROJ-123'
    $fwt = New-TicketWorktree -Repo $fb -Branch 'jb/PROJ-124' -MergeLocally $false -Base 'feature/PROJ-123'
    Check 'feature base: worktree is created' $fwt.ok $true
    Check 'feature base: forks from the feature''s tip on origin' (Get-Sha $fwt.path HEAD) (Get-Sha $fb.hub 'origin/feature/PROJ-123')
    Check 'feature base: the feature''s earlier work is in it' (Test-Path (Join-Path $fwt.path 'feature.txt')) $true
    Check 'feature base: main''s unrelated work is not' (Test-Path (Join-Path $fwt.path 'main-only.txt')) $false
    Add-Commit -Dir $fwt.path -File 'story.txt' -Subject 'PROJ-124: first'
    Add-Commit -Dir $fwt.path -File 'story.txt' -Subject 'PROJ-124: second'
    $fsq = Compress-TicketCommits -WorkDir $fwt.path -TicketId '2' -Title 'Story' -IssueRef '' `
        -BaseBranch 'feature/PROJ-123' -Summary 'A story of the feature.' -MergeLocally $false
    Check 'feature base: the squash folds only the ticket''s own commits' $fsq.from 2
    Check 'feature base: one commit past the feature' (git -C $fwt.path rev-list --count origin/feature/PROJ-123..HEAD) 1

    $nwt = New-TicketWorktree -Repo $fb -Branch 'jb/other' -MergeLocally $false
    Check 'a neighbour of the same project, no base of its own: forks from origin/main' (Get-Sha $nwt.path HEAD) (Get-Sha $fb.hub 'origin/main')
    Check '... with none of the feature in it' (Test-Path (Join-Path $nwt.path 'feature.txt')) $false

    # ---- a branch cut on the project's base, then the ticket moved to a slice ----------------
    # A defect filed on main and then put in the slice whose code it is about. The slice was cut
    # before main's latest, so it does not contain the branch: a fast-forward cannot move it, and
    # the rebase would carry main's newer commits into the ticket. With nothing of its own, it is
    # reset to the slice; with one commit of its own, or anything uncommitted, it is left alone.
    Write-Host "== a branch moved to a new base"
    $mv = New-Hub 'moved'
    git -C $mv.hub branch --no-track slice/13-cards main *> $null
    $sw = Join-Path $root 'moved-slice'
    git -C $mv.hub worktree add $sw slice/13-cards *> $null
    Add-Commit -Dir $sw -File 'cards.txt' -Subject 'the slice''s own code'
    git -C $mv.hub worktree remove --force $sw *> $null
    Add-Commit -Dir $mv.hub -File 'main-later.txt' -Subject 'main moves on, the slice has not taken it'

    $ew = Join-Path $root 'moved-empty'
    git -C $mv.hub worktree add -b ticket-1 $ew main *> $null
    Check 'no prior base given: an empty branch the slice does not contain stays put' `
        (Update-MergedBranch -Path $ew -BaseRef 'slice/13-cards') 0
    Check 'with the project''s base: it is moved' `
        ((Update-MergedBranch -Path $ew -BaseRef 'slice/13-cards' -PriorBaseRef 'main') -gt 0) $true
    Check '... to the slice''s tip' (Get-Sha $ew HEAD) (Get-Sha $mv.hub 'slice/13-cards')
    Check '... with the slice''s code in it' (Test-Path (Join-Path $ew 'cards.txt')) $true
    Check '... and none of main''s newer work' (Test-Path (Join-Path $ew 'main-later.txt')) $false
    Check 'already on the slice: nothing to do' (Update-MergedBranch -Path $ew -BaseRef 'slice/13-cards' -PriorBaseRef 'main') 0

    $ow = Join-Path $root 'moved-own'
    git -C $mv.hub worktree add -b ticket-2 $ow main *> $null
    Add-Commit -Dir $ow -File 'fix.txt' -Subject 'the ticket''s own work'
    $before = Get-Sha $ow HEAD
    Check 'a commit of its own: left alone' (Update-MergedBranch -Path $ow -BaseRef 'slice/13-cards' -PriorBaseRef 'main') 0
    Check '... where it was' (Get-Sha $ow HEAD) $before

    $dw = Join-Path $root 'moved-dirty'
    git -C $mv.hub worktree add -b ticket-3 $dw main *> $null
    Set-Content -Path (Join-Path $dw 'wip.txt') -Value 'not committed' -Encoding ascii
    Check 'uncommitted work: left alone' (Update-MergedBranch -Path $dw -BaseRef 'slice/13-cards' -PriorBaseRef 'main') 0
    Check '... and kept' (Test-Path (Join-Path $dw 'wip.txt')) $true

    # ---- a ticket's branch name ---------------------------------------------------------------
    # The board names it (BranchNaming, handed over as the claim's branchName); the recorded name
    # outranks it, and only a claim without the field falls back to the key the script used to build.
    Write-Host "== Get-TicketBranchName"
    Check 'recorded name wins over the board''s' (Get-TicketBranchName -RecordedBranch ' jb/122-signing ' -BoardBranch 'jb/122-other' -IssueBranchToken '122' -BranchPrefix 'jb/' -TicketId '7') 'jb/122-signing'
    Check 'the board''s name, as it is' (Get-TicketBranchName -RecordedBranch '' -BoardBranch 'jb/123-open-the-signing-link' -IssueBranchToken '123' -BranchPrefix 'jb/' -TicketId '7') 'jb/123-open-the-signing-link'
    Check 'no board name (an older claim): prefix and issue token' (Get-TicketBranchName -RecordedBranch '' -BoardBranch '' -IssueBranchToken 'PROJ-123' -BranchPrefix 'jb/' -TicketId '7') 'jb/PROJ-123'
    Check 'no board name, no issue: the ticket id' (Get-TicketBranchName -RecordedBranch '' -IssueBranchToken '' -BranchPrefix 'jb/' -TicketId '7') 'jb/ticket-7'

    # The folder a branch's worktree is made in. BranchNaming.WorktreeDirName is the board's copy,
    # which a rename moves the worktree to: the same cases are in TicketBranchNameTests.
    Check 'folder: a prefix is flattened' (Get-WorktreeDirName 'jb/PROJ-1') 'jb-PROJ-1'
    Check 'folder: path characters and spaces' (Get-WorktreeDirName 'a b\c:d') 'a-b-c-d'
    Check 'folder: no dash or dot at either end' (Get-WorktreeDirName '/jb/x.') 'jb-x'

    $nm = New-Hub 'naming'
    $nwt2 = Resolve-Worktree -RepoDir $nm.hub -WorktreeRoot $nm.wt -Skill 'speculate' -TicketId '7' `
        -RecordedBranch '' -BoardBranch 'jb/PROJ-123-open-the-link' -IssueBranchToken 'PROJ-123' -BaseBranch 'main' -BranchPrefix 'jb/' `
        -CopyFiles @() -Setup @() -ReviewBranch '' -MergeLocally $false
    Check 'speculate makes the branch under the board''s name' $nwt2.branch 'jb/PROJ-123-open-the-link'
    Check '... and it is a real branch in the hub' ([bool](git -C $nm.hub rev-parse --verify --quiet 'refs/heads/jb/PROJ-123-open-the-link')) $true

    # A rename from the drawer is git branch -m in the hub: the worktree's HEAD goes with it, and the
    # next run, handed the new name, finds the same worktree rather than making another.
    git -C $nm.hub branch -m 'jb/PROJ-123-open-the-link' 'jb/PROJ-123-renamed' *> $null
    $again = Resolve-Worktree -RepoDir $nm.hub -WorktreeRoot $nm.wt -Skill 'implement' -TicketId '7' `
        -RecordedBranch 'jb/PROJ-123-renamed' -BoardBranch 'jb/PROJ-123-renamed' -IssueBranchToken 'PROJ-123' -BaseBranch 'main' -BranchPrefix 'jb/' `
        -CopyFiles @() -Setup @() -ReviewBranch '' -MergeLocally $false
    Check 'after a rename, the next run attaches to the same worktree' (Get-FullPathKey $again.path) (Get-FullPathKey $nwt2.path)
    Check '... on the new name' (git -C $again.path rev-parse --abbrev-ref HEAD) 'jb/PROJ-123-renamed'
    Check '... and makes nothing new' $again.created $false
}
finally {
    # Worktree .git files are read-only on Windows; -Force is what removes them.
    Remove-Item -Path $root -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ""
if ($script:fail -eq 0) { Write-Host "ALL $($script:total) CHECKS PASSED" -ForegroundColor Green }
else { Write-Host "$($script:fail) of $($script:total) FAILED" -ForegroundColor Red }
exit $script:fail

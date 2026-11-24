# Exercises the slice catch-up half of data/worker.ps1 against real throwaway repositories: a
# catch-up ticket's work is one real merge commit of another branch into its slice, so the worker
# commits a merge left resolved but uncommitted, and at hand-off asks whether the branch holds that
# merge, still stands on the slice's own commits, and still merges with the slice.
#
# worker.ps1 cannot be dot-sourced - it is a script that works a claim - so its functions are lifted
# out of its syntax tree and defined here, with what they borrow from heartbeat-common.ps1 stubbed.
#
#   pwsh -NoProfile -ExecutionPolicy Bypass -File data/worker-catchup.tests.ps1
#
# ASCII ONLY - see heartbeat-common.ps1.

$ErrorActionPreference = 'Continue'
$worker = Join-Path $PSScriptRoot 'worker.ps1'

function Write-Log { param([string]$Message) }
function Invoke-WithMutex { param([string]$Name, [scriptblock]$Body, [int]$TimeoutMs) return & $Body }

$tree = [System.Management.Automation.Language.Parser]::ParseFile($worker, [ref]$null, [ref]$null)
foreach ($fn in $tree.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
    . ([scriptblock]::Create($fn.Extent.Text))
}

$env:GIT_TERMINAL_PROMPT = '0'
$root = Join-Path ([IO.Path]::GetTempPath()) ("whetstone-catchup-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
$script:fail = 0
$script:total = 0

function Check {
    param([string]$What, $Got, $Want)
    $script:total++
    if ("$Got" -eq "$Want") { Write-Host "ok    $What" -ForegroundColor DarkGray }
    else { $script:fail++; Write-Host "FAIL  $What - expected '$Want', got '$Got'" -ForegroundColor Red }
}

function Set-Line {
    param([string]$Dir, [string]$File, [string]$Text, [string]$Subject)
    Set-Content -Path (Join-Path $Dir $File) -Value $Text -Encoding ascii
    git -C $Dir add -A *> $null
    git -C $Dir commit -m $Subject *> $null
}

# main; slice/24-parent off it, and slice/32-child off the parent; then the parent and the child
# both change notify.txt, so the child cannot take the parent's latest without a conflict. The
# catch-up ticket's worktree is on its own branch, forked from the child's slice branch.
function New-Slices {
    param([string]$Name)
    $hub = Join-Path $root $Name
    New-Item -ItemType Directory -Path $hub -Force | Out-Null
    git -C $hub init -b main *> $null
    git -C $hub config user.email 'test@example.com'
    git -C $hub config user.name 'Test'
    git -C $hub config commit.gpgsign false
    Set-Line -Dir $hub -File 'notify.txt' -Text 'send' -Subject 'init'
    git -C $hub branch 'slice/24-parent' *> $null
    git -C $hub branch 'slice/32-child' 'slice/24-parent' *> $null

    $p = Join-Path $root "$Name-parent"
    git -C $hub worktree add $p 'slice/24-parent' *> $null
    Set-Line -Dir $p -File 'notify.txt' -Text "send`npush" -Subject 'Parent: send a push'
    $c = Join-Path $root "$Name-child"
    git -C $hub worktree add $c 'slice/32-child' *> $null
    Set-Line -Dir $c -File 'notify.txt' -Text "send`nwho" -Subject 'Child: say who gets it'
    Set-Line -Dir $c -File 'child.txt' -Text 'own' -Subject 'Child: its own file'

    $wt = Join-Path $root "$Name-ticket"
    git -C $hub worktree add -b 'jb/catch-up-32' $wt 'slice/32-child' *> $null
    return @{ hub = $hub; parent = $p; child = $c; wt = $wt }
}

# The merge a catch-up run makes: the parent merged in, the conflict resolved to keep both sides.
function Invoke-Merge {
    param($S, [switch]$Commit)
    git -C $S.wt -c core.editor=true merge --no-ff 'slice/24-parent' *> $null
    Set-Content -Path (Join-Path $S.wt 'notify.txt') -Value "send`npush`nwho" -Encoding ascii
    git -C $S.wt add -A *> $null
    if ($Commit) { git -C $S.wt -c core.editor=true commit --no-edit *> $null }
}

function Test-Shape { param($S) return Test-CatchUpBranch -WorkDir $S.wt -From 'slice/24-parent' -BaseRef 'slice/32-child' }

try {
    Write-Host "== Format-CatchUpNote"
    Check 'no catch-up -> no line' (Format-CatchUpNote -From '' -BaseRef 'slice/32-child') ''
    $note = Format-CatchUpNote -From 'slice/24-parent' -BaseRef 'slice/32-child'
    Check 'names the merge to make' ($note -like '*git merge --no-ff slice/24-parent*') 'True'
    Check 'forbids the rewrites' ($note -like '*No rebase, no squash*') 'True'

    Write-Host "== Test-CatchUpBranch"
    $a = New-Slices -Name 'a'
    $s = Test-Shape $a
    Check 'nothing merged yet -> does not hold the parent' $s.holdsFrom 'False'
    Invoke-Merge $a -Commit
    $s = Test-Shape $a
    Check 'merged -> holds the parent' $s.holdsFrom 'True'
    Check 'merged -> stands on the slice' $s.keepsSlice 'True'
    Check 'merged, slice where it was -> not behind' $s.behind 0
    Check 'the merge commit has two parents' (@("$(git -C $a.wt log -1 --format=%P)".Trim() -split ' ').Count) 2

    # The slice moves on: another of its tickets lands, on a file the catch-up did not touch.
    Set-Line -Dir $a.child -File 'other.txt' -Text 'more' -Subject 'Child: another ticket'
    $s = Test-Shape $a
    Check 'slice moved cleanly -> behind' $s.behind 1
    Check 'slice moved cleanly -> no conflict' $s.conflicts.Count 0
    # ...and then one that changes the very line the catch-up resolved.
    Set-Line -Dir $a.child -File 'notify.txt' -Text "send`nwho, and why" -Subject 'Child: say why'
    $s = Test-Shape $a
    Check 'slice moved onto the resolved line -> conflicts' ($s.conflicts -join ',') 'notify.txt'

    # A rebase onto the parent instead of a merge: the slice's commits are copies now.
    $b = New-Slices -Name 'b'
    git -C $b.wt -c core.editor=true rebase 'slice/24-parent' *> $null
    Set-Content -Path (Join-Path $b.wt 'notify.txt') -Value "send`npush`nwho" -Encoding ascii
    git -C $b.wt add -A *> $null
    $env:GIT_EDITOR = 'true'; git -C $b.wt rebase --continue *> $null; Remove-Item Env:GIT_EDITOR
    $s = Test-Shape $b
    Check 'rebased onto the parent -> holds the parent' $s.holdsFrom 'True'
    Check 'rebased onto the parent -> does not stand on the slice' $s.keepsSlice 'False'

    # The slice already had everything of the parent's: nothing was left to catch up.
    $c = New-Slices -Name 'c'
    git -C $c.child -c core.editor=true merge --no-ff 'slice/24-parent' *> $null
    Set-Content -Path (Join-Path $c.child 'notify.txt') -Value "send`npush`nwho" -Encoding ascii
    git -C $c.child add -A *> $null; git -C $c.child -c core.editor=true commit --no-edit *> $null
    $s = Test-Shape $c
    Check 'slice already holds the parent -> holds' $s.holdsFrom 'True'
    Check 'slice already holds the parent -> stands' $s.keepsSlice 'True'

    Write-Host "== Complete-CatchUpMerge"
    $d = New-Slices -Name 'd'
    Check 'no merge in progress -> nothing to do' ($null -eq (Complete-CatchUpMerge -WorkDir $d.wt)) 'True'
    git -C $d.wt -c core.editor=true merge --no-ff 'slice/24-parent' *> $null
    $r = Complete-CatchUpMerge -WorkDir $d.wt
    Check 'still unmerged -> refused' $r.ok 'False'
    Check 'still unmerged -> merge left in progress for the leftover net' ("$(git -C $d.wt rev-parse -q --verify MERGE_HEAD)".Trim().Length -gt 0) 'True'
    Invoke-Merge $d
    $r = Complete-CatchUpMerge -WorkDir $d.wt
    Check 'resolved and staged -> committed' $r.ok 'True'
    Check 'committed as a merge' (@("$(git -C $d.wt log -1 --format=%P)".Trim() -split ' ').Count) 2
    Check 'and the tree is clean' "$(git -C $d.wt status --porcelain)".Trim() ''
    Check 'and the shape holds' (Test-Shape $d).holdsFrom 'True'
}
finally {
    Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
}

Write-Host ""
if ($script:fail -gt 0) { Write-Host "$($script:fail) of $($script:total) FAILED" -ForegroundColor Red; exit 1 }
Write-Host "all $($script:total) passed" -ForegroundColor Green

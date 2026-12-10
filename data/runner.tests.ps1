# Exercises the parts of data/runner.ps1 that decide what a worker on a worker host sees: the host
# file, the claim rewritten to this machine's paths, the project kit unpacked over an old one, and
# what a check-in reports about the runs it holds. The loop itself talks to the board host's API and
# is proven by a live run (docs/worker-hosts-plan.md, step 9).
#
# runner.ps1 cannot be dot-sourced (it starts a loop), so its functions are lifted out of its
# syntax tree, as worker-base.tests.ps1 does for worker.ps1.
#
#   pwsh -NoProfile -ExecutionPolicy Bypass -File data/runner.tests.ps1
#
# ASCII ONLY - see heartbeat-common.ps1.

$ErrorActionPreference = 'Continue'
# The PowerShell running these tests starts the processes they watch, so a run under 7 proves the
# runner finds and starts 7's processes, and a run under 5.1 proves 5.1's.
$Self = (Get-Process -Id $PID).Path
# Hidden on Windows; elsewhere there are no windows and Start-Process refuses -WindowStyle.
$Hide = if ($IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{} }
# What runner.ps1 gets from heartbeat-common.ps1, which the lifted functions do not load.
$PsHost = $Self
. (Join-Path $PSScriptRoot 'process-table.ps1')
# ...and what runner.ps1 sets at its own top level.
$HiddenWindow = $Hide
$runner = Join-Path $PSScriptRoot 'runner.ps1'

function Write-Log { param([string]$Message) }
# What reaping this host's worktrees takes from the scripts runner.ps1 dot-sources.
. (Join-Path $PSScriptRoot 'worker-board.ps1')
. (Join-Path $PSScriptRoot 'worker-repos.ps1')
. (Join-Path $PSScriptRoot 'runner-reap.ps1')

$tree = [System.Management.Automation.Language.Parser]::ParseFile($runner, [ref]$null, [ref]$null)
foreach ($fn in $tree.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
    . ([scriptblock]::Create($fn.Extent.Text))
}

$root = Join-Path ([IO.Path]::GetTempPath()) ("whetstone-runner-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Path $root -Force | Out-Null
$script:fail = 0
$script:total = 0

function Check {
    param([string]$What, $Got, $Want)
    $script:total++
    if ("$Got" -eq "$Want") { Write-Host "ok    $What" -ForegroundColor DarkGray }
    else { $script:fail++; Write-Host "FAIL  $What - expected '$Want', got '$Got'" -ForegroundColor Red }
}

function Write-Json { param([string]$Path, [string]$Text) Set-Content -Path $Path -Value $Text -Encoding ascii }

# A claim shaped as claim-next returns it, with the board host's paths.
function New-Claim {
    param([string]$MemoryDir = 'C:\board\alpha\.claude\memory')
    return (@"
{ "ticket": { "id": 12, "phase": "NeedsImplementation", "branch": "t-12" }, "skill": "implement", "runId": 812,
  "project": { "key": "alpha", "projectPath": "C:\\board\\alpha", "worktreeRoot": "C:\\board\\.worktrees\\alpha",
               "dataDir": "C:\\board\\Whetstone\\data\\projects\\alpha", "skillsDir": "C:\\board\\Whetstone\\data\\projects\\alpha\\skills",
               "skillFile": "C:\\board\\Whetstone\\data\\projects\\alpha\\skills\\implement\\skill.md",
               "memoryDir": "$($MemoryDir -replace '\\', '\\')", "memoryIndex": "x", "baseBranch": "main", "mergeInsteadOfPr": true,
               "worktreeCopyFiles": [".env.local"] } }
"@ | ConvertFrom-Json)
}

try {
    # ---- Read-HostConfig -------------------------------------------------------
    Write-Host "== Read-HostConfig"
    $f = Join-Path $root 'host.json'
    Write-Json $f '{ "name": "bravo-host", "projects": { "alpha": { "path": "D:\\src\\alpha" }, "beta": { "path": "D:\\src\\beta", "worktreeRoot": "E:\\wt\\beta" }, "nopath": {} } }'
    $h = Read-HostConfig -Path $f
    Check 'reads: ok' $h.ok $true
    Check 'reads: name' $h.name 'bravo-host'
    Check 'reads: a project without a path is dropped' (@($h.projects.Keys | Sort-Object) -join ',') 'alpha,beta'
    Check 'reads: worktree root kept when given' $h.projects['beta'].worktreeRoot 'E:\wt\beta'

    Check 'missing file: refused' (Read-HostConfig -Path (Join-Path $root 'none.json')).ok $false
    Write-Json $f '{ "name": "bad name/", "projects": { "alpha": { "path": "D:\\a" } } }'
    Check 'bad name: refused' (Read-HostConfig -Path $f).ok $false
    Write-Json $f '{ "name": "bravo-host", "projects": {} }'
    Check 'no projects: refused' (Read-HostConfig -Path $f).ok $false
    Write-Json $f '{ not json'
    Check 'not json: refused' (Read-HostConfig -Path $f).ok $false
    Write-Json $f '{ "name": "bravo-host", "projects": { "alpha": { "path": "D:\\a" } } }'
    Check 'auto-update: on unless said otherwise' (Read-HostConfig -Path $f).autoUpdate $true
    Write-Json $f '{ "name": "bravo-host", "autoUpdate": false, "projects": { "alpha": { "path": "D:\\a" } } }'
    Check 'auto-update: off when host.json says false' (Read-HostConfig -Path $f).autoUpdate $false
    Write-Json $f '{ "name": "bravo-host", "autoUpdate": "no", "projects": { "alpha": { "path": "D:\\a" } } }'
    Check 'auto-update: anything but false leaves it on' (Read-HostConfig -Path $f).autoUpdate $true

    # ---- Convert-ClaimForHost --------------------------------------------------
    Write-Host "== Convert-ClaimForHost"
    # This machine's paths are spelled as this machine spells them; the claim's are the board
    # host's, which may be another kind of machine altogether.
    $src = [IO.Path]::Combine($root, 'src')
    $kitDir = [IO.Path]::Combine($root, 'Whetstone', 'data', 'projects', 'alpha')
    $c = Convert-ClaimForHost -Claim (New-Claim) -HostName 'bravo-host' -Map @{ path = [IO.Path]::Combine($src, 'alpha') + [IO.Path]::DirectorySeparatorChar; worktreeRoot = '' } -ProjectDir $kitDir
    Check 'stamped with the host' $c.host 'bravo-host'
    Check 'repo is the clone here' $c.project.projectPath ([IO.Path]::Combine($src, 'alpha'))
    Check 'worktree root defaults beside the clone, as the board host does' $c.project.worktreeRoot ([IO.Path]::Combine($src, '.worktrees', 'alpha'))
    Check 'data dir is the kit' $c.project.dataDir $kitDir
    Check "skill file is the kit's" $c.project.skillFile ([IO.Path]::Combine($kitDir, 'skills', 'implement', 'skill.md'))
    Check "notes are the kit's copy" $c.project.memoryDir ([IO.Path]::Combine($kitDir, '_notes'))
    Check "notes index is the kit's copy" $c.project.memoryIndex ([IO.Path]::Combine($kitDir, '_notes', 'MEMORY.md'))
    Check 'run id kept' $c.runId 812
    Check 'base and delivery kept' "$($c.project.baseBranch) $($c.project.mergeInsteadOfPr)" 'main True'
    Check 'branch kept' $c.ticket.branch 't-12'
    Check "the board host's data root, for the prompt's path rule" $c.boardDataRoot 'C:\board\Whetstone\data'

    $wt = [IO.Path]::Combine($root, 'wt')
    $c = Convert-ClaimForHost -Claim (New-Claim -MemoryDir '') -HostName 'bravo-host' -Map @{ path = [IO.Path]::Combine($src, 'alpha'); worktreeRoot = $wt } -ProjectDir $kitDir
    Check 'worktree root from host.json when given' $c.project.worktreeRoot $wt
    Check 'a project with no notes store still has none' "[$($c.project.memoryDir)]" '[]'

    Write-Host "== Get-BoardDataRoot"
    Check 'a Windows board host, read anywhere' (Get-BoardDataRoot 'C:\board\Whetstone\data\projects\alpha\') 'C:\board\Whetstone\data'
    Check 'a Mac board host, read anywhere' (Get-BoardDataRoot '/Users/josh/Whetstone/data/projects/alpha') '/Users/josh/Whetstone/data'
    Check 'none is none' "[$(Get-BoardDataRoot '')]" '[]'

    # ---- Install-ProjectKit ----------------------------------------------------
    Write-Host "== Install-ProjectKit"
    $src = Join-Path $root 'kit-src'
    New-Item -ItemType Directory -Path (Join-Path $src 'skills\implement') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $src '_notes') -Force | Out-Null
    Set-Content -Path (Join-Path $src 'skills\implement\skill.md') -Value 'new skill' -Encoding ascii
    Set-Content -Path (Join-Path $src 'guard.ps1') -Value '# new guard' -Encoding ascii
    Set-Content -Path (Join-Path $src '_notes\MEMORY.md') -Value 'notes' -Encoding ascii
    $zip = Join-Path $root 'kit.zip'
    Compress-Archive -Path (Join-Path $src '*') -DestinationPath $zip

    $proj = Join-Path $root 'projects\alpha'
    New-Item -ItemType Directory -Path (Join-Path $proj 'skills\old-phase') -Force | Out-Null
    Set-Content -Path (Join-Path $proj 'skills\old-phase\skill.md') -Value 'a skill since deleted on the board host' -Encoding ascii
    Set-Content -Path (Join-Path $proj 'guard.ps1') -Value '# old guard' -Encoding ascii

    Install-ProjectKit -ZipPath $zip -ProjectDir $proj
    Check 'kit: new skill in place' ((Get-Content (Join-Path $proj 'skills\implement\skill.md')) -join '') 'new skill'
    Check 'kit: guard replaced' ((Get-Content (Join-Path $proj 'guard.ps1')) -join '') '# new guard'
    Check 'kit: notes in place' (Test-Path (Join-Path $proj '_notes\MEMORY.md')) $true
    Check 'kit: a skill the board host no longer has is gone' (Test-Path (Join-Path $proj 'skills\old-phase')) $false

    # ---- Get-RunReport ---------------------------------------------------------
    Write-Host "== Get-RunReport"
    $done = Start-Process -FilePath $Self -ArgumentList '-NoProfile', '-Command', 'exit 7' -PassThru @Hide
    try { $null = $done.Handle } catch { }
    $done.WaitForExit()
    $live = Start-Process -FilePath $Self -ArgumentList '-NoProfile', '-Command', 'Start-Sleep 30' -PassThru @Hide
    try {
        $now = Get-Date
        $runs = @{
            5 = @{ Process = $live; Pid = $live.Id; TicketId = '12'; RunId = 812; Project = 'alpha'; StartedAt = $now; ExitCode = $null; ExitedAt = $null }
            6 = @{ Process = $done; Pid = $done.Id; TicketId = '13'; RunId = 813; Project = 'alpha'; StartedAt = $now; ExitCode = $null; ExitedAt = $now }
            7 = @{ Process = $null; Pid = $null; TicketId = '14'; RunId = 814; Project = 'alpha'; StartedAt = $now; ExitCode = 3; ExitedAt = $now }
        }
        $report = Get-RunReport -Runs $runs
        Check 'report: one entry per run, in slot order' (($report | ForEach-Object { $_.slot }) -join ',') '5,6,7'
        Check 'report: a live run is not exited' $report[0].exited $false
        Check 'report: a finished run carries its exit code' "$($report[1].exited) $($report[1].exitCode)" 'True 7'
        Check 'report: a run that never started reports why by its code' "$($report[2].exited) $($report[2].exitCode)" 'True 3'
        Check 'report: ids are numbers' "$($report[0].ticketId.GetType().Name) $($report[0].runId)" 'Int32 812'
        $json = @{ runs = $report } | ConvertTo-Json -Depth 6 -Compress
        Check 'report: serialises as a list' (($json | ConvertFrom-Json).runs.Count) 3
        $one = @{ runs = (Get-RunReport -Runs @{ 5 = $runs[5] }) } | ConvertTo-Json -Depth 6 -Compress
        Check 'report: a single run still serialises as a list' ($one -match '"runs":\[') $true
        $none = @{ runs = (Get-RunReport -Runs @{}) } | ConvertTo-Json -Depth 6 -Compress
        Check 'report: no runs serialises as an empty list' ($none -match '"runs":\[\]') $true
    }
    finally { try { $live.Kill() } catch { } }

    # ---- Get-UpdateAction ------------------------------------------------------
    Write-Host "== Get-UpdateAction"
    $a = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
    $b = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb'
    Check 'same commit: nothing to do' (Get-UpdateAction -Own $a -Board $a -LiveRuns 0 -Stopping $false -Enabled $true) 'none'
    Check 'same commit, other case: nothing to do' (Get-UpdateAction -Own $a -Board $a.ToUpper() -LiveRuns 0 -Stopping $false -Enabled $true) 'none'
    Check 'board named no commit: nothing to do' (Get-UpdateAction -Own $a -Board '' -LiveRuns 0 -Stopping $false -Enabled $true) 'none'
    Check 'own commit unknown: nothing to do' (Get-UpdateAction -Own '' -Board $b -LiveRuns 0 -Stopping $false -Enabled $true) 'none'
    Check 'differ with runs out: wait for them' (Get-UpdateAction -Own $a -Board $b -LiveRuns 2 -Stopping $false -Enabled $true) 'wait'
    Check 'differ, stopping: leave it' (Get-UpdateAction -Own $a -Board $b -LiveRuns 0 -Stopping $true -Enabled $true) 'none'
    Check 'differ, auto-update off: leave it' (Get-UpdateAction -Own $a -Board $b -LiveRuns 0 -Stopping $false -Enabled $false) 'none'
    Check 'differ and idle: update' (Get-UpdateAction -Own $a -Board $b -LiveRuns 0 -Stopping $false -Enabled $true) 'update'

    # ---- Off Windows PowerShell 5.1 ----------------------------------------------
    Write-Host "== Test-OnWindowsPowerShell / Get-PwshTaskAction"
    Check 'a runner on 5.1 is' (Test-OnWindowsPowerShell -Edition 'Desktop' -SupervisorName 'pwsh.exe') $true
    Check 'a runner on 7 under a 5.1 supervisor is' (Test-OnWindowsPowerShell -Edition 'Core' -SupervisorName 'powershell.exe') $true
    Check 'a 5.1 supervisor named another case is' (Test-OnWindowsPowerShell -Edition 'Core' -SupervisorName 'PowerShell.EXE') $true
    Check 'on 7 under 7 is not' (Test-OnWindowsPowerShell -Edition 'Core' -SupervisorName 'pwsh.exe') $false
    Check 'on 7 with no supervisor is not' (Test-OnWindowsPowerShell -Edition 'Core' -SupervisorName '') $false
    $pw = 'C:\Program Files\PowerShell\7\pwsh.exe'
    $taskArgs = '-WindowStyle Hidden -ExecutionPolicy Bypass -File C:\Whetstone\data\runner.ps1 -HostFile D:\h.json'
    $n = Get-PwshTaskAction -Execute 'powershell.exe' -Arguments $taskArgs -PsHost $pw
    Check 'a task on powershell.exe moves to 7' $n.Execute $pw
    Check 'keeping its arguments word for word' $n.Arguments $taskArgs
    Check 'a full, quoted path to 5.1 moves too' ((Get-PwshTaskAction -Execute '"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"' -Arguments $taskArgs -PsHost $pw).Execute) $pw
    Check 'a task already on pwsh is left' (Get-PwshTaskAction -Execute 'pwsh.exe' -Arguments $taskArgs -PsHost $pw) $null
    Check 'a task on a full pwsh path is left' (Get-PwshTaskAction -Execute $pw -Arguments $taskArgs -PsHost $pw) $null
    Check 'an action that is something else is left' (Get-PwshTaskAction -Execute 'cmd.exe' -Arguments '/c x.bat' -PsHost $pw) $null

    # ---- Update-OwnCheckout, against real repos -------------------------------
    Write-Host "== Update-OwnCheckout"
    $env:GIT_TERMINAL_PROMPT = '0'
    function New-Commit { param([string]$Dir, [string]$Text)
        Add-Content -Path (Join-Path $Dir 'f.txt') -Value $Text -Encoding ascii
        git -C $Dir add -A *> $null; git -C $Dir commit -q -m $Text *> $null
        return "$(git -C $Dir rev-parse HEAD)".Trim()
    }
    function New-Checkouts { param([string]$Name)
        $boardRepo = Join-Path $root "$Name-board"
        New-Item -ItemType Directory -Path $boardRepo -Force | Out-Null
        git -C $boardRepo init -q -b main *> $null
        git -C $boardRepo config user.email t@example.com; git -C $boardRepo config user.name T; git -C $boardRepo config commit.gpgsign false
        $null = New-Commit $boardRepo 'one'
        $here = Join-Path $root "$Name-worker"
        git clone -q $boardRepo $here *> $null
        git -C $here config user.email t@example.com; git -C $here config user.name T; git -C $here config commit.gpgsign false
        return @{ board = $boardRepo; here = $here }
    }

    $c = New-Checkouts 'ff'
    $target = New-Commit $c.board 'two'
    $null = New-Commit $c.board 'three, past the board host'
    git -C $c.board checkout -q $target *> $null   # the board host is on 'two', origin has more
    $r = Update-OwnCheckout -Repo $c.here -Sha $target
    Check 'a commit only origin has: fetched and moved to' "$($r.ok) $($r.state)" 'True moved'
    Check '... to exactly the board host commit, not the tip' "$(git -C $c.here rev-parse HEAD)".Trim() $target

    $c = New-Checkouts 'present'
    $target = New-Commit $c.board 'two'
    git -C $c.here fetch -q origin *> $null
    Check 'already fetched: moved' (Update-OwnCheckout -Repo $c.here -Sha $target).state 'moved'

    $c = New-Checkouts 'missing'
    $r = Update-OwnCheckout -Repo $c.here -Sha 'cccccccccccccccccccccccccccccccccccccccc'
    Check 'a commit origin does not have: missing, nothing moved' "$($r.ok) $($r.state)" 'False missing'

    $c = New-Checkouts 'dirty'
    $target = New-Commit $c.board 'two'
    Add-Content -Path (Join-Path $c.here 'f.txt') -Value 'a person editing' -Encoding ascii
    $before = "$(git -C $c.here rev-parse HEAD)".Trim()
    $r = Update-OwnCheckout -Repo $c.here -Sha $target
    Check 'modified tracked files: refused' "$($r.ok) $($r.state)" 'False dirty'
    Check '... and nothing moved' "$(git -C $c.here rev-parse HEAD)".Trim() $before

    $c = New-Checkouts 'untracked'
    $target = New-Commit $c.board 'two'
    Set-Content -Path (Join-Path $c.here 'host.json') -Value '{}' -Encoding ascii
    Check 'an untracked file (host.json, say) does not stop it' (Update-OwnCheckout -Repo $c.here -Sha $target).state 'moved'

    $c = New-Checkouts 'backwards'
    $old = "$(git -C $c.board rev-parse HEAD)".Trim()
    $ahead = New-Commit $c.here 'here, ahead of the board'
    $r = Update-OwnCheckout -Repo $c.here -Sha $old
    Check 'a board host behind this checkout: followed' "$($r.ok) $($r.state)" 'True rewound'
    Check '... onto exactly its commit' "$(git -C $c.here rev-parse HEAD)".Trim() $old
    Check '... with the old commit kept as a branch' "$(git -C $c.here rev-parse $r.backup)".Trim() $ahead
    Check '... named for when and what' ($r.backup -match '^runner-backup/\d{8}-\d{6}-[0-9a-f]{7}$') $true

    # What a rebase on the board host looks like from here: the commit this checkout followed is
    # replaced by a copy of itself on a new base.
    $c = New-Checkouts 'rebased'
    $followed = New-Commit $c.board 'ours'
    git -C $c.here fetch -q origin *> $null; git -C $c.here merge -q --ff-only $followed *> $null
    git -C $c.board reset -q --hard HEAD~1 *> $null
    $null = New-Commit $c.board 'theirs, from origin'
    $rebased = New-Commit $c.board 'ours, rebased'
    $r = Update-OwnCheckout -Repo $c.here -Sha $rebased
    Check 'a board host that rebased: followed' "$($r.ok) $($r.state)" 'True rewound'
    Check '... onto its new commit' "$(git -C $c.here rev-parse HEAD)".Trim() $rebased
    Check '... the commit it had followed kept' "$(git -C $c.here rev-parse $r.backup)".Trim() $followed

    $c = New-Checkouts 'sideways'
    $target = New-Commit $c.board 'board went one way'
    $mine = New-Commit $c.here 'this went another'
    $r = Update-OwnCheckout -Repo $c.here -Sha $target -FollowRewrites $false
    Check 'diverged, with followRewrites off: refused' "$($r.ok) $($r.state)" 'False not-ff'
    Check '... and nothing moved' "$(git -C $c.here rev-parse HEAD)".Trim() $mine
    Check '... and no backup made' "$(git -C $c.here branch --list 'runner-backup/*')".Trim() ''

    $c = New-Checkouts 'sideways-dirty'
    $target = New-Commit $c.board 'board went one way'
    $mine = New-Commit $c.here 'this went another'
    Add-Content -Path (Join-Path $c.here 'f.txt') -Value 'a person editing' -Encoding ascii
    $r = Update-OwnCheckout -Repo $c.here -Sha $target
    Check 'a rewrite over modified tracked files: still refused' "$($r.ok) $($r.state)" 'False dirty'
    Check '... and nothing moved' "$(git -C $c.here rev-parse HEAD)".Trim() $mine

    $c = New-Checkouts 'prune'
    foreach ($i in 1..12) { git -C $c.here branch ("runner-backup/20260101-0000{0:d2}-abcdef0" -f $i) *> $null }
    Remove-OldBackups -Repo $c.here
    $left = @(git -C $c.here for-each-ref --format='%(refname:short)' 'refs/heads/runner-backup/')
    Check 'only the newest ten backups are kept' $left.Count 10
    Check '... the oldest go first' ($left -contains 'runner-backup/20260101-000001-abcdef0') $false

    Write-Host "== update-runner.ps1: finding the runner"
    $upd = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'update-runner.ps1'), [ref]$null, [ref]$null)
    foreach ($fn in $upd.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)) { . ([scriptblock]::Create($fn.Extent.Text)) }
    $common = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'heartbeat-common.ps1'), [ref]$null, [ref]$null)
    . ([scriptblock]::Create(($common.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -eq 'Test-RunsScript' }, $false) | Select-Object -First 1).Extent.Text))
    $standIn = Join-Path $root 'standin\data'
    New-Item -ItemType Directory -Path $standIn -Force | Out-Null
    $RunnerScript = Join-Path $standIn 'runner.ps1'
    Set-Content -Path $RunnerScript -Value 'Start-Sleep 30' -Encoding ascii
    $elsewhere = Join-Path $root 'elsewhere\runner.ps1'
    New-Item -ItemType Directory -Path (Split-Path $elsewhere) -Force | Out-Null
    Set-Content -Path $elsewhere -Value 'Start-Sleep 30' -Encoding ascii
    Check 'no runner running: none found' @(Get-RunnerProcesses).Count 0
    $p1 = Start-Process -FilePath $Self -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $RunnerScript) -PassThru @Hide
    $p2 = Start-Process -FilePath $Self -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $elsewhere) -PassThru @Hide
    try {
        Start-Sleep -Milliseconds 800
        $found = @(Get-RunnerProcesses)
        Check 'this checkout''s runner is found' (@($found | ForEach-Object { $_.ProcessId }) -contains $p1.Id) $true
        Check '... and another checkout''s runner.ps1 is not' (@($found | ForEach-Object { $_.ProcessId }) -contains $p2.Id) $false
    }
    finally { foreach ($p in $p1, $p2) { try { $p.Kill() } catch { } } }
    Check 'no scheduled task runs a stand-in: none found' ($null -eq (Find-RunnerTask -Script $RunnerScript)) $true
    Check 'a task''s -HostFile is read, quoted' (Get-HostFileArg '-File C:\W\data\runner.ps1 -HostFile "D:\cfg\my host.json"') 'D:\cfg\my host.json'
    Check '... or bare' (Get-HostFileArg '-File C:\W\data\runner.ps1 -HostFile D:\cfg\host.json') 'D:\cfg\host.json'
    Check '... and none is none' (Get-HostFileArg '-File C:\W\data\runner.ps1') ''
    $otherCheckout = Join-Path $root 'other-checkout'
    $otherRunner = Join-Path $otherCheckout 'data\runner.ps1'
    New-Item -ItemType Directory -Path (Split-Path $otherRunner) -Force | Out-Null
    Set-Content -Path $otherRunner -Value 'Start-Sleep 30' -Encoding ascii
    $p3 = Start-Process -FilePath $Self -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $otherRunner) -PassThru @Hide
    $p4 = Start-Process -FilePath $Self -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $RunnerScript) -PassThru @Hide
    try {
        Start-Sleep -Milliseconds 800
        $others = @(Find-OtherRunners)
        Check 'a runner running from another checkout is named by its folder' ($others -contains [IO.Path]::GetFullPath($otherCheckout)) $true
        Check '... and this checkout''s own is not' ($others -contains [IO.Path]::GetFullPath((Split-Path -Parent $standIn))) $false
    }
    finally { foreach ($p in $p3, $p4) { try { $p.Kill() } catch { } } }

    Write-Host "== Read-HostConfig followRewrites\"
    $hf = Join-Path $root 'host-follow.json'
    Write-Json $hf '{ "name": "bravo-host", "projects": { "alpha": { "path": "D:\\src\\alpha" } } }'
    Check 'followRewrites is on unless it says otherwise' (Read-HostConfig -Path $hf).followRewrites $true
    Write-Json $hf '{ "name": "bravo-host", "followRewrites": false, "projects": { "alpha": { "path": "D:\\src\\alpha" } } }'
    Check '... and off when it says false' (Read-HostConfig -Path $hf).followRewrites $false

    # ---- Invoke-RunnerSupervisor, with a stand-in for the runner ----------------
    Write-Host "== Invoke-RunnerSupervisor"
    $RunnerUpdatedExit = 75
    $count = Join-Path $root 'starts.txt'
    $standIn = Join-Path $root 'stand-in.ps1'
    # Exits 75 ("updated, start me again") the first time, then 3.
    Set-Content -Path $standIn -Encoding ascii -Value @"
Add-Content -Path '$count' -Value 'x'
if (@(Get-Content '$count').Count -lt 2) { exit 75 }
exit 3
"@
    $code = Invoke-RunnerSupervisor -ChildArgs @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $standIn) -PauseSeconds 0
    Check 'started again after an update, and once more only' @(Get-Content $count).Count 2
    Check 'ends with the first other exit code' $code 3

    # ---- Test-SupervisorAlive ---------------------------------------------------
    # The supervisor can die (a closed console, a Ctrl+C) and leave the runner running. After an
    # update the runner must know whether anything will start it again.
    Write-Host "== Test-SupervisorAlive"
    $common = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'heartbeat-common.ps1'), [ref]$null, [ref]$null)
    . ([scriptblock]::Create(($common.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -eq 'Test-RunsScript' }, $false) | Select-Object -First 1).Extent.Text))
    $DataRoot = Join-Path $root 'sup-data'
    New-Item -ItemType Directory -Path $DataRoot -Force | Out-Null
    $fakeRunner = Join-Path $DataRoot 'runner.ps1'
    $otherScript = Join-Path $DataRoot 'something-else.ps1'
    Set-Content -Path $fakeRunner -Value 'Start-Sleep 30' -Encoding ascii
    Set-Content -Path $otherScript -Value 'Start-Sleep 30' -Encoding ascii
    $sup = Start-Process -FilePath $Self -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $fakeRunner) -PassThru @Hide
    $other = Start-Process -FilePath $Self -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $otherScript) -PassThru @Hide
    try {
        Start-Sleep -Milliseconds 800
        Check 'a live supervisor running this runner.ps1' (Test-SupervisorAlive -SupervisorPid $sup.Id) $true
        Check 'a live process that is something else (a reused pid)' (Test-SupervisorAlive -SupervisorPid $other.Id) $false
        Check 'none given' (Test-SupervisorAlive -SupervisorPid 0) $false
        $sup.Kill(); $sup.WaitForExit()
        Check 'a supervisor that has gone' (Test-SupervisorAlive -SupervisorPid $sup.Id) $false
    }
    finally { foreach ($p in $sup, $other) { try { $p.Kill() } catch { } } }

    # ---- The Claude account the board chose -------------------------------------------
    # Which logins this machine has is heartbeat-common.ps1's, which cannot be dot-sourced here
    # (it reads the config and starts a provider), so those functions are lifted out of it too.
    Write-Host "== Get-ClaudeLogins"
    $common = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'heartbeat-common.ps1'), [ref]$null, [ref]$null)
    foreach ($lifted in 'Get-ClaudeProfilePath', 'Get-ClaudeCredentialsPath', 'Get-ClaudeKeychainService', 'Test-ClaudeLogin', 'Read-ClaudeIdentity', 'Get-ClaudeLogins',
                        'Test-ClaudeCredentialsAlive', 'Test-ClaudeAuthFailure', 'Get-ClaudeDeadLoginFile', 'Get-ClaudeCredentialsStamp', 'Set-ClaudeLoginDead', 'Test-ClaudeLoginMarkedDead') {
        . ([scriptblock]::Create(($common.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -eq $lifted }, $false) | Select-Object -First 1).Extent.Text))
    }
    $script:ClaudeIdentityCache = @{}
    $RunDir = Join-Path $root 'run'
    New-Item -ItemType Directory -Path $RunDir -Force | Out-Null
    # A login as the CLI writes it: an access token for hours, a refresh token for weeks.
    $soon = [datetimeoffset]::UtcNow.AddHours(8).ToUnixTimeMilliseconds()
    $later = [datetimeoffset]::UtcNow.AddDays(30).ToUnixTimeMilliseconds()
    $past = [datetimeoffset]::UtcNow.AddDays(-1).ToUnixTimeMilliseconds()
    $liveLogin = "{ `"claudeAiOauth`": { `"accessToken`": `"a`", `"expiresAt`": $soon, `"refreshToken`": `"r`", `"refreshTokenExpiresAt`": $later } }"
    # No keychain here, whoever is signed in on the machine running this.
    $script:ClaudeKeychainProbe = { param($service) $false }
    $home1 = Join-Path $root 'home'
    $second = Join-Path $root 'logins\second'
    $third = Join-Path $root 'logins\third'
    foreach ($d in (Join-Path $home1 '.claude'), $second, $third) { New-Item -ItemType Directory -Path $d -Force | Out-Null }
    # The CLI's own login: profile beside ~/.claude, credentials inside it.
    Write-Json (Join-Path $home1 '.claude.json') '{ "oauthAccount": { "accountUuid": "uuid-a", "emailAddress": "a@example.com" } }'
    Write-Json (Join-Path $home1 '.claude\.credentials.json') $liveLogin
    Write-Json (Join-Path $second '.claude.json') '{ "oauthAccount": { "accountUuid": "uuid-b" } }'
    Write-Json (Join-Path $second '.credentials.json') $liveLogin
    # Signed in once and signed out: a profile, no credentials.
    Write-Json (Join-Path $third '.claude.json') '{ "oauthAccount": { "accountUuid": "uuid-c" } }'
    $script:Accounts = @(
        [pscustomobject]@{ name = 'Second'; configDir = $second },
        [pscustomobject]@{ name = 'second'; configDir = $third },
        [pscustomobject]@{ name = 'Third'; configDir = $third },
        [pscustomobject]@{ name = 'NoDir'; configDir = '' })
    function Get-Global { param([string]$Key) if ($Key -eq 'claudeAccounts') { return $script:Accounts } return $null }
    $savedProfile = $env:USERPROFILE; $savedDir = $env:CLAUDE_CONFIG_DIR
    try {
        $env:USERPROFILE = $home1
        Remove-Item Env:CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
        $logins = @(Get-ClaudeLogins)
        Check 'signed-in logins only, the CLI''s own first' (($logins | ForEach-Object { "$($_.name)=$($_.uuid)" }) -join ',') 'Default=uuid-a,Second=uuid-b'
        Check 'the CLI''s own login has no folder of its own' "$($logins[0].configDir)" ''
        Check 'an email when the profile has one' "$($logins[0].email)" 'a@example.com'

        # On macOS the CLI keeps the login in the keychain and writes no credential file.
        $keychained = Get-ClaudeKeychainService -ConfigDir $third
        Check 'the default login''s keychain item has no suffix' (Get-ClaudeKeychainService -ConfigDir '') 'Claude Code-credentials'
        Check 'a login folder''s item is suffixed by its hash' ($keychained -match '^Claude Code-credentials-[0-9a-f]{8}$') $true
        $script:ClaudeKeychainProbe = { param($service) $service -eq $keychained }
        Check 'a login kept in the keychain counts' ((@(Get-ClaudeLogins) | ForEach-Object { $_.name }) -join ',') 'Default,Second,Third'
        $script:ClaudeKeychainProbe = { param($service) $false }

        Write-Host "== A login that can no longer sign in"
        $at = [datetimeoffset]::UtcNow
        Check 'both tokens usable' (Test-ClaudeCredentialsAlive -Text $liveLogin -Now $at) $true
        Check 'access token spent, refresh token good' (Test-ClaudeCredentialsAlive -Now $at -Text "{ `"claudeAiOauth`": { `"accessToken`": `"a`", `"expiresAt`": $past, `"refreshToken`": `"r`", `"refreshTokenExpiresAt`": $later } }") $true
        Check 'both tokens empty' (Test-ClaudeCredentialsAlive -Now $at -Text '{ "claudeAiOauth": { "accessToken": "", "refreshToken": "" } }') $false
        Check 'access spent, refresh past its own expiry' (Test-ClaudeCredentialsAlive -Now $at -Text "{ `"claudeAiOauth`": { `"accessToken`": `"a`", `"expiresAt`": $past, `"refreshToken`": `"r`", `"refreshTokenExpiresAt`": $past } }") $false
        Check 'access spent, no refresh token' (Test-ClaudeCredentialsAlive -Now $at -Text "{ `"claudeAiOauth`": { `"accessToken`": `"a`", `"expiresAt`": $past } }") $false
        Check 'a refresh token with no expiry does not expire' (Test-ClaudeCredentialsAlive -Now $at -Text '{ "claudeAiOauth": { "refreshToken": "r" } }') $true
        Check 'no Claude login in the file at all' (Test-ClaudeCredentialsAlive -Now $at -Text '{ "mcpOAuth": {} }') $false
        Check 'a file caught mid-write is not a logout' (Test-ClaudeCredentialsAlive -Now $at -Text '{ "claudeAiOauth": { "acc') $true

        $secondCreds = Join-Path $second '.credentials.json'
        Write-Json $secondCreds '{ "claudeAiOauth": { "accessToken": "", "refreshToken": "" } }'
        Check 'a login with empty tokens is not reported' ((@(Get-ClaudeLogins) | ForEach-Object { $_.name }) -join ',') 'Default'
        Write-Json $secondCreds $liveLogin

        Write-Host "== A login a run found dead"
        Check 'the CLI refusing to sign in' (Test-ClaudeAuthFailure -Text 'Failed to authenticate. API Error: 401 {"type":"error","error":{"type":"authentication_error"}}') $true
        Check '... or asking for /login' (Test-ClaudeAuthFailure -Text 'Invalid API key - Please run /login') $true
        Check 'a usage limit is not a login' (Test-ClaudeAuthFailure -Text "You've hit your session limit - resets 8pm") $false
        Set-ClaudeLoginDead -ConfigDir $second -Until (Get-Date).AddMinutes(60) -Text 'Failed to authenticate' -TicketId 7
        Check 'a login marked dead here is not reported' ((@(Get-ClaudeLogins) | ForEach-Object { $_.name }) -join ',') 'Default'
        Check '... the mark is the login''s, not the CLI''s own' (Test-Path (Get-ClaudeDeadLoginFile -ConfigDir '')) $false
        (Get-Item -LiteralPath $secondCreds -Force).LastWriteTimeUtc = (Get-Date).ToUniversalTime().AddMinutes(1)
        Check 'signed in again (its file rewritten): reported again' ((@(Get-ClaudeLogins) | ForEach-Object { $_.name }) -join ',') 'Default,Second'
        Check '... and the lapsed mark is gone' (Test-Path (Get-ClaudeDeadLoginFile -ConfigDir $second)) $false
        Set-ClaudeLoginDead -ConfigDir $second -Until (Get-Date).AddMinutes(-1) -Text 'Failed to authenticate'
        Check 'a mark past its hour lapses by itself' ((@(Get-ClaudeLogins) | ForEach-Object { $_.name }) -join ',') 'Default,Second'
        Set-ClaudeLoginDead -ConfigDir '' -Until (Get-Date).AddMinutes(60) -Text 'Failed to authenticate'
        Check 'the CLI''s own login can be marked too' ((@(Get-ClaudeLogins) | ForEach-Object { $_.name }) -join ',') 'Second'
        Remove-Item (Get-ClaudeDeadLoginFile -ConfigDir '') -Force

        Write-Host "== Find-LoginAccountId"
        Check 'a pause from a login folder names its account' (Find-LoginAccountId -Logins $logins -ConfigDir "$second\") 'uuid-b'
        Check 'a pause with no folder is the CLI''s own' (Find-LoginAccountId -Logins $logins -ConfigDir '') 'uuid-a'
        Check 'a folder that is no login here names none' "$(Find-LoginAccountId -Logins $logins -ConfigDir $third)" ''
    }
    finally {
        $env:USERPROFILE = $savedProfile
        if ($savedDir) { $env:CLAUDE_CONFIG_DIR = $savedDir } else { Remove-Item Env:CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue }
    }

    Write-Host "== Set-ClaimClaudeAccount"
    $claim = New-Claim
    $order = [pscustomobject]@{ kind = 'start'; claude = $null }
    Check 'no choice from the board: nothing added' "$(Set-ClaimClaudeAccount -Claim $claim -Order $order -Logins $logins)" ''
    Check '... and the claim carries no account' ($null -eq $claim.claudeAccount) $true
    $order = [pscustomobject]@{ claude = [pscustomobject]@{ gated = $false; reason = 'Smart switch is off' } }
    $null = Set-ClaimClaudeAccount -Claim $claim -Order $order -Logins $logins
    Check 'the switch off: nothing added' ($null -eq $claim.claudeAccount) $true

    $claim = New-Claim
    $order = [pscustomobject]@{ claude = [pscustomobject]@{ gated = $true; accountId = 'UUID-B'; account = 'Work'; reason = 'x' } }
    Check 'an account this machine has: no refusal' "$(Set-ClaimClaudeAccount -Claim $claim -Order $order -Logins $logins)" ''
    Check '... its folder, by id whatever the case' $claim.claudeAccount.configDir $second
    Check '... and the board''s name for it' $claim.claudeAccount.account 'Work'

    $claim = New-Claim
    $savedDir = $env:CLAUDE_CONFIG_DIR
    Remove-Item Env:CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
    $order = [pscustomobject]@{ claude = [pscustomobject]@{ gated = $true; accountId = 'uuid-a'; account = 'A' } }
    $null = Set-ClaimClaudeAccount -Claim $claim -Order $order -Logins $logins
    Check 'the CLI''s own login: an empty folder' "$($claim.claudeAccount.configDir)" ''
    Check '... gated, not refused' "$($claim.claudeAccount.gated) $($claim.claudeAccount.refused)" 'True '
    if ($savedDir) { $env:CLAUDE_CONFIG_DIR = $savedDir }

    $claim = New-Claim
    $order = [pscustomobject]@{ claude = [pscustomobject]@{ gated = $true; accountId = 'uuid-z'; account = 'Gone' } }
    Check 'an account signed out since the check-in refuses the run' (Set-ClaimClaudeAccount -Claim $claim -Order $order -Logins $logins) 'the board chose Claude account Gone, which this computer has no login for'

    $claim = New-Claim
    $order = [pscustomobject]@{ claude = [pscustomobject]@{ gated = $true; accountId = $null; reason = 'A weekly 85% >= 80%' } }
    Check 'no account under its limits: the run is not refused here' "$(Set-ClaimClaudeAccount -Claim $claim -Order $order -Logins $logins)" ''
    Check '... the worker is told why, to turn a Claude phase down' $claim.claudeAccount.refused 'A weekly 85% >= 80%'
    Check '... with no folder' "$($claim.claudeAccount.configDir)" ''

    # ---- QA's browser install ----------------------------------------------------------
    Write-Host "== Test-PlaywrightInstall"
    $PlaywrightInstallingMarker = '.installing'
    $pw = Join-Path $root 'playwright-mcp'
    New-Item -ItemType Directory -Path $pw -Force | Out-Null
    Write-Json (Join-Path $pw 'package.json') '{ "dependencies": { "@playwright/mcp": "0.0.84" } }'
    $s = Test-PlaywrightInstall -Dir $pw
    Check 'nothing installed: not ready' $s.ok $false
    Check '... and says what it wants' $s.pinned '0.0.84'
    $mcp = Join-Path $pw 'node_modules\@playwright\mcp'
    New-Item -ItemType Directory -Path $mcp -Force | Out-Null
    Write-Json (Join-Path $mcp 'package.json') '{ "version": "0.0.80" }'
    Check 'an older version: not ready, so it is installed again' (Test-PlaywrightInstall -Dir $pw).ok $false
    Write-Json (Join-Path $mcp 'package.json') '{ "version": "0.0.84" }'
    Check 'the pinned version: ready' (Test-PlaywrightInstall -Dir $pw).ok $true
    Set-Content -LiteralPath (Join-Path $pw '.installing') -Value 'npm ci started' -Encoding ascii
    Check 'an install under way (or one a runner died in): not ready' (Test-PlaywrightInstall -Dir $pw).ok $false

    # ---- Which PowerShell the fleet starts ---------------------------------------------
    # Get-PsHost is heartbeat-common.ps1's too. Mirrors PowerShellHost in C#.
    Write-Host "== Get-PsHost"
    . ([scriptblock]::Create(($common.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -eq 'Get-PsHost' }, $false) | Select-Object -First 1).Extent.Text))
    function Get-Global { param([string]$Key) if ($Key -eq 'psHost') { return 'powershell' } return $null }
    $got = Get-PsHost
    Check 'never Windows PowerShell, whatever an old psHost setting says' ($got -notmatch '(?i)(^|[\\/])powershell(\.exe)?$') $true
    if (-not $IsWindows -and $PSVersionTable.PSEdition -eq 'Core') {
        # Off Windows, by name: this very PowerShell's path can be Homebrew's inner binary, which skips
        # the wrapper that tells it where its .NET is.
        Check 'run on 7: pwsh by name, off Windows' $got 'pwsh'
    }
    elseif ($PSVersionTable.PSEdition -eq 'Core') {
        Check 'run on 7: this very PowerShell' $got $Self
    }
    else {
        $installed = Join-Path $env:ProgramFiles 'PowerShell\7\pwsh.exe'
        $want = if (Get-Command 'pwsh.exe' -CommandType Application -ErrorAction SilentlyContinue) { 'a pwsh.exe' }
                elseif (Test-Path -LiteralPath $installed) { 'a pwsh.exe' } else { 'pwsh' }
        $shown = if ($got -like '*pwsh.exe') { 'a pwsh.exe' } else { $got }
        Check 'run on 5.1: 7 where it is installed, else pwsh by name' $shown $want
    }

    # ---- A ticket's copies here go once no run holds it (docs/capture-retention.md) ----
    $hd = Join-Path $root 'copies-data'
    $old = (Get-Date).AddHours(-3)
    function New-Copy { param([string]$Rel, [datetime]$At)
        $f = Join-Path $hd $Rel
        New-Item -ItemType Directory -Path (Split-Path -Parent $f) -Force | Out-Null
        [IO.File]::WriteAllBytes($f, [byte[]](1, 2, 3))
        (Get-Item -LiteralPath $f).LastWriteTime = $At
        $d = Get-Item -LiteralPath (Split-Path -Parent $f)
        while ($d.FullName.Length -gt $hd.Length) { $d.LastWriteTime = $At; $d = $d.Parent }
    }
    New-Copy 'qa-captures/12/shot.png' $old
    New-Copy 'qa-captures/12/sub/page.md' $old
    New-Copy 'issue-attachments/12/from-PROJ-1/mock.png' $old
    New-Copy 'ticket-files/12/log.txt' $old
    New-Copy 'discovery/12/runs/20261115-053000/video-2026-11-15T05-30-00-000Z.webm' $old
    New-Copy 'qa-captures/13/shot.png' $old
    New-Copy 'qa-captures/14/shot.png' (Get-Date)
    New-Copy 'qa-captures/notes/readme.txt' $old
    $gone = @(Remove-HostTicketCopies -DataRoot $hd -Keep @(13))
    Check 'copies: an old ticket nobody holds goes from every store' (@($gone | Sort-Object) -join ',') 'discovery/12,issue-attachments/12,qa-captures/12,ticket-files/12'
    Check 'copies: ... and is off the disk' (Test-Path (Join-Path $hd 'qa-captures/12')) $false
    Check 'copies: a ticket a run here holds is kept' (Test-Path (Join-Path $hd 'qa-captures/13/shot.png')) $true
    Check 'copies: one written to in the last hour is kept' (Test-Path (Join-Path $hd 'qa-captures/14/shot.png')) $true
    Check 'copies: a folder not named by a ticket is not this sweep''s' (Test-Path (Join-Path $hd 'qa-captures/notes/readme.txt')) $true
    Check 'copies: no data folders, nothing to do' (@(Remove-HostTicketCopies -DataRoot (Join-Path $root 'no-such-data')).Count) 0

    # ---- This host's worktrees ------------------------------------------------------
    Write-Host "== Get-HostWorktreeRoot / Get-HostDisks"
    Check 'root: host.json names one' (Get-HostWorktreeRoot -Key 'beta' -Map @{ path = 'D:\src\beta'; worktreeRoot = 'E:\wt\beta' }) 'E:\wt\beta'
    $derived = Get-HostWorktreeRoot -Key 'alpha' -Map @{ path = (Join-Path $root 'src/alpha'); worktreeRoot = '' }
    Check 'root: otherwise .worktrees/<key> beside the clone' $derived ([IO.Path]::Combine($root, 'src', '.worktrees', 'alpha'))
    $disks = @(Get-HostDisks -Folders @($root, (Join-Path $root 'not-made-yet/deeper'), ''))
    Check 'disks: two folders on one drive are one drive' $disks.Count 1
    Check 'disks: ... with its free space' ($disks[0].freeBytes -gt 0 -and $disks[0].totalBytes -ge $disks[0].freeBytes) $true
    Check 'disks: ... named by its root, not the folder' ($root.StartsWith($disks[0].root.TrimEnd([IO.Path]::DirectorySeparatorChar)) -and $disks[0].root -ne $root) $true

    Write-Host "== Get-HeldWorktreeNames"
    $claimHeld = Get-HeldWorktreeNames -Claims @(
        [pscustomobject]@{ ticket = [pscustomobject]@{ id = 7; branch = ''; review = $null }; branchName = 'jb/PROJ-7' },
        [pscustomobject]@{ ticket = [pscustomobject]@{ id = 8; branch = 'tk-8'; review = [pscustomobject]@{ sourceBranch = 'feature/x' } }; branchName = '' })
    Check 'held: the branch the board named, before the ticket records it' ($claimHeld['b:jb/PROJ-7'] -and $claimHeld['n:jb-PROJ-7']) $true
    Check 'held: the recorded branch' $claimHeld['b:tk-8'] $true
    Check 'held: the walk-through checkout of a run' $claimHeld['n:walkthrough-ticket-7'] $true
    Check 'held: the review worktree of a run' $claimHeld['n:review-feature-x'] $true

    Write-Host "== Remove-HostWorktrees"
    $hub = Join-Path $root 'reap/alpha'
    New-Item -ItemType Directory -Path $hub -Force | Out-Null
    git -C $hub init -b main *> $null
    git -C $hub config user.email 'test@example.com'
    git -C $hub config user.name 'Test'
    git -C $hub config commit.gpgsign false
    Set-Content -LiteralPath (Join-Path $hub '.gitignore') -Value 'node_modules/' -Encoding ascii
    Set-Content -LiteralPath (Join-Path $hub 'a.txt') -Value 'one' -Encoding ascii
    git -C $hub add -A *> $null
    git -C $hub commit -m init *> $null
    $wtRoot = Join-Path $root 'reap/.worktrees/alpha'
    function Add-Wt { param([string]$Name, [string]$Branch, [string]$Under = $wtRoot)
        $p = Join-Path $Under $Name
        if ($Branch) { git -C $hub worktree add -b $Branch $p main *> $null } else { git -C $hub worktree add --detach $p main *> $null }
        return $p }
    $done    = Add-Wt 'tk-done' 'tk-done'
    New-Item -ItemType Directory -Path (Join-Path $done 'node_modules/pkg') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $done 'node_modules/pkg/index.js') -Value 'x' -Encoding ascii
    $open    = Add-Wt 'tk-open' 'tk-open'
    $dirty   = Add-Wt 'tk-dirty' 'tk-dirty'
    Set-Content -LiteralPath (Join-Path $dirty 'new.txt') -Value 'work' -Encoding ascii
    $held    = Add-Wt 'jb-PROJ-7' 'jb/PROJ-7'
    $walk    = Add-Wt 'walkthrough-ticket-5' ''
    $review  = Add-Wt 'review-feature-x' ''
    $odd     = Add-Wt 'something-detached' ''
    $locked  = Add-Wt 'tk-locked' 'tk-locked'
    git -C $hub worktree lock $locked *> $null
    $outside = Add-Wt 'tk-outside' 'tk-outside' (Join-Path $root 'reap/elsewhere')
    $merging = Add-Wt 'tk-merging' 'tk-merging'
    Set-Content -LiteralPath (Join-Path $merging 'a.txt') -Value 'theirs' -Encoding ascii
    git -C $merging commit -am theirs *> $null
    Set-Content -LiteralPath (Join-Path $hub 'a.txt') -Value 'ours' -Encoding ascii
    git -C $hub commit -am ours *> $null
    git -C $merging merge main *> $null
    git -C $merging checkout --theirs -- a.txt *> $null
    git -C $merging add a.txt *> $null
    New-Item -ItemType Directory -Path (Join-Path $wtRoot 'not-a-worktree') -Force | Out-Null

    $listed = @(Get-HostWorktrees -Repo $hub -Root $wtRoot)
    Check 'list: every worktree straight under the root that the board can place, and nothing else' (@($listed | ForEach-Object { $_.name } | Sort-Object) -join ',') 'jb-PROJ-7,review-feature-x,tk-dirty,tk-done,tk-merging,tk-open,walkthrough-ticket-5'
    Check 'list: a branch worktree is asked about by its branch' (@($listed | Where-Object { $_.name -eq 'jb-PROJ-7' })[0].branch) 'jb/PROJ-7'
    Check 'list: a walk-through by its ticket' (@($listed | Where-Object { $_.name -eq 'walkthrough-ticket-5' })[0].ticketId) 5
    Check 'list: a review by its name' (@($listed | Where-Object { $_.name -eq 'review-feature-x' })[0].kind) 'review'

    $script:asked = @()
    $askAll = { param($Key, $Items)
        $script:asked += @($Items | ForEach-Object { "$Key/$($_.name)" })
        return @($Items | ForEach-Object { [pscustomobject]@{ name = $_.name; reap = ($_.name -ne 'tk-open'); why = 'Done long ago' } }) }
    $projects = @{ alpha = @{ path = $hub; worktreeRoot = $wtRoot } }
    $r = Remove-HostWorktrees -Projects $projects -Ask $askAll -Held { @{ 'b:jb/PROJ-7' = $true; 'n:jb-PROJ-7' = $true } } -QuietMinutes 0
    Check 'reap: a worktree a live run holds is never asked about' (@($script:asked | Where-Object { $_ -like '*PROJ-7' }).Count) 0
    Check 'reap: what the board says may go and nothing here keeps goes' (@($r.removed | ForEach-Object { ($_ -split ':')[0] } | Sort-Object) -join ',') 'alpha/review-feature-x,alpha/tk-done,alpha/walkthrough-ticket-5'
    Check 'reap: ... off the disk, ignored packages and all' (Test-Path $done) $false
    Check 'reap: ... and the branch is kept' ([bool](git -C $hub branch --list tk-done)) $true
    Check 'reap: ... and git no longer lists it' (Test-RegisteredWorktree -RepoDir $hub -Path $done) $false
    Check 'reap: the board saying keep is kept' (Test-Path $open) $true
    Check 'reap: uncommitted work is kept, and says why' (@($r.kept | Where-Object { $_ -like 'alpha/tk-dirty:*uncommitted*' }).Count) 1
    Check 'reap: a stopped merge is kept, and says why' (@($r.kept | Where-Object { $_ -like 'alpha/tk-merging:*merge is stopped*' }).Count) 1
    Check 'reap: the held one is still there' (Test-Path $held) $true
    Check 'reap: a locked worktree is not touched' (Test-Path $locked) $true
    Check 'reap: one outside the root is not touched' (Test-Path $outside) $true
    Check 'reap: a detached one it cannot place is not touched' (Test-Path $odd) $true
    Check 'reap: a folder git does not know is not touched' (Test-Path (Join-Path $wtRoot 'not-a-worktree')) $true
    Check 'reap: nothing failed' @($r.failed).Count 0
    Check 'reap: nothing is left moved aside' @(Get-ChildItem -LiteralPath $wtRoot -Directory -Force | Where-Object { $_.Name -like '.reaping-*' }).Count 0

    # Freshly written: a run this runner does not know about yet may be in it.
    $fresh = Add-Wt 'tk-fresh' 'tk-fresh'
    $r2 = Remove-HostWorktrees -Projects $projects -Ask $askAll -QuietMinutes 60
    Check 'reap: one git wrote to in the last hour is kept' ((Test-Path $fresh) -and @($r2.kept | Where-Object { $_ -like 'alpha/tk-fresh:*last 60 min*' }).Count -eq 1) $true

    $r3 = Remove-HostWorktrees -Projects $projects -Ask $askAll -QuietMinutes 0 -BudgetSeconds 0
    Check 'reap: out of time, it stops and says there is more' "$($r3.more) $(@($r3.removed).Count) $(Test-Path $fresh)" 'True 0 True'

    $r4 = Remove-HostWorktrees -Projects $projects -Ask { param($Key, $Items) throw 'board unreachable' } -QuietMinutes 0
    Check 'reap: a board it cannot ask removes nothing, and says so' "$(@($r4.removed).Count) $(@($r4.failed | Where-Object { $_ -like '*board unreachable*' }).Count) $(Test-Path $fresh)" '0 1 True'
    $r5 = Remove-HostWorktrees -Projects @{ ghost = @{ path = (Join-Path $root 'no-clone'); worktreeRoot = '' } } -Ask $askAll -QuietMinutes 0
    Check 'reap: a project with no clone here is skipped' "$(@($r5.removed).Count) $(@($r5.failed).Count)" '0 0'

    # A run that starts between the board's answer and the move: the held list is read again
    # under the lock, so the worktree it is about to use is not moved out from under it.
    $script:heldCalls = 0
    $lateHeld = { $script:heldCalls++; if ($script:heldCalls -le 1) { @{} } else { @{ 'b:tk-fresh' = $true } } }
    $r6 = Remove-HostWorktrees -Projects $projects -Ask $askAll -Held $lateHeld -QuietMinutes 0
    Check 'reap: a run that starts after the board answered keeps its worktree' ((Test-Path $fresh) -and @($r6.kept | Where-Object { $_ -like 'alpha/tk-fresh:*holds it now*' }).Count -eq 1) $true
    $r7 = Remove-HostWorktrees -Projects $projects -Ask $askAll -Held { $null } -QuietMinutes 0
    Check 'reap: not knowing what the runs hold, it removes nothing' "$(@($r7.removed).Count) $(Test-Path $fresh) $(@($r7.failed).Count)" '0 True 1'

    # The hub lock held elsewhere - a worker making a worktree: the pass does not queue behind it.
    $lockName = 'Local\CDH-' + ("hub-$hub" -replace '[^A-Za-z0-9_-]', '-')
    $holder = Start-Process -FilePath $Self -PassThru @Hide -ArgumentList @('-NoProfile', '-Command',
        "`$m = New-Object System.Threading.Mutex(`$false, '$lockName'); `$null = `$m.WaitOne(); Start-Sleep -Seconds 20")
    Start-Sleep -Seconds 3
    $t0 = Get-Date
    $r8 = Remove-HostWorktrees -Projects $projects -Ask $askAll -QuietMinutes 0 -LockWaitMs 1000
    $took = ((Get-Date) - $t0).TotalSeconds
    Stop-Process -Id $holder.Id -Force -ErrorAction SilentlyContinue
    Check 'reap: the hub busy, it gives up within its short wait' ($took -lt 10) $true
    Check '... says there is more, and touched nothing' "$($r8.more) $(@($r8.removed).Count) $(Test-Path $fresh)" 'True 0 True'
    Check '... and says why' (@($r8.kept | Where-Object { $_ -like '*hub was busy*' }).Count) 1

    # A pass killed between its two steps leaves a moved-aside folder; the next pass finishes it.
    $half = Join-Path $wtRoot 'tk-half'
    git -C $hub worktree add -b tk-half $half main *> $null
    git -C $hub worktree move $half (Join-Path $wtRoot '.reaping-tk-half') *> $null
    git -C (Join-Path $wtRoot '.reaping-tk-half') checkout --quiet --detach *> $null
    $r9 = Remove-HostWorktrees -Projects $projects -Ask { param($Key, $Items) @() } -QuietMinutes 0
    Check 'reap: a folder a killed pass moved aside is finished off' "$(Test-Path (Join-Path $wtRoot '.reaping-tk-half')) $(@($r9.removed | Where-Object { $_ -like 'alpha/tk-half:*' }).Count)" 'False 1'
    Check '... the branch kept' ([bool](git -C $hub branch --list tk-half)) $true

    Write-Host "== The held list and the pass cadence"
    $hf = Join-Path $root 'reap-held.json'
    Write-ReapHeld -Path $hf -Held @{ 'b:tk-1' = $true; 'n:tk-1' = $true }
    $back = Read-ReapHeld -Path $hf
    Check 'held file: read back' "$($back['b:tk-1']) $($back['n:tk-1']) $($back.Count)" 'True True 2'
    Write-ReapHeld -Path $hf -Held @{ 'b:tk-1' = $true } -Now (Get-Date).AddMinutes(-30)
    Check 'held file: one the runner stopped writing reads as unknown' ($null -eq (Read-ReapHeld -Path $hf)) $true
    Check 'held file: none at all reads as unknown' ($null -eq (Read-ReapHeld -Path (Join-Path $root 'no-held.json'))) $true

    $t = Get-Date '2026-11-16T10:00:00'
    Check 'cadence: a pass that finished comes back in an hour' (Get-NextReapAt -ExitCode 0 -Now $t) $t.AddMinutes(60)
    Check 'cadence: one that stopped with more comes back in five minutes, not every loop' (Get-NextReapAt -ExitCode $ReapMoreExit -Now $t) $t.AddMinutes(5)
    Check 'cadence: one that failed waits the hour too' (Get-NextReapAt -ExitCode 1 -Now $t) $t.AddMinutes(60)

    # The runner's loop starts a pass and goes on: a removal that takes minutes runs in the pass's
    # own process, so the loop reads its next start order straight away. A stand-in pass that
    # takes 15s proves the start returns at once and the pass is still going.
    $slow = Join-Path $root 'slow-pass.ps1'
    Set-Content -LiteralPath $slow -Value 'Start-Sleep -Seconds 15; exit 10' -Encoding ascii
    $t0 = Get-Date
    $pass = Start-ReapPass -Script $slow
    $took = ((Get-Date) - $t0).TotalSeconds
    Check 'a slow removal does not hold up the loop: starting the pass returns at once' ($took -lt 5) $true
    Check '... while the pass is still running' ($pass -and -not $pass.HasExited) $true
    if ($pass) { $pass.WaitForExit(30000) | Out-Null }
    Check '... and its "more" reaches the runner as its exit code' $pass.ExitCode $ReapMoreExit

    # ---- This machine's simulator: which claims hold it, and what is shut down once one is over ----
    & {
        $IosSimulatorDevice = 'ios:simulator'
        $claim = [pscustomobject]@{ leases = @('ticket:12', 'alpha:app-stack@bravo-host', 'ios:simulator@bravo-host') }
        Check 'simulator: a claim holding this host''s simulator lease' (Test-ClaimHoldsSimulator -Claim $claim -HostName 'bravo-host') $true
        Check 'simulator: another host''s is not this one''s' (Test-ClaimHoldsSimulator -Claim $claim -HostName 'charlie-host') $false
        Check 'simulator: the board host''s own key is never a worker host''s' (Test-ClaimHoldsSimulator -Claim ([pscustomobject]@{ leases = @('ios:simulator') }) -HostName 'bravo-host') $false

        $script:stopCalls = @()
        function Stop-NewSimulators { param([string[]]$Before) $script:stopCalls += ,@($Before); return ,@('CCCC-3') }
        $run = @{ RunId = 7; SimBefore = @('AAAA-1'); SimReset = $false }
        Reset-RunSimulators -Run $run -Why 'it ended'
        Reset-RunSimulators -Run $run -Why 'again'
        Check 'simulator: a run that held it is reset once, against what was up when it started' "$($script:stopCalls.Count) $($script:stopCalls[0] -join ',')" '1 AAAA-1'
        $script:stopCalls = @()
        Reset-RunSimulators -Run @{ RunId = 8; SimBefore = $null; SimReset = $false } -Why 'it ended'
        Check 'simulator: a run that never held it shuts nothing down' $script:stopCalls.Count 0
    }

    # --- Normal priority: what a task made in Task Scheduler's UI (priority 7) takes away -------
    if ($OnWindows) {
        # This test process stands in for the runner: lowered to what priority 7 gives, then raised.
        $null = Initialize-ProcessPriorityType
        (Get-Process -Id $PID).PriorityClass = 'BelowNormal'
        $null = [WhetstoneProcessPriority]::SetIo(1)
        $null = [WhetstoneProcessPriority]::SetMemory(2)
        $low = Get-OwnProcessPriority
        Check 'priority: the test starts where a priority-7 task starts a runner' "$($low.cpu) $($low.io) $($low.memory)" 'BelowNormal 1 2'

        $was = Set-NormalProcessPriority
        $now = Get-OwnProcessPriority
        Check 'priority: it reports what it found' "$($was.cpu) $($was.io) $($was.memory)" 'BelowNormal 1 2'
        Check 'priority: CPU, I/O and memory are all raised to normal' "$($now.cpu) $($now.io) $($now.memory)" 'Normal 2 5'
        Check 'priority: a second call has nothing to change' ($null -eq (Set-NormalProcessPriority)) $true

        $child = Start-Process -FilePath $Self -ArgumentList '-NoProfile', '-Command', 'Start-Sleep 2' -PassThru @Hide
        Check 'priority: a process it starts afterwards inherits normal' "$($child.PriorityClass)" 'Normal'
        $null = $child.WaitForExit(10000)

        (Get-Process -Id $PID).PriorityClass = 'AboveNormal'
        Check 'priority: a process above normal is left there' "$($null -eq (Set-NormalProcessPriority)) $((Get-Process -Id $PID).PriorityClass)" 'True AboveNormal'
        (Get-Process -Id $PID).PriorityClass = 'Normal'
    }
    else {
        Check 'priority: off Windows there is nothing to read or raise' "$($null -eq (Get-OwnProcessPriority)) $($null -eq (Set-NormalProcessPriority))" 'True True'
    }
}

# An exception is a failure, not the end of the list: without this, everything after it
# goes unrun and the summary still says every check passed.
catch { $script:fail++; $script:total++; Write-Host "FAIL  stopped by an exception: $($_.Exception.Message)" -ForegroundColor Red }
finally {
    Remove-Item -Path $root -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ""
if ($script:fail -eq 0) { Write-Host "ALL $($script:total) CHECKS PASSED" -ForegroundColor Green }
else { Write-Host "$($script:fail) of $($script:total) FAILED" -ForegroundColor Red }
exit $script:fail

# Exercises data/process-table.ps1: the one process table and tree kill the fleet uses on any OS.
#
# A Mac's half is read from ps, which this Windows machine cannot run, so it is driven with a Mac's
# own output; the rest runs against this machine's real processes.
#
#   pwsh -NoProfile -ExecutionPolicy Bypass -File data/process-table.tests.ps1
#
# ASCII ONLY - see heartbeat-common.ps1.

$ErrorActionPreference = 'Continue'
$script:total = 0; $script:fail = 0
function Check {
    param([string]$Name, $Got, $Want)
    $script:total++
    if ("$Got" -ceq "$Want") { Write-Host "ok    $Name" }
    else { $script:fail++; Write-Host "FAIL  $Name - expected '$Want', got '$Got'" -ForegroundColor Red }
}

. (Join-Path $PSScriptRoot 'process-table.ps1')
$Self = (Get-Process -Id $PID).Path

try {
    Write-Host "== ConvertFrom-PsListing, from a Mac's ps"
    # ps -axww -o pid=,ppid=,lstart=,args= on macOS, under LC_ALL=C.
    $mac = @(
        '    1     0 Mon Nov  2 08:14:03 2026 /sbin/launchd',
        '  812     1 Mon Nov  9 10:00:00 2026 /usr/local/bin/pwsh -NoProfile -ExecutionPolicy Bypass -File /Users/pat/Whetstone/data/worker.ps1 -Agent 3 -TicketId 42',
        '  840   812 Mon Nov  9 10:00:07 2026 node /usr/local/bin/claude -p --output-format stream-json',
        '  901     1 Tue Nov 10 23:59:59 2026 /Applications/Visual Studio Code.app/Contents/MacOS/Electron',
        'not a row at all'
    )
    $rows = ConvertFrom-PsListing -Lines $mac
    Check 'every row that is one, and nothing else' $rows.Count 4
    $w = $rows | Where-Object ProcessId -eq 812
    Check 'pid and parent' "$($w.ProcessId) $($w.ParentProcessId)" '812 1'
    Check 'the name is the executable''s file name' $w.Name 'pwsh'
    Check 'the command line is whole' $w.CommandLine '/usr/local/bin/pwsh -NoProfile -ExecutionPolicy Bypass -File /Users/pat/Whetstone/data/worker.ps1 -Agent 3 -TicketId 42'
    Check 'a day of one digit (two spaces before it) still reads' ($rows | Where-Object ProcessId -eq 1).CreationDate.ToString('yyyy-MM-dd HH:mm:ss') '2026-11-02 08:14:03'
    Check 'the start time' $w.CreationDate.ToString('yyyy-MM-dd HH:mm:ss') '2026-11-09 10:00:00'
    Check 'an agent under it is named node, which the claude pattern lists' ($rows | Where-Object ProcessId -eq 840).Name 'node'
    Check 'a path with a space is cut at it, and matches no pattern' ($rows | Where-Object ProcessId -eq 901).Name 'Visual'
    Check 'an empty listing is an empty table' @(ConvertFrom-PsListing -Lines @()).Count 0

    Write-Host "== Get-ProcessTable, on this machine"
    $me = @(Get-ProcessTable -Id $PID)
    Check 'one process by id' $me.Count 1
    Check '... named as its image' $me[0].Name ([IO.Path]::GetFileName($Self))
    $parent = if ($PSVersionTable.PSEdition -eq 'Core') { (Get-Process -Id $PID).Parent.Id } else { $me[0].ParentProcessId }
    Check '... with its parent' $me[0].ParentProcessId $parent
    Check '... and its command line' ($me[0].CommandLine -like '*process-table.tests.ps1*') $true
    Check 'the fleet''s shells include this one' (@(Get-ProcessTable -Shells | Where-Object ProcessId -eq $PID).Count) 1
    Check 'the whole table is more than the shells' (@(Get-ProcessTable).Count -gt @(Get-ProcessTable -Shells).Count) $true
    Check 'a pid that is not running is no rows' @(Get-ProcessTable -Id 999999).Count 0

    Write-Host "== Stop-ProcessTree"
    # A shell that starts a grandchild and waits on it: the kill has to take both.
    $marker = Join-Path ([IO.Path]::GetTempPath()) ("pt-" + [guid]::NewGuid().ToString('N') + '.txt')
    $inner = "Start-Sleep 60"
    # Hidden on Windows; elsewhere there are no windows and Start-Process refuses -WindowStyle.
    $Hide = if ($IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{} }
    $innerHide = if ($IsWindows) { ' -WindowStyle Hidden' } else { '' }
    $outer = "`$c = Start-Process -FilePath '$Self' -ArgumentList '-NoProfile','-Command','$inner' -PassThru$innerHide; Set-Content -Path '$marker' -Value `$c.Id; Start-Sleep 60"
    $p = Start-Process -FilePath $Self -ArgumentList '-NoProfile', '-Command', $outer -PassThru @Hide
    $deadline = (Get-Date).AddSeconds(20)
    while (-not (Test-Path $marker) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    $child = [int]("$(Get-Content $marker -ErrorAction SilentlyContinue)".Trim())
    Check 'the grandchild started' ($child -gt 0) $true
    Stop-ProcessTree -Id $p.Id
    Start-Sleep -Milliseconds 800
    Check 'the process is gone' $p.HasExited $true
    Check '... and what it started' ($null -eq (Get-Process -Id $child -ErrorAction SilentlyContinue)) $true
    Remove-Item $marker -Force -ErrorAction SilentlyContinue
    Stop-ProcessTree -Id 0
    Stop-ProcessTree -Id 999999
    Check 'nothing to kill is not an error' $true $true

    Write-Host "== Test-NamesFolder"
    $wt = '/Users/pat/.worktrees/alpha/ticket-20'
    Check 'the folder itself' (Test-NamesFolder -Text $wt -Folder $wt) $true
    Check 'a path under it' (Test-NamesFolder -Text "node $wt/packages/core/node_modules/vitest/vitest.mjs run" -Folder $wt) $true
    Check 'quoted' (Test-NamesFolder -Text "cd '$wt' && pnpm test:db" -Folder $wt) $true
    Check 'never a longer name that starts the same' (Test-NamesFolder -Text '/Users/pat/.worktrees/alpha/ticket-2028/x' -Folder $wt) $false
    Check '... even when the folder is named later on' (Test-NamesFolder -Text "/Users/pat/.worktrees/alpha/ticket-2028 $wt/y" -Folder $wt) $true
    Check 'nothing' (Test-NamesFolder -Text '' -Folder $wt) $false

    Write-Host "== Select-LeftoverProcesses"
    $t0 = [datetime]'2026-12-10 12:00:00'
    $row = { param($id, $pp, $cmd, $min) [pscustomobject]@{ ProcessId = $id; ParentProcessId = $pp; Name = 'node'; CommandLine = $cmd; CreationDate = $t0.AddMinutes($min) } }
    $table = @(
        (& $row 100 1 '/usr/bin/dotnet Whetstone.dll' -600),            # the board, long running
        (& $row 200 1 'zsh -c pnpm test:db' 5),                           # the suite's shell, orphaned, in the worktree by its folder
        (& $row 201 200 'node src/test/db-suite.mjs' 5),
        (& $row 202 201 "node $wt/packages/core/node_modules/vitest/vitest.mjs run" 6),
        (& $row 300 100 "claude -p --analysis" 7),                         # the board's analysis, in the worktree, parent alive
        (& $row 400 1 'node src/test/db-suite.mjs' -30),                   # orphaned and in the worktree, but older than the run
        (& $row 500 1 'node next dev' 8),                                  # orphaned, in another ticket's worktree
        (& $row 600 4242 "bash -c cd $wt && npm run dev" 9),              # a parent that is gone, named by its command line
        (& $row 700 100 "node $wt/x.js" 3),                                # the parent id 100 is alive and older: not orphaned
        (& $row 800 900 "node $wt/y.js" 4),                                # the parent id was reused by a newer process
        (& $row 900 1 'launchd-ish' 20),
        (& $row 950 1 "node $wt/spared.js" 9)
    )
    $folders = @{ 200 = $wt; 201 = "$wt/packages/core"; 300 = $wt; 400 = "$wt/packages/core"; 500 = '/Users/pat/.worktrees/alpha/ticket-2028' }
    $left = @(Select-LeftoverProcesses -Table $table -Folders $folders -Folder $wt -Since $t0 -Spare @(950))
    $ids = ($left | ForEach-Object { $_.ProcessId } | Sort-Object) -join ','
    Check 'the orphaned suite and what it started, the gone-parent shell, the reused-parent one' $ids '200,201,202,600,800'
    Check 'the root comes before what it started' ((@($left | ForEach-Object ProcessId) -join ',').StartsWith('200,201,202')) $true
    Check 'no folder, nothing' @(Select-LeftoverProcesses -Table $table -Folders $folders -Folder '' -Since $t0).Count 0
    Check 'started later than everything, nothing' @(Select-LeftoverProcesses -Table $table -Folders $folders -Folder $wt -Since $t0.AddHours(1)).Count 0

    Write-Host "== Stop-LeftoverProcesses, on this machine"
    $dir = Join-Path ([IO.Path]::GetTempPath()) ("lo-" + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $dir
    $dir = (Resolve-Path $dir).Path
    $since = (Get-Date).AddSeconds(-2)
    $marker = Join-Path $dir 'child.txt'
    # A shell that starts a sleeper in the folder and exits at once: the sleeper is left orphaned,
    # as an agent's background command is when its run ends.
    $hideKid = if ($OnWindows) { ' -WindowStyle Hidden' } else { '' }
    $outer = "`$c = Start-Process -FilePath '$Self' -ArgumentList '-NoProfile','-Command','Start-Sleep 120','#','$dir' -WorkingDirectory '$dir' -PassThru$hideKid; Set-Content -Path '$marker' -Value `$c.Id"
    $p = Start-Process -FilePath $Self -ArgumentList '-NoProfile', '-Command', $outer -PassThru @Hide
    $deadline = (Get-Date).AddSeconds(20)
    while (-not (Test-Path $marker) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    $kid = [int]("$(Get-Content $marker -ErrorAction SilentlyContinue)".Trim())
    $null = $p.WaitForExit(10000)
    Check 'the sleeper started, and its shell is gone' (($kid -gt 0) -and $p.HasExited) $true
    $stopped = @(Stop-LeftoverProcesses -Folder $dir -Since $since)
    Start-Sleep -Milliseconds 800
    Check 'it is stopped' ($null -eq (Get-Process -Id $kid -ErrorAction SilentlyContinue)) $true
    Check '... and reported' (@($stopped | Where-Object ProcessId -eq $kid).Count) 1
    Check 'this shell is never one' (@($stopped | Where-Object ProcessId -eq $PID).Count) 0
    Check 'a folder that is not there stops nothing' @(Stop-LeftoverProcesses -Folder (Join-Path $dir 'nope') -Since $since).Count 0
    Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue

    Write-Host "== The setup shell, from worker.ps1"
    $tree = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'worker.ps1'), [ref]$null, [ref]$null)
    . ([scriptblock]::Create(($tree.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -eq 'Get-SetupShell' }, $false) | Select-Object -First 1).Extent.Text))
    $s = Get-SetupShell -Script '( npm ci ) 2>&1' -Windows $true
    Check 'Windows: cmd, AutoRun skipped' "$($s.Exe) $($s.Args)" 'cmd.exe /d /s /c "( npm ci ) 2>&1"'
    $s = Get-SetupShell -Script '( npm ci ) 2>&1 && ( dotnet restore ) 2>&1' -Windows $false
    Check 'elsewhere: sh -c, the script quoted as one argument' "$($s.Exe) $($s.Args)" '/bin/sh -c "( npm ci ) 2>&1 && ( dotnet restore ) 2>&1"'
    if (-not $OnWindows) {
        # What sh is actually handed, through Start-Process the way a setup is started: the shape
        # alone passed while every setup command on a Mac failed with a syntax error.
        $tricky = 'printf "%s|" "two words" "a \"quoted\" one" \\back $HOME > /dev/null; ( echo ran ) 2>&1'
        $s = Get-SetupShell -Script $tricky -Windows $false
        $out = Join-Path ([IO.Path]::GetTempPath()) ("sh-" + [guid]::NewGuid().ToString('N') + '.txt')
        $p = Start-Process -FilePath $s.Exe -ArgumentList $s.Args -RedirectStandardOutput $out -NoNewWindow -PassThru -Wait
        Check 'elsewhere: sh runs the script it was given' "$($p.ExitCode) $((Get-Content $out -Raw).Trim())" '0 ran'
        $s = Get-SetupShell -Script 'printf "%s|" "two words" "a \"q\"" ''back\slash\''' -Windows $false
        $null = Start-Process -FilePath $s.Exe -ArgumentList $s.Args -RedirectStandardOutput $out -NoNewWindow -PassThru -Wait
        Check '... every quote and backslash as written' ((Get-Content $out -Raw).TrimEnd()) 'two words|a "q"|back\slash\|'
        Remove-Item $out -ErrorAction SilentlyContinue
    }
    Check '... named sh, which an orphaned setup is told apart by' $s.Name 'sh'
    Check 'unasked, it is this machine''s' (Get-SetupShell -Script 'x').Name $(if ($OnWindows) { 'cmd' } else { 'sh' })
}
catch { $script:fail++; $script:total++; Write-Host "FAIL  stopped by an exception: $($_.Exception.Message)" -ForegroundColor Red }

Write-Host ""
if ($script:fail -eq 0) { Write-Host "ALL $script:total CHECKS PASSED" -ForegroundColor Green; exit 0 }
Write-Host "$script:fail of $script:total FAILED" -ForegroundColor Red
exit 1

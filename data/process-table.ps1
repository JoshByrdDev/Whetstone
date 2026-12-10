# ============================================================
# The machine's processes, on any OS: one table and one tree kill, for everything in the fleet
# that looks for its own processes or ends them.
#
# Its own file, not part of heartbeat-common.ps1, so that what cannot load that file - the
# watchdog's job, a test lifting a function out of worker.ps1 - can load this one.
#
# ASCII ONLY - see heartbeat-common.ps1.
# ============================================================
# Windows answers through CIM, as the fleet always has. macOS has no CIM, so there the same
# table is read from ps. Either way a row is ProcessId, ParentProcessId, Name (the image's file
# name: pwsh.exe here, pwsh on a Mac, so a pattern like 'claude*' matches on both), CommandLine
# and CreationDate. ps prints a command line unquoted, so on a Mac Test-RunsScript can only read a
# -File path without spaces in it - which is why a Mac checkout lives at a path without any.
$OnWindows = ($PSVersionTable.PSEdition -ne 'Core') -or $IsWindows

# Rows from the text of `ps -axww -o pid=,ppid=,lstart=,args=` (lstart is a fixed five words,
# 'Mon Nov  9 10:00:00 2026'). A function of its own so the tests can hand it a Mac's output.
function ConvertFrom-PsListing {
    param([string[]]$Lines)
    $rows = New-Object System.Collections.Generic.List[object]
    foreach ($line in $Lines) {
        $m = [regex]::Match("$line", '^\s*(\d+)\s+(\d+)\s+(\w{3}\s+\w{3}\s+\d{1,2}\s+[\d:]{8}\s+\d{4})\s+(.*)$')
        if (-not $m.Success) { continue }
        $cmd = $m.Groups[4].Value.TrimEnd()
        # The executable is the first word of the command line; a path to it with a space in it
        # (an .app bundle's) is read up to the space, which leaves a name no fleet pattern matches.
        $exe = ($cmd -split '\s+', 2)[0]
        $started = $null
        try { $started = [datetime]::ParseExact(($m.Groups[3].Value -replace '\s+', ' '), 'ddd MMM d HH:mm:ss yyyy', [Globalization.CultureInfo]::InvariantCulture) } catch { }
        $rows.Add([pscustomobject]@{
            ProcessId = [int]$m.Groups[1].Value; ParentProcessId = [int]$m.Groups[2].Value
            Name = [IO.Path]::GetFileName($exe); CommandLine = $cmd; CreationDate = $started
        })
    }
    return $rows.ToArray()
}

# Every process, or the one -Id names, or (-Shells) only the fleet's own PowerShells - either
# edition, because a heartbeat started on one may find workers a previous one started on the other.
function Get-ProcessTable {
    param([int]$Id = 0, [switch]$Shells)
    if ($OnWindows) {
        $filter = if ($Id -gt 0) { "ProcessId=$Id" } elseif ($Shells) { "Name='powershell.exe' OR Name='pwsh.exe'" } else { $null }
        $cim = if ($filter) { Get-CimInstance Win32_Process -Filter $filter -ErrorAction SilentlyContinue }
               else { Get-CimInstance Win32_Process -ErrorAction SilentlyContinue }
        return @($cim | ForEach-Object {
            [pscustomobject]@{ ProcessId = [int]$_.ProcessId; ParentProcessId = [int]$_.ParentProcessId; Name = "$($_.Name)"
                               CommandLine = "$($_.CommandLine)"; CreationDate = $_.CreationDate } })
    }
    $psArgs = @('-axww', '-o', 'pid=,ppid=,lstart=,args=')
    if ($Id -gt 0) { $psArgs = @('-ww', '-p', "$Id", '-o', 'pid=,ppid=,lstart=,args=') }
    $locale = $env:LC_ALL
    $env:LC_ALL = 'C'   # lstart in English, whatever the machine's language
    try { $rows = @(ConvertFrom-PsListing -Lines @(& ps @psArgs 2>$null)) }
    finally { $env:LC_ALL = $locale }
    if ($Shells) { $rows = @($rows | Where-Object { $_.Name -in 'pwsh', 'pwsh-preview' }) }
    return @($rows)
}

# Kill a process and everything it started. Windows: taskkill /T, as before. Elsewhere: .NET's own
# tree kill, which 7 has and 5.1 (Windows-only) does not need.
function Stop-ProcessTree {
    param([int]$Id)
    if ($Id -le 0) { return }
    if ($OnWindows) { & taskkill.exe /PID $Id /T /F *> $null; return }
    try { [System.Diagnostics.Process]::GetProcessById($Id).Kill($true) } catch { }
}

# --- What a run left running in its worktree ---
#
# An agent's background command outlives the agent: when the run ends, its shell is handed to the
# system (a parent of 1 on a Mac, a parent that is gone on Windows) and goes on. One that went on was
# a whole database suite, started seconds before its run handed off: it held a project's one-suite
# lock for nobody, and the next run's suite waited its full forty minutes behind it. So when a run
# ends, whatever it left in its worktree is stopped (Stop-LeftoverProcesses, from worker.ps1).
#
# A leftover is a process that is orphaned (its parent is gone), started since the run began, and
# in the worktree - its working folder is, or its command line names a path in it - together with
# everything it started. Orphaned is what keeps this to the run's own: an analysis the board runs in
# the same worktree, or a person's shell open there, still has its parent and is never touched.

# Each process's working folder where the OS gives it cheaply: lsof on a Mac or Linux. Windows has
# no cheap way to read another process's folder, so there the command line alone places a process.
function Get-ProcessFolders {
    $map = @{}
    if ($OnWindows) { return $map }
    $p = 0
    foreach ($l in @(& lsof -w -d cwd -Fpn 2>$null)) {
        if ($l.StartsWith('p')) { $p = 0; [void][int]::TryParse($l.Substring(1), [ref]$p) }
        elseif ($l.StartsWith('n') -and $p -gt 0) { $map[$p] = $l.Substring(1) }
    }
    return $map
}

# Whether $Text names $Folder or a path under it: the folder's path followed by the end, a
# separator, a quote or a space - so ticket-20 is never found in ticket-2028.
function Test-NamesFolder {
    param([string]$Text, [string]$Folder)
    if (-not $Text -or -not $Folder) { return $false }
    $cmp = if ($OnWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    $roots = @($Folder)
    if ($OnWindows) { $roots += $Folder.Replace('\', '/') }
    foreach ($root in $roots) {
        $i = $Text.IndexOf($root, $cmp)
        while ($i -ge 0) {
            $after = $i + $root.Length
            if ($after -ge $Text.Length -or $Text[$after] -in [char[]]@('/', '\', '"', "'", ' ', ';', ')')) { return $true }
            $i = $Text.IndexOf($root, $after, $cmp)
        }
    }
    return $false
}

# The leftovers, from a table (Get-ProcessTable) and folders (Get-ProcessFolders), so the tests can
# hand it any machine's. Roots first, then what each started. $Spare are never chosen.
function Select-LeftoverProcesses {
    param([object[]]$Table, [hashtable]$Folders = @{}, [string]$Folder, [datetime]$Since, [int[]]$Spare = @())
    if (-not $Folder -or -not $Table) { return @() }
    $root = $Folder.TrimEnd('/', '\')
    if (-not $root) { return @() }
    $byId = @{}; foreach ($r in $Table) { $byId[[int]$r.ProcessId] = $r }
    $children = @{}
    foreach ($r in $Table) {
        $pp = [int]$r.ParentProcessId
        if (-not $children.ContainsKey($pp)) { $children[$pp] = New-Object System.Collections.Generic.List[object] }
        $children[$pp].Add($r)
    }
    $isNew = { param($r) $null -ne $r.CreationDate -and $r.CreationDate -ge $Since }
    $orphaned = {
        param($r)
        $pp = [int]$r.ParentProcessId
        if ($pp -le 1) { return $true }
        $parent = $byId[$pp]
        if (-not $parent) { return $true }
        # A parent id that was reused: the process holding it now started after the child did.
        return ($null -ne $parent.CreationDate -and $null -ne $r.CreationDate -and $parent.CreationDate -gt $r.CreationDate)
    }
    $chosen = New-Object System.Collections.Generic.List[object]
    $seen = @{}
    foreach ($r in $Table) {
        $id = [int]$r.ProcessId
        if ($id -in $Spare -or -not (& $isNew $r) -or -not (& $orphaned $r)) { continue }
        $here = (Test-NamesFolder -Text "$($r.CommandLine)" -Folder $root) -or
                ($Folders.ContainsKey($id) -and (Test-NamesFolder -Text "$($Folders[$id])" -Folder $root))
        if (-not $here) { continue }
        $queue = New-Object System.Collections.Generic.Queue[object]
        $queue.Enqueue($r)
        while ($queue.Count) {
            $c = $queue.Dequeue()
            $cid = [int]$c.ProcessId
            if ($seen.ContainsKey($cid) -or $cid -in $Spare) { continue }
            $seen[$cid] = $true
            $chosen.Add($c)
            if ($children.ContainsKey($cid)) {
                foreach ($k in $children[$cid]) { if (& $isNew $k) { $queue.Enqueue($k) } }
            }
        }
    }
    return $chosen.ToArray()
}

# Stop what a run left in $Folder, started since $Since. Never this process or anything above it.
# Returns the rows it stopped.
function Stop-LeftoverProcesses {
    param([string]$Folder, [datetime]$Since)
    if (-not $Folder -or -not (Test-Path -LiteralPath $Folder)) { return @() }
    $table = @(Get-ProcessTable)
    $spare = New-Object System.Collections.Generic.List[int]
    $byId = @{}; foreach ($r in $table) { $byId[[int]$r.ProcessId] = $r }
    $at = $PID
    while ($at -gt 0 -and -not $spare.Contains($at)) {
        $spare.Add($at)
        $at = if ($byId[$at]) { [int]$byId[$at].ParentProcessId } else { 0 }
    }
    $full = try { [IO.Path]::GetFullPath($Folder) } catch { $Folder }
    $left = @(Select-LeftoverProcesses -Table $table -Folders (Get-ProcessFolders) -Folder $full -Since $Since -Spare $spare.ToArray())
    foreach ($r in $left) { Stop-ProcessTree -Id ([int]$r.ProcessId) }
    return $left
}

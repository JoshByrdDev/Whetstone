# ============================================================
# Lending a waiting run's berth (this machine only).
#
# A run can spend a long stretch doing nothing but waiting for something one machine has one of: a
# project that lets only one whole test suite run at a time makes the second run wait for the first,
# for half an hour or more. Ending that run would free its berth but throw away everything its agent
# knows about the change it is in the middle of, so it keeps its berth and goes on waiting - and while
# it waits, the orchestrator lends the berth out: one extra run of a short phase per waiting run, in a
# berth number past this machine's count.
#
# How a run says it is waiting: worker.ps1 hands every run on this machine a path in
# WHETSTONE_WAIT_FILE (data/run/waiting-<slot>.json). Whatever the run starts that waits - the
# project's own script, which this repository never names - writes a JSON object there while it
# waits and removes it when the wait ends:
#
#   { "pid": <the waiting process>, "what": "<what it waits for, a few words>", "since": "<ISO time>" }
#
# rewritten at least once a minute. A marker is believed only while its process is alive and the
# file is fresh, so one left by a process that was killed never lends anything.
#
# Lent berths take only short phases ($LendableSkills), never one that may itself run a whole suite
# or a stack. When the waiting run gets what it waited for, its lent run finishes where it is: the
# machine runs one over its count for a few minutes, which is the price of never stopping a run.
#
# Dot-sourced by heartbeat.ps1 after heartbeat-hosts.ps1. Functions only.
# Tests: pwsh -NoProfile -ExecutionPolicy Bypass -File data/heartbeat-lend.tests.ps1
#
# ASCII ONLY - see heartbeat-common.ps1.
# ============================================================

# The phases a lent berth may take: short ones that run no whole suite and no stack of their own.
$LendableSkills = @('speculate', 'refine')

# A wait shorter than this lends nothing: a suite that is nearly done is not worth a run beside it.
$LendAfterSeconds = 60

# A marker not rewritten for this long is a waiter that stopped saying so.
$WaitMarkerStaleSeconds = 180

function Get-WaitMarkerPath {
    param([int]$Slot)
    return Join-Path $RunDir "waiting-$Slot.json"
}

function Test-WaiterAlive {
    param([int]$ProcessId)
    if ($ProcessId -le 0) { return $false }
    return $null -ne (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)
}

# What a berth's run says it is waiting for, or $null: no marker, one that does not parse, one whose
# process is gone, or one not rewritten for $WaitMarkerStaleSeconds.
function Read-WaitMarker {
    param([string]$Path, [datetime]$Now = (Get-Date))
    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return $null }
    try {
        $item = Get-Item -LiteralPath $Path -ErrorAction Stop
        if (($Now - $item.LastWriteTime).TotalSeconds -gt $WaitMarkerStaleSeconds) { return $null }
        $m = Get-Content -LiteralPath $Path -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    }
    catch { return $null }
    $waiter = 0
    if (-not [int]::TryParse("$($m.pid)", [ref]$waiter) -or -not (Test-WaiterAlive -ProcessId $waiter)) { return $null }
    $since = $item.LastWriteTime
    # PowerShell 7's ConvertFrom-Json hands an ISO time back as a date already; 5.1 as text.
    if ($m.since -is [datetime]) { $since = $m.since.ToLocalTime() }
    elseif ($m.since) {
        try { $since = ([datetimeoffset]::Parse("$($m.since)", [Globalization.CultureInfo]::InvariantCulture)).LocalDateTime } catch { }
    }
    $what = "$($m.what)".Trim()
    if (-not $what) { $what = 'something this machine has one of' }
    return [pscustomobject]@{ Pid = $waiter; What = $what; Since = $since }
}

# This machine's runs that have been waiting long enough to lend their berth, as { Slot, Marker } in
# berth order. A lent
# run's own waiting lends nothing, so a lent berth can never be lent on.
function Get-WaitingRuns {
    param([datetime]$Now = (Get-Date))
    $waiting = @()
    foreach ($slot in @($Agents.Keys | Sort-Object)) {
        if ($slot -lt 1 -or $slot -gt $MaxHeartbeatWorkers) { continue }
        if ($Agents[$slot].Lent) { continue }
        $m = Read-WaitMarker -Path (Get-WaitMarkerPath -Slot $slot) -Now $Now
        if ($m -and ($Now - $m.Since).TotalSeconds -ge $LendAfterSeconds) { $waiting += [pscustomobject]@{ Slot = $slot; Marker = $m } }
    }
    return $waiting
}

function Get-LentCount {
    return @($Agents.Keys | Where-Object { $Agents[$_].Lent }).Count
}

# A berth number for a lent run: past this machine's count and within its ceiling, or 0.
function Get-LentSlot {
    for ($i = $HeartbeatWorkers + 1; $i -le $MaxHeartbeatWorkers; $i++) {
        if (-not $Agents.ContainsKey($i)) { return $i }
    }
    return 0
}

# The phases a lent berth may ask for now: $LendableSkills, less any whose provider is paused at its
# usage limit ($script:OpenSkills, set by the main loop; $null means none is).
function Get-LendSkills {
    if ($null -eq $script:OpenSkills) { return @($LendableSkills) }
    return @($LendableSkills | Where-Object { @($script:OpenSkills) -contains $_ })
}

# Lend the berths of this machine's waiting runs, one short run per waiting run. Run after Start-Fill,
# so a berth is lent only once this machine's own count is full. Returns how many were started.
function Start-LentFill {
    if (-not $script:BoardOpen) { return 0 }
    $skills = @(Get-LendSkills)
    if ($skills.Count -eq 0) { return 0 }

    $launched = 0
    while ($true) {
        if (Test-Path $StopFile) { break }
        $waiting = @(Get-WaitingRuns)
        if ($waiting.Count -le (Get-LentCount)) { break }
        $slot = Get-LentSlot
        if ($slot -eq 0) { break }

        $claim = Invoke-ClaimNext -Skills $skills
        if (-not $claim) { break }

        $for = $waiting[(Get-LentCount)]
        $why = "agent $($for.Slot) is waiting on $($for.Marker.What)"
        try {
            if (Start-Agent -Claim $claim -Slot $slot -LentFor $why) {
                Add-WorkedTicket -TicketId "$($claim.ticket.id)" -Project "$($claim.project.key)"
                $launched++
                continue
            }
        }
        catch {
            Write-Log "ERROR launching lent agent ${slot}: $($_.Exception.Message)"
            Send-DashboardEvent -Type "error" -Error $_.Exception.Message
            Send-LeaseRelease -TicketId "$($claim.ticket.id)" -Reason "agent could not be started"
        }
        break
    }
    return $launched
}

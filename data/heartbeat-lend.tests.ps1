# Exercises data/heartbeat-lend.ps1 - lending a waiting run's berth to a short phase - against a
# stubbed claim and launch: which markers are believed, how many berths are lent, which phases a
# lent berth asks for, and where it is put.
#
#   pwsh -NoProfile -ExecutionPolicy Bypass -File data/heartbeat-lend.tests.ps1
#
# ASCII ONLY - see heartbeat-common.ps1.

$ErrorActionPreference = 'Continue'
. (Join-Path $PSScriptRoot 'heartbeat-lend.ps1')

$RunDir = Join-Path ([IO.Path]::GetTempPath()) ("whetstone-lend-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $RunDir -Force | Out-Null
$StopFile = Join-Path $RunDir 'stop'
$MaxHeartbeatWorkers = 10
$HeartbeatWorkers = 3
$script:BoardOpen = $true
$script:OpenSkills = $null
$script:fail = 0
$script:total = 0

function Check {
    param([string]$What, $Got, $Want)
    $script:total++
    if ("$Got" -eq "$Want") { Write-Host "ok    $What" -ForegroundColor DarkGray }
    else { $script:fail++; Write-Host "FAIL  $What - expected '$Want', got '$Got'" -ForegroundColor Red }
}

function Write-Log { param([string]$Message) $script:Logs += $Message }
function Send-DashboardEvent { param($Type, $Text, $Agent, [Alias('Error')]$Err) }
function Send-LeaseRelease { param([string]$TicketId, [string]$Reason) $script:Released += $TicketId }
function Add-WorkedTicket { param($TicketId, $Project) }

$script:Claims = New-Object System.Collections.Queue
$script:AskedSkills = @()
function Invoke-ClaimNext {
    param([string[]]$Skills = $null)
    $script:AskedSkills += ($Skills -join '+')
    if ($script:Claims.Count -gt 0) { return $script:Claims.Dequeue() }
    return $null
}
function Start-Agent {
    param($Claim, [int]$Slot, [string]$LentFor = '')
    $Agents[$Slot] = @{ TicketId = "$($Claim.ticket.id)"; Lent = [bool]$LentFor }
    $script:Started += "$Slot=#$($Claim.ticket.id)"
    $script:Why += $LentFor
    return $true
}

function New-Claim { param([int]$Id) return [pscustomobject]@{ ticket = [pscustomobject]@{ id = $Id; phase = 'NeedsRefinement' }; project = [pscustomobject]@{ key = 'alpha' }; skill = 'refine' } }

# A marker as a waiting process writes it. -Pid defaults to this test's own, which is alive.
function Set-Marker {
    param([int]$Slot, [int]$ProcessId = $PID, [int]$Ago = 300, [int]$WrittenAgo = 0, [string]$What = 'the whole test suite')
    $path = Get-WaitMarkerPath -Slot $Slot
    @{ pid = $ProcessId; what = $What; since = (Get-Date).AddSeconds(-$Ago).ToUniversalTime().ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath $path
    if ($WrittenAgo) { (Get-Item -LiteralPath $path).LastWriteTime = (Get-Date).AddSeconds(-$WrittenAgo) }
}

function Reset-Lend {
    Get-ChildItem -LiteralPath $RunDir -Filter 'waiting-*.json' | Remove-Item -Force
    if (Test-Path $StopFile) { Remove-Item $StopFile -Force }
    $script:Agents = @{ 1 = @{ TicketId = '101' }; 2 = @{ TicketId = '102' }; 3 = @{ TicketId = '103' } }
    $script:Claims = New-Object System.Collections.Queue
    $script:AskedSkills = @()
    $script:Started = @()
    $script:Why = @()
    $script:Logs = @()
    $script:Released = @()
    $script:BoardOpen = $true
    $script:OpenSkills = $null
    $script:HeartbeatWorkers = 3
}

# A process that has ended, for a marker whose waiter is gone.
$gone = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList '-NoProfile', '-Command', 'exit 0' -PassThru
$gone.WaitForExit()
$deadPid = $gone.Id

Write-Host "== Read-WaitMarker"
Reset-Lend
Check 'no marker is not waiting' ($null -eq (Read-WaitMarker -Path (Get-WaitMarkerPath -Slot 1))) $true
Set-Marker -Slot 1
$m = Read-WaitMarker -Path (Get-WaitMarkerPath -Slot 1)
Check 'a live, fresh marker is read' $m.Pid $PID
Check 'with what it waits for' $m.What 'the whole test suite'
Check 'and since when' ([math]::Round(((Get-Date) - $m.Since).TotalSeconds / 60)) 5
Set-Marker -Slot 1 -ProcessId $deadPid
Check 'a marker whose process is gone is not believed' ($null -eq (Read-WaitMarker -Path (Get-WaitMarkerPath -Slot 1))) $true
Set-Marker -Slot 1 -WrittenAgo 600
Check 'a marker not rewritten for ten minutes is not believed' ($null -eq (Read-WaitMarker -Path (Get-WaitMarkerPath -Slot 1))) $true
Set-Content -LiteralPath (Get-WaitMarkerPath -Slot 1) -Value 'not json'
Check 'a marker that does not parse is not believed' ($null -eq (Read-WaitMarker -Path (Get-WaitMarkerPath -Slot 1))) $true
@{ pid = $PID } | ConvertTo-Json | Set-Content -LiteralPath (Get-WaitMarkerPath -Slot 1)
$m = Read-WaitMarker -Path (Get-WaitMarkerPath -Slot 1)
Check 'a marker with only a pid is read' $m.Pid $PID
Check 'and says something for what' ([bool]$m.What) $true

Write-Host "== Get-WaitingRuns"
Reset-Lend
Set-Marker -Slot 2
Set-Marker -Slot 3 -Ago 10
Check 'a run waiting five minutes counts; one waiting ten seconds does not yet' (@(Get-WaitingRuns | ForEach-Object { $_.Slot }) -join ',') '2'
$Agents[4] = @{ TicketId = '104'; Lent = $true }
Set-Marker -Slot 4
Check 'a lent run that waits lends nothing' (@(Get-WaitingRuns | ForEach-Object { $_.Slot }) -join ',') '2'
Set-Marker -Slot 5
Check 'a marker in a berth with no run lends nothing' (@(Get-WaitingRuns | ForEach-Object { $_.Slot }) -join ',') '2'

Write-Host "== Start-LentFill"
Reset-Lend
$script:Claims.Enqueue((New-Claim 201))
Check 'nobody waiting: nothing is claimed' (Start-LentFill) 0
Check 'and nothing asked for' $script:AskedSkills.Count 0

Reset-Lend
Set-Marker -Slot 2
Set-Marker -Slot 3
1..3 | ForEach-Object { $script:Claims.Enqueue((New-Claim (200 + $_))) }
Check 'two waiting: two berths are lent' (Start-LentFill) 2
Check 'past this machine''s count' ($script:Started -join ',') '4=#201,5=#202'
Check 'asking for the short phases only' ($script:AskedSkills -join ',') 'speculate+refine,speculate+refine'
Check 'saying whose berth' $script:Why[0] 'agent 2 is waiting on the whole test suite'
Check 'and the second whose' $script:Why[1] 'agent 3 is waiting on the whole test suite'
Check 'the lent runs are marked lent' ($Agents[4].Lent -and $Agents[5].Lent) $true
Check 'a second pass lends no more' (Start-LentFill) 0

Remove-Item (Get-WaitMarkerPath -Slot 3) -Force
Check 'one wait over: still nothing more' (Start-LentFill) 0
$Agents.Remove(4); $Agents.Remove(5)
Check 'its lent runs done: one waiting is one lent again' (Start-LentFill) 1
Check 'into the first berth past the count' ($script:Started[-1]) '4=#203'

Reset-Lend
Set-Marker -Slot 2
Check 'nothing short to do: nothing lent' (Start-LentFill) 0
Check 'and the claim was asked once' $script:AskedSkills.Count 1

Reset-Lend
Set-Marker -Slot 2
$script:Claims.Enqueue((New-Claim 211))
$script:OpenSkills = @('implement', 'refine')
Check 'with a provider paused, only what is open' (Start-LentFill) 1
Check 'is asked for' ($script:AskedSkills -join ',') 'refine'

Reset-Lend
Set-Marker -Slot 2
$script:Claims.Enqueue((New-Claim 212))
$script:OpenSkills = @('implement')
Check 'no short phase open: nothing lent' (Start-LentFill) 0
Check 'and nothing asked for' $script:AskedSkills.Count 0

Reset-Lend
Set-Marker -Slot 2
$script:Claims.Enqueue((New-Claim 213))
$script:BoardOpen = $false
Check 'this computer switched off: nothing lent' (Start-LentFill) 0

Reset-Lend
Set-Marker -Slot 2
$script:Claims.Enqueue((New-Claim 214))
Set-Content -Path $StopFile -Value 'stop'
Check 'a stop pending: nothing lent' (Start-LentFill) 0

Reset-Lend
Set-Marker -Slot 2
$script:Claims.Enqueue((New-Claim 215))
$script:HeartbeatWorkers = 10
Check 'no berth number left under the ceiling: nothing lent' (Start-LentFill) 0
Check 'and nothing claimed' $script:AskedSkills.Count 0

Reset-Lend
$script:HeartbeatWorkers = 2
Set-Marker -Slot 2
$script:Claims.Enqueue((New-Claim 216))
$Agents.Remove(3)
$Agents[3] = @{ TicketId = '103' }   # a run left above a count that was lowered
Check 'a berth above a lowered count that is still running is skipped' (Start-LentFill) 1
Check 'for the next free one' ($script:Started[-1]) '4=#216'

Remove-Item -LiteralPath $RunDir -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ""
if ($script:fail -eq 0) { Write-Host "ALL $($script:total) CHECKS PASSED" -ForegroundColor Green }
else { Write-Host "$($script:fail) of $($script:total) FAILED" -ForegroundColor Red }
exit $script:fail

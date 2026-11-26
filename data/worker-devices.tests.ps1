# Exercises how data/worker.ps1 names what a run holds in its prompt (Format-HeldResources) - the
# slot and device of a device resource two runs can share - lifted out of worker.ps1's syntax tree
# as the other worker tests do.
#
#   pwsh -NoProfile -ExecutionPolicy Bypass -File data/worker-devices.tests.ps1
#
# ASCII ONLY - see heartbeat-common.ps1.

$ErrorActionPreference = 'Stop'
$worker = Join-Path $PSScriptRoot 'worker.ps1'
$tree = [System.Management.Automation.Language.Parser]::ParseFile($worker, [ref]$null, [ref]$null)
foreach ($name in 'Format-HeldResources', 'Get-UnnamedDeviceSlots') {
    $fn = $tree.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -eq $name }, $false) | Select-Object -First 1
    . ([scriptblock]::Create($fn.Extent.Text))
}

$script:fail = 0
$script:total = 0
function Check {
    param([string]$What, $Got, $Want)
    $script:total++
    if ("$Got" -eq "$Want") { Write-Host "ok    $What" -ForegroundColor DarkGray }
    else { $script:fail++; Write-Host "FAIL  $What - expected '$Want', got '$Got'" -ForegroundColor Red }
}
$tick = [char]96
function T([string]$s) { return $s.Replace("'", "$tick") }

# A board from before slots sends only the lease names.
$old = '{ "leases": ["ticket:5", "alpha:app-stack", "android:emulator@bravo-host"] }' | ConvertFrom-Json
Check 'no held: the bare names, host dropped' ((Format-HeldResources -Claim $old) -join ', ') (T "'alpha:app-stack', 'android:emulator'")

# A stack on slot 1, a device on slot 0 and on slot 1 with their devices, and one on slot 1 with none.
$c = @'
{ "leases": ["ticket:5", "alpha:app-stack", "android:emulator", "ios:simulator", "claude:slot"],
  "held": [
    { "resource": "alpha:app-stack", "slot": 1, "device": null, "isDevice": false },
    { "resource": "android:emulator", "slot": 0, "device": "pixel_avd", "isDevice": true },
    { "resource": "ios:simulator", "slot": 1, "device": "iPhone QA2", "isDevice": true },
    { "resource": "claude:slot", "slot": 2, "device": null, "isDevice": false } ] }
'@ | ConvertFrom-Json
$got = Format-HeldResources -Claim $c
Check 'a stack slot is not repeated' $got[0] (T "'alpha:app-stack'")
Check 'slot 0 with a device names it' $got[1] (T "'android:emulator' (slot 0, device 'pixel_avd')")
Check 'slot 1 names its own device' $got[2] (T "'ios:simulator' (slot 1, device 'iPhone QA2')")
Check 'a slot of something that is not a device is not a device' $got[3] (T "'claude:slot'")
Check 'every device here has a device named' (Get-UnnamedDeviceSlots -Claim $c).Count 0

$short = @'
{ "leases": ["ticket:5", "ios:simulator@bravo-host"],
  "held": [ { "resource": "ios:simulator@bravo-host", "slot": 1, "device": null, "isDevice": true } ] }
'@ | ConvertFrom-Json
Check 'a device slot with none set up says so' @(Format-HeldResources -Claim $short)[0] (T "'ios:simulator' (slot 1, no device set up for it)")
Check 'and is listed, host dropped' ((Get-UnnamedDeviceSlots -Claim $short) -join ',') 'ios:simulator'

$plain = '{ "leases": ["ticket:5", "alpha:app-stack"], "held": [ { "resource": "alpha:app-stack@bravo-host", "slot": 0, "device": null, "isDevice": false } ] }' | ConvertFrom-Json
Check 'slot 0 and no device reads as before' ((Format-HeldResources -Claim $plain) -join ', ') (T "'alpha:app-stack'")
Check 'a board from before slots lists none unnamed' (Get-UnnamedDeviceSlots -Claim $old).Count 0

Write-Host ""
if ($script:fail -gt 0) { Write-Host "$script:fail of $script:total FAILED" -ForegroundColor Red; exit 1 }
Write-Host "all $script:total passed" -ForegroundColor Green

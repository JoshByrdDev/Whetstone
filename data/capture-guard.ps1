# ============================================================
# capture-guard.ps1 - the PreToolUse hook of a prototype screen run
# ============================================================
# A screen run (Services/PrototypeScreens.cs) is the board sending an agent to a prototype off
# this machine, on a host the project's owner listed (prototypeCapture.hosts), to photograph the
# screens a phase asked for. It is the one agent that may leave the machine, and this file is
# what keeps that to one address list wide.
#
# It is not worker-guard.ps1 and does not share its rules: a worker is denied every host but this
# machine, and a screen run is denied every host but the listed ones - this machine included,
# because nothing the run is for is here. Deny by default:
#
#   - Only the browser's tools (mcp__playwright__*), and StructuredOutput, which is how the run
#     answers. The run is launched with no built-in tool (--tools ""), so anything else reaching
#     here is a launch that went wrong.
#   - Not the browser tools that reach this machine rather than the page: running code in the
#     browser server's own Node process, uploading a local file, reading or writing storage state
#     on disk, tracing to disk, rerouting requests.
#   - A navigation, or a new tab with a URL, only to an http(s) URL on a listed host (or a
#     subdomain of one; with a port, only that port) - never one carrying a user name or password.
#
# The browser is also started with --allowed-origins over the same hosts plus the project's asset
# origins. That is a second layer, not this one: the browser's list neither claims to be a
# boundary nor covers redirects.
#
# Claude only, as every hook is. The run is only ever launched on claude.
#
# ASCII ONLY - see heartbeat-common.ps1.
# ============================================================

param(
    # The listed hosts, comma-separated: host, or host:port.
    [string]$Hosts
)

$ErrorActionPreference = 'Stop'

function Write-Decision {
    param([string]$Decision, [string]$Reason)
    $json = '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"' + $Decision + '"'
    if ($Reason) {
        $escaped = [regex]::Replace($Reason, '[\\"\u0000-\u001f\u007f-￿]', { param($m) '\u{0:x4}' -f [int][char]$m.Value })
        $json += ',"permissionDecisionReason":"' + $escaped + '"'
    }
    [Console]::Out.Write($json + '}}')
    [Console]::Out.Flush()
    [Environment]::Exit(0)
}

function Deny {
    param([string]$What)
    Write-Decision -Decision 'deny' -Reason ("BLOCKED BY THE SCREEN-RUN GUARD: $What`n`n" +
        "This run may use the browser and nothing else, and may open pages only on the prototype's own hosts. " +
        "If the screen you were asked for is not reachable that way, report it as not captured, with why.")
}

$tool = ''
$ti = @{}
try {
    $doc = [System.Text.Json.JsonDocument]::Parse([Console]::In.ReadToEnd()).RootElement
    foreach ($jp in $doc.EnumerateObject()) {
        if ($jp.Name -eq 'tool_name') { $tool = $jp.Value.ToString() }
        elseif ($jp.Name -eq 'tool_input' -and $jp.Value.ValueKind -eq 'Object') {
            foreach ($jq in $jp.Value.EnumerateObject()) { $ti[$jq.Name] = $jq.Value.ToString() }
        }
    }
}
catch {
    Deny "the guard could not read this tool call, so it cannot clear it ($($_.Exception.Message))"
}

$allowed = @("$Hosts" -split ',' | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })

function Test-ListedUrl {
    param([string]$Url)
    if (-not $Url) { return $false }
    $u = $null
    if (-not [Uri]::TryCreate($Url.Trim(), [UriKind]::Absolute, [ref]$u)) { return $false }
    if ($u.Scheme -ne 'http' -and $u.Scheme -ne 'https') { return $false }
    if ($u.UserInfo) { return $false }
    $h = $u.IdnHost.ToLowerInvariant()
    foreach ($entry in $allowed) {
        $parts = $entry.Split(':')
        if ($parts.Count -gt 1 -and "$($u.Port)" -ne $parts[1]) { continue }
        if ($h -eq $parts[0] -or $h.EndsWith('.' + $parts[0])) { return $true }
    }
    return $false
}

if ($allowed.Count -eq 0) { Deny "the run was started with no prototype hosts, so no page is one it may open" }

# The run's answer: --json-schema hands it a StructuredOutput tool, which only returns that answer.
if ($tool -eq 'StructuredOutput') { Write-Decision -Decision 'allow' }

if ($tool -notlike 'mcp__playwright__*') { Deny "'$tool' is not one of the browser's tools" }

$name = $tool.Substring('mcp__playwright__'.Length)
$refused = @(
    'browser_run_code_unsafe', 'browser_file_upload', 'browser_set_storage_state', 'browser_storage_state',
    'browser_start_tracing', 'browser_stop_tracing', 'browser_route', 'browser_unroute', 'browser_route_list',
    'browser_network_state_set', 'browser_pdf_save', 'browser_install'
)
if ($name -in $refused) { Deny "'$name' reaches this machine rather than the page" }

if ($name -eq 'browser_navigate') {
    if (-not (Test-ListedUrl $ti['url'])) { Deny "opening '$($ti['url'])', which is not on the prototype's hosts ($($allowed -join ', '))" }
}
if ($name -eq 'browser_tabs' -and $ti.ContainsKey('url') -and $ti['url']) {
    if (-not (Test-ListedUrl $ti['url'])) { Deny "opening a tab on '$($ti['url'])', which is not on the prototype's hosts ($($allowed -join ', '))" }
}

Write-Decision -Decision 'allow'

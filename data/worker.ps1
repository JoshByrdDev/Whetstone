# ============================================================
# One agent, one ticket, one process.
#
# The orchestrator claims a ticket and launches this script for it. Everything that happens to that
# ticket happens here: its worktree, its Claude session, the safety nets over what the session left
# behind, the cycle report, the leases it gives back, and the reflection pass afterwards.
#
# It is a separate PROCESS rather than a function for one reason that matters more than tidiness.
# The worker timeout kills claude by walking the process tree from a root pid, and when every agent
# hung off the single orchestrator that root was shared - one agent timing out would have killed the
# other two mid-sentence. Here the root is $PID, which is this agent and nothing else.
#
# Usage: pwsh -ExecutionPolicy Bypass -File worker.ps1 -ClaimFile <path> -Agent <1..N>
#
# ASCII ONLY - see heartbeat-common.ps1.
# ============================================================

param(
    [Parameter(Mandatory = $true)][string]$ClaimFile,
    [Parameter(Mandatory = $true)][int]$Agent,
    # Identification only - the claim file is the source of truth for what this run works on. This
    # is here so that an orchestrator starting up can tell, from the process table alone, which
    # ticket a worker left over from a previous orchestrator is holding. Reading it off the command
    # line rather than out of the claim file matters: the claim file is named after the slot, so
    # after a restart it may describe a different run entirely, and sparing the wrong lease is worse
    # than sparing none. See Find-OrphanAgents in heartbeat.ps1.
    [int]$TicketId = 0,
    # Identification only, like -TicketId: on a worker host, the run id its runner was ordered to
    # start, so a runner starting up can adopt a survivor by the run its board host knows it as.
    [string]$RunId = ''
)

$DataRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $DataRoot "heartbeat-common.ps1")
# The branch round trip for a run on a worker host. Functions only; nothing in it runs unless the
# claim says this run is on one - see $onHost below.
. (Join-Path $DataRoot "worker-board.ps1")
# A ticket's workspace on a project whose code is several repos (docs/multi-repo-plan.md). Functions
# only; a project of one repo takes its set-of-one path, which is Resolve-Worktree as it always was.
. (Join-Path $DataRoot "worker-repos.ps1")
# The Discovery track's run (docs/discovery-track-plan.md). Functions only.
. (Join-Path $DataRoot "worker-discovery.ps1")

# A project's workerEnv, ready to set: the names it may set, each value with {machineCache} made
# this machine's folder for the project (<data root>/cache/<key>), and the names it may not set.
# Refused are the names this pipeline sets or reads itself - its own WHETSTONE_* (the guard trusts
# WHETSTONE_BOARD_HOST), the providers' logins and homes, git's, the paths every process resolves
# through, and turbo's remote cache (Get-TurboRemoteEnv's, never a project's, so turbo talks to
# nothing but the board) - because a project config that could set those could route around the rules
# that are not its to change. Dirs lists the names whose value is a {machineCache} folder, which the
# caller creates. Pure apart from reading its arguments, so worker-env.tests.ps1 can drive it.
function Get-WorkerEnv {
    param($Spec, [string]$CacheRoot, [string]$ProjectKey)
    $out = @{ Env = [ordered]@{}; Refused = @(); Dirs = [Collections.Generic.HashSet[string]]::new() }
    if ($null -eq $Spec) { return $out }
    $pairs = if ($Spec -is [Collections.IDictionary]) { $Spec.GetEnumerator() | ForEach-Object { @{ Name = "$($_.Key)"; Value = $_.Value } } }
             else { $Spec.PSObject.Properties | ForEach-Object { @{ Name = $_.Name; Value = $_.Value } } }
    $deny = '^(WHETSTONE_|CLAUDE|ANTHROPIC|CODEX|GEMINI|OPENAI|GIT_|GCM_)|^(PATH|PSMODULEPATH|PATHEXT|HOME|USERPROFILE|APPDATA|LOCALAPPDATA|TEMP|TMP|COMSPEC|SYSTEMROOT|WINDIR)$|^TURBO_(API|TOKEN|TEAM|TEAMID|LOGIN)$'
    $cache = [IO.Path]::Combine($CacheRoot, $ProjectKey)
    foreach ($p in $pairs) {
        $name = $p.Name
        if ($name.StartsWith('_')) { continue }
        if ($name -notmatch '^[A-Za-z_][A-Za-z0-9_]*$' -or $name -match $deny -or $p.Value -isnot [string]) { $out.Refused += $name; continue }
        $value = $p.Value
        if ($value.Contains('{machineCache}')) {
            $value = [IO.Path]::GetFullPath($value.Replace('{machineCache}', $cache))
            [void]$out.Dirs.Add($name)
        }
        $out.Env[$name] = $value
    }
    return $out
}

# On a worker host, the environment that points turbo's remote cache at the board host's own API
# for this project (TurboCache, /api/turbo/<key>/v8/...), when the board serves it: the claim's
# project.sharedTurboCache. Its address is the board's, host and port exactly - the one address
# WHETSTONE_BOARD_HOST lets a worker host reach - so the worker-host exception stays one address
# wide. Nothing on the board host, whose workers already read and write the folder the board
# serves (their TURBO_CACHE_DIR), and an HTTP round trip there would only write each file twice.
# The token is not a secret: turbo will not use a remote cache without one, and the board checks
# none. Empty when off, so a project without turbo, or a board that does not serve it, sets nothing.
# Pure, so worker-env.tests.ps1 can drive it.
function Get-TurboRemoteEnv {
    param([bool]$On, [bool]$OnHost, [string]$DashboardUrl, [string]$ProjectKey)
    $out = [ordered]@{}
    if (-not $On -or -not $OnHost -or -not $ProjectKey) { return $out }
    $uri = $null
    if (-not [Uri]::TryCreate($DashboardUrl, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -notin @('http', 'https')) { return $out }
    $out['TURBO_API']   = "$($uri.Scheme)://$($uri.Host):$($uri.Port)/api/turbo/$([Uri]::EscapeDataString($ProjectKey))"
    $out['TURBO_TOKEN'] = 'whetstone'
    $out['TURBO_TEAM']  = 'whetstone'
    return $out
}

# Windows' reserved TCP port ranges, from netsh's tables (IPv4 and IPv6 run together): each row's
# Start and End, and Administered when a person reserved it (netsh marks those with *). A reserved
# range refuses every bind inside it - node says "listen EACCES" - except an administered one,
# which only keeps the NAT service from taking those ports, so the stack that owns them still can.
# The NAT service (winnat, under Hyper-V, WSL and Docker) picks its blocks again at every boot.
# Pure, so worker-stack-ports.tests.ps1 hands it netsh's text.
function ConvertFrom-ExcludedPortRanges {
    param([string]$Text)
    $out = [Collections.Generic.List[object]]::new()
    foreach ($line in ("$Text" -split "`r?`n")) {
        if ($line -match '^\s*(\d+)\s+(\d+)\s*(\*)?\s*$') {
            $out.Add([pscustomobject]@{ Start = [int]$Matches[1]; End = [int]$Matches[2]; Administered = [bool]$Matches[3] })
        }
    }
    return ,$out.ToArray()
}

# This machine's reserved ranges as netsh prints them; empty off Windows, where nothing reserves
# ports this way, and when netsh cannot be asked (the check then passes, as it did before it existed).
function Get-ExcludedPortText {
    if (-not $IsWindows) { return '' }
    try {
        $v4 = & netsh interface ipv4 show excludedportrange protocol=tcp 2>$null
        $v6 = & netsh interface ipv6 show excludedportrange protocol=tcp 2>$null
        return ((@($v4) + @($v6)) -join "`n")
    } catch { return '' }
}

# Whether stack slot $Slot can listen on its ports here: $null when it can, else the ports a
# reserved range holds (Port, Start, End) and what to reserve instead (Start, Count - contiguous
# runs of slots 0..$Slot's ports that no administered range covers yet, so reserving them keeps the
# NAT service off every slot up to this one). $Spec is the claim's project.stackPorts: slot 0's
# ports and the step per slot (ProjectConfig.StackPorts). Pure; the live call is the caller's.
function Get-StackPortProblem {
    param($Spec, [int]$Slot, $Ranges)
    if ($null -eq $Spec -or -not $Spec.ports) { return $null }
    $step = [int]$Spec.slotStep
    $base = @($Spec.ports | ForEach-Object { [int]$_ })
    $held = @(foreach ($port in ($base | ForEach-Object { $_ + $step * $Slot })) {
        $r = @($Ranges | Where-Object { -not $_.Administered -and $port -ge $_.Start -and $port -le $_.End }) | Select-Object -First 1
        if ($r) { [pscustomobject]@{ Port = $port; Start = $r.Start; End = $r.End } }
    })
    if ($held.Count -eq 0) { return $null }
    $want = @(foreach ($n in 0..$Slot) { foreach ($b in $base) { $b + $step * $n } }) | Sort-Object -Unique |
        Where-Object { $p = $_; -not @($Ranges | Where-Object { $_.Administered -and $p -ge $_.Start -and $p -le $_.End }) }
    $reserve = [Collections.Generic.List[object]]::new()
    foreach ($p in @($want)) {
        $last = if ($reserve.Count) { $reserve[$reserve.Count - 1] } else { $null }
        if ($last -and $p -eq $last.Start + $last.Count) { $last.Count++ }
        else { $reserve.Add([pscustomobject]@{ Start = $p; Count = 1 }) }
    }
    return [pscustomobject]@{ Held = $held; Reserve = $reserve.ToArray() }
}

# What the ticket is told when its slot's ports are reserved: which, why it is the machine's and
# not the ticket's, and the commands that fix it for good - in an elevated shell, because only an
# administrator can stop the NAT service or reserve ports.
function Format-StackPortComment {
    param($Problem, [int]$Slot, [string]$Machine)
    $ports = ($Problem.Held | ForEach-Object { "$($_.Port) (reserved in $($_.Start)-$($_.End))" }) -join ', '
    $cmds = @('net stop winnat') +
        @($Problem.Reserve | ForEach-Object { "netsh int ipv4 add excludedportrange protocol=tcp startport=$($_.Start) numberofports=$($_.Count)" }) +
        @('net start winnat', 'netsh interface ipv4 show excludedportrange protocol=tcp')
    return "This run could not start: $Machine has reserved the ports stack slot $Slot listens on - $ports. " +
        "Windows' NAT service (Hyper-V, WSL, Docker) takes blocks of ports at boot, and nothing can listen inside one, so the stack would fail with ``listen EACCES``. " +
        "Nothing on this ticket is at fault and no agent was started. To fix it for good, run these on $Machine in an elevated PowerShell while no QA runs there (stopping winnat briefly drops Docker and WSL networking; restart Docker if it does not recover):`n`n" +
        "``````powershell`n" + ($cmds -join "`n") + "`n```````n`n" +
        "The ports you reserve show with a ``*`` in the last listing and stay yours across reboots. Then unblock this ticket."
}

# A worker is its own top-level session, never a child of one. When the app was started from inside
# Claude Code (`dotnet run` in a session's shell), every process under it inherits that session's
# variables: CLAUDECODE=1 makes claude refuse to launch at all ("cannot be launched inside another
# Claude Code session"), and a desktop session's ANTHROPIC_BASE_URL and CLAUDE_CODE_* would route the
# worker through a proxy and auth that belong to someone else's session. Only when CLAUDECODE says
# we really are under a session; and only what the host injected - a CLAUDE*/ANTHROPIC* variable the
# user set persistently (User or Machine scope) is theirs and stays. A normally launched app does
# nothing here. The app strips the same set at startup (Program.cs); this covers an app not yet
# restarted onto that.
if ($env:CLAUDECODE) {
    foreach ($name in @(Get-ChildItem Env: | Where-Object { $_.Name -match '^(CLAUDE|ANTHROPIC)' } | ForEach-Object Name)) {
        if ($null -eq [Environment]::GetEnvironmentVariable($name, 'User') -and
            $null -eq [Environment]::GetEnvironmentVariable($name, 'Machine')) {
            Remove-Item "Env:$name" -ErrorAction SilentlyContinue
        }
    }
}

# Which Claude login this run spends, when the dashboard has been switched off the CLI's own. After
# the strip above, which would take it for something a host session injected; and here rather than
# in the orchestrator, because a worker is a fresh process that has just read config - so a switch
# reaches the next run with nothing restarted, and runs already out finish on the account they
# began with. Everything this process starts inherits it: the agent, its reflection, the notes store.
$claudeAccountDir = Get-ClaudeAccountDir
if ($claudeAccountDir) { $env:CLAUDE_CONFIG_DIR = $claudeAccountDir }

# Nobody is watching a worker, so git must never stop to ask. With several GitHub accounts stored,
# Git Credential Manager answers an unpinned fetch with an account picker on the human's desktop -
# once per fetch, per worker, forever. Fail the call instead; every fetch here already tolerates
# failure. The account for a repo is pinned with `credential.https://github.com.username` in it.
$env:GCM_INTERACTIVE     = 'never'
$env:GIT_TERMINAL_PROMPT = '0'

# From here on every log line and every event this process emits is stamped with its slot.
$script:AgentSlot = $Agent

if (-not (Test-Path $ClaimFile)) {
    Write-Log "ERROR: claim file not found at $ClaimFile - nothing to work."
    exit 1
}
try { $Claim = Get-Content -Path $ClaimFile -Raw | ConvertFrom-Json }
catch {
    Write-Log "ERROR: could not read the claim at ${ClaimFile}: $($_.Exception.Message)"
    exit 1
}

# On a worker host the board may choose the account instead (the smart switch, held across
# machines): its runner puts that account's login folder here, '' for the CLI's own. It outranks
# this machine's claudeAccount above, which is what the board is holding this host back from.
# With no account at all ("refused") the run is turned down below, once its provider is known.
$claudeChoice = $Claim.claudeAccount
if ($claudeChoice -and $claudeChoice.gated -and -not "$($claudeChoice.refused)") {
    if ("$($claudeChoice.configDir)") { $env:CLAUDE_CONFIG_DIR = "$($claudeChoice.configDir)" }
    else { Remove-Item Env:CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue }
    Write-Log "  Claude account $($claudeChoice.account), as the board chose for this computer."
}

# --- Helpers this agent alone needs ---
#
# Get-Prop and Format-ToolCall used to live here. They moved to providers.ps1 (dot-sourced through
# heartbeat-common.ps1) when the second provider arrived: reading a tool call's shape is knowledge
# about a CLI, not about this agent, and Codex's tool calls need the same formatter.

# Report what one worker run spent, so the dashboard can answer "what does a ticket cost us" in
# something other than anecdotes. Fire-and-forget like the event feed: these numbers are worth
# having and never worth failing a cycle over. Note there is no dollar figure - this whole system
# runs on a Max subscription with no per-call billing, so the scarce resource is rate-limit
# headroom, which is tokens and time.
function Send-CycleReport {
    param(
        [string]$TicketId, [string]$Project, [string]$Phase, [string]$Skill, [bool]$Resumed,
        [string]$Model, [datetime]$StartedAt, [double]$DurationSeconds, [int]$Mutations,
        [string]$Outcome, $ApiDurationSeconds = $null, $NumTurns = $null,
        $InputTokens = $null, $OutputTokens = $null, $CacheReadTokens = $null, $CacheCreationTokens = $null,
        $PeakContextTokens = $null, $ToolResultChars = $null, $LargestToolResults = $null,
        $ContextWindowTokens = $null, $Compactions = $null,
        $ToolTimings = $null,
        [hashtable]$Detail = $null
    )
    if (-not $DashboardUrl -or -not $TicketId) { return }
    try {
        $payload = @{
            ticketId        = [int]$TicketId
            project         = $Project
            phase           = $Phase
            skill           = $Skill
            resumed         = $Resumed
            model           = $Model
            startedAt       = $StartedAt.ToUniversalTime().ToString("o")
            durationSeconds = [math]::Round($DurationSeconds, 1)
            mutations       = $Mutations
            outcome         = $Outcome
        }
        # Only send what this run actually knows. A cycle killed at the timeout never saw a result
        # event, and an absent token count is a fact about that cycle - not a zero.
        if ($null -ne $ApiDurationSeconds)  { $payload.apiDurationSeconds  = $ApiDurationSeconds }
        if ($null -ne $NumTurns)            { $payload.numTurns            = $NumTurns }
        if ($null -ne $InputTokens)         { $payload.inputTokens         = $InputTokens }
        if ($null -ne $OutputTokens)        { $payload.outputTokens        = $OutputTokens }
        if ($null -ne $CacheReadTokens)     { $payload.cacheReadTokens     = $CacheReadTokens }
        if ($null -ne $CacheCreationTokens) { $payload.cacheCreationTokens = $CacheCreationTokens }
        if ($null -ne $PeakContextTokens)   { $payload.peakContextTokens   = $PeakContextTokens }
        if ($null -ne $ToolResultChars)     { $payload.toolResultChars     = $ToolResultChars }
        if ($null -ne $LargestToolResults)  { $payload.largestToolResults  = @($LargestToolResults) }
        if ($null -ne $ContextWindowTokens) { $payload.contextWindowTokens = $ContextWindowTokens }
        if ($null -ne $Compactions)         { $payload.compactions         = $Compactions }
        if ($null -ne $ToolTimings)         { $payload.toolTimings         = $ToolTimings }
        # How the run was set up and what it left (New-RunDetail), the same rule again: only the
        # parts it learned. A run that ended before its agent started knows its setup and no more.
        if ($Detail) {
            $d = @{}
            foreach ($k in $Detail.Keys) { if ($null -ne $Detail[$k]) { $d[$k] = $Detail[$k] } }
            if ($d.Count -gt 0) { $payload.detail = $d }
        }

        $body = $payload | ConvertTo-Json -Compress -Depth 5
        Invoke-RestMethod -Uri "$DashboardUrl/api/heartbeat/cycles" -Method Post `
            -ContentType $JsonContentType -Body (ConvertTo-JsonBody $body) -TimeoutSec 5 | Out-Null
    }
    catch { Write-Log "  (metrics) cycle report failed: $($_.Exception.Message)" }
}

# What a Bash call is, for adding its time up with others like it: the program and the first word
# it was given that is not an option - `pnpm test:db`, `git diff`, `docker compose` - after a
# leading `cd <dir> &&` and any `NAME=value` it was prefixed with. Not the whole command, which is
# different every time and would make every call a group of one.
function Get-CommandKey {
    param([string]$Command)
    $c = "$Command".Trim()
    while ($c -match '^cd\s+("[^"]*"|''[^'']*''|\S+)\s*(&&|;)\s*(.*)$') { $c = $Matches[3].Trim() }
    $words = @($c -split '\s+' | Where-Object { $_ })
    $i = 0
    while ($i -lt $words.Count -and $words[$i] -match '^[A-Za-z_][A-Za-z0-9_]*=') { $i++ }
    if ($i -ge $words.Count) { return '' }
    $key = $words[$i]
    # Only a program whose first word is a subcommand or a script gets it: `pnpm test`, `git diff`,
    # `node scripts/x.mjs`. For anything else (rg, grep, cat) the next word is what it was asked
    # about, which would make every call a group of its own.
    $withSub = @('pnpm', 'npm', 'npx', 'yarn', 'bun', 'dotnet', 'docker', 'git', 'cargo', 'go', 'uv',
                 'make', 'gradle', 'gradlew', './gradlew', 'mvn', 'gh', 'node', 'python', 'python3', 'pwsh',
                 'turbo', 'xcodebuild', 'xcrun', 'adb', 'flutter', 'kubectl', 'eas', 'expo')
    if ($withSub -notcontains $key.ToLowerInvariant()) {
        if ($key.Length -gt 48) { $key = $key.Substring(0, 48) }
        return $key
    }
    # A flag that names its value in the next word (`pnpm --filter web test`, `git -C dir log`).
    $takesValue = @('--filter', '-F', '-C', '--prefix', '-w', '--workspace', '-f', '--file', '-p', '--project')
    for ($j = $i + 1; $j -lt $words.Count; $j++) {
        $w = $words[$j]
        if ($w -in $takesValue) { $j++; continue }
        if ($w.StartsWith('-')) { continue }
        if ($w -match '^(&&|\||;|>|2>)') { break }
        $key = "$key $w"; break
    }
    if ($key.Length -gt 48) { $key = $key.Substring(0, 48) }
    return $key
}

# Where a run's time went, from its tool calls: how long each took between the agent asking for it
# and its result coming back, as the stream showed them. Summed per tool (a Bash call by its
# command, Get-CommandKey), the slowest calls by name, and the total. Calls that ran side by side
# are each counted whole, so the total can pass the run's own length - it is the time spent
# waiting on tools, not a share of the clock. $null when no call was timed.
function Get-ToolTimings {
    param($Results, [int]$TopTools = 12, [int]$TopCalls = 8)
    $timed = @($Results | Where-Object { $null -ne $_.seconds })
    if ($timed.Count -eq 0) { return $null }
    $keyed = foreach ($r in $timed) {
        $key = if ($r.tool -eq 'Bash' -and $r.detail) {
            $k = Get-CommandKey -Command $r.detail
            if ($k) { "Bash: $k" } else { 'Bash' }
        } else { "$($r.tool)" }
        [pscustomobject]@{ key = $key; tool = "$($r.tool)"; detail = "$($r.detail)"; seconds = [double]$r.seconds }
    }
    $byTool = @($keyed | Group-Object key | ForEach-Object {
        [ordered]@{
            tool    = $_.Name
            calls   = $_.Count
            seconds = [math]::Round((($_.Group | Measure-Object seconds -Sum).Sum), 1)
        }
    } | Sort-Object { $_.seconds } -Descending | Select-Object -First $TopTools)
    $slowest = @($keyed | Sort-Object seconds -Descending | Select-Object -First $TopCalls | ForEach-Object {
        $d = $_.detail
        if ($d.Length -gt 160) { $d = $d.Substring(0, 160) }
        [ordered]@{ tool = $_.tool; detail = $d; seconds = [math]::Round($_.seconds, 1) }
    })
    return [ordered]@{
        seconds = [math]::Round((($keyed | Measure-Object seconds -Sum).Sum), 1)
        calls   = $keyed.Count
        byTool  = $byTool
        slowest = $slowest
    }
}

# The part of a cycle report that says how the run was set up and what it left behind (see
# CycleRun on the board). Made as the cycle starts and filled in as the run learns each part, so a
# run that ends early still reports what it knew. The keys are the API's names.
function New-RunDetail {
    param([string]$Provider, [string]$Effort, [string]$RunHost = '', [int]$Slot = 0, [int]$RunId = 0)
    return [ordered]@{
        provider = $(if ($Provider) { $Provider } else { $null }); effort = $(if ($Effort) { $Effort } else { $null })
        # The ticket lease's id - the run's own id, which the QA ruling log credits each call to.
        runId = $(if ($RunId -gt 0) { $RunId } else { $null })
        # Where it ran: a worker host's name, or the dispatch order's name for the board host.
        host = $(if ($RunHost) { $RunHost } else { '@board' }); slot = $(if ($Slot -gt 0) { $Slot } else { $null })
        cliVersion = $null; skillHash = $null; promptHash = $null; sessionId = $null
        prepSeconds = $null; startupSeconds = $null; handoffSeconds = $null
        startRebase = $null; baseBehind = $null
        filesChanged = $null; linesAdded = $null; linesRemoved = $null; runCommits = $null; changedFiles = $null
        commitRanges = $null; runFiles = $null
        experimentId = $null; experimentArm = $null; experimentApplied = $null
    }
}

# The first 12 hex digits of the SHA-256 of some text, as UTF-8: enough to tell two versions of a
# skill or a prompt apart, short enough to read in a table. $null for no text.
function Get-TextHash {
    param([string]$Text)
    if (-not $Text) { return $null }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $bytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Text)) }
    finally { $sha.Dispose() }
    return (-join ($bytes[0..5] | ForEach-Object { $_.ToString('x2') }))
}

# What a branch changes against its base, summed over the places it lives: @{ files; added; removed;
# paths }. Each place is @{ path; baseRef; dir } - a worktree, the ref it is measured against, and,
# on a project of several repos, the repo's folder that starts each of its paths. Three dots, so it
# is the branch's own change and not whatever has landed on the base since. A binary file counts as
# changed with no lines. $null when no place could be measured.
function Get-BranchChangeStats {
    param([object[]]$Places)
    $files = 0; $added = 0; $removed = 0; $measured = $false
    $paths = New-Object System.Collections.Generic.List[string]
    foreach ($p in $Places) {
        if (-not $p.path -or -not $p.baseRef) { continue }
        $rows = @(git -C $p.path -c core.quotepath=off diff --numstat --no-renames "$($p.baseRef)...HEAD" 2>$null)
        if ($LASTEXITCODE -ne 0) { continue }
        $measured = $true
        foreach ($row in $rows) {
            $cols = "$row" -split "`t", 3
            if ($cols.Count -lt 3) { continue }
            $files++
            if ($cols[0] -match '^\d+$') { $added += [int]$cols[0] }
            if ($cols[1] -match '^\d+$') { $removed += [int]$cols[1] }
            [void]$paths.Add($(if ($p.dir) { "$($p.dir)/$($cols[2])" } else { $cols[2] }))
        }
    }
    if (-not $measured) { return $null }
    return @{ files = $files; added = $added; removed = $removed; paths = $paths.ToArray() }
}

# What an experiment arm makes of this run's role and skill (docs/bugs-and-experiments-plan.md,
# 2.4). The board decides the arm and whether it applies; this only applies it. All or nothing: an
# override that cannot be honoured - a provider this machine does not know, a model that is not the
# provider's, a variant file that is not there - runs the whole arm as configured and says so, so a
# run that fell back is never counted as the arm's. Returns @{ Provider; Model; Effort; SkillFile;
# Id; Arm; Applied; Note }. Id is $null when the claim carries no experiment.
function Set-ExperimentArm {
    param($Role, $Experiment, [string]$SkillsDir, [string]$Skill, [string]$SkillFile)

    $plain = @{ Provider = $Role.Provider; Model = $Role.Model; Effort = $Role.Effort; SkillFile = $SkillFile
                Id = $null; Arm = $null; Applied = $false; Note = $null }
    if (-not $Experiment -or -not $Experiment.id) { return $plain }
    $plain.Id = [int]$Experiment.id
    $plain.Arm = "$($Experiment.arm)"
    if (-not $Experiment.applied) {
        $plain.Note = $(if ("$($Experiment.note)") { "$($Experiment.note)" } else { 'arm not applied by the board' })
        return $plain
    }

    $provider = $Role.Provider
    $model = $Role.Model
    $effort = $Role.Effort
    $wantProvider = "$($Experiment.provider)".Trim().ToLowerInvariant()
    if ($wantProvider) {
        $provider = Get-AgentProvider -Name $wantProvider
        if ($provider.Key -ne $wantProvider) { $plain.Note = "provider '$wantProvider' is not known here"; return $plain }
        if ($provider.Key -ne $Role.Provider.Key) { $model = $provider.DefaultWorkerModel }
    }
    $wantModel = "$($Experiment.model)".Trim()
    if ($wantModel) {
        if (-not (Test-AgentModelBelongsTo -ProviderKey $provider.Key -Model $wantModel)) {
            $plain.Note = "model '$wantModel' is not a $($provider.Key) model"; return $plain
        }
        $model = $wantModel
    }
    $wantEffort = "$($Experiment.effort)".Trim()
    if ($wantEffort) { $effort = $wantEffort }
    $file = $SkillFile
    $variant = "$($Experiment.skillVariant)".Trim()
    if ($variant) {
        $file = [IO.Path]::Combine($SkillsDir, $Skill, 'variants', "$variant.md")
        if (-not (Test-Path -LiteralPath $file)) { $plain.Note = "variant file '$variant.md' is not here"; return $plain }
    }
    return @{ Provider = $provider; Model = $model; Effort = $effort; SkillFile = $file
              Id = $plain.Id; Arm = $plain.Arm; Applied = $true; Note = $null }
}

# What a run's own commits were, summed over its places: @{ ranges; files }. Each range is
# @{ repo; from; to } - where the place's HEAD was when the agent started and where it is now - and
# files are the paths those commits changed, repo-prefixed on a project of several. A place whose
# HEAD did not move contributes nothing. The board derives which run wrote a traced bug from these:
# the range while its commits exist, the files once a squash has rewritten them. $null for none.
function Get-RunCommitRange {
    param([object[]]$Places)
    $ranges = New-Object System.Collections.Generic.List[object]
    $files = New-Object System.Collections.Generic.List[string]
    foreach ($p in $Places) {
        if (-not $p.path -or -not $p.startHead) { continue }
        $end = "$(git -C $p.path rev-parse --verify --quiet HEAD 2>$null)".Trim()
        if (-not $end -or $end -eq $p.startHead) { continue }
        [void]$ranges.Add(@{ repo = $(if ($p.dir) { "$($p.dir)" } else { '' }); from = $p.startHead; to = $end })
        $names = @(git -C $p.path -c core.quotepath=off diff --name-only --no-renames "$($p.startHead)..$end" 2>$null)
        if ($LASTEXITCODE -ne 0) { continue }
        foreach ($n in $names) {
            if (-not "$n") { continue }
            if ($files.Count -ge 200) { break }
            [void]$files.Add($(if ($p.dir) { "$($p.dir)/$n" } else { "$n" }))
        }
    }
    if ($ranges.Count -eq 0) { return $null }
    return @{ ranges = $ranges.ToArray(); files = $files.ToArray() }
}

# Does a branch exist locally or on origin? Asked of the hub repo, which shares its refs with
# every worktree hanging off it.
function Test-BranchRef {
    param([string]$RepoDir, [string]$Name)
    git -C $RepoDir rev-parse --verify --quiet "refs/heads/$Name" *> $null
    if ($LASTEXITCODE -eq 0) { return "local" }
    git -C $RepoDir rev-parse --verify --quiet "refs/remotes/origin/$Name" *> $null
    if ($LASTEXITCODE -eq 0) { return "remote" }
    return $null
}

# Which ref is "the base" right now: what a new branch forks from, what a finished one is rebased
# onto, and what the squash measures against. One answer for all three, because a branch forked
# from one ref and measured against another has other people's commits inside its range.
#
# A project that delivers by pull request gets origin/<base> whenever it exists. The local ref lives
# in the human's checkout and trails origin by however long it is since they last pulled.
#
# A project that merges instead (mergeInsteadOfPr) is the other way round. A finished ticket is
# merged into the LOCAL base in the hub and nothing is pushed, so that ref is where every earlier
# ticket and the owner's own unpushed commits are - on a project where a push is a
# production deploy, it can sit dozens of commits ahead of origin. There the local ref is the base, with
# one exception: when it is strictly behind origin, origin wins, since the merge fast-forwards the
# local ref to it before landing anything. Diverged stays local - the merge refuses a diverged base
# until a person reconciles it, and until then local is still where this ticket will land.
#
# The board draws its diff and runs its own rebase by the same rule - BaseRefAsync in
# Services/TicketGitService.cs - and the two have to agree, or a person reviews a different range
# from the one that was squashed. data/worker-base.tests.ps1 covers this side.
#
# Asks whatever repo it is pointed at; a worktree shares the hub's refs, so either gives the same
# answer. Does not fetch. Returns $null when the base exists nowhere.
# Which BRANCH this ticket's work is based on, before Resolve-BaseRef says which ref of it: the
# ticket's own when the claim names one (the base its owner filed it on, on any project; or an
# open slice's branch, on a project with slice branches - docs/slice-branches.md), else the
# project's baseBranch, else the global one. The board works the same answer out for the diff a
# person reviews and its own rebase (SliceBranches.ForTicketAsync in Services/), and tells it here
# rather than leaving it to be worked out, so a worker host is told it too. A claim that carries no
# baseBranch means exactly what it always meant.
function Resolve-TicketBase {
    param($Claim, [string]$DefaultBase)
    $ticketBase = "$($Claim.baseBranch)".Trim()
    if ($ticketBase) { return $ticketBase }
    $projectBase = "$($Claim.project.baseBranch)".Trim()
    if ($projectBase) { return $projectBase }
    return $DefaultBase
}

# Why a ticket's own base cannot be worked here, or $null when it can. Delivered by pull request,
# Resolve-BaseRef forks from origin/<base> when origin has it and from the local branch when only
# that exists - and a ticket forked from a branch origin lacks has nowhere to open its pull request
# into. So on such a project every writable member whose base is the ticket's must have it on
# origin, fetched first in case the owner pushed it a minute ago. The board refuses to file a ticket
# like that (TicketBaseProblemAsync); this is the same rule at the claim, for a branch deleted
# from origin since. A slice branch is local by design, and a merge-locally project needs only the
# local branch, which Resolve-Worktree already reports when it is missing.
function Test-TicketBaseOnOrigin {
    param([object[]]$Members, [string]$TicketBase, [bool]$MergeLocally, [switch]$NoFetch)
    $TicketBase = "$TicketBase".Trim()
    if (-not $TicketBase -or $MergeLocally -or $TicketBase.StartsWith('slice/')) { return $null }
    foreach ($m in @($Members)) {
        if ($m.readOnly -eq $true -or "$($m.baseBranch)" -ne $TicketBase) { continue }
        $hub = "$($m.hub)"
        $where = if ("$($m.dir)") { "$($m.dir)" } else { 'the project''s repo' }
        git -C $hub rev-parse --verify --quiet "refs/remotes/origin/$TicketBase" *> $null
        if ($LASTEXITCODE -eq 0) { continue }
        if (-not $NoFetch) {
            git -C $hub fetch origin $TicketBase --quiet *> $null
            git -C $hub rev-parse --verify --quiet "refs/remotes/origin/$TicketBase" *> $null
            if ($LASTEXITCODE -eq 0) { continue }
        }
        return "the ticket's base branch '$TicketBase' is not on origin in $where; this project is delivered by pull request, so a ticket based on it forks from origin's copy and opens its pull request into it"
    }
    return $null
}

# What a claim holds beside the ticket, as the prompt names it: `ios:simulator` alone, or with its
# slot and the device that slot means (`ios:simulator` (slot 1, device `Phone B`)). Read from
# the claim's `held` (ClaimResult.Held); a board that sends none gives the bare names, as before. A
# stack's slot is not repeated: the Stack slot line already says it.
function Format-HeldResources {
    param($Claim)
    $plain = { param($k) ("$k" -split '@')[0] }
    $held = @($Claim.held | Where-Object { $_ -and "$($_.resource)" -and "$($_.resource)" -notlike 'ticket:*' })
    if ($held.Count -eq 0) {
        return @(@($Claim.leases) | Where-Object { "$_" -and "$_" -notlike 'ticket:*' } | ForEach-Object { "``$(& $plain $_)``" })
    }
    return @($held | ForEach-Object {
        $name = "``$(& $plain $_.resource)``"
        if ("$($_.device)") { "$name (slot $([int]$_.slot), device ``$($_.device)``)" }
        elseif ($_.isDevice -eq $true -and [int]$_.slot -gt 0) { "$name (slot $([int]$_.slot), no device set up for it)" }
        else { $name }
    })
}

# The devices a claim holds on a slot above 0 with no device named for it: nothing is set up for
# that slot, so the run must not touch the resource's slot-0 device, which another run may be on.
function Get-UnnamedDeviceSlots {
    param($Claim)
    return @(@($Claim.held) | Where-Object { $_ -and $_.isDevice -eq $true -and [int]$_.slot -gt 0 -and -not "$($_.device)" } |
        ForEach-Object { "$($_.resource)".Split('@')[0] })
}

function Resolve-BaseRef {
    param([string]$RepoDir, [string]$BaseBranch, [bool]$MergeLocally)

    git -C $RepoDir rev-parse --verify --quiet "refs/remotes/origin/$BaseBranch" *> $null
    $hasRemote = ($LASTEXITCODE -eq 0)
    git -C $RepoDir rev-parse --verify --quiet "refs/heads/$BaseBranch" *> $null
    $hasLocal = ($LASTEXITCODE -eq 0)

    if (-not $hasRemote) { if ($hasLocal) { return $BaseBranch } else { return $null } }
    if (-not $MergeLocally -or -not $hasLocal) { return "origin/$BaseBranch" }

    $localOnly  = [int](git -C $RepoDir rev-list --count "refs/remotes/origin/$BaseBranch..refs/heads/$BaseBranch" 2>$null)
    $remoteOnly = [int](git -C $RepoDir rev-list --count "refs/heads/$BaseBranch..refs/remotes/origin/$BaseBranch" 2>$null)
    if ($remoteOnly -gt 0 -and $localOnly -eq 0) { return "origin/$BaseBranch" }
    return $BaseBranch
}

# Bring a branch that has nothing of its own up to the base it will be planned against.
#
# This is the ticket that was merged and then sent back: every commit on its branch is already in
# the base, and the base has since gained whatever was merged after it. Planning there means
# planning against code that has been replaced. Nothing is rewritten - a fast-forward only moves
# the branch along commits the base already has - and a branch holding even one commit of its own
# is left exactly where it is, for the rebase before hand-off to deal with.
#
# The other case is a ticket whose base changed after its branch was cut: a defect filed on the
# project's base and then put in the slice whose code it is about. Its branch holds nothing but the
# project's base, which a slice that has not taken the base's latest does not contain, so there is
# nothing to fast-forward along - and the rebase would carry the project's newer commits into the
# ticket. With -PriorBaseRef (the project's base), a branch with no commit outside both bases, in a
# clean worktree, is reset to the new base instead: it loses nothing that was its own.
# Returns how many commits the branch moved; 0 when there was nothing to do.
function Update-MergedBranch {
    param([string]$Path, [string]$BaseRef, [string]$PriorBaseRef)

    $own = @(git -C $Path rev-list "$BaseRef..HEAD" 2>$null | Where-Object { $_ }).Count
    if ($LASTEXITCODE -ne 0) { return 0 }
    if ($own -gt 0) {
        if (-not $PriorBaseRef -or $PriorBaseRef -eq $BaseRef) { return 0 }
        git -C $Path rev-parse --verify --quiet "$PriorBaseRef^{commit}" *> $null
        if ($LASTEXITCODE -ne 0) { return 0 }
        $mine = @(git -C $Path rev-list HEAD --not $BaseRef $PriorBaseRef 2>$null | Where-Object { $_ }).Count
        if ($LASTEXITCODE -ne 0 -or $mine -gt 0) { return 0 }
        if (@(git -C $Path status --porcelain 2>$null | Where-Object { $_ }).Count -gt 0) { return 0 }
        $moved = @(git -C $Path rev-list "HEAD..$BaseRef" 2>$null | Where-Object { $_ }).Count
        git -C $Path reset -q --hard $BaseRef *> $null
        if ($LASTEXITCODE -ne 0) { return 0 }
        return [Math]::Max($moved, 1)
    }
    $behind = @(git -C $Path rev-list "HEAD..$BaseRef" 2>$null | Where-Object { $_ }).Count
    if ($behind -le 0) { return 0 }

    git -C $Path merge --ff-only $BaseRef *> $null
    if ($LASTEXITCODE -ne 0) { return 0 }
    return $behind
}

# Turn a branch name into a directory name. Branch names carry characters a path cannot ('jb/X'),
# and nesting them as real subdirectories would bury one ticket's worktree inside another's when
# prefixes collide. Flattening keeps every worktree a single, greppable folder under the root.
# Written three times, and they must agree: BranchNaming.WorktreeDirName is where the board's branch
# rename (RenameTicketBranchAsync) moves a ticket's worktree or workspace, so the next run finds it here,
# and runner.ps1's copy is how a worker host's runner knows which worktree a live run holds.
function Get-WorktreeDirName {
    param([string]$Branch)
    $name = $Branch -replace '[\\/:*?"<>|]', '-'
    $name = $name -replace '\s+', '-'
    return $name.Trim('-', '.')
}

# Map branch name -> worktree path, straight from git. Git is the registry here: it already tracks
# every worktree and the branch each one holds, so we ask it rather than keeping a second list that
# could disagree (the user is free to add, move or remove worktrees by hand at any time).
function Get-WorktreeMap {
    param([string]$RepoDir)
    $map = @{}
    $current = $null
    foreach ($line in (git -C $RepoDir worktree list --porcelain 2>$null)) {
        if ($line -like 'worktree *')   { $current = $line.Substring(9).Trim() }
        elseif ($line -like 'branch *') {
            $ref = $line.Substring(7).Trim()
            if ($ref -like 'refs/heads/*' -and $current) { $map[$ref.Substring(11)] = $current }
        }
        # A worktree stopped mid-rebase is detached, but the branch is still its (Get-BranchWorktree).
        elseif ($line -eq 'detached' -and $current) {
            $rebasing = Get-RebasingBranch -Dir $current
            if ($rebasing -and -not $map.ContainsKey($rebasing)) { $map[$rebasing] = $current }
        }
    }
    return $map
}

# Package install scripts assume a POSIX toolbox: @shopify/react-native-skia's postinstall runs
# `rm -rf` and `cp -R` through npm's cmd.exe, and fails on 'rm is not recognized'. A human's
# install works because their shell has Git's usr\bin on PATH; the worker's does not. Setup puts it
# on PATH APPENDED, not prepended - usr\bin also carries find.exe and sort.exe, which must not
# shadow Windows' own. $null when git has no usr\bin beside it.
function Get-GitUsrBin {
    # Git for Windows' own usr\bin; there is none elsewhere. Asked of the edition rather than of
    # $OnWindows, which a caller that lifts this function may not have. On Linux git's exec path is
    # /usr/lib/git-core, three folders above which is nothing, and Join-Path refuses that.
    if (-not ($IsWindows -or $PSVersionTable.PSEdition -ne 'Core')) { return $null }
    $execPath = git --exec-path 2>$null
    if (-not $execPath) { return $null }
    # <git>\mingw64\libexec\git-core -> <git>\usr\bin
    $candidate = Join-Path (Split-Path (Split-Path (Split-Path $execPath -Parent) -Parent) -Parent) 'usr\bin'
    if (Test-Path (Join-Path $candidate 'rm.exe')) { return $candidate }
    return $null
}

# Prepare a freshly created worktree so it can actually build. A worktree carries only TRACKED
# files, which is exactly right for source and exactly wrong for everything a build needs and
# gitignores: node_modules, restored packages, .env, appsettings.Development.json. Without this a
# worker fails deep into its run, on an error that looks nothing like its real cause.
# Returns $null on success, or a reason string.
function Initialize-Worktree {
    param([string]$Path, [string]$RepoDir, [string[]]$CopyFiles, [string[]]$Setup,
          [double]$TimeoutMinutes = $(if ($WorktreeSetupTimeoutMinutes) { $WorktreeSetupTimeoutMinutes } else { 60 }),
          [double]$StallMinutes = $(if ($null -ne $WorktreeSetupStallMinutes) { $WorktreeSetupStallMinutes } else { 20 }))

    foreach ($rel in $CopyFiles) {
        if (-not $rel) { continue }
        $src = Join-Path $RepoDir $rel
        if (-not (Test-Path $src)) { Write-Log "    (skip) no '$rel' in $RepoDir"; continue }
        $dest = Join-Path $Path $rel
        $destDir = Split-Path $dest -Parent
        if ($destDir -and -not (Test-Path $destDir)) { New-Item -ItemType Directory -Path $destDir -Force | Out-Null }
        try { Copy-Item -Path $src -Destination $dest -Recurse -Force -ErrorAction Stop; Write-Log "    copied $rel" }
        catch { return "could not copy '$rel' into the worktree: $($_.Exception.Message)" }
    }

    $gitUsrBin = Get-GitUsrBin
    $failedMarker = Get-SetupFailedMarker -Path $Path
    $savedPath = $env:PATH
    if ($gitUsrBin -and ($env:PATH -split ';') -notcontains $gitUsrBin) { $env:PATH = "$env:PATH;$gitUsrBin" }
    try {
        foreach ($cmd in $Setup) {
            if (-not $cmd) { continue }
            Write-Log "    setup: $cmd"
            # Kept as well as logged: on a worker host the log is on another machine, and "exit 1" on
            # the ticket says nothing a person can act on. The tail goes into the block reason.
            $run = Invoke-SetupCommand -Command $cmd -WorkDir $Path -TimeoutMinutes $TimeoutMinutes -StallMinutes $StallMinutes
            if ($run.stalled) {
                if ($failedMarker) { Set-Content -Path $failedMarker -Value $cmd -Encoding ascii }
                return "worktree setup command printed nothing for $StallMinutes min and was stopped: $cmd" + (Format-OutputTail -Lines $run.output)
            }
            if ($run.timedOut) {
                if ($failedMarker) { Set-Content -Path $failedMarker -Value $cmd -Encoding ascii }
                return "worktree setup command timed out after $TimeoutMinutes min and was stopped: $cmd" + (Format-OutputTail -Lines $run.output)
            }
            if ($run.code -ne 0) {
                if ($failedMarker) { Set-Content -Path $failedMarker -Value $cmd -Encoding ascii }
                return "worktree setup command failed (exit $($run.code)): $cmd" + (Format-OutputTail -Lines $run.output)
            }
        }
    }
    finally { $env:PATH = $savedPath }
    if ($failedMarker -and (Test-Path $failedMarker)) { Remove-Item $failedMarker -Force }
    return $null
}

# The shell a setup command runs in: cmd on Windows (/d skips AutoRun), sh everywhere else. A
# project's setup commands are written for its machine's shell, so a project worked on a Mac has
# sh commands in its project.json. The parentheses and 2>&1 mean the same in both.
function Get-SetupShell {
    # Asked here rather than read from process-table.ps1, which a test lifting this may not load.
    param([string]$Script, [bool]$Windows = (($PSVersionTable.PSEdition -ne 'Core') -or $IsWindows))
    if ($Windows) { return @{ Exe = 'cmd.exe'; Args = "/d /s /c `"$Script`""; Name = 'cmd' } }
    # One string, with the script quoted as one argument. Start-Process joins an array with spaces
    # and the process launcher splits the line again - by double quotes and backslashes, the same
    # rules as Windows, on every machine - so an unquoted '( npm ci ) 2>&1' reached sh as '-c' '('
    # and every setup command failed with a syntax error before it ran.
    $q = New-Object System.Text.StringBuilder
    [void]$q.Append('"')
    $slashes = 0
    foreach ($ch in $Script.ToCharArray()) {
        if ($ch -eq '\') { $slashes++; continue }
        if ($ch -eq '"') { [void]$q.Append('\', 2 * $slashes + 1).Append('"') }
        else { if ($slashes) { [void]$q.Append('\', $slashes) }; [void]$q.Append($ch) }
        $slashes = 0
    }
    if ($slashes) { [void]$q.Append('\', 2 * $slashes) }
    [void]$q.Append('"')
    return @{ Exe = '/bin/sh'; Args = "-c $($q.ToString())"; Name = 'sh' }
}

# Run one worktree setup command, for at most $TimeoutMinutes in all and $StallMinutes without a new
# line of output (0 = no stall limit). Returns @{ code; timedOut; stalled; output } - stalled is the
# silent kind of timeout, and timedOut is true for both.
#
# Its own process, not a pipeline in this one, for two reasons. A command still running at the limit
# has to be stopped, children and all - an install is a cmd running a package manager running node -
# and only a process of its own has a tree to kill. And its stdin is an empty file, so a prompt
# (a package manager asking whether to download itself) reads end-of-input and fails at once with
# its question in the output, rather than waiting for an answer nobody on this machine will give.
# Output goes to a file and is logged as it arrives, so a long install still shows progress.
function Invoke-SetupCommand {
    param([string]$Command, [string]$WorkDir, [double]$TimeoutMinutes, [double]$StallMinutes = 0)
    $base = Join-Path ([IO.Path]::GetTempPath()) ("whetstone-setup-" + [guid]::NewGuid().ToString('N'))
    $outFile = "$base.out"
    $inFile = "$base.in"
    [IO.File]::WriteAllText($inFile, '')
    $output = New-Object System.Collections.Generic.List[string]
    $reader = $null
    try {
        # The parentheses take the 2>&1 to every command in "a && b".
        $shell = Get-SetupShell -Script "( $Command ) 2>&1"
        $stdin = @{ RedirectStandardInput = $inFile }
        if ($shell.Name -eq 'sh') {
            # Off Windows the shell reads /dev/null itself. pwsh on Unix copies a redirected input
            # file into the child's stdin after starting it, and a command that has already exited
            # (an echo, a quick cp) breaks that pipe - the setup "failed" with "Broken pipe" though
            # it ran.
            $shell = Get-SetupShell -Script "( $Command ) 2>&1 < /dev/null"
            $stdin = @{}
        }
        $p = Start-Process -FilePath $shell.Exe -ArgumentList $shell.Args -WorkingDirectory $WorkDir `
            -RedirectStandardOutput $outFile -NoNewWindow -PassThru @stdin
        try { $null = $p.Handle } catch { }
        $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
        $lastOutput = Get-Date
        $timedOut = $false
        $stalled = $false
        while ($true) {
            $done = $p.WaitForExit(1000)
            if (-not $reader -and (Test-Path $outFile)) {
                $reader = New-Object IO.StreamReader((New-Object IO.FileStream($outFile, 'Open', 'Read', 'ReadWrite')))
            }
            if ($reader) {
                while ($null -ne ($line = $reader.ReadLine())) { Write-Log "      $line"; [void]$output.Add($line); $lastOutput = Get-Date }
            }
            if ($done) { break }
            $now = Get-Date
            $silent = $StallMinutes -gt 0 -and ($now - $lastOutput).TotalMinutes -ge $StallMinutes
            if ($silent -or $now -ge $deadline) {
                $timedOut = $true
                $stalled = $silent
                $what = if ($silent) { "nothing printed for $StallMinutes min" } else { "still running after $TimeoutMinutes min" }
                Write-Log "      ($what - stopping it and everything it started)"
                Stop-ProcessTree -Id $p.Id
                $null = $p.WaitForExit(15000)
                if ($reader) { while ($null -ne ($line = $reader.ReadLine())) { [void]$output.Add($line) } }
                break
            }
        }
        $code = if ($timedOut) { $null } else { $p.ExitCode }
        return @{ code = $code; timedOut = $timedOut; stalled = $stalled; output = $output }
    }
    finally {
        if ($reader) { $reader.Dispose() }
        Remove-Item $outFile, $inFile -Force -ErrorAction SilentlyContinue
    }
}

# The last lines a failed command printed, as a block to append to a reason: blank lines and colour
# codes dropped, each line cut short, the fence that holds them kept intact. Empty when it printed
# nothing, so a reason without output reads exactly as it did before.
function Format-OutputTail {
    param([System.Collections.Generic.List[string]]$Lines, [int]$Count = 15, [int]$Width = 300)
    if (-not $Lines -or $Lines.Count -eq 0) { return '' }
    $ansi = "$([char]27)\[[0-9;]*[A-Za-z]"
    $fence = '`' * 3
    $kept = @($Lines | ForEach-Object { ("$_" -replace $ansi, '').TrimEnd() } | Where-Object { $_.Trim() })
    if ($kept.Count -eq 0) { return '' }
    $tail = @($kept | Select-Object -Last $Count | ForEach-Object {
        $l = $_.Replace($fence, "'''")
        if ($l.Length -gt $Width) { $l.Substring(0, $Width) + ' ...' } else { $l }
    })
    return "`n`nLast lines of its output:`n$fence`n" + ($tail -join "`n") + "`n$fence"
}

# What git said when `git worktree add` failed, as the tail of a reason: its last few lines, after
# Format-OutputTail. A full disk then reads as git's "No space left on device" on the ticket.
function Format-GitAddFailure {
    param([object[]]$Lines)
    $list = New-Object 'System.Collections.Generic.List[string]'
    foreach ($l in @($Lines)) { if ($null -ne $l) { $list.Add("$l") } }
    return (Format-OutputTail -Lines $list -Count 5)
}

# Where a worktree records that its setup did not finish. It lives in the worktree's own git dir
# (.git\worktrees\<name>), not the tree, so it can never be committed or dirty a status check.
# A marker for FAILURE rather than success, so worktrees made before it existed are not all
# re-set-up at once. Without it a retry finds the worktree registered, treats it as ready, and
# starts a phase on a half-installed node_modules.
function Get-SetupFailedMarker {
    param([string]$Path)
    $gitDir = git -C $Path rev-parse --absolute-git-dir 2>$null
    if (-not $gitDir) { return $null }
    return Join-Path $gitDir 'whetstone-setup-failed'
}

# Speculation reads code and writes a plan; it almost never runs anything that needs the worktree's
# dependencies installed. Yet it is the phase that creates the worktree, so it paid for the install
# up front - a median of a minute and a half on every ticket, before its agent said a word. So on
# speculate the install runs beside the agent instead of before it, and the worker waits for it once
# the agent is done (Wait-BackgroundSetup), by which time it has nearly always finished.
#
# The setup-failed marker is what makes that safe. It is written BEFORE the install starts and
# removed only when it succeeds, so a run that dies half-way, or an install that fails, leaves a
# worktree the next phase sets up again - exactly the path an interrupted install already takes. It
# names the install's process, so that next phase can wait for one still running rather than start
# a second install over it (Wait-OrphanSetup).
#
# Files are copied first and synchronously: they are quick, and the agent may want them. Returns
# the handle Wait-BackgroundSetup takes, or $null when there is nothing to install or it could not
# be started - in which case the caller sets up in the foreground as before.
function Start-BackgroundSetup {
    param([string]$Path, [string]$RepoDir, [string[]]$CopyFiles, [string[]]$Setup)
    $commands = @($Setup | Where-Object { "$_".Trim() })
    $copyError = Initialize-Worktree -Path $Path -RepoDir $RepoDir -CopyFiles $CopyFiles -Setup @()
    if ($copyError) { return @{ error = $copyError } }
    if ($commands.Count -eq 0) { return $null }
    $marker = Get-SetupFailedMarker -Path $Path
    if (-not $marker) { return $null }

    $base = Join-Path ([IO.Path]::GetTempPath()) ("whetstone-setup-" + [guid]::NewGuid().ToString('N'))
    [IO.File]::WriteAllText("$base.in", '')
    # One shell running each command in turn and stopping at the first that fails, as the foreground
    # loop does. Each command's 2>&1 is inside its own parentheses.
    $chain = ($commands | ForEach-Object { "( $_ ) 2>&1" }) -join ' && '
    $gitUsrBin = Get-GitUsrBin
    $savedPath = $env:PATH
    try {
        Set-Content -Path $marker -Value "starting: $($commands -join ' && ')" -Encoding ascii
        if ($gitUsrBin -and ($env:PATH -split ';') -notcontains $gitUsrBin) { $env:PATH = "$env:PATH;$gitUsrBin" }
        $shell = Get-SetupShell -Script $chain
        $p = Start-Process -FilePath $shell.Exe -ArgumentList $shell.Args -WorkingDirectory $Path `
            -RedirectStandardOutput "$base.out" -RedirectStandardInput "$base.in" -NoNewWindow -PassThru
        try { $null = $p.Handle } catch { }
        Set-Content -Path $marker -Value "background pid=$($p.Id): $($commands -join ' && ')" -Encoding ascii
    }
    catch {
        Remove-Item "$base.in", "$base.out" -Force -ErrorAction SilentlyContinue
        Write-Log "    could not start setup in the background ($($_.Exception.Message)) - running it now instead"
        return $null
    }
    finally { $env:PATH = $savedPath }
    foreach ($cmd in $commands) { Write-Log "    setup (in the background): $cmd" }
    return @{ process = $p; marker = $marker; base = $base; commands = $commands; started = Get-Date }
}

# Wait for the install Start-BackgroundSetup began, for at most the setup timeout from when it
# started. Success removes the marker. Failure leaves it, naming what failed, so the next phase runs
# setup again in the foreground - and blocks the ticket with the output if it fails there too, which
# is where a failure that is not a fluke gets its proper report. Returns $true when it succeeded.
function Wait-BackgroundSetup {
    param($Job, [double]$TimeoutMinutes = $(if ($WorktreeSetupTimeoutMinutes) { $WorktreeSetupTimeoutMinutes } else { 60 }),
          [double]$StallMinutes = $(if ($null -ne $WorktreeSetupStallMinutes) { $WorktreeSetupStallMinutes } else { 20 }))
    if (-not $Job -or -not $Job.process) { return $true }
    $p = $Job.process
    $deadline = $Job.started.AddMinutes($TimeoutMinutes)
    $waited = Get-Date
    # The same two limits as a foreground setup, the silence measured by the output file growing.
    # Its clock starts at the wait, not at the install: an install the agent ran beside may well
    # have finished printing long ago and be on its last link, and it gets the stall limit from now.
    $outFile = "$($Job.base).out"
    $lastSize = -1
    $lastGrowth = Get-Date
    $done = $false
    while ($true) {
        $left = $deadline - (Get-Date)
        if ($left.TotalMilliseconds -le 0) { break }
        if ($p.WaitForExit([int][math]::Min(2000, $left.TotalMilliseconds))) { $done = $true; break }
        $size = try { (Get-Item $outFile -ErrorAction Stop).Length } catch { 0 }
        if ($size -ne $lastSize) { $lastSize = $size; $lastGrowth = Get-Date }
        elseif ($StallMinutes -gt 0 -and ((Get-Date) - $lastGrowth).TotalMinutes -ge $StallMinutes) { break }
    }
    $waitSec = [math]::Round(((Get-Date) - $waited).TotalSeconds)
    $tookSec = [math]::Round(((Get-Date) - $Job.started).TotalSeconds)
    try {
        if (-not $done) {
            Stop-ProcessTree -Id $p.Id
            $null = $p.WaitForExit(15000)
            Set-Content -Path $Job.marker -Value ($Job.commands -join ' && ') -Encoding ascii
            Write-Log "  Background setup still running ($([math]::Round(((Get-Date) - $Job.started).TotalMinutes)) min in, or silent for $StallMinutes) - stopped it; the next phase sets the worktree up again."
            return $false
        }
        if ($p.ExitCode -eq 0) {
            Remove-Item $Job.marker -Force -ErrorAction SilentlyContinue
            Write-Log "  Background setup finished in ${tookSec}s (waited ${waitSec}s for it after the agent)."
            return $true
        }
        Set-Content -Path $Job.marker -Value ($Job.commands -join ' && ') -Encoding ascii
        $tail = @()
        if (Test-Path "$($Job.base).out") { $tail = @(Get-Content "$($Job.base).out" -Tail 15 -ErrorAction SilentlyContinue) }
        Write-Log "  Background setup failed (exit $($p.ExitCode)) after ${tookSec}s; the next phase sets the worktree up again."
        foreach ($line in $tail) { if ("$line".Trim()) { Write-Log "      $line" } }
        return $false
    }
    finally { Remove-Item "$($Job.base).in", "$($Job.base).out" -Force -ErrorAction SilentlyContinue }
}

# A marker left by a background install that may still be going - its run exited early, before it
# could wait (a required server that never came up, say), and this phase was claimed straight after.
# Wait for that install to end before setting up again, or two package managers would be writing
# the same node_modules at once. A pid reused by something else is told apart by its name.
function Wait-OrphanSetup {
    param([string]$Marker, [double]$TimeoutMinutes = $(if ($WorktreeSetupTimeoutMinutes) { $WorktreeSetupTimeoutMinutes } else { 60 }))
    if (-not $Marker -or -not (Test-Path $Marker)) { return }
    $m = [regex]::Match("$(Get-Content $Marker -Raw -ErrorAction SilentlyContinue)", 'background pid=(\d+)')
    if (-not $m.Success) { return }
    $p = Get-Process -Id ([int]$m.Groups[1].Value) -ErrorAction SilentlyContinue
    # /bin/sh is bash or dash under another name on most machines, and a Mac names it bash.
    if (-not $p -or $p.ProcessName -notin 'cmd', 'sh', 'bash', 'dash') { return }
    Write-Log "  A background setup from an earlier run is still going (pid $($p.Id)) - waiting for it before setting up again"
    if (-not $p.WaitForExit([int]($TimeoutMinutes * 60000))) { Stop-ProcessTree -Id $p.Id }
}

# The name of the branch a ticket owns: the one it already has, else the name the board gave it on
# the claim (branchName - BranchNaming in the board's C#, which applies the project's prefix and
# branchNameStyle, so the name the new-ticket form showed is the name made here). Only a claim from a
# board without that field reaches the last two: one from its linked issue, else one from its own id.
# Every repo of a project of several gets the same one.
function Get-TicketBranchName {
    param([string]$RecordedBranch, [string]$IssueBranchToken, [string]$BranchPrefix, [string]$TicketId,
          [string]$BoardBranch)
    $recorded = if ($RecordedBranch) { $RecordedBranch.Trim() } else { "" }
    $board    = if ($BoardBranch) { $BoardBranch.Trim() } else { "" }
    $issue    = if ($IssueBranchToken) { $IssueBranchToken.Trim() } else { "" }
    if ($recorded) { return $recorded }
    if ($board)    { return $board }
    if ($issue)    { return "$BranchPrefix$issue" }
    return "${BranchPrefix}ticket-$TicketId"
}

# Give this ticket its own checkout BEFORE the worker runs.
#
# This is the whole point of the worktree model: the worker never touches $RepoDir, which is the
# human's own clone of the same repo. They can sit on any branch, with any amount of uncommitted
# work, and a cycle starting here cannot switch it, dirty it, or care. Every git command below
# either targets the hub read-only (list/fetch/rev-parse) or creates a NEW directory.
#
# Returns a hashtable:
#   ok=$true  + path/branch  -> run the worker in 'path'
#   ok=$true  + deferred     -> not a git repo; run in $RepoDir as before
#   ok=$false + reason       -> caller must block the ticket and skip the worker
# Speculate creates the branch and its worktree; the later phases attach to what already exists.
#
# Three switches exist for a project of several repos, which calls this once per repo from
# Resolve-Workspace (data/worker-repos.ps1), and none of them is passed for a single repo:
#   -WorktreeName  the folder under $WorktreeRoot, instead of one named after the branch (or after
#                  the branch under review) - the repo's own folder name, inside the workspace
#   -MayCreate     create the branch from the base outside speculate too: a repo the ticket has
#                  not touched has nothing on its branch to lose
#   -NoSetup       hand the worktree back unprepared, with needsSetup = $true where setup would
#                  have run, so the workspace can set every repo up at once
#
# And one for speculate on a project of one: -BackgroundSetup starts the setup commands beside the
# agent rather than before it, and hands back setupJob for Wait-BackgroundSetup (see Start-BackgroundSetup).
function Resolve-Worktree {
    param(
        [string]$RepoDir, [string]$WorktreeRoot, [string]$Skill, [string]$TicketId,
        [string]$RecordedBranch, [string]$IssueBranchToken, [string]$BaseBranch, [string]$BranchPrefix, [string]$BoardBranch,
        [string[]]$CopyFiles, [string[]]$Setup, [string]$ReviewBranch, [bool]$MergeLocally, [bool]$OnBase,
        [string]$WorktreeName, [switch]$MayCreate, [switch]$NoSetup, [switch]$BackgroundSetup,
        [string]$ProjectBaseBranch
    )

    # git writes normal progress to stderr; keep that from turning into a terminating error if the
    # caller ever runs under -ErrorAction Stop. Success is judged by $LASTEXITCODE / HEAD, not stderr.
    $ErrorActionPreference = 'Continue'

    if (-not (Test-Path (Join-Path $RepoDir ".git"))) {
        return @{ ok = $true; deferred = $true; reason = "not a git repo" }
    }
    if (-not $WorktreeRoot) {
        return @{ ok = $false; reason = "no worktree root configured for this project and none could be derived from its path" }
    }

    # ---- Review track: somebody else's branch, checked out DETACHED ----------
    #
    # Detached is the whole point, and it is doing three jobs at once. It means no local branch of
    # theirs exists here to accidentally commit onto or push. It sidesteps git's refusal to check
    # out a branch that is already checked out somewhere else, which would otherwise fire whenever
    # the human has that same branch open in their own clone. And it makes the worktree's state
    # obviously not-ours to anything that later looks at it.
    #
    # The worktree is reused across passes rather than rebuilt: preparing one costs an npm ci, and a
    # branch that is reviewed three times as its author responds should pay that once.
    if ($ReviewBranch) {
        $res = Invoke-WithMutex -Name "hub-$RepoDir" -TimeoutMs 900000 -Body {
            git -C $RepoDir worktree prune *> $null

            $hasOrigin = @(git -C $RepoDir remote 2>$null) -contains 'origin'
            if ($hasOrigin) { git -C $RepoDir fetch origin --prune *> $null }

            # Their branch as origin has it. Never a local ref: a stale local copy of someone else's
            # branch is exactly the thing that would have us review a commit they replaced days ago.
            $startRef = "origin/$ReviewBranch"
            $sha = (git -C $RepoDir rev-parse --verify --quiet $startRef 2>$null)
            if ($LASTEXITCODE -ne 0 -or -not $sha) {
                return @{ ok = $false; reason = "branch '$ReviewBranch' was not found on origin - it may have been renamed, merged or deleted" }
            }
            $sha = $sha.Trim()

            $wtPath = Join-Path $WorktreeRoot $(if ($WorktreeName) { $WorktreeName } else { Get-WorktreeDirName "review-$ReviewBranch" })

            if (Test-Path $wtPath) {
                # By Get-FullPathKey, as every other worktree is recognised: Resolve-Path follows no
                # link, and git names the worktree by its real path.
                $isKnown = Test-RegisteredWorktree -RepoDir $RepoDir -Path $wtPath
                if (-not $isKnown) {
                    return @{ ok = $false; reason = "'$wtPath' already exists but git does not know it as a worktree; move or remove it by hand" }
                }

                # A previous review run should have left nothing behind - the leftover commit is
                # skipped on this track on purpose. Anything here means a run edited their code,
                # which is the one thing this phase must never do, so it is reported rather than
                # tidied away.
                # A generated file rewritten in its own line endings is not an edit (Get-ReadTreeChanges).
                $dirty = @(Get-ReadTreeChanges -Path $wtPath -Restore)
                if ($dirty.Count -gt 0) {
                    return @{ ok = $false; reason = "the review worktree at '$wtPath' has uncommitted changes - a previous run modified code it was only supposed to read. Inspect and clean it by hand" }
                }

                git -C $wtPath checkout --detach $sha *> $null
                if ($LASTEXITCODE -ne 0) {
                    return @{ ok = $false; reason = "could not move the review worktree at '$wtPath' to $sha" }
                }
                return @{ ok = $true; path = $wtPath; branch = $ReviewBranch; sha = $sha; created = $false }
            }

            if (-not (Test-Path $WorktreeRoot)) { New-Item -ItemType Directory -Path $WorktreeRoot -Force | Out-Null }
            git -C $RepoDir worktree add --detach $wtPath $sha *> $null
            if ($LASTEXITCODE -ne 0) {
                return @{ ok = $false; reason = "could not create a detached worktree for '$ReviewBranch' at '$wtPath'" }
            }
            return @{ ok = $true; path = $wtPath; branch = $ReviewBranch; sha = $sha; created = $true }
        }

        if (-not $res.ok) { return $res }
        if (-not $res.created) {
            $marker = Get-SetupFailedMarker -Path $res.path
            if (-not ($marker -and (Test-Path $marker))) { return $res }
            Write-Log "  Review worktree at $($res.path) never finished setup - running it again"
        }
        else { Write-Log "  Prepared a detached review worktree at $($res.path)" }
        if ($NoSetup) { $res.needsSetup = $true; return $res }
        $prepError = Initialize-Worktree -Path $res.path -RepoDir $RepoDir -CopyFiles $CopyFiles -Setup $Setup
        if ($prepError) { return @{ ok = $false; reason = $prepError } }
        return $res
    }

    # ---- A slice's walk-through: the base branch as it stands, checked out DETACHED ----
    #
    # It changes no code, so it owns no branch: QA drives the slice's story against what the base
    # already has. Detached for the same reasons as a review - nothing to commit onto, and no clash
    # with the base being checked out in the human's own folder.
    if ($OnBase) {
        $res = Invoke-WithMutex -Name "hub-$RepoDir" -TimeoutMs 900000 -Body {
            git -C $RepoDir worktree prune *> $null
            $hasOrigin = @(git -C $RepoDir remote 2>$null) -contains 'origin'
            if ($hasOrigin) { git -C $RepoDir fetch origin --prune *> $null }
            $startRef = Resolve-BaseRef -RepoDir $RepoDir -BaseBranch $BaseBranch -MergeLocally $MergeLocally
            if (-not $startRef) { return @{ ok = $false; reason = "base branch '$BaseBranch' not found" } }
            $sha = "$(git -C $RepoDir rev-parse --verify --quiet $startRef 2>$null)".Trim()
            if (-not $sha) { return @{ ok = $false; reason = "could not read '$startRef'" } }
            $wtPath = Join-Path $WorktreeRoot (Get-WorktreeDirName "walkthrough-ticket-$TicketId")
            if (Test-Path $wtPath) {
                $dirty = git -C $wtPath status --porcelain 2>$null
                if ($dirty) {
                    return @{ ok = $false; reason = "the walk-through worktree at '$wtPath' has uncommitted changes - a previous run changed files it was only supposed to test. Inspect and clean it by hand" }
                }
                git -C $wtPath checkout --detach $sha *> $null
                if ($LASTEXITCODE -ne 0) { return @{ ok = $false; reason = "could not move the walk-through worktree at '$wtPath' to $sha" } }
                return @{ ok = $true; path = $wtPath; branch = $BaseBranch; sha = $sha; created = $false }
            }
            if (-not (Test-Path $WorktreeRoot)) { New-Item -ItemType Directory -Path $WorktreeRoot -Force | Out-Null }
            git -C $RepoDir worktree add --detach $wtPath $sha *> $null
            if ($LASTEXITCODE -ne 0) { return @{ ok = $false; reason = "could not create a detached worktree of '$startRef' at '$wtPath'" } }
            return @{ ok = $true; path = $wtPath; branch = $BaseBranch; sha = $sha; created = $true }
        }
        if (-not $res.ok) { return $res }
        if (-not $res.created) {
            $marker = Get-SetupFailedMarker -Path $res.path
            if (-not ($marker -and (Test-Path $marker))) { return $res }
        }
        $prepError = Initialize-Worktree -Path $res.path -RepoDir $RepoDir -CopyFiles $CopyFiles -Setup $Setup
        if ($prepError) { return @{ ok = $false; reason = $prepError } }
        return $res
    }

    $branchName = Get-TicketBranchName -RecordedBranch $RecordedBranch -IssueBranchToken $IssueBranchToken -BoardBranch $BoardBranch `
        -BranchPrefix $BranchPrefix -TicketId $TicketId
    $dirName = if ($WorktreeName) { $WorktreeName } else { Get-WorktreeDirName $branchName }

    # Everything from here to the HEAD check touches the HUB repo, which every agent working this
    # project shares. `git worktree prune` and `git worktree add` racing each other on one repo can
    # leave a half-registered worktree behind - a state nothing downstream knows how to recover
    # from - so the hub is entered by one agent at a time.
    #
    # The lock is deliberately narrow. The expensive half of preparing a worktree is the setup
    # commands (npm ci is minutes), and those run afterwards, inside this agent's own brand-new
    # directory, where no other agent can see them. Serialising those too would make the second
    # agent's first cycle wait on the first agent's package install for no reason at all.
    $res = Invoke-WithMutex -Name "hub-$RepoDir" -TimeoutMs 900000 -Body {
        # Clear registrations for worktrees whose directory has been deleted by hand, so a stale
        # entry never blocks re-creating one at the same path.
        git -C $RepoDir worktree prune *> $null

        $existing = (Get-WorktreeMap -RepoDir $RepoDir)[$branchName]
        if ($existing -and (Test-Path $existing)) {
            # Already has a home - including one the user moved or made themselves. Use it where it is.
            $root = Get-FullPathKey $WorktreeRoot
            $here = Get-FullPathKey $existing
            # By this machine's separator: a hard-coded backslash made no worktree on a Mac the fleet's
            # own, so one a killed run left dirty was refused as a person's on every retry.
            $ours = [bool]($root -and $here.StartsWith("$root$([IO.Path]::DirectorySeparatorChar)"))

            # A rebase or merge an earlier run left stopped: kept under a ref and aborted, so this
            # phase starts on the branch and not on a detached HEAD halfway through rewriting it
            # (Undo-StoppedGitOperation). A person's worktree is theirs to finish.
            $stopped = $null
            $op = Get-StoppedGitOperation -Dir $existing
            if ($op -and -not $ours) {
                return @{ ok = $false; reason = "a git $($op.kind) is stopped in the worktree at '$existing', which is outside this project's worktree root - finish or abort it there first" }
            }
            if ($op) {
                $undo = Undo-StoppedGitOperation -Dir $existing -Why 'before a new phase started on it'
                if (-not $undo.ok) { return @{ ok = $false; reason = $undo.reason } }
                $stopped = $undo
            }

            $dirty = git -C $existing status --porcelain --untracked-files=no 2>$null
            if (-not $dirty) { return @{ ok = $true; path = $existing; branch = $branchName; created = $false; stopped = $stopped } }

            # Uncommitted changes in one of the fleet's own worktrees are what a run killed before its
            # hand-off nets left behind (Save-WorkerLeftovers commits everything a run that ends
            # normally leaves). Refusing them blocked the ticket on every retry - an answer of
            # "discard and retry" reached only the next agent, which never started - so they are set
            # aside in a named stash, exactly as a worker host does (Update-BranchFromBoard), and
            # the caller says so on the ticket. A worktree outside the root is a person's: theirs to clean.
            if (-not $ours) {
                return @{ ok = $false; reason = "uncommitted changes in the worktree at '$existing', which is outside this project's worktree root - refusing to start a phase on a dirty tree someone else may be working in" }
            }
            $saved = Save-WorktreeLeftovers -Dir $existing -Branch $branchName -Why 'before a new phase started on it'
            if (-not $saved.ok) { return @{ ok = $false; reason = $saved.reason } }
            return @{ ok = $true; path = $existing; branch = $branchName; created = $false; stopped = $stopped
                      stash = $(if ($saved.sha) { $saved } else { $null }) }
        }

        $wtPath = Join-Path $WorktreeRoot $dirName
        if (Test-Path $wtPath) {
            # A directory is sitting where the worktree belongs but git does not know it as one.
            # Never delete it - it could be anything, including work someone cared about.
            return @{ ok = $false; reason = "'$wtPath' already exists but is not a registered worktree for '$branchName'; move or remove it by hand" }
        }
        if (-not (Test-Path $WorktreeRoot)) { New-Item -ItemType Directory -Path $WorktreeRoot -Force | Out-Null }

        $hasOrigin = @(git -C $RepoDir remote 2>$null) -contains 'origin'
        $exists = Test-BranchRef -RepoDir $RepoDir -Name $branchName

        if ($exists) {
            # The branch is real but has no worktree: first phase after the model changed, or the
            # user removed the worktree by hand and the ticket came back around. Re-attach it.
            $headHere = (git -C $RepoDir rev-parse --abbrev-ref HEAD 2>$null)
            if ($headHere -eq $branchName) {
                return @{ ok = $false; reason = "branch '$branchName' is checked out in '$RepoDir'; git allows a branch in one worktree only - switch that checkout to another branch first" }
            }
            $startRef = if ($exists -eq "local") { $branchName } else { "origin/$branchName" }
            # git's own words are kept for the reason: a full disk, a path too long, a lock left by a
            # killed run - each reads as itself, rather than as an unexplained failure.
            $addOut = if ($exists -eq "local") { @(git -C $RepoDir worktree add $wtPath $branchName 2>&1 | ForEach-Object { "$_" }) }
                      else                     { @(git -C $RepoDir worktree add -b $branchName $wtPath $startRef 2>&1 | ForEach-Object { "$_" }) }
            if ($LASTEXITCODE -ne 0) {
                return @{ ok = $false; reason = "could not create a worktree for existing branch '$branchName' at '$wtPath'$(Format-GitAddFailure $addOut)" }
            }
        }
        elseif ($Skill -eq 'speculate' -or $MayCreate) {
            # Nothing exists yet - this phase owns creating both. Fork from the freshest base we can
            # see, and which ref that is depends on how this project delivers: see Resolve-BaseRef.
            if ($hasOrigin) { git -C $RepoDir fetch origin --prune *> $null }
            $startRef = Resolve-BaseRef -RepoDir $RepoDir -BaseBranch $BaseBranch -MergeLocally $MergeLocally
            if (-not $startRef) { return @{ ok = $false; reason = "base branch '$BaseBranch' not found" } }

            # --no-track matters: forking from origin/<base> otherwise makes git set the new branch's
            # upstream to origin/<base>, which is a lie - this branch has no counterpart on origin,
            # and anything asking "is this branch published?" gets the wrong answer.
            $addOut = @(git -C $RepoDir worktree add -b $branchName --no-track $wtPath $startRef 2>&1 | ForEach-Object { "$_" })
            if ($LASTEXITCODE -ne 0) {
                return @{ ok = $false; reason = "could not create branch '$branchName' off '$startRef' at '$wtPath'$(Format-GitAddFailure $addOut)" }
            }
        }
        else {
            # implement / qa-test / refine: never create a branch. No branch = upstream error.
            return @{ ok = $false; reason = "no feature branch for this ticket (expected one from speculation)" }
        }

        $current = (git -C $wtPath rev-parse --abbrev-ref HEAD 2>$null)
        if ($current -ne $branchName) {
            return @{ ok = $false; reason = "worktree at '$wtPath' is on '$current', not '$branchName'" }
        }

        return @{ ok = $true; path = $wtPath; branch = $branchName; created = $true }
    }

    if (-not $res.ok) { return $res }

    # Only where the base is local, and only for the phase that plans. On a pull-request project a
    # branch whose work has already merged is a question for a person (refinement blocks on it);
    # here it is the ordinary case of a merged ticket sent back, and the follow-up simply merges
    # again on top.
    $moved = 0
    if ($MergeLocally -and $Skill -eq 'speculate') {
        $baseRef = Resolve-BaseRef -RepoDir $RepoDir -BaseBranch $BaseBranch -MergeLocally $true
        # The project's own base, for a branch cut there before the ticket moved to another one.
        $priorRef = if ($ProjectBaseBranch -and $ProjectBaseBranch -ne $BaseBranch) {
            Resolve-BaseRef -RepoDir $RepoDir -BaseBranch $ProjectBaseBranch -MergeLocally $true
        } else { $null }
        if ($baseRef) { $moved = Update-MergedBranch -Path $res.path -BaseRef $baseRef -PriorBaseRef $priorRef }
    }

    if ($moved -gt 0) {
        # Setup runs again: $moved commits can move a lockfile as easily as anything else.
        Write-Log "  Branch '$($res.branch)' had nothing of its own - moved it $moved commit(s) to $baseRef"
    }
    elseif (-not $res.created) {
        $marker = Get-SetupFailedMarker -Path $res.path
        if (-not ($marker -and (Test-Path $marker))) { return $res }
        Wait-OrphanSetup -Marker $marker
        Write-Log "  Worktree at $($res.path) never finished setup - running it again"
    }
    else { Write-Log "  Prepared a new worktree at $($res.path)" }
    if ($NoSetup) { $res.needsSetup = $true; return $res }
    if ($BackgroundSetup) {
        $job = Start-BackgroundSetup -Path $res.path -RepoDir $RepoDir -CopyFiles $CopyFiles -Setup $Setup
        if ($job -and $job.error) { return @{ ok = $false; reason = $job.error } }
        if ($job) { $res.setupJob = $job; return $res }
    }
    $prepError = Initialize-Worktree -Path $res.path -RepoDir $RepoDir -CopyFiles $CopyFiles -Setup $Setup
    if ($prepError) { return @{ ok = $false; reason = $prepError } }
    return $res
}

# Commit with the message delivered through a file (-F), never as a -m argument. PowerShell 5.1
# does not escape embedded double quotes when it builds a native command line, so any message
# containing one - and ticket titles and implementation summaries routinely do - splits into
# extra arguments that git reads as pathspecs and fails on ("pathspec ... did not match").
# UTF-8 without BOM: git takes the file's bytes verbatim, and a BOM would land in the subject.
# Returns git's exit code.
function Invoke-GitCommitFromFile {
    param([string]$Message)
    $msgFile = Join-Path ([IO.Path]::GetTempPath()) ("whetstone-commit-" + [guid]::NewGuid().ToString("N") + ".txt")
    [IO.File]::WriteAllText($msgFile, $Message, (New-Object System.Text.UTF8Encoding($false)))
    try {
        git commit -F $msgFile *> $null
        return $LASTEXITCODE
    }
    finally { Remove-Item $msgFile -Force -ErrorAction SilentlyContinue }
}

# Safety net for a worker that finished without committing. The implement skill already requires a
# clean tree before hand-off, but a worker deep in the work can hand off having skipped that step -
# and the failure then surfaces a PHASE LATER, as Resolve-Worktree refusing to start QA on a dirty
# tree. That reads like a QA fault, blocks the ticket, and strands the work uncommitted. Catch it at
# the end of the cycle that caused it instead.
#
# Committing blind is safe here precisely because Resolve-Worktree refuses to START a cycle on a
# dirty tree, and because this worktree belongs to this ticket alone: anything uncommitted now was
# produced by the worker that just ran, on this ticket's own branch. Untracked files are included
# (-A) - a new migration or component is exactly the kind of file that gets left behind. Returns
# $null when the tree was already clean (the normal case).
#
# Never over a rebase or merge the run left stopped. A stopped rebase's HEAD is detached, so a
# commit there moves no branch: the branch stays where it was while that commit is what the hand-
# back sends, and on a worker host the two machines then disagree about the branch for good. The
# operation is kept under a ref and aborted instead (Undo-StoppedGitOperation), which leaves the
# branch as it was before the operation began, and the answer says so in stopped.
function Save-WorkerLeftovers {
    param([string]$WorkDir, [string]$TicketId, [string]$Title, [string]$IssueRef, [string]$Skill)

    # git writes progress to stderr; success is judged by $LASTEXITCODE, not by stderr being empty.
    $ErrorActionPreference = 'Continue'
    if (-not (Test-Path (Join-Path $WorkDir ".git"))) { return $null }

    $undo = Undo-StoppedGitOperation -Dir $WorkDir -Why 'when the run that left it ended'
    if (-not $undo.ok) {
        return @{ ok = $false; files = 0; branch = "$(git -C $WorkDir rev-parse --abbrev-ref HEAD 2>$null)".Trim(); reason = $undo.reason }
    }
    if ($undo.kind) { return @{ ok = $true; files = 0; stopped = $undo } }

    Push-Location $WorkDir
    try {
        $dirty = git status --porcelain 2>$null
        if (-not $dirty) { return $null }

        $branch = (git rev-parse --abbrev-ref HEAD 2>$null)
        $files  = @($dirty | Where-Object { $_ }).Count
        $short  = if ($Title.Length -gt 60) { $Title.Substring(0, 60).TrimEnd() + "..." } else { $Title }

        # The message belongs to the repo's history, so it describes the change and nothing else. How
        # the commit came to be made is a fact about this ticket, not about the code, and it is already
        # recorded where it belongs: the ticket comment posted by the caller.
        $issue  = "$IssueRef".Trim()
        $msg    = if ($issue) { "${issue}: $short" } else { $short }

        git add -A *> $null
        if ((Invoke-GitCommitFromFile -Message $msg) -ne 0) { return @{ ok = $false; files = $files; branch = $branch } }

        return @{ ok = $true; files = $files; branch = $branch; sha = (git rev-parse --short HEAD 2>$null) }
    }
    finally { Pop-Location }
}

# Wrap one paragraph at the width git log renders comfortably. $Hang indents continuation lines, so
# a wrapped bullet stays visually attached to its marker.
function Format-Wrapped {
    param([string]$Text, [int]$Width = 72, [string]$Hang = "")
    $out = @()
    $line = ""
    foreach ($word in ($Text.Trim() -split '\s+')) {
        $candidate = if ($line) { "$line $word" } else { $word }
        if ($candidate.Length -le $Width) { $line = $candidate }
        else { $out += $line; $line = "$Hang$word" }
    }
    if ($line) { $out += $line }
    return ($out -join "`n")
}

# Turn the ticket's implementation summary into a commit body someone will actually read.
#
# The summary is written as one dense paragraph - right for a ticket panel, a wall of text in
# `git log`. The sentences already do different jobs (what it delivers, then how, then what it
# touches), so the first becomes the opening paragraph and the rest become bullets. That is the
# shape the bodies already in this repo use, and it degrades safely: a summary that will not split
# is simply one wrapped paragraph, with every word still present either way.
function Format-CommitBody {
    param([string]$Text, [int]$Width = 72)

    $clean = ($Text -replace "`r`n", " ") -replace "`n", " "
    # Sentence end = .!? then space then a capital. Conservative on purpose: a missed split leaves
    # a longer bullet, while an eager one would cut a sentence in half.
    $sentences = @([regex]::Split($clean.Trim(), '(?<=[.!?])\s+(?=[A-Z])') | Where-Object { $_.Trim() })
    if ($sentences.Count -le 1) { return (Format-Wrapped -Text $clean -Width $Width) }

    $parts = @()
    $parts += (Format-Wrapped -Text $sentences[0] -Width $Width)
    $parts += ""    # blank line between the opening paragraph and the bullets
    foreach ($s in $sentences[1..($sentences.Count - 1)]) {
        $parts += (Format-Wrapped -Text "- $($s.Trim())" -Width $Width -Hang "  ")
    }
    return ($parts -join "`n").Trim()
}

# Would rewriting the commits in <MergeBase>..HEAD destroy history that exists somewhere else?
# Returns the reason it would, or $null when the range is this machine's alone. Must be called with
# the worktree as the current directory.
#
# Shared by the squash net and the rebase below, because both rewrite the same commits and a rule
# that only one of them obeyed would be no rule at all.
#
# The question is whether these COMMITS are published - not whether the branch has an upstream. A
# ticket branch forked from origin/<base> used to get an upstream of origin/<base> automatically, so
# that test called every branch published and the safety net never once fired. An upstream is only
# damning when it names this branch's own counterpart on origin.
function Test-CommitsPublished {
    param([string]$Branch, [string]$MergeBase)

    $upstream = (git rev-parse --abbrev-ref --symbolic-full-name '@{u}' 2>$null)
    if ($LASTEXITCODE -eq 0 -and $upstream -eq "origin/$Branch") {
        return "branch tracks its own counterpart on origin"
    }

    $onRemote = git ls-remote --heads origin $Branch 2>$null
    if ($onRemote) { return "branch already exists on origin" }

    # Remote branches are ancestor-closed, so testing the OLDEST commit we would rewrite is the
    # complete test: any remote holding a later one holds this one too.
    $oldest = @(git rev-list --reverse "$MergeBase..HEAD" 2>$null | Where-Object { $_ })[0]
    if ($oldest) {
        $carriers = @(git branch -r --contains $oldest 2>$null | Where-Object { $_ })
        if ($carriers.Count -gt 0) { return "these commits are already on $($carriers[0].Trim())" }
    }

    return $null
}

# The project's rebase resolver (data/projects/<key>/rebase-resolve.ps1), or '' when it has none -
# including on a worker host, whose project kit does not carry it, so a run there rebases as before.
function Get-RebaseResolver {
    param([string]$ProjectDir)
    if (-not $ProjectDir) { return '' }
    $p = Join-Path $ProjectDir 'rebase-resolve.ps1'
    if (Test-Path -LiteralPath $p) { return $p }
    return ''
}

# Whether the tree in the current directory is stopped in the middle of a rebase, either backend.
function Test-RebaseInProgress {
    foreach ($state in 'rebase-merge', 'rebase-apply') {
        $d = (git rev-parse --git-path $state 2>$null)
        if ($d -and (Test-Path $d)) { return $true }
    }
    return $false
}

# One stop of a rebase, handed to the project's resolver in the tree that is mid-rebase (the current
# directory). Its contract is the board's (TicketGitService.RunRebaseResolverAsync): one JSON object
# on stdin - conflicted, baseRef, branch, repo - and exit 0 having staged a resolution, or non-zero
# having changed nothing, with its reason on stderr. Returns @{ ok; why; lines }.
function Invoke-RebaseResolver {
    param([string]$Resolver, [string[]]$Conflicted, [string]$BaseRef, [string]$Branch)
    try {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $PsHost
        $psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$Resolver`""
        $psi.WorkingDirectory = (Get-Location).Path
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.RedirectStandardInput = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.EnvironmentVariables['WHETSTONE_BASE_REF'] = $BaseRef
        $psi.EnvironmentVariables['GIT_EDITOR'] = 'true'
        $proc = [System.Diagnostics.Process]::Start($psi)
        $proc.StandardInput.Write((@{ conflicted = @($Conflicted); baseRef = $BaseRef; branch = $Branch; repo = '' } | ConvertTo-Json -Compress))
        $proc.StandardInput.Close()
        $out = $proc.StandardOutput.ReadToEndAsync()
        $err = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(600000)) {
            try { $proc.Kill() } catch { }
            return @{ ok = $false; why = 'it did not finish within ten minutes'; lines = @() }
        }
        $lines = @(($out.Result -replace "`r`n", "`n").Split("`n") | Where-Object { "$_".Trim() })
        if ($proc.ExitCode -eq 0) { return @{ ok = $true; why = $null; lines = $lines } }
        $why = "$($err.Result)".Trim()
        if (-not $why) { $why = "exit code $($proc.ExitCode)" }
        return @{ ok = $false; why = $why; lines = $lines }
    }
    catch {
        return @{ ok = $false; why = "it could not be started: $($_.Exception.Message)"; lines = @() }
    }
}

# Bring a finished ticket's branch up to date with the base it will be merged into.
#
# A branch is cut from the base when the ticket is speculated and never looks at it again, so by
# the time a multi-phase ticket reaches review its base can be days old. The staleness is invisible
# until the merge, which is the worst moment to find it: the ticket has been signed off, the worker
# that wrote the code is long gone, and the conflict lands on a person. Rebasing here means a clean
# branch stays clean and a dirty one is found while there is still a phase that can fix it.
#
# The fetch runs in the WORKTREE rather than the hub. Worktrees share the hub's object store, so it
# updates the same origin/<base> either way - and doing it here means the human's own checkout is
# never touched at all, not even to move a remote-tracking ref. It is still taken under the hub lock:
# the object store and the ref namespace are shared with every other agent on this repo, and two
# fetches racing there is how you get "cannot lock ref" on a run nobody is watching.
#
# Which ref "the base" is comes from Resolve-BaseRef, and every result names it as 'base'. On a
# project that merges locally that is usually the local branch, which is what makes this rebase
# bring in the tickets merged since this one was cut - origin has none of them.
#
# Cheap because of the one-ticket-one-commit rule: by this point the branch is a single commit, so
# the rebase is one patch and a conflict names exactly the files a human would look at anyway.
#
# -Resolver is the project's rebase-resolve.ps1 when it has one (Get-RebaseResolver): each stop of the rebase is handed to
# it, as the board's rebase does (TicketGitService.RebaseAsync), and a stop it settles is continued.
# The case it is for is two tickets taking the same migration number: without it the hand-off sent
# the ticket back for a whole implement, QA and refine cycle only to be renumbered. A decline, or a
# "resolved" that leaves a file unmerged, ends in the same abort as any conflict.
function Update-BranchFromBase {
    param([string]$WorkDir, [string]$BaseBranch, [string]$RepoDir, [bool]$MergeLocally, [string]$Resolver = '')

    $ErrorActionPreference = 'Continue'
    if (-not (Test-Path (Join-Path $WorkDir ".git"))) { return $null }

    Push-Location $WorkDir
    try {
        $branch = (git rev-parse --abbrev-ref HEAD 2>$null)
        if (-not $branch -or $branch -eq $BaseBranch) { return $null }
        if (git status --porcelain 2>$null) { return @{ ok = $false; reason = "working tree is not clean" } }

        # A rebase left half-finished by an earlier crash. Touching it would compound the mess.
        if (Test-RebaseInProgress) { return @{ ok = $false; reason = "a rebase is already in progress here" } }

        # No origin means nothing to be stale against - unless the base moves locally, which on a
        # project that merges instead of raising a PR it does every time a ticket lands.
        git remote get-url origin *> $null
        $hasOrigin = ($LASTEXITCODE -eq 0)
        if (-not $hasOrigin -and -not $MergeLocally) { return $null }

        if ($hasOrigin) {
            Invoke-WithMutex -Name "hub-$RepoDir" -TimeoutMs 900000 -Body {
                git fetch origin $BaseBranch --quiet 2>$null
            } | Out-Null
        }

        if ($MergeLocally) { $baseRef = Resolve-BaseRef -RepoDir $WorkDir -BaseBranch $BaseBranch -MergeLocally $true }
        else {
            $baseRef = "origin/$BaseBranch"
            git rev-parse --verify --quiet "refs/remotes/$baseRef" *> $null
            if ($LASTEXITCODE -ne 0) { $baseRef = $null }
        }
        if (-not $baseRef) { return $null }   # no base to measure against

        $behind = [int](git rev-list --count "HEAD..$baseRef" 2>$null)
        if ($behind -le 0) { return @{ ok = $true; behind = 0; rebased = $false; branch = $branch; base = $baseRef } }

        $ahead = [int](git rev-list --count "$baseRef..HEAD" 2>$null)
        if ($ahead -le 0) { return $null }   # nothing of ours to move

        $mergeBase = (git merge-base HEAD $baseRef 2>$null)
        if (-not $mergeBase) { return @{ ok = $false; behind = $behind; base = $baseRef; reason = "no merge base with '$baseRef'" } }

        # A rebase rewrites exactly what a squash rewrites, so it answers to exactly the same rule.
        $published = Test-CommitsPublished -Branch $branch -MergeBase $mergeBase
        if ($published) { return @{ ok = $false; behind = $behind; base = $baseRef; reason = $published } }

        $backup = "refs/heads/$branch-prerebase"
        git update-ref $backup HEAD *> $null

        git -c core.editor=true rebase $baseRef *> $null
        $rebaseOk = ($LASTEXITCODE -eq 0)

        $settled = @(); $said = @(); $declined = $null
        if (-not $rebaseOk -and $Resolver -and (Test-Path -LiteralPath $Resolver)) {
            for ($stop = 0; $stop -lt 50 -and (Test-RebaseInProgress); $stop++) {
                $stopped = @(git diff --name-only --diff-filter=U 2>$null | Where-Object { $_ })
                if ($stopped.Count -eq 0) { break }
                $r = Invoke-RebaseResolver -Resolver $Resolver -Conflicted $stopped -BaseRef $baseRef -Branch $branch
                $said += @($r.lines)
                if (-not $r.ok) { $declined = $r.why; break }
                if (@(git diff --name-only --diff-filter=U 2>$null | Where-Object { $_ }).Count -gt 0) {
                    $declined = 'it exited as resolved but left files unmerged'; break
                }
                $settled += $stopped
                git -c core.editor=true rebase --continue *> $null
                if ($LASTEXITCODE -eq 0) { $rebaseOk = $true; break }
            }
        }

        if (-not $rebaseOk) {
            # Conflicts. Name the files before unwinding - once the rebase is aborted the evidence
            # is gone, and "it conflicts" without saying where is not worth putting on a ticket.
            $conflicts = @(git diff --name-only --diff-filter=U 2>$null | Where-Object { $_ })
            git rebase --abort *> $null
            git reset --hard $backup *> $null
            git update-ref -d $backup *> $null
            # The resolver may have left files git does not track; the abort restores tracked ones only.
            # The tree was clean going in (checked above), so nothing untracked here is anyone's work.
            if ($said.Count -gt 0 -or $declined) { git clean -fdq -- . *> $null }
            $why = "conflicts with $baseRef"
            if ($declined) { $why += " (the project's rebase resolver declined: $declined)" }
            return @{ ok = $false; behind = $behind; base = $baseRef; conflicts = $conflicts; reason = $why; declined = $declined }
        }

        git update-ref -d $backup *> $null
        return @{
            ok = $true; behind = $behind; rebased = $true; branch = $branch; base = $baseRef
            sha = (git rev-parse --short HEAD 2>$null)
            resolved = @($settled | Select-Object -Unique); resolverSaid = @($said | Where-Object { $_ })
            mergeBase = $mergeBase
        }
    }
    finally { Pop-Location }
}

# After the refine hand-off rebase moved a branch: the project's short check (its steward.syncChecks,
# on the claim as project.rebaseChecks - a typecheck, not the suite), run in the worktree. A rebase
# git calls clean can still break the build - the base renamed something this ticket calls - and
# without this the first thing to notice was the steward's merge check, after a review had been
# spent on a branch that does not compile. The worktree's setup runs first, because the base may
# have brought new dependencies, and a check failing on a missing package proves nothing about the
# ticket. The tree was clean going in (the rebase requires it), so whatever the check leaves behind
# is its own and is removed. A check with whenChanged runs only when this ticket's diff or what the
# base brought in touches one of its paths, as the steward's do.
# Returns $null when there is nothing to run, else @{ ok; ran; failed = the check's name; fault =
# why nothing was proved either way; tail = its last lines }.
function Invoke-RebaseRecheck {
    param([string]$WorkDir, $Checks, [string[]]$Setup, [string]$BaseRef, [string]$MergeBase)
    $ErrorActionPreference = 'Continue'
    $all = @($Checks | Where-Object { $_ -and "$($_.run)".Trim() })
    if ($all.Count -eq 0) { return $null }

    Push-Location $WorkDir
    try {
        $touched = $null
        $due = @()
        foreach ($c in $all) {
            $paths = @($c.whenChanged | Where-Object { $_ })
            if ($paths.Count -eq 0) { $due += $c; continue }
            if ($null -eq $touched) {
                $touched = @(git diff --name-only "$BaseRef...HEAD" 2>$null) +
                           @(if ($MergeBase) { git diff --name-only $MergeBase $BaseRef 2>$null })
            }
            $hit = $false
            foreach ($w in $paths) {
                $p = "$w".Replace('\', '/')
                if (@($touched | Where-Object { "$_".StartsWith($p, [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0) { $hit = $true; break }
            }
            if ($hit) { $due += $c }
        }
        if ($due.Count -eq 0) { return $null }

        try {
            $setupProblem = Initialize-Worktree -Path $WorkDir -RepoDir $WorkDir -CopyFiles @() -Setup @($Setup | Where-Object { $_ })
            if ($setupProblem) { return @{ ok = $false; fault = "the worktree's setup did not finish on the rebased branch: $setupProblem"; tail = '' } }

            foreach ($c in $due) {
                $minutes = if ($c.timeoutMinutes) { [double]$c.timeoutMinutes } else { 15 }
                Write-Log "    re-check after the rebase: $($c.name)"
                $saved = $env:WHETSTONE_BASE_REF
                $env:WHETSTONE_BASE_REF = $BaseRef
                try { $run = Invoke-SetupCommand -Command "$($c.run)" -WorkDir $WorkDir -TimeoutMinutes $minutes }
                finally { $env:WHETSTONE_BASE_REF = $saved }
                $tail = Format-OutputTail -Lines $run.output -Count 20
                if ($run.timedOut) { return @{ ok = $false; fault = "'$($c.name)' did not finish in $minutes minutes"; tail = $tail } }
                if ($run.code -ne 0) {
                    $fault = "$($c.machineFault)"
                    if ($fault -and (($run.output -join "`n") -match $fault)) {
                        return @{ ok = $false; fault = "'$($c.name)' did not get as far as checking anything, which is the machine's to fix"; tail = $tail }
                    }
                    return @{ ok = $false; failed = "$($c.name)"; tail = $tail }
                }
            }
            return @{ ok = $true; ran = @($due | ForEach-Object { "$($_.name)" }) }
        }
        finally {
            if (git status --porcelain 2>$null) {
                Write-Log "    the re-check left files behind - removing them (the tree was clean before it ran)"
                git checkout -- . *> $null
                git clean -fdq -- . *> $null
            }
        }
    }
    finally { Pop-Location }
}

# The files the branch as a whole conflicts on with $BaseRef, judged on its final state: a three-way
# merge of the tip with the base, written nowhere. That is the same answer the hand-off rebase gets
# after refinement has squashed the branch to one commit, and a different one from rebasing a branch
# of several commits, which can stop on an intermediate state the later commits already put right.
# Returns @{ ok; conflicts } - ok is $false only when git could not answer.
function Get-MergeConflicts {
    param([string]$WorkDir, [string]$BaseRef)
    $out = @(git -C $WorkDir merge-tree --write-tree --name-only --no-messages HEAD $BaseRef 2>$null)
    $code = $LASTEXITCODE
    if ($code -eq 0) { return @{ ok = $true; conflicts = @() } }
    if ($code -ne 1) { return @{ ok = $false; conflicts = @() } }
    # The first line is the tree it would have written; the rest name the conflicted files.
    return @{ ok = $true; conflicts = @($out | Select-Object -Skip 1 | Where-Object { "$_".Trim() } | Select-Object -Unique) }
}

# Bring the branch up to date with the base as an implement or QA run starts, rather than only once
# refinement is done. The hand-off rebase finds a conflict at the very end, when the only way back is
# a whole implement - QA - refine loop: over six weeks that was 78 loops and about a tenth of all the
# fleet's worker time, and a third of the tickets that reached review went back once for it. Found
# here, a conflict costs much less: an implement run resolves it as part of the pass it is making
# anyway, and a QA run sends the ticket back before it spends its own run testing code that cannot
# merge. A clean rebase also means QA tests what will actually land.
#
# Returns $null when there was nothing to do, or @{ rebased; base; behind; sha; conflicts } - with
# conflicts set only when the branch's final state does not merge (Get-MergeConflicts). A rebase that
# stops on an intermediate commit while the whole merges cleanly leaves the branch as it was, and the
# hand-off rebase takes it after the squash, as it always has.
function Update-BranchAtStart {
    param([string]$WorkDir, [string]$BaseBranch, [string]$RepoDir, [bool]$MergeLocally, [string]$Resolver = '')
    $r = Update-BranchFromBase -WorkDir $WorkDir -BaseBranch $BaseBranch -RepoDir $RepoDir -MergeLocally $MergeLocally -Resolver $Resolver
    if (-not $r) { return $null }
    if ($r.ok) { return @{ rebased = [bool]$r.rebased; base = $r.base; behind = $r.behind; sha = $r.sha; conflicts = @()
                           resolved = @($r.resolved); resolverSaid = @($r.resolverSaid) } }
    if (-not $r.conflicts) { return @{ rebased = $false; base = $r.base; reason = $r.reason; conflicts = @() } }
    $whole = Get-MergeConflicts -WorkDir $WorkDir -BaseRef $r.base
    $files = if ($whole.ok) { @($whole.conflicts) } else { @($r.conflicts) }
    return @{ rebased = $false; base = $r.base; behind = $r.behind; conflicts = $files
              reason = $(if ($files.Count -eq 0) { "an intermediate commit conflicts, the branch as a whole does not" } else { $r.reason }) }
}

# Collapse a refined ticket's branch to one commit. Refinement is meant to do this itself (its skill
# says so, with this exact recipe) but a worker deep in validating the code reaches the hand-off
# having skipped it - it looked straight at three commits, two of them fix-ups, and moved on. So the
# invariant is enforced here: one ticket, one commit.
#
# This rewrites history, which is only safe under conditions we check rather than assume: a feature
# branch that is not the base, whose commits are on no remote branch and which has no counterpart on
# origin, so nothing published is being rewritten. `reset --soft` cannot change the tree by
# construction - the index and working tree are untouched - and we verify the tree hash across the
# rewrite anyway, restoring from a backup ref if it ever differs. Note that the tree check says
# nothing about WHICH commits were folded in, so the range has to be right independently.
# Returns $null when there was nothing to do.
function Compress-TicketCommits {
    param([string]$WorkDir, [string]$TicketId, [string]$Title, [string]$IssueRef, [string]$BaseBranch, [string]$Summary, [bool]$MergeLocally)

    $ErrorActionPreference = 'Continue'
    if (-not (Test-Path (Join-Path $WorkDir ".git"))) { return $null }

    Push-Location $WorkDir
    try {
        $branch = (git rev-parse --abbrev-ref HEAD 2>$null)
        if (-not $branch -or $branch -eq $BaseBranch) { return $null }
        if (git status --porcelain 2>$null) { return @{ ok = $false; reason = "working tree is not clean" } }

        # Resolve the base the same way Resolve-Worktree forks from it. On a pull-request project
        # that is origin/<base> when we have it: the local ref lives in the human's checkout and is
        # routinely stale - measuring against it puts every commit origin has gained since their
        # last pull inside the squash range, which is not a cosmetic difference. On the branch that
        # prompted this, that was 14 published commits about to be folded into one, and
        # `reset --soft` preserves the tree either way, so the tree-hash check would have waved it
        # straight through.
        #
        # On a project that merges locally the same mistake runs the other way. A ticket merged
        # into local <base> and then sent back has commits that <base> already contains and origin
        # has never seen; measured against origin they are all in range, and squashing them
        # rewrites history the base holds, so the next merge brings the feature in a second time.
        # Measured against the local ref the merge base is the last merged commit and the range is
        # only what is new.
        $baseRef = Resolve-BaseRef -RepoDir $WorkDir -BaseBranch $BaseBranch -MergeLocally $MergeLocally
        if (-not $baseRef) { return @{ ok = $false; reason = "base branch '$BaseBranch' not found" } }

        $mergeBase = (git merge-base HEAD $baseRef 2>$null)
        if (-not $mergeBase) { return @{ ok = $false; reason = "no merge base with '$baseRef'" } }

        $subjects = @(git log --format=%s "$mergeBase..HEAD" 2>$null | Where-Object { $_ })
        if ($subjects.Count -lt 2) { return $null }   # already one commit - nothing to tidy

        $published = Test-CommitsPublished -Branch $branch -MergeBase $mergeBase
        if ($published) { return @{ ok = $false; reason = $published } }

        $treeBefore = (git rev-parse "HEAD^{tree}" 2>$null)
        $backup = "refs/heads/$branch-presquash"
        git update-ref $backup HEAD *> $null

        # The body has to describe the branch as a whole, the way a reader of the history needs it -
        # a list of the commits it replaced describes the journey, which is exactly what squashing is
        # meant to throw away. The ticket's implementation summary already IS that description (kept
        # current by every implementation pass), so use it. Only when there is none do we fall back
        # to the old subjects, on the grounds that some record beats none.
        $issue = "$IssueRef".Trim()
        $subject = if ($issue) { "${issue}: $($Title.Trim())" } else { $Title.Trim() }
        if ($Summary -and $Summary.Trim()) {
            $body = Format-CommitBody -Text $Summary.Trim()
        }
        else {
            [array]::Reverse($subjects)   # oldest first: the original work, then the fix-ups on it
            $body = "No implementation summary was recorded for this ticket. It squashes:`n" +
                    (($subjects | ForEach-Object { "- $_" }) -join "`n")
        }
        $message = "$subject`n`n$body"

        git reset --soft $mergeBase *> $null
        if ((Invoke-GitCommitFromFile -Message $message) -ne 0) {
            git reset --hard $backup *> $null
            git update-ref -d $backup *> $null
            return @{ ok = $false; reason = "the squash commit failed; branch restored" }
        }

        $treeAfter = (git rev-parse "HEAD^{tree}" 2>$null)
        if ($treeBefore -ne $treeAfter) {
            git reset --hard $backup *> $null
            git update-ref -d $backup *> $null
            return @{ ok = $false; reason = "squash would have changed the tree; branch restored untouched" }
        }

        git update-ref -d $backup *> $null
        return @{ ok = $true; from = $subjects.Count; branch = $branch; sha = (git rev-parse --short HEAD 2>$null) }
    }
    finally { Pop-Location }
}

# ---- A ticket under PR review -------------------------------------------------------------------
#
# Once a branch is in a pull request someone has commented on, everything above that rewrites it -
# the squash, the hand-off rebase, the start rebase - is the wrong thing to do: it replaces the
# commits the reviewer read, loses their comment threads, and turns the owner's next push into a
# force push. The board records what the reviewer last saw as the ticket's reviewedOn (the branch
# head per repo, "dir@sha, ..." or a bare sha on a project of one; Ticket.ReviewedOn), and from then
# on the branch works in rounds: the reviewed commits stay byte for byte, each round is one commit on
# top of them per touched repo, a bounce inside the round amends that commit, and nothing rebases.
# data/worker-review.tests.ps1 covers this.

# The commit the reviewer saw in one repo, from a ticket's reviewedOn. $Dir is the repo's folder on a
# project of several and empty on a project of one. $null when that repo has none - a repo the round
# touches for the first time, which the reviewer has never seen and which is squashed as usual.
function Get-ReviewedSha {
    param([string]$ReviewedOn, [string]$Dir = '')
    if (-not "$ReviewedOn".Trim()) { return $null }
    foreach ($part in ("$ReviewedOn" -split ',')) {
        $p = $part.Trim()
        if (-not $p) { continue }
        $at = $p.LastIndexOf('@')
        $d = if ($at -gt 0) { $p.Substring(0, $at) } else { '' }
        $sha = if ($at -gt 0) { $p.Substring($at + 1) } else { $p }
        if ($d -ieq $Dir) { return $sha.Trim() }
    }
    return $null
}

# The prompt's line for a ticket under PR review, appended to the base-ref line ({{REVIEW_NOTE}});
# empty when it is not. Pipeline rule, so it names no repo's commit style - the conventions file does.
function Format-ReviewNote {
    param([string]$ReviewedOn)
    if (-not "$ReviewedOn".Trim()) { return '' }
    return "`n- **Under PR review:** this branch is in a pull request someone has reviewed, and the reviewer last saw ``$($ReviewedOn.Trim())``" +
        " (``dir@sha`` per repo on a workspace of several). Those commits stay exactly as they are - no ``--amend``, squash, rebase or reset that reaches them." +
        " This round's changes are ONE new commit on top of them in each repo you change: the first fix of the round makes it, and every later fix in the same round (a QA bounce, an owner's note) amends it." +
        " Its message follows the repo's own style for review fixes (the conventions file and ``git log`` decide) and describes this round only. ``git log <reviewed sha>..HEAD`` is the round." +
        " Wherever your skill says one commit against the base ref, it means this shape instead - its **Under PR review** section says what changes for this phase. The heartbeat keeps the branch to this shape after you and does not rebase it."
}

# ---- A slice's catch-up ------------------------------------------------------------------------
#
# A catch-up ticket (Ticket.CatchUpFrom) brings its slice's branch up to another branch - the slice's
# parent, or the base - because the board's own merge of it conflicted past the project's resolver.
# Its work is one real merge commit, and that commit is the point: the slice records that it holds
# the other branch only by having it as a parent. Squashed or rebased it is a plain commit, and the
# next catch-up conflicts on the same lines again. So the start rebase, the squash and the hand-off
# rebase all stand aside for it, and the hand-off checks the shape instead (Test-CatchUpBranch).
# data/worker-catchup.tests.ps1 covers this.

# The prompt's line for a catch-up, appended to the base-ref line; empty for any other ticket.
function Format-CatchUpNote {
    param([string]$From, [string]$BaseRef)
    if (-not "$From".Trim()) { return '' }
    return "`n- **A slice's catch-up:** this ticket brings ``$BaseRef`` up to ``$($From.Trim())``, which the board could not merge by itself." +
        " The work is ONE real merge commit: ``git merge --no-ff $($From.Trim())``, every conflict resolved so both sides' changes stand, and the merge committed as a merge (``git commit --no-edit``, never ``--squash``)." +
        " No rebase, no squash, no cherry-pick, no ``reset`` that reaches the merge: each turns it into a plain commit and the slice never records that it holds ``$($From.Trim())``." +
        " A later fix of yours goes in a commit on top of the merge. If ``$BaseRef`` moves while you work, bring it in with another ``git merge --no-ff $BaseRef``, never a rebase." +
        " Generated files (a migration and its journal or snapshot, a lockfile, generated types) are generated again by the project's own tooling after the merge, the slice's after the other side's." +
        " Wherever your skill says one commit against the base ref, or tells you to rebase or squash, it means this shape instead - its **A slice's catch-up** section says what changes for this phase. The heartbeat keeps to this shape after you and does not squash or rebase the branch."
}

# A catch-up run that resolved its merge but stopped short of committing it: every conflict settled
# and staged, MERGE_HEAD still there. That is finished work one command from done, and the leftover
# net would otherwise abort it - so the merge is committed as a merge here, first. A merge with files
# still unmerged is left for the leftover net to keep and abort, as any stopped operation is.
# Returns $null when there was nothing to do, or @{ ok; sha; reason }.
function Complete-CatchUpMerge {
    param([string]$WorkDir)
    $ErrorActionPreference = 'Continue'
    $gitDir = "$(git -C $WorkDir rev-parse --git-dir 2>$null)".Trim()
    if (-not $gitDir) { return $null }
    if (-not [System.IO.Path]::IsPathRooted($gitDir)) { $gitDir = Join-Path $WorkDir $gitDir }
    if (-not (Test-Path -LiteralPath (Join-Path $gitDir 'MERGE_HEAD'))) { return $null }
    if (@(git -C $WorkDir diff --name-only --diff-filter=U 2>$null | Where-Object { $_ }).Count -gt 0) {
        return @{ ok = $false; reason = 'the merge still has unmerged files' }
    }
    git -C $WorkDir add -A *> $null
    git -C $WorkDir -c core.editor=true commit --no-edit *> $null
    if ($LASTEXITCODE -ne 0) { return @{ ok = $false; reason = 'git could not commit the resolved merge' } }
    return @{ ok = $true; sha = "$(git -C $WorkDir rev-parse --short HEAD 2>$null)".Trim() }
}

# Whether a catch-up's branch has the shape its ticket asks for, at hand-off: it holds more of $From
# than its slice does (so the merge was made), it still stands on the slice's own commits rather than
# on copies of them (a rebase onto $From leaves the branch meeting the slice only where the slice
# met $From), and it merges with the slice as the slice is now.
# Returns @{ holdsFrom; keepsSlice; conflicts; behind; base }.
function Test-CatchUpBranch {
    param([string]$WorkDir, [string]$From, [string]$BaseRef)
    $ErrorActionPreference = 'Continue'
    $fromRef = "refs/heads/$From"
    git -C $WorkDir rev-parse --verify --quiet $fromRef *> $null
    if ($LASTEXITCODE -ne 0) { $fromRef = $From }
    $mine = "$(git -C $WorkDir merge-base HEAD $fromRef 2>$null)".Trim()
    $slices = "$(git -C $WorkDir merge-base $BaseRef $fromRef 2>$null)".Trim()
    # The slice already holds all of $From: nothing was left to catch up, which is not this run's fault.
    git -C $WorkDir merge-base --is-ancestor $fromRef $BaseRef *> $null
    $already = ($LASTEXITCODE -eq 0)
    $holds = $already
    if (-not $holds -and $mine -and $slices -and $mine -ne $slices) {
        git -C $WorkDir merge-base --is-ancestor $slices $mine *> $null
        $holds = ($LASTEXITCODE -eq 0)
    }
    $meets = "$(git -C $WorkDir merge-base HEAD $BaseRef 2>$null)".Trim()
    $keeps = $already -or ($meets -and $meets -ne $slices)
    $behind = [int]"$(git -C $WorkDir rev-list --count "HEAD..$BaseRef" 2>$null)".Trim()
    $merge = if ($behind -gt 0) { Get-MergeConflicts -WorkDir $WorkDir -BaseRef $BaseRef } else { @{ ok = $true; conflicts = @() } }
    return @{ holdsFrom = [bool]$holds; keepsSlice = [bool]$keeps; conflicts = @($merge.conflicts); behind = $behind; base = $BaseRef }
}

# The board's reading of reviewedOn now, for after the agent: a run that classifies its send-back as
# found in PR review turns the mode on mid-run, so the claim's copy is stale for the nets. Returns
# @{ ok; reviewedOn } - ok $false when the board could not be asked, and the claim's copy stands.
function Get-TicketReviewedOn {
    param([string]$TicketId)
    if (-not $DashboardUrl -or -not $TicketId) { return @{ ok = $false; reviewedOn = $null } }
    try {
        $t = Invoke-RestMethod -Uri "$DashboardUrl/api/tickets/$TicketId" -TimeoutSec 5
        return @{ ok = $true; reviewedOn = "$($t.reviewedOn)".Trim() }
    }
    catch { return @{ ok = $false; reviewedOn = $null } }
}

# Keep a branch under review to its shape: the reviewed commits, untouched, and one commit on top
# for this round. The skills do this themselves; this is the net for a run that left the round as
# several commits, or that amended or squashed into the reviewed commit despite being told not to -
# both are put right by `reset --soft <reviewed>` and one commit, which by construction leaves the
# tree exactly as the run left it (checked anyway, as the squash does).
#
# The round commit's message is the run's own: the first commit it made on top of the reviewed one,
# which the skills tell it to write in the repo's own style for this round only. Only when the run
# wrote into the reviewed commit instead is there no such message, and then the net writes a plain
# one and says so on the ticket.
#
# Refused, leaving the branch exactly as it is, when:
# - the reviewed commit is not in this repo - a sha the board recorded that this clone never had;
# - the branch has taken in commits from the base since the review (a rebase or a merge of the
#   base) - folding those would put other people's work into the round commit;
# - the commits it would fold are already on a remote - the owner pushed the round, so rewriting it
#   is a force push; re-taking what the reviewer saw on the drawer is the owner's move.
# Returns $null when there is nothing to do (no round yet, or exactly one round commit on top).
function Compress-ReviewRound {
    param([string]$WorkDir, [string]$ReviewedSha, [string]$Title, [string]$IssueRef, [string]$BaseBranch, [bool]$MergeLocally)

    $ErrorActionPreference = 'Continue'
    if (-not $ReviewedSha -or -not (Test-Path (Join-Path $WorkDir ".git"))) { return $null }

    Push-Location $WorkDir
    try {
        $branch = (git rev-parse --abbrev-ref HEAD 2>$null)
        if (-not $branch -or $branch -eq $BaseBranch) { return $null }
        if (git status --porcelain 2>$null) { return @{ ok = $false; reason = "working tree is not clean" } }

        $reviewed = "$(git rev-parse --verify --quiet "$ReviewedSha^{commit}" 2>$null)".Trim()
        if (-not $reviewed) { return @{ ok = $false; reason = "the commit the reviewer saw ($ReviewedSha) is not in this repo" } }
        $head = "$(git rev-parse HEAD 2>$null)".Trim()
        if ($head -eq $reviewed) { return $null }

        git merge-base --is-ancestor $reviewed HEAD *> $null
        $onTop = ($LASTEXITCODE -eq 0)

        # Nothing of the base may come in with the round. Where the branch now meets the base has to
        # be where the reviewed commit already met it, or something brought newer base commits in.
        $baseRef = Resolve-BaseRef -RepoDir $WorkDir -BaseBranch $BaseBranch -MergeLocally $MergeLocally
        if ($baseRef) {
            $meet = "$(git merge-base HEAD $baseRef 2>$null)".Trim()
            if ($meet) {
                git merge-base --is-ancestor $meet $reviewed *> $null
                if ($LASTEXITCODE -ne 0) {
                    return @{ ok = $false; reason = "the branch has taken in commits from $baseRef since the review (a rebase or a merge of the base), so its round cannot be folded into one commit without carrying other people's work" }
                }
            }
        }

        if ($onTop) {
            $round = @(git rev-list --reverse "$reviewed..HEAD" 2>$null | Where-Object { $_ })
            if ($round.Count -le 1) { return $null }
            $carriers = @(git branch -r --contains $round[0] 2>$null | Where-Object { $_ })
            if ($carriers.Count -gt 0) {
                return @{ ok = $false; reason = "this round's commits are already on $($carriers[0].Trim()), so folding them would need a force push. If the reviewer has seen them, re-take what the reviewer saw on the ticket's drawer" }
            }
            $message = (@(git log -1 --format=%B $round[0] 2>$null) -join "`n").TrimEnd()
            $from = $round.Count
            $machine = $false
        }
        else {
            $from = @(git rev-list "$reviewed..HEAD" 2>$null | Where-Object { $_ }).Count
            $issue = "$IssueRef".Trim()
            $subject = if ($issue) { "${issue}: Address review - $($Title.Trim())" } else { "Address review - $($Title.Trim())" }
            $message = "$subject`n`nThe changes made for this round of review, on top of the commit the reviewer saw."
            $machine = $true
        }

        $treeBefore = (git rev-parse "HEAD^{tree}" 2>$null)
        $backup = "refs/heads/$branch-preround"
        git update-ref $backup HEAD *> $null

        git reset --soft $reviewed *> $null
        if ((Invoke-GitCommitFromFile -Message $message) -ne 0) {
            git reset --hard $backup *> $null
            git update-ref -d $backup *> $null
            return @{ ok = $false; reason = "the round commit failed; branch restored" }
        }
        if ((git rev-parse "HEAD^{tree}" 2>$null) -ne $treeBefore) {
            git reset --hard $backup *> $null
            git update-ref -d $backup *> $null
            return @{ ok = $false; reason = "folding the round would have changed the tree; branch restored untouched" }
        }
        git update-ref -d $backup *> $null
        return @{ ok = $true; from = $from; rewroteReviewed = (-not $onTop); machineMessage = $machine
                  branch = $branch; sha = (git rev-parse --short HEAD 2>$null); reviewed = (git rev-parse --short $reviewed 2>$null) }
    }
    finally { Pop-Location }
}

# The hand-off rebase's stand-in under review: does the branch as it stands still merge with the
# base? Asked the way the start rebase asks after a conflict (Get-MergeConflicts, a merge written
# nowhere) and never acted on - rebasing would rewrite what the reviewer read, so a conflict is said
# and left for the owner to decide. Fetches the base first, under the hub lock, as the rebase does.
# Returns $null when there is no base to measure against, else @{ ok; base; behind; conflicts }.
function Test-ReviewBranchMerges {
    param([string]$WorkDir, [string]$BaseBranch, [string]$RepoDir, [bool]$MergeLocally)

    $ErrorActionPreference = 'Continue'
    if (-not (Test-Path (Join-Path $WorkDir ".git"))) { return $null }

    git -C $WorkDir remote get-url origin *> $null
    if ($LASTEXITCODE -eq 0) {
        Invoke-WithMutex -Name "hub-$RepoDir" -TimeoutMs 900000 -Body {
            git -C $WorkDir fetch origin $BaseBranch --quiet 2>$null
        } | Out-Null
    }
    $baseRef = Resolve-BaseRef -RepoDir $WorkDir -BaseBranch $BaseBranch -MergeLocally $MergeLocally
    if (-not $baseRef) { return $null }
    $behind = [int](git -C $WorkDir rev-list --count "HEAD..$baseRef" 2>$null)
    if ($behind -le 0) { return @{ ok = $true; base = $baseRef; behind = 0; conflicts = @() } }
    $whole = Get-MergeConflicts -WorkDir $WorkDir -BaseRef $baseRef
    return @{ ok = $whole.ok; base = $baseRef; behind = $behind; conflicts = @($whole.conflicts) }
}

# What is new for the reviewer in one repo, for the comment a ticket under review carries when it
# reaches NeedsReview: the commits on top of what they saw, and whether pushing the branch moves
# origin's copy by a fast-forward. push is 'fast-forward', 'up-to-date', 'not-pushed' (origin has
# no copy), 'diverged' (it would take a force push) or 'unknown' (origin could not be asked).
function Get-ReviewRoundReport {
    param([string]$WorkDir, [string]$ReviewedSha)

    $ErrorActionPreference = 'Continue'
    $branch = "$(git -C $WorkDir rev-parse --abbrev-ref HEAD 2>$null)".Trim()
    $commits = @(git -C $WorkDir log --format='%h %s' "$ReviewedSha..HEAD" 2>$null | Where-Object { $_ })
    $remote = ''
    $push = 'unknown'
    $line = @(git -C $WorkDir ls-remote --heads origin $branch 2>$null | Where-Object { $_ })
    if ($LASTEXITCODE -eq 0 -and $line.Count -eq 0) { $push = 'not-pushed' }
    elseif ($line.Count -gt 0) {
        $remote = ("$($line[0])" -split '\s+')[0]
        $head = "$(git -C $WorkDir rev-parse HEAD 2>$null)".Trim()
        if ($remote -eq $head) { $push = 'up-to-date' }
        else {
            git -C $WorkDir merge-base --is-ancestor $remote HEAD *> $null
            $push = switch ($LASTEXITCODE) { 0 { 'fast-forward' } 1 { 'diverged' } default { 'unknown' } }
        }
    }
    return @{ branch = $branch; commits = $commits; remote = $remote; push = $push }
}

# ---- Reflection ------------------------------------------------------------------------------

# The output contract for reflection, owned HERE rather than in each project's reflect-prompt.md.
#
# The format is the orchestrator's business: this script is what has to parse the answer, route it,
# and refuse it when it is not an answer at all. A per-project file that could describe a different
# shape is a per-project file that can silently break the parser. What stays project-owned is what
# to LOOK FOR, which is the half that genuinely differs between repos.
#
# The examples are drawn from this system's own history: the good ones are real facts that saved a
# later run, the bad ones are real suggestions that were filed ~50 times and applied zero times.
$ReflectOutputContract = @'

---

# OUTPUT CONTRACT (this section overrides any output format described above)

Reply with a JSON array and NOTHING else - no preamble, no explanation, no markdown fences. An empty
array `[]` is the correct and common answer; most runs teach nothing new, and inventing a finding to
fill the silence is worse than silence.

Each element:

  {
    "kind":       "environment" | "codebase" | "defect" | "process",
    "key":        "short-kebab-case-id",
    "text":       "One or two sentences. Specific enough to act on without this run's context.",
    "confidence": "high" | "low",
    "ticket":     true | false,
    "files":      ["path/to/file.ts"]
  }

- "environment" - a durable fact about THIS machine or stack: a port, a path, a credential location,
  a tool that hangs, a container that needs a flag.
- "codebase"    - a durable fact about THIS repo: where a thing lives, a convention that is enforced,
  a file format requirement, a build step that is required or pointless.
- "defect"      - a bug in this project's code that the run noticed in passing and that its ticket
  is not fixing: a wrong total, data shown to the wrong user, a check that never runs. It becomes a
  ticket in the Backlog for the owner to triage, never a note. Say what is wrong, where (file and
  function), and how it shows. A fact about how the repo or machine BEHAVES ("the seed script
  takes four minutes", "sqlcmd needs -C") is not a defect - it is "environment" or "codebase".
  A defect also lists "files": the repo paths of the code that is wrong - not of the code where the
  run saw it show - as they appear in the diff or the log (on a project of several repos, starting
  with the repo's folder). They decide which branch its ticket is filed on: the branch this run was
  on when it changed one of them, the project's base otherwise. Leave the list out, rather than
  guess, when the run never saw where the code is. Only a defect has it.
- "process"     - a change to how the heartbeat itself works (a skill, a prompt, this script).

A BUG IS NOT A FACT. Writing one into the notes store makes every later run read it as how the code
is meant to behave, and nobody ever fixes it - that is how privacy and money bugs sat in a store
for weeks as "known". If the run saw the code do something wrong, it is "defect".

WHICH KIND IS IT? One question decides:

  Would a human developer, or an interactive Claude session in this repo, also be wrong
  without this fact?

- YES - it is "environment" or "codebase". That is knowledge about the repo and the machine; it is
  written into the repo's own notes store, where every future run, every interactive session and
  every human reads it.
- Only the unattended pipeline would be wrong - it is "process". That is not knowledge, it is a
  change to a skill or a prompt, and it goes to a queue a human reviews.

Do not file a repo fact as "process" because it happened to bite an automated run, and do not file a
workflow change as "codebase" because it involves this repo. The test is only ever who else is wrong.
- "confidence"  - about YOUR EVIDENCE, and nothing else:
    "high" - you saw this happen in this run's log. You are reporting an observation.
    "low"  - you are inferring it, generalising from one case, or reconstructing what probably
             happened. You are reporting a guess. A guess is DROPPED, whatever its kind: it is not
             written anywhere, and its key is not marked known, so the run that actually sees it
             can still report it. Only say "low" when that is what it deserves.
  Do not lower it because the fact might get fixed later, or because you are unsure how long it will
  hold. How durable a fact is, is not something you can know from one run, and it is not what this
  field is for - a bug you watched happen is "high" even though someone may fix it tomorrow. Judging
  durability here is what used to send first-hand discoveries to a human review queue at random.
- "key"         - a stable identifier for the fact, so the same discovery made twice is recognised as
  one fact. Name the thing, not the incident: "migration-files-need-bom", not "bom-issue-today".
- "ticket"      - true when the fact is only true while THIS ticket is open: it names this ticket,
  its branch, or something it took - a migration number, a seeded row, a clash with another open
  ticket over the same number. Such a note is kept until the ticket is done and then deleted.
  false (or left out) for a fact about the repo or machine that outlives the ticket.

WORTH REPORTING (real examples from this system):
  - migration .cs files must start with a UTF-8 BOM to match the existing convention
  - the DB was at compatibility level 150, which is why GENERATE_SERIES failed
  - Postman assertions must use PascalCase against the Conversion API
  - query the DB from the host with sqlcmd; docker exec sqlcmd is the slow path

NOT WORTH REPORTING (all of these were actually filed, and all were useless):
  - "avoid duplicate searches in the same session"
  - "read a file once and keep it in context rather than re-reading"
  - "maintain awareness of files already examined"
  - "be more careful", "plan better", or any restatement of ordinary tool hygiene
  - anything already listed under KNOWN FACTS below
  - anything about the business logic of the code itself - that belongs in the ticket, not here

If you have nothing that clears that bar, reply exactly: []
'@

# Strip a project's legacy output-format section, keeping only its "what to look for" guidance.
# The contract now lives in this script (see $ReflectOutputContract), and leaving the old one in
# place would hand the model two different formats and let it pick.
function Get-ReflectGuidance {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return "" }
    $text = Get-Content -Path $Path -Raw
    $idx = $text.IndexOf("`n## Output Format")
    if ($idx -ge 0) { $text = $text.Substring(0, $idx) }
    return $text.TrimEnd()
}

# Every fact ever accepted for this project, one key per line. Dedup is mechanical for a reason:
# the old prompt handed the model the whole lessons file and asked it not to repeat anything, and
# it repeated things anyway - "avoid duplicate searches" was filed three separate times.
function Get-ReflectKeys {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return @() }
    return @(Get-Content -Path $Path | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })
}

# Pull the JSON array out of a model reply that may have wrapped it in fences or chat.
# Returns $null when there is no array to be found - which is how a rate-limit message, a crash
# dump, or an apology gets thrown away instead of appended to the suggestions file as though it
# were a suggestion. ("You've hit your limit - resets 11:30am" is sitting in that file today.)
function ConvertFrom-ReflectOutput {
    param([string]$Text)
    if (-not $Text) { return $null }
    $start = $Text.IndexOf('[')
    $end   = $Text.LastIndexOf(']')
    if ($start -lt 0 -or $end -le $start) { return $null }
    # The same list on 5.1 and 7. 5.1's ConvertFrom-Json hands a JSON array back as one object and 7
    # enumerates it, so `[]` is an empty array on one and nothing at all on the other - and nothing
    # reads as "no answer" above. The foreach flattens either shape, and the comma keeps an empty
    # list from being unrolled into $null on the way out.
    try { $parsed = $Text.Substring($start, $end - $start + 1) | ConvertFrom-Json }
    catch { return $null }
    $items = @(foreach ($p in $parsed) { $p })
    return , $items
}

# A bug reflection noticed in passing, filed as a ticket in Needs Speculation.
#
# Not a note: a bug written into the notes store is read by every later run as how the code is meant
# to behave, and fixed by nobody. One project's store held a quarter bug reports - privacy and money
# among them - none of which ever became a ticket. And not the Suggestions queue either: that queue's
# one action is "apply", which hands its items to an agent that edits skills and prompts, so a code
# defect there is in front of the wrong reader with the wrong button. A ticket is on the board, where
# bugs are triaged anyway. It goes straight to Needs Speculation rather than Backlog: parked in
# Backlog, a defect waited for a person who did not know it was there, and the first run on it is
# the check its description asks for - confirmed, or blocked as wrong or already fixed for the owner
# to close. It is marked a bug so a fix of it is traced like any other. The owner can narrow both
# per project, and the board applies it: a bug on the base parked in the Backlog after all
# (baseBugsToBacklog), or none filed from a pipeline they do not take bugs from (bugFilingTracks).
#
# Returns the new ticket's id; 'noted' when the board declined to file it because the project files
# no bugs from runs on that ticket's pipeline (ProjectConfig.BugFilingTracks) and left what was seen as
# a comment on that ticket instead; or $null when the board could not be reached or refused it.
function New-DefectTicket {
    param([string]$ProjectKey, [string]$Key, [string]$Text, [string]$FoundOn, [string[]]$Files)

    if (-not $DashboardUrl -or -not $ProjectKey -or -not $Text) { return $null }
    $title = Get-NoteSummary -Text $Text -Max 90
    $desc = $Text + "`n`n---`n`n" +
        "Filed by the heartbeat's reflection after a run on ticket #$FoundOn, which noticed this in passing " +
        "(reflection key ``$Key``). Nobody has checked it yet: confirm it before planning a fix, and delete " +
        "this ticket if it is wrong."
    $body = @{
        projectKey = $ProjectKey; title = $title; description = $desc; phase = 'NeedsSpeculation'
        isBug = $true; skipClassroomAnalysis = $true
    }
    # Based where the ticket it was seen on is - its own base, else its open slice - which the board
    # works out (CreateTicketRequest.FoundOn). Filed on the project's base instead, a defect in a
    # slice's code lands on a branch that has none of that code, and blocks there.
    # Unless that branch changes none of the files the defect is in: then the code is the base's, and
    # the board files it there (TicketEndpoints.DefectBaseAsync). On a feature branch, bugs in shared
    # code a run walked through were all filed on the feature, where their fix waited for it to ship.
    if ($FoundOn -match '^\d+$') {
        $body.foundOn = [int]$FoundOn
        $named = @($Files | Where-Object { "$_".Trim() } | ForEach-Object { "$_".Trim() })
        if ($named.Count -gt 0) { $body.foundIn = $named }
    }
    $body = $body | ConvertTo-Json
    try {
        $t = Invoke-RestMethod -Uri "$DashboardUrl/api/tickets" -Method Post -ContentType 'application/json' `
            -Body ([Text.Encoding]::UTF8.GetBytes($body)) -TimeoutSec 15
        if ($t -and $t.id) { return "$($t.id)" }
        if ($t -and $t.filed -eq $false) { return 'noted' }
    }
    catch { Write-Log "  Reflection: the board refused defect '$Key': $($_.Exception.Message)" }
    return $null
}

# Whether a finding is about the ticket it was learned on rather than about the repo. The model is
# asked (the contract's "ticket" field); this is the half that does not depend on it remembering:
# a finding that names the ticket, its tracker key or its branch is about that ticket. A fifth of
# one project's store was facts like these - two tickets taking the same migration number, a row
# one ticket seeded - none of which ever expired.
function Test-FindingNamesTicket {
    param([string]$Text, [string]$TicketId, [string]$IssueKey, [string]$Branch)
    if (-not $Text) { return $false }
    if ($TicketId -match '^\d+$' -and $Text -match "(?i)((?<![\w&])#$TicketId\b|\bticket\s*#?$TicketId\b)") { return $true }
    if ($IssueKey -and $Text -match ("(?i)(?<![\w-])" + [regex]::Escape($IssueKey) + "(?![\w])")) { return $true }
    if ($Branch -and $Branch.Length -ge 6 -and $Text.IndexOf($Branch, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    return $false
}

# A ticket's phase on the board, for retiring the notes that belong to it: its phase name, 'Gone'
# when the board says it does not exist, $null when the board could not be asked.
function Get-BoardTicketPhase {
    param([string]$TicketId)
    if (-not $DashboardUrl -or -not $TicketId) { return $null }
    try {
        $t = Invoke-RestMethod -Uri "$DashboardUrl/api/tickets/$TicketId" -TimeoutSec 5
        return "$($t.phase)"
    }
    catch {
        $code = $null
        try { $code = [int]$_.Exception.Response.StatusCode } catch { }
        if ($code -eq 404) { return 'Gone' }
        return $null
    }
}

# Give a key back: a finding claimed in phase one that could not be placed in phase two (a defect the
# board would not take) is not "known", and leaving its key claimed would stop the next run that
# sees the same thing from filing it.
function Remove-ReflectKey {
    param([string]$Path, [string]$Key, [string]$LockName)
    if (-not (Test-Path $Path)) { return }
    Invoke-WithMutex -Name $LockName -TimeoutMs 60000 -Body {
        $kept = @(Get-Content -Path $Path | Where-Object { $_.Trim().ToLowerInvariant() -ne $Key })
        Set-Content -Path $Path -Value $kept -Encoding UTF8
    } | Out-Null
}

# Write-MemoryNote moved to notes-store.ps1 when reflection gained a third outcome. Writing a fact
# is no longer a one-liner appended to a file: it has to find the note that fact belongs to, decide
# between creating and merging, keep the index in step, and leave a git trail. That is a subject of
# its own, and the heartbeat's maintenance pass needs the same functions.


# Per-project reflection: mine the run for durable facts (best-effort, time-boxed).
# The reflect prompt and the review queue live in the dashboard-owned project data dir; accepted
# facts go to $MemoryDir, the notes store inside the project's own repo. The reflection claude call
# runs in $RepoDir (the worktree the run just used).
function Invoke-Reflection {
    param($ProjectDataDir, $RepoDir, $RunLog, $MemoryDir, $TicketId, [string]$ProjectKey,
        [string]$IssueKey, [string]$Branch, [int]$NotesBudgetBytes = 15360)

    if (-not $ProjectDataDir) { return }
    # The project's reflect-prompt.md is still the switch: delete it and this project stops
    # reflecting. Its contents are now guidance only.
    $reflectFile = Join-Path $ProjectDataDir "reflect-prompt.md"
    if (-not (Test-Path $reflectFile)) { return }
    if ($RunLog.Count -le 5) { return }

    Write-Log "--- Reflection ---"
    try {
        $suggestionsFile = Join-Path $ProjectDataDir "improvement-suggestions.md"
        $keysFile        = Join-Path $ProjectDataDir "reflection-keys.txt"

        $guidance = Get-ReflectGuidance -Path $reflectFile

        # A real List, not a PowerShell array: `@()` returned from a function collapses to $null,
        # and a one-line file collapses to a bare string, either of which turns `+=` into string
        # concatenation and makes every duplicate check quietly answer "no". That exact bug let a
        # reply file the same fact twice in one pass.
        $knownKeys = New-Object System.Collections.Generic.List[string]
        foreach ($k in (Get-ReflectKeys -Path $keysFile)) { [void]$knownKeys.Add($k) }
        # The notes store is the other half of "already known": a fact a human wrote by hand, or one
        # filed before this project kept a key list, exists only as a filename. Without this, every
        # fact the interactive sessions already recorded is fair game to be discovered again.
        if ($MemoryDir -and (Test-Path $MemoryDir)) {
            foreach ($f in (Get-ChildItem -Path $MemoryDir -Filter *.md -File -ErrorAction SilentlyContinue)) {
                $stem = $f.BaseName.ToLowerInvariant()
                if ($stem -ne 'memory' -and -not $knownKeys.Contains($stem)) { [void]$knownKeys.Add($stem) }
            }
        }

        # The key list is the whole of what reflection is shown of the store. It used to be handed
        # the index as well, which is the same keys again with a summary beside each - about 18k
        # tokens on every reflection of the busiest project, to answer a question the keys already
        # answer. Whether a finding is really new is not left to the model reading titles anyway: a
        # repeated key is caught mechanically, and a fact recorded under another name is found by
        # Find-RelatedNotes when it is placed.

        $logForReflect = $RunLog
        if ($logForReflect.Count -gt 200) { $logForReflect = $logForReflect[-200..-1] }

        $knownBlock = if ($knownKeys.Count -gt 0) { (($knownKeys | ForEach-Object { "- $_" }) -join "`n") } else { "(none yet)" }
        $reflectPrompt = @(
            $guidance,
            $ReflectOutputContract,
            "`n---`n`n# KNOWN FACTS (already recorded - do not report these again)`n`n$knownBlock",
            "`n---`n`n# RUN LOG TO ANALYSE`n`n" + ($logForReflect -join "`n")
        ) -join "`n"

        # Per-ticket, not one shared name: three agents reflecting at once would otherwise overwrite
        # each other's prompt between the write and the read, and the reply would be about someone
        # else's run.
        $tempReflectFile = Join-Path ([IO.Path]::GetTempPath()) "claude-reflect-prompt-$TicketId.md"
        Set-Content -Path $tempReflectFile -Value $reflectPrompt -Encoding UTF8
        # NB: a Start-Job runs in a separate process and does NOT inherit script variables, so the
        # whole command has to be passed in (not rebuilt from $ReflectProvider inside the block, which
        # is not defined there - providers.ps1 is not sourced in a job).
        $reflectCmd = Get-AgentReflectionCommand -Provider $ReflectProvider -Model $ReflectionModel `
            -ReasoningEffort $ReflectEffort
        $reflectJob = Start-Job -ScriptBlock {
            param($file, $dir, $cmd)
            # A job is its own process and inherits none of the parent's encoding setup, so the
            # UTF-8 fix has to be repeated here or this reply comes back mangled on its own.
            try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
            $OutputEncoding = New-Object System.Text.UTF8Encoding($false)
            Set-Location $dir
            # Re-cast on the way out of serialisation: what crosses a job boundary is a deserialised
            # PSObject, and a native command's argv is the wrong place to discover that.
            $exe     = [string]$cmd.Exe
            $cmdArgs = @($cmd.Args | ForEach-Object { [string]$_ })
            # Stdout and stderr are told apart rather than folded together. The CLI warns on stderr
            # about things that are none of this call's business (a permission rule it will not
            # match, a workspace it does not trust), and 5.1 renders each such line as an error
            # record ending "[], RemoteException" - a bracket AHEAD of the reply, which the parser
            # took for the start of the array. Every reflection was discarded for days on that.
            # Stderr is still handed back when there is no reply at all, so a call that failed
            # outright says why in the log.
            $said   = New-Object System.Collections.Generic.List[string]
            $warned = New-Object System.Collections.Generic.List[string]
            Get-Content -Path $file -Raw | & $exe @cmdArgs 2>&1 | ForEach-Object {
                if ($_ -is [System.Management.Automation.ErrorRecord]) { $warned.Add([string]$_) }
                else { $said.Add([string]$_) }
            }
            $reply = ($said -join "`n").Trim()
            if ($reply) { $reply } else { $warned -join "`n" }
        } -ArgumentList $tempReflectFile, $RepoDir, $reflectCmd

        if (Wait-Job $reflectJob -Timeout 120) {
            $reflectOutput = (Receive-Job $reflectJob) -join "`n"
        }
        else {
            Write-Log "  Reflection timed out - skipping"
            Stop-Job $reflectJob
            Stop-DescendantAgent -RootPid $PID -Pattern $ReflectProvider.ProcessPattern
            $reflectOutput = ""
        }
        Remove-Job $reflectJob -Force -ErrorAction SilentlyContinue
        Remove-Item $tempReflectFile -Force -ErrorAction SilentlyContinue

        $findings = ConvertFrom-ReflectOutput -Text $reflectOutput
        if ($null -eq $findings) {
            # Not an answer. Whatever it is - a rate-limit notice, a timeout, an apology - it is not
            # a finding, and the one thing never to do with it is write it into the file a human
            # reads as a list of findings.
            $preview = ("$reflectOutput" -replace "\s+", " ").Trim()
            if ($preview.Length -gt 120) { $preview = $preview.Substring(0, 120) + "..." }
            if ($preview) { Write-Log "  Reflection produced no parseable findings - discarded: $preview" }
            else { Write-Log "  Reflection produced no output" }
            return
        }

        # Filing happens in two phases, split by what has to be serialised.
        #
        # Phase one claims keys under a per-project lock, and re-reads the key list inside it. Two
        # agents on the same project finish within seconds of each other often enough, and the key
        # list read before the model was called is by then several minutes stale: without this they
        # both find the same fact "new" and file it twice, which is the exact failure the mechanical
        # dedup exists to prevent. It does no I/O beyond the key file, so the lock is held briefly.
        #
        # Phase two places each claimed fact, and deliberately runs OUTSIDE that lock, because
        # placing a fact can now cost an agent call of its own. Holding a project-wide lock across
        # two minutes of model time would serialise reflection across the whole fleet - the same
        # reason the reflection call itself has always been outside it. What phase two touches is
        # protected at a finer grain instead: the index has its own mutex, note files are written one
        # key at a time, and the git snapshot serialises on the store.
        $stamp = Get-Date -Format 'yyyy-MM-dd HH:mm'
        $claim = Invoke-WithMutex -Name "reflect-$ProjectDataDir" -TimeoutMs 60000 -Body {
            $accepted  = New-Object System.Collections.Generic.List[object]
            $duplicate = 0
            $guesses   = 0

            $live = New-Object System.Collections.Generic.List[string]
            foreach ($k in (Get-ReflectKeys -Path $keysFile)) { [void]$live.Add($k) }
            foreach ($k in $knownKeys) { if (-not $live.Contains($k)) { [void]$live.Add($k) } }

            foreach ($f in $findings) {
                $text = ("$($f.text)" -replace "\s+", " ").Trim()
                if (-not $text) { continue }
                # One shape for every key, whatever the model sent (ConvertTo-NoteKey says why).
                $key = ConvertTo-NoteKey -Text "$($f.key)"
                if (-not $key) { $key = ConvertTo-NoteKey -Text $text }

                if ($live.Contains($key)) { $duplicate++; continue }

                # A guess goes nowhere. The contract defines "low" as inference rather than
                # observation, and the queue those used to land in was the evidence: of seventeen
                # items one was actionable and one was plainly wrong - reflection had read a correct
                # skill rule as a mistake. Not claimed either, so a later run that SEES the thing
                # can still report it first-hand.
                $confidence = "$($f.confidence)".Trim().ToLowerInvariant()
                if ($confidence -ne 'high') { $guesses++; continue }

                [void]$accepted.Add([pscustomobject]@{
                    Key        = $key
                    Text       = $text
                    Kind       = "$($f.kind)".Trim().ToLowerInvariant()
                    Confidence = $confidence
                    # Either the model said so or the text names the ticket; see Test-FindingNamesTicket.
                    Ticket     = (($f.ticket -eq $true) -or "$($f.ticket)" -eq 'true' -or
                                  (Test-FindingNamesTicket -Text $text -TicketId $TicketId -IssueKey $IssueKey -Branch $Branch))
                    # A defect's files, which decide its ticket's base (New-DefectTicket).
                    Files      = @(@($f.files) | Where-Object { $_ -is [string] -and $_.Trim() } | ForEach-Object { $_.Trim() })
                })

                Add-Utf8Text -Path $keysFile -Text ($key + [Environment]::NewLine)
                [void]$live.Add($key)   # so a reply that repeats itself cannot file the same fact twice
            }

            return @{ accepted = $accepted; duplicate = $duplicate; guesses = $guesses }
        }

        $promoted = 0; $merged = 0; $filed = 0; $ticketed = 0
        # .Count on the list itself: @() around a generic List throws "Argument types do not match"
        # on 5.1, and it threw AFTER phase one had claimed the keys - so the facts were lost and
        # marked as known in the same breath.
        if ($claim.accepted.Count -gt 0 -and $MemoryDir) { [void](Initialize-NoteStoreGit -MemoryDir $MemoryDir) }

        foreach ($a in $claim.accepted) {
            # The routing rule, and the only place it is enforced rather than described.
            #
            # A first-hand fact about the machine or the repo is knowledge: a human or an interactive
            # session would be just as wrong without it, so it belongs in the repo's notes store
            # where all three readers find it. Writing it automatically is the whole point - the
            # review list once sat at ~50 unactioned items, so anything that only lands there lands
            # nowhere.
            #
            # A change to how the pipeline itself should behave is a proposal, not a fact, and it
            # waits for a human in the Suggestions queue - the only thing that queue now holds.
            # Guesses were dropped in phase one.
            if ($a.Kind -eq 'process') {
                Add-Utf8Text -Path $suggestionsFile -Text ("`n- [ ] [process] $($a.Text)  (key: $($a.Key), $stamp)`n")
                $filed++
                continue
            }

            # A bug is neither a fact nor a proposal about the pipeline: it is work for the owner, and
            # it goes where work goes (New-DefectTicket says why not the notes or the queue). It is
            # never written into the store, not even as the fallback when the board cannot be reached
            # - its key is handed back instead, so the next run that trips over it files it then.
            if ($a.Kind -eq 'defect') {
                $filedAs = New-DefectTicket -ProjectKey $ProjectKey -Key $a.Key -Text $a.Text -FoundOn $TicketId -Files $a.Files
                # Declined by the project's choice, not by a failure: noted on the ticket, so its key
                # stays claimed and the next run that sees the same thing does not note it again.
                if ($filedAs -eq 'noted') {
                    Write-Log "  Reflection: defect '$($a.Key)' not filed - this project takes no bugs from this pipeline; noted on ticket #$TicketId"
                    continue
                }
                if ($filedAs) {
                    Write-Log "  Reflection: filed defect '$($a.Key)' as ticket #$filedAs"
                    $ticketed++
                }
                else {
                    Remove-ReflectKey -Path $keysFile -Key $a.Key -LockName "reflect-$ProjectDataDir"
                    Write-Log "  Reflection: could not file defect '$($a.Key)' - left unclaimed for a later run"
                }
                continue
            }

            $landed = $false
            if (($a.Kind -eq 'environment' -or $a.Kind -eq 'codebase') -and $MemoryDir) {

                # Does this already have a home? The old code asked only whether the KEY existed,
                # which is why a fact already written up under a different name was filed for a
                # human to notice by hand. Find-RelatedNotes proposes; Resolve-FactPlacement, which
                # is the half that reads actual prose, decides - and answers 'new' for free when
                # there is nothing close enough to be worth an agent call.
                #
                # A fact about this ticket is never folded: into a durable note it would outlive the
                # ticket, and a durable fact is never folded into one of these, which are deleted
                # when their ticket is done. It is its own note, tagged with the ticket.
                $noteTicket = if ($a.Ticket -and "$TicketId" -match '^\d+$') { "$TicketId" } else { "" }
                $candidates = if ($a.Ticket) { @() } else { @(Find-RelatedNotes -MemoryDir $MemoryDir -Text $a.Text -DurableOnly) }
                $placement  = @{ Outcome = 'new' }
                if ($candidates.Count -gt 0) {
                    $placement = Resolve-FactPlacement -MemoryDir $MemoryDir -Text $a.Text `
                        -Candidates $candidates -Stamp $stamp -ReflectCmd $reflectCmd -RepoDir $RepoDir
                }

                if ($placement.Outcome -eq 'merged' -or $placement.Outcome -eq 'appended') {
                    Write-Log "  Reflection: folded '$($a.Key)' into $($placement.Key) ($($placement.Outcome))"
                    $merged++
                    $landed = $true
                }
                elseif (Write-MemoryNote -MemoryDir $MemoryDir -Key $a.Key -Text $a.Text -Stamp $stamp -Ticket $noteTicket) {
                    $promoted++
                    $landed = $true
                }
            }

            if (-not $landed) {
                # A fact with nowhere to go - a project with no notes store, a kind the contract does
                # not have, a write that failed. Not queued: the queue is for changes to the pipeline,
                # and a fact parked there was a fact nobody read. Said in the log, and its key handed
                # back so a run with somewhere to put it can.
                Remove-ReflectKey -Path $keysFile -Key $a.Key -LockName "reflect-$ProjectDataDir"
                Write-Log "  Reflection: nowhere to put '$($a.Key)' ($($a.Kind)) - not recorded"
            }
        }

        if ($MemoryDir -and ($promoted -or $merged)) {
            Save-NoteStoreSnapshot -MemoryDir $MemoryDir -Message "Reflection after $TicketId : $promoted new, $merged merged"
        }

        if ($promoted -or $merged -or $filed -or $ticketed -or $claim.duplicate -or $claim.guesses) {
            Write-Log "  Reflection: $promoted written to notes, $merged folded into existing notes, $filed filed for review, $ticketed filed as tickets, $($claim.duplicate) already known, $($claim.guesses) dropped as guesses"
        }
        else { Write-Log "  Reflection: nothing new" }

        # Consolidation rides on the back of reflection because this is where the agent command and
        # the worktree are already set up, and because reflection is already outside the measured
        # window. Past retiring finished tickets' notes it does nothing unless the index is over
        # its byte budget, so the common case costs a frontmatter read per note.
        Invoke-NoteStoreMaintenance -MemoryDir $MemoryDir -ProjectDataDir $ProjectDataDir `
            -ReflectCmd $reflectCmd -RepoDir $RepoDir -TicketPhaseOf $script:TicketPhaseOf `
            -BudgetBytes $NotesBudgetBytes
    }
    catch { Write-Log "  Reflection error: $($_.Exception.Message)" }
}

# How the maintenance pass asks the board whether a ticket is finished. A variable, so the tests can
# answer for the board.
$script:TicketPhaseOf = { param($id) Get-BoardTicketPhase -TicketId $id }

# ---- The cycle -------------------------------------------------------------------------------

$ticketId    = "$($Claim.ticket.id)"
$phase       = "$($Claim.ticket.phase)"
$title       = "$($Claim.ticket.title)"
$projectKey  = "$($Claim.project.key)"
$projectName = "$($Claim.project.displayName)"
$projectPath = "$($Claim.project.projectPath)"
$skill       = "$($Claim.skill)"
# Delivery (our own work) or Review (somebody else's branch). Everything downstream that must not
# write to a branch we do not own keys off this: the worktree is checked out detached, the leftover
# commit is skipped, and the prompt gains a section that overrides the commit rule.
$track       = "$($Claim.ticket.track)".Trim()
if (-not $track) { $track = "Delivery" }
$isReview    = ($track -eq "Review")
# A slice's walk-through owns no branch either: it tests the base as it stands. Both read-only kinds
# skip everything that writes to a branch - the leftover commit, the branch record, the hand-back.
$isWalkthrough = [bool]$Claim.ticket.walkthrough
# A discovery owns no code at all: it uses the product as the base has it (docs/discovery-track-plan.md).
$isDiscovery = ($track -eq "Discovery")
$readsOnly   = $isReview -or $isWalkthrough -or $isDiscovery
# The branch under review lives on the review target, not on ticket.branch - a review ticket never
# owns a branch. Empty for a delivery ticket.
$reviewBranch = "$($Claim.ticket.review.sourceBranch)".Trim()
# On a project of several repos, the ones that branch is in as the board last knew them
# (ReviewTarget.Repos). The workspace finds them again; these are only ever added to. Empty on a
# project of one.
$reviewRepos = @(@($Claim.ticket.review.repos) | ForEach-Object { "$_".Trim() } | Where-Object { $_ })
$reviewRepo  = $reviewRepos -join ', '
# The provider, model and effort this phase runs on: its role in agentRoles, named by the skill. A
# phase can run on a different CLI from the one before it, so everything below that builds, reads
# or reaps the agent takes its provider from here rather than from one fleet-wide setting.
# Resolved once, here, so the command line, the cycle report and the log all name the same thing -
# a metrics row that disagreed with what actually ran would be worse than no row at all.
$phaseRole       = Get-AgentRole -Role $skill
$AgentProvider   = $phaseRole.Provider
$phaseModel      = $phaseRole.Model
$WorkerReasoningEffort = $phaseRole.Effort
# Reflection is a role of its own, so it can run on a cheap model of any provider.
$reflectRole     = Get-AgentRole -Role 'reflection'
$ReflectProvider = $reflectRole.Provider
$ReflectionModel = $reflectRole.Model
$ReflectEffort   = $reflectRole.Effort
$skillFile   = "$($Claim.project.skillFile)"
# An experiment arm, when the board put this ticket in one for this skill: its provider, model,
# effort and skill file replace the role's above, before anything is built from them.
$armRun = Set-ExperimentArm -Role $phaseRole -Experiment $Claim.experiment -SkillsDir "$($Claim.project.skillsDir)" `
    -Skill $skill -SkillFile $skillFile
if ($armRun.Id) {
    $AgentProvider = $armRun.Provider
    $phaseModel = $armRun.Model
    $WorkerReasoningEffort = $armRun.Effort
    $skillFile = $armRun.SkillFile
    $how = if ($armRun.Applied) { 'applied' } else { "not applied: $($armRun.Note)" }
    Write-Log "  Experiment $($armRun.Id), arm '$($armRun.Arm)' ($how): $($AgentProvider.Key) $phaseModel effort $WorkerReasoningEffort, skill $(Split-Path -Leaf $skillFile)"
}
$memoryDir   = "$($Claim.project.memoryDir)"
$memoryIndex = "$($Claim.project.memoryIndex)"
# The index's byte budget (ProjectConfig.NotesIndexBudgetBytes). A board older than this field sends
# none, which means the default rather than no limit.
$notesBudget = 15360
if ($null -ne $Claim.project.notesIndexBudgetBytes) { $notesBudget = [int]$Claim.project.notesIndexBudgetBytes }
$resumed     = if ($Claim.resumed) { "yes" } else { "no" }
# What the ticket's pull request reviewer last saw, when it is under PR review (Ticket.ReviewedOn):
# the branch then works in rounds on top of those commits rather than in one rewritten commit - no
# start rebase, no squash, no hand-off rebase (see Compress-ReviewRound). Read again after the
# agent, since a run that classifies its send-back as found in PR review turns it on mid-run.
$reviewedOn = "$($Claim.ticket.reviewedOn)".Trim()
if ($reviewedOn) { Write-Log "  Under PR review: the reviewer last saw $reviewedOn." }
# A slice's catch-up (Ticket.CatchUpFrom): the branch this ticket merges into its slice. Its work is a
# merge commit, so nothing below squashes or rebases it (see Test-CatchUpBranch).
$catchUpFrom = "$($Claim.ticket.catchUpFrom)".Trim()
if ($catchUpFrom) { Write-Log "  A slice's catch-up: merges $catchUpFrom into its slice; no squash, no rebase." }

# Human-authored standing instructions for this ticket. Injected into EVERY phase's prompt
# (not left to the worker to fetch) so it is always in context and always outranks the
# description. Claude has no tool that can write this back.
$masterNotes = "$($Claim.ticket.masterNotes)".Trim()
if ($masterNotes) {
    $masterNotesBlock = "The human owner left MASTER NOTES on this ticket. They are the HIGHEST AUTHORITY: where they conflict with the ticket description, the linked issue, or the skill's defaults, the master notes win. Re-read them before each step and make sure your work respects them.`n`n<master_notes>`n$masterNotes`n</master_notes>"
} else {
    $masterNotesBlock = "(none on this ticket)"
}
# What moved in the linked issue since this ticket was speculated. The dashboard computes
# and renders it at claim time; a phase that had to remember to go and check would miss one.
$issueChanges = "$($Claim.issueChanges)".Trim()
if (-not $issueChanges) { $issueChanges = "(no tracker baseline for this ticket - nothing to compare against)" }
# The answer to a question an earlier run asked by blocking the ticket, rendered by the dashboard at
# claim time. Present only on the run immediately after a human unblocked it - see
# TicketService.LastBlockEpisodeAsync - so it is the run that can actually use it.
$blockNote = "$($Claim.blockNote)".Trim()
if (-not $blockNote) { $blockNote = "(this ticket has not been blocked and unblocked - nothing to catch up on)" }
# Notes the ticket's owner left that no run has answered yet, rendered by the dashboard at claim
# time (TicketService.RenderOwnerNotes) with the local path of anything they attached. Delivered
# here rather than left in the comment timeline for the same reason the block answer is: a run that
# has to remember to go looking for one is a run that will miss it. Every note listed here holds
# this phase's hand-off until acknowledge_note clears it.
$ownerNotes = "$($Claim.ownerNotes)".Trim()
if (-not $ownerNotes) { $ownerNotes = "(the owner has left no unanswered notes on this ticket - nothing to answer)" }
# The Review track's standing override. Empty on a delivery run, so that pipeline reads exactly as
# it always has. It is a whole section rather than a line because it has to REPEAL two of the hard
# rules below it - the one that says commit whatever you leave behind, and the one that describes
# the worktree as this ticket's own branch - and a rule contradicted in passing is a rule the model
# gets to choose about.
if ($isReview) {
    $trackRules = @"
**This ticket is on the REVIEW track. The branch in your working directory belongs to ANOTHER DEVELOPER.**

You are reading ``$reviewBranch``$(if ($reviewRepos.Count -gt 0) { " in every repo the **Repos** list below marks under review" }) to give its author feedback. You are not building anything.

- **Change nothing.** Not a file, not a line, not an obvious one-character fix. Everything you would
  have fixed becomes an ``add_review_comment`` instead, addressed to the person who wrote it.
- **This overrides the "Leave the worktree clean" rule below.** That rule tells you to commit
  whatever you have changed. Here there is nothing to commit, because you change nothing. Your
  worktree is checked out DETACHED - there is no branch of theirs here to commit onto - and the
  heartbeat will not commit for you. A dirty tree at the end of this run is reported on the ticket
  as a fault, not tidied away.
- **Never ``git commit``, ``git push``, ``git checkout``, ``git switch``, ``git rebase`` or ``git reset``.**
  The dashboard refuses to push, rebase or force-push this branch at all; do not try to route around it.
- **Nothing you write is sent anywhere.** ``add_review_comment`` and ``set_review_verdict`` stage
  feedback on the local ticket. The ticket's owner reads it, edits it, and sends what they choose
  under their own name. There is no tool here that posts to the pull request, on purpose.
- **Finding defects is SUCCESS.** This phase has one forward hand-off and you take it whatever you
  found. There is no route back to implementation - the code is not ours to fix.
"@
} elseif ($isDiscovery) {
    # The phase's own rules are in its skill; these are the ones every discovery phase shares. The
    # site, the commit and the run's capture folder are appended once they are known (below).
    $trackRules = @"
**This ticket is on the DISCOVERY track. Its description is a direction - who to be and what they came to do - and nobody's code is under change.**

Your working directory is the project's base, checked out detached, there to be read. This overrides the "Leave the worktree clean" rule below: change no file and commit nothing - not a fix, not a note. Everything this run produces goes onto the ticket through the discovery tools (``get_discovery``, and this phase's own: ``set_discovery_route`` while Charting, ``log_observation`` and ``log_visit`` while Scouting, ``propose``, ``drop_idea`` and ``withdraw_proposal`` while Sifting, and while Rechecking ``check_goal`` beside the scout's and the sift's). Nothing you write is filed or approved: the owner gives every verdict, and there is no tool that does it for them.
"@
} else {
    $trackRules = if ($isWalkthrough) { @"
**This ticket is a slice's WALK-THROUGH. Your working directory is ``$(Resolve-TicketBase -Claim $Claim -DefaultBase $BaseBranch)`` as it stands, checked out detached.**

There is no change to test and no branch of this ticket's own. Drive the slice's story, written in the ticket's description, end to end against the app as that branch has it, one step at a time, capturing each. Change no file and commit nothing: a step that fails is reported by blocking this ticket with the step it failed at, never fixed here.
"@ } else { "" }
}
# Dashboard-owned per-project data dir (holds reflect-prompt and the review queue).
$projectDataDir = "$($Claim.project.dataDir)"
if (-not $projectDataDir) { $projectDataDir = $null }
# Set only when this run is on a worker host - another machine than the board's, started by its
# runner (data/runner.ps1), which stamps the host's name and rewrites the claim's paths to its own
# clone before this script sees it. Everything that differs on a worker host keys off $onHost, so a
# claim without it - every board host run - takes none of those paths. See docs/worker-hosts-plan.md.
$runHost = "$($Claim.host)".Trim()
$onHost  = [bool]$runHost
$runId   = "$($Claim.runId)".Trim()

Write-Log "--- Working ticket #$ticketId [$projectKey] phase=$phase skill=$skill provider=$($AgentProvider.Key) model=$phaseModel effort=$WorkerReasoningEffort resumed=$resumed ---"
Send-DashboardEvent -Type "cycle_start" -TicketId $ticketId -Phase $phase -Project $projectKey

# Wall clock for the WHOLE cycle, started before the worktree is prepared. On a project whose
# setup runs npm ci that preparation is minutes of real time the model's own duration never
# sees, and it is real time this agent cannot spend on another ticket.
$cycleStartedAt = (Get-Date).ToUniversalTime()
$cycleTimer     = [System.Diagnostics.Stopwatch]::StartNew()
# What this run will say about how it was set up and what it left, filled in as it goes and sent
# with every cycle report below, however the run ends.
$runDetail = New-RunDetail -Provider "$($AgentProvider.Key)" -Effort "$WorkerReasoningEffort" -RunHost $runHost -Slot $Agent -RunId $(if ("$runId" -match '^\d+$') { [int]$runId } else { 0 })
if ($armRun.Id) {
    $runDetail.experimentId = $armRun.Id
    $runDetail.experimentArm = $armRun.Arm
    $runDetail.experimentApplied = [bool]$armRun.Applied
}

# The repo this project points at. This is the HUB, and the human's own checkout of it - the
# worker never runs here. It runs in a worktree hanging off it (resolved just below), so the
# human can stay on whatever branch they like, with whatever uncommitted work they like.
$repoDir = if ($projectPath -and (Test-Path $projectPath)) { $projectPath } else { $null }
$workDir = if ($repoDir) { $repoDir } else { $DataRoot }
if (-not $repoDir) {
    Write-Log "  WARNING: project path '$projectPath' not found - running from data root."
}

# Per-project settings, falling back to the global defaults when unset.
$effectiveBase   = Resolve-TicketBase -Claim $Claim -DefaultBase $BaseBranch
# A project with slice branches (docs/slice-branches.md): a worker host mirrors all of them.
$mirrorSlices    = [bool]$Claim.project.sliceBranches
$projectPrefix   = "$($Claim.project.branchPrefix)".Trim()
$effectivePrefix = if ($projectPrefix) { $projectPrefix } else { $BranchPrefix }
# Delivery by a local merge rather than a pull request, which decides what "the base" is - see
# Resolve-BaseRef. The claim says so; one written by an app not yet restarted onto this does not
# carry the field at all, and the skills already assume the answer, so that case reads the
# project's own two files the way the registry does (project.json over project.defaults.json).
$mergeLocally    = ($Claim.project.mergeInsteadOfPr -eq $true)
if ($null -eq $Claim.project.mergeInsteadOfPr -and $Claim.project.dataDir) {
    foreach ($name in 'project.defaults.json', 'project.json') {
        $file = Join-Path "$($Claim.project.dataDir)" $name
        if (-not (Test-Path $file)) { continue }
        try {
            $value = (Get-Content -Path $file -Raw | ConvertFrom-Json).mergeInsteadOfPr
            if ($null -ne $value) { $mergeLocally = ($value -eq $true) }
        }
        catch { }
    }
}

# A run that cannot start, said once: a comment, a cycle row, the claim given back. -Block when it
# needs a person; otherwise the ticket is simply left for the next claim, on whichever machine.
function Stop-CycleEarly {
    # -Refund: nothing was attempted and the cause is the machine, not the ticket, so the attempt is
    # given back. Without it a give-back still counts towards the attempt cap, and a worker host
    # whose clone is broken blocks every ticket it is sent within three passes.
    param([string]$Reason, [string]$Comment, [switch]$Block, [switch]$Refund)
    Write-Log "  $Reason - $(if ($Block) { 'blocking' } else { 'giving back' }) ticket #$ticketId."
    if ($Block) { Block-Ticket -TicketId $ticketId -Reason $Reason }
    elseif ($Refund) { Send-AttemptRefund -TicketId $ticketId -Reason $Reason }
    Send-TicketComment -TicketId $ticketId -Body $Comment
    Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error $Reason
    # Still a cycle: it consumed wall clock and produced nothing. A failure that leaves no row
    # behind is a failure the metrics will report as a pipeline that never stumbles.
    $cycleTimer.Stop()
    Send-CycleReport -TicketId $ticketId -Project $projectKey -Phase $phase -Skill $skill `
        -Resumed ([bool]$Claim.resumed) -Model $phaseModel -StartedAt $cycleStartedAt `
        -DurationSeconds $cycleTimer.Elapsed.TotalSeconds -Mutations 0 -Outcome "Error" -Detail $runDetail
    Send-LeaseRelease -TicketId $ticketId -Reason $Reason
    Send-DashboardEvent -Type "cycle_end" -TicketId $ticketId -Project $projectKey
    exit 0
}

# Sent to this worker host when no Claude account it has was under its limits, and this phase runs
# on Claude after all (the account filled between the claim and the order, or an experiment arm
# moved the phase onto Claude). Nothing has been touched yet, so it is given back quietly with its
# attempt refunded - the ticket is not at fault, and it goes to whichever machine has room.
if ($claudeChoice -and $claudeChoice.gated -and "$($claudeChoice.refused)" -and $AgentProvider.Key -eq 'claude') {
    $why = "no Claude account on this computer is under its limits ($($claudeChoice.refused))"
    Write-Log "  $why - giving ticket #$ticketId back."
    Send-AttemptRefund -TicketId $ticketId -Reason "it was sent to a worker host with $why"
    Send-LeaseRelease -TicketId $ticketId -Reason $why
    Send-DashboardEvent -Type "cycle_end" -TicketId $ticketId -Project $projectKey
    exit 0
}

# The repos this project's code is in, in config order: the set of one for a project that is one
# repo, built from the same keys as $effectiveBase above. See Get-RepoMembers.
$repoMembers = @(Get-RepoMembers -Project $Claim.project -DefaultBase $BaseBranch -TicketBase "$($Claim.baseBranch)")
$multiRepo   = Test-MultiRepo $repoMembers
# The members with their worktrees' paths, once the workspace exists. Empty for a project of one.
$workMembers = @()
# The claim never sends one here (the board's claim filter), and the round trip below is one repo's.
if ($multiRepo -and $onHost) {
    Stop-CycleEarly -Reason "a project of several repos cannot run on a worker host yet" `
        -Comment "This run was sent to worker host ``$runHost``, but $projectName is several repos and a worker host can only work a project of one so far (docs/multi-repo-plan.md). Nothing was done; the ticket is left for the board host."
}

# On a worker host the clone is brought up to the board host's refs before the worktree is
# resolved: its base, its view of origin, and this ticket's branch as the board host last had it.
# That commit is also what the hand-back at the end says it expects to replace. A board host it
# cannot reach is not the ticket's fault, so the claim is given back rather than the ticket
# blocked; a branch that cannot be brought level without losing work is, and needs a person.
$boardStartSha = ''
if ($onHost -and $repoDir) {
    # Every run on a worker host, a review included: a review reads somebody's branch as the board
    # host's origin/* has it, and the mirror is how this clone has that at all.
    $sync = Sync-BoardRefs -RepoDir $repoDir -BaseBranch $effectiveBase -MirrorSlices:$mirrorSlices
    if (-not $sync.ok) {
        # Nothing back at all means it threw; its error is in this host's heartbeat log.
        $why = if ("$($sync.reason)") { $sync.reason } else { "the sync stopped on an error (see the heartbeat log on $runHost)" }
        Stop-CycleEarly -Refund -Reason "Could not sync with the board host ($runHost): $why" `
            -Comment "This run was on worker host ``$runHost`` and could not bring its clone up to the board host's repo: $why. No work was attempted; the ticket goes back to the queue, and the attempt is not counted."
    }
    $recordedBranch = if ($readsOnly) { "" } else { "$($Claim.ticket.branch)".Trim() }
    if ($recordedBranch) {
        $got = Get-BoardBranch -RepoDir $repoDir -Branch $recordedBranch
        if (-not $got.ok) {
            Stop-CycleEarly -Refund -Reason "Could not fetch '$recordedBranch' from the board host ($runHost): $($got.reason)" `
                -Comment "This run was on worker host ``$runHost`` and could not fetch this ticket's branch from the board host: $($got.reason). No work was attempted; the ticket goes back to the queue."
        }
        $boardStartSha = $got.sha
        $level = Update-BranchFromBoard -RepoDir $repoDir -Branch $recordedBranch -BoardSha $got.sha
        if (-not $level.ok) {
            Stop-CycleEarly -Block -Reason "Branch '$recordedBranch' on worker host $runHost cannot be brought level with the board host: $($level.reason)" `
                -Comment "This run was on worker host ``$runHost``, whose copy of ``$recordedBranch`` cannot be brought level with the board host's without losing work: $($level.reason). Ticket blocked; no work was attempted. Compare the two machines' branches and keep the one that is right, then unblock."
        }
        Write-Log "  Worker host $runHost - '$recordedBranch' against the board host: $($level.state)"
        if ($level.stopped) {
            $st = $level.stopped
            Write-Log "  Worker host $runHost - undid a stopped $($st.kind) on '$recordedBranch', kept as $($st.ref)."
            Send-TicketComment -TicketId $ticketId -Body (Format-StoppedGitOperation -Stopped $st -Where " on worker host ``$runHost``")
        }
        # Commits only this clone's branch had, kept here and on the board host before the reset.
        if ($level.diverged) {
            $dv = $level.diverged
            Write-Log "  Worker host $runHost - '$recordedBranch' had diverged; kept its tip as $($dv.ref) (equivalent: $($dv.equivalent), on the board host: $($dv.onBoard))."
            Send-TicketComment -TicketId $ticketId -Body (Format-DivergedCommits -Diverged $dv -Branch $recordedBranch -BoardSha $got.sha -Where " on worker host ``$runHost``")
        }
        # Leftovers of an earlier run here - one killed before its hand-off nets - set aside rather
        # than blocking on them. Said on the ticket, because they are the only copy.
        if ($level.stash) {
            $s = $level.stash
            $names = (@($s.files) | Select-Object -First 10 | ForEach-Object { "- $_" }) -join "`n"
            $more = if (@($s.files).Count -gt 10) { "`n- ... and $(@($s.files).Count - 10) more" } else { '' }
            Write-Log "  Worker host $runHost - set aside $(@($s.files).Count) uncommitted file(s) on '$recordedBranch' as stash $($s.sha)."
            Send-TicketComment -TicketId $ticketId -Body "Worker host ``$runHost`` found $(@($s.files).Count) uncommitted file(s) in this ticket's worktree there, left by an earlier run that never finished. Every commit of this branch is already on the board host, so they were set aside in a stash rather than blocking the ticket, and this run starts from the branch as the board host has it.`n`n$names$more`n`nThey are kept on ``$runHost`` as stash ``$($s.sha)`` (``git stash list`` in that clone shows it as: $($s.message)). To look: ``git stash show -p --include-untracked $($s.sha)``. Nothing needs doing unless something in them was wanted."
        }
    }
}
# The ticket's own files - the owner's attachments, the linked issue's - kept at the same paths
# under this machine's data root as the board host's, which is what the paths the ticket tools hand
# out name (see HostDataMirror). Not fatal: a run that needed one and lacks it says so.
if ($onHost) {
    $ticketData = Get-BoardTicketData -DashboardUrl $DashboardUrl -TicketId $ticketId -DataRoot $DataRoot
    if ($ticketData.ok) { Write-Log "  Ticket files from the board host: $($ticketData.files)" }
    else { Write-Log "  WARNING: could not fetch the ticket's files from the board host: $($ticketData.reason)" }
}

# A ticket filed on a base of its own, on a project delivered by pull request, needs that base on
# origin (Test-TicketBaseOnOrigin). Blocked rather than given back: the branch is the owner's to push
# or the ticket's base the owner's to change, and another claim would find it missing the same way.
# A worker host reads origin through the board host's mirror and does not fetch it itself.
if ($repoDir) {
    $baseProblem = Test-TicketBaseOnOrigin -Members $repoMembers -TicketBase "$($Claim.baseBranch)" `
        -MergeLocally $mergeLocally -NoFetch:$onHost
    if ($baseProblem) {
        Stop-CycleEarly -Block -Reason $baseProblem `
            -Comment "This ticket could not start: $baseProblem. Push the branch to origin, or clear the ticket's base from the drawer while it has no branch of its own, then unblock it."
    }
}

# The ports this run's stack slot listens on, checked before anything is set up: on Windows the
# NAT service reserves blocks of ports at boot, a slot inside one cannot start the stack at all, and
# a run that found out from its own `listen EACCES` used to spend itself and then improvise a port
# outside the slot table. Only for a run holding one of the project's own leases (its stack) on a
# project that says its ports (stackPorts). Blocked rather than given back: the next claim on this
# machine's slot would find the same range, and freeing it takes an administrator.
$ownStackLease = @($Claim.leases | Where-Object { ("$_" -split '@')[0] -like "${projectKey}:*" })
if ($Claim.project.stackPorts -and $ownStackLease.Count -gt 0) {
    $portSlot = if ($null -ne $Claim.stackSlot) { [int]$Claim.stackSlot } else { 0 }
    $portProblem = Get-StackPortProblem -Spec $Claim.project.stackPorts -Slot $portSlot `
        -Ranges (ConvertFrom-ExcludedPortRanges -Text (Get-ExcludedPortText))
    if ($portProblem) {
        $machine = if ($runHost) { $runHost } else { "$env:COMPUTERNAME" }
        Stop-CycleEarly -Block -Reason "stack slot $portSlot's ports are reserved on $machine ($(($portProblem.Held | ForEach-Object Port) -join ', '))" `
            -Comment (Format-StackPortComment -Problem $portProblem -Slot $portSlot -Machine $machine)
    }
}

# The project's own folder (data/projects/<key>), for the worktree's setup commands and everything
# after them. It is the one place a project keeps what its repos do not: a compose file that moves
# its stack's host ports off another project's, say, which a setup command names by this path
# rather than copying into the worktree, where it would be an untracked file to commit. Set before
# the worktree is prepared, unlike the run's other variables below, because setup runs then.
if ($projectDataDir) { $env:WHETSTONE_PROJECT_DIR = "$projectDataDir" }

# Give the ticket its own checkout before anything else: the MCP config below points Augment at
# the working directory, so the working directory has to be settled first.
if ($repoDir) {
    # A project of several repos gets a workspace: one worktree per repo, inside a folder that is
    # not itself a repo. Its members, each with its worktree's path, are what every per-repo step
    # below loops over. A project of one takes exactly the call it always did.
    $wt = if ($multiRepo) {
        Resolve-Workspace -Members $repoMembers -WorktreeRoot "$($Claim.project.worktreeRoot)".Trim() `
            -Skill $skill -TicketId $ticketId -RecordedBranch "$($Claim.ticket.branch)" -BoardBranch "$($Claim.branchName)" `
            -IssueBranchToken "$($Claim.issueBranchToken)" -BranchPrefix $effectivePrefix `
            -ReviewBranch $(if ($isReview) { $reviewBranch } else { "" }) -ReviewRepos $reviewRepos `
            -MergeLocally $mergeLocally -OnBase ($isWalkthrough -or $isDiscovery)
    } else {
        Resolve-Worktree -RepoDir $repoDir -WorktreeRoot "$($Claim.project.worktreeRoot)".Trim() `
            -Skill $skill -TicketId $ticketId -RecordedBranch "$($Claim.ticket.branch)" -BoardBranch "$($Claim.branchName)" `
            -IssueBranchToken "$($Claim.issueBranchToken)" -BaseBranch $effectiveBase -BranchPrefix $effectivePrefix `
            -ProjectBaseBranch $(Resolve-TicketBase -Claim @{ project = $Claim.project } -DefaultBase $BaseBranch) `
            -CopyFiles @($Claim.project.worktreeCopyFiles) -Setup @($Claim.project.worktreeSetup) `
            -ReviewBranch $(if ($isReview) { $reviewBranch } else { "" }) -MergeLocally $mergeLocally -OnBase ($isWalkthrough -or $isDiscovery) `
            -BackgroundSetup:($skill -eq 'speculate') `
            -MayCreate:([bool]$catchUpFrom -and $skill -eq 'implement')
        # A catch-up is filed straight to implementation - there is no plan to speculate - so its
        # first implement run is the one that forks its branch from the slice.
    }

    if (-not $wt.ok) {
        $reason = "Workspace setup failed ($skill): $($wt.reason)"
        # The reason may carry a failed command's output after its first line; the log has that
        # already, line by line, and the activity feed wants one line.
        $headline = ($reason -split "`n")[0]
        $where = if ($onHost) { " on worker host ``$runHost``" } else { "" }
        Write-Log "  $headline - blocking ticket #$ticketId."
        Block-Ticket -TicketId $ticketId -Reason $reason
        Send-TicketComment -TicketId $ticketId -Body "Heartbeat could not prepare a git worktree for this ticket$where. Ticket blocked; no work was attempted.`n`n$($wt.reason)"
        Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error $headline
        # Still a cycle: it consumed wall clock and produced nothing. A failure that leaves no
        # row behind is a failure the metrics will report as a pipeline that never stumbles.
        $cycleTimer.Stop()
        Send-CycleReport -TicketId $ticketId -Project $projectKey -Phase $phase -Skill $skill `
            -Resumed ([bool]$Claim.resumed) -Model $phaseModel -StartedAt $cycleStartedAt `
            -DurationSeconds $cycleTimer.Elapsed.TotalSeconds -Mutations 0 -Outcome "Error" -Detail $runDetail
        # No work happened, so anything the claim reserved has to go back immediately - a
        # workspace failure must not leave the QA stack held for the rest of the timeout.
        Send-LeaseRelease -TicketId $ticketId -Reason "workspace setup failed"
        Send-DashboardEvent -Type "cycle_end" -TicketId $ticketId -Project $projectKey
        exit 0
    }
    # Leftovers of a run killed before its hand-off nets, set aside rather than blocking on them
    # (Resolve-Worktree). Said on the ticket, because the stash is the only copy of them.
    $undone = @()
    if ($wt.stopped) { $undone += @{ dir = ''; stopped = $wt.stopped } }
    if ($wt.stoppeds) { $undone += @($wt.stoppeds) }
    foreach ($one in $undone) {
        $inRepo = if ($one.dir) { " (``$($one.dir)``)" } else { '' }
        $where = if ($onHost) { " on worker host ``$runHost``" } else { '' }
        Write-Log "  Undid a stopped $($one.stopped.kind) in the worktree$inRepo, kept as $($one.stopped.ref)."
        Send-TicketComment -TicketId $ticketId -Body ((Format-StoppedGitOperation -Stopped $one.stopped -Where $where) + $inRepo)
    }
    $setAside = @()
    if ($wt.stash) { $setAside += @{ dir = ''; stash = $wt.stash } }
    if ($wt.stashes) { $setAside += @($wt.stashes) }
    foreach ($one in $setAside) {
        $s = $one.stash
        $inRepo = if ($one.dir) { " of ``$($one.dir)``" } else { '' }
        $names = (@($s.files) | Select-Object -First 10 | ForEach-Object { "- $_" }) -join "`n"
        $more = if (@($s.files).Count -gt 10) { "`n- ... and $(@($s.files).Count - 10) more" } else { '' }
        Write-Log "  Set aside $(@($s.files).Count) uncommitted file(s) in the worktree$inRepo as stash $($s.sha)."
        Send-TicketComment -TicketId $ticketId -Body "Found $(@($s.files).Count) uncommitted file(s) in this ticket's worktree$inRepo, left by an earlier run that stopped before it could commit them. They were set aside in a stash rather than blocking the ticket, and this run starts from the branch's last commit.`n`n$names$more`n`nThey are kept as stash ``$($s.sha)`` (``git stash list`` shows it as: $($s.message)). To look: ``git stash show -p --include-untracked $($s.sha)``. To take them back: ``git stash apply $($s.sha)`` in the worktree. Nothing needs doing unless something in them was wanted."
    }
    if ($wt.path) {
        $workDir = $wt.path
        # The install speculate left running beside its agent (Start-BackgroundSetup). Waited for
        # after the agent, and named in the prompt so the agent knows not to lean on it.
        $setupJob = $wt.setupJob
        if ($multiRepo) {
            $workMembers = @($wt.members)
            # What the project keeps for its workspace's root - a conventions file that maps its
            # repos, say. Copied every phase, so an edit in the project folder is the one the next
            # run reads; it sits outside every repo, so nothing ever commits it.
            $copied = Copy-WorkspaceFiles -From (Join-Path "$($Claim.project.dataDir)" 'workspace') -To $workDir `
                -Skip @($workMembers | ForEach-Object { $_.dir })
            if ($copied -gt 0) { Write-Log "  Copied $copied workspace file(s) from the project folder" }
        }
        if ($isWalkthrough) {
            Write-Log "  Walk-through worktree: $workDir (detached at $($wt.sha) on '$($wt.branch)')"
            # Not Set-TicketBranch: the base is not this ticket's branch, and a merge must never see it as one.
        }
        elseif ($isDiscovery) {
            Write-Log "  Discovery worktree: $workDir (detached at $($wt.sha) on '$($wt.branch)')"
            # Not Set-TicketBranch either: a discovery owns no branch.
        }
        elseif ($isReview) {
            if ($multiRepo) {
                $headsNote = (@($wt.heads) | ForEach-Object { "$($_.dir)@$("$($_.sha)".Substring(0, [Math]::Min(8, "$($_.sha)".Length)))" }) -join ', '
                Write-Log "  Review workspace: $workDir ('$($wt.branch)' in $headsNote; the rest at their bases: $((@($workMembers | Where-Object { -not $_.underReview } | ForEach-Object { $_.dir })) -join ', '))"
                # The repos under review and the commits this pass reads are the board's before the
                # agent's first comment, which is anchored to its own repo's commit. Without them a
                # comment would be dated against the last pass, so a run that cannot record them
                # does not start.
                $reviewRepo = (@($wt.heads) | ForEach-Object { $_.dir }) -join ', '
                if (-not (Set-ReviewHeads -TicketId $ticketId -Heads @($wt.heads))) {
                    $reason = "Workspace setup failed ($skill): could not record the repos under review ($headsNote) with the board"
                    Write-Log "  $reason - blocking ticket #$ticketId."
                    Block-Ticket -TicketId $ticketId -Reason $reason
                    Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error $reason
                    $cycleTimer.Stop()
                    Send-CycleReport -TicketId $ticketId -Project $projectKey -Phase $phase -Skill $skill `
                        -Resumed ([bool]$Claim.resumed) -Model $phaseModel -StartedAt $cycleStartedAt `
                        -DurationSeconds $cycleTimer.Elapsed.TotalSeconds -Mutations 0 -Outcome "Error" -Detail $runDetail
                    Send-LeaseRelease -TicketId $ticketId -Reason "workspace setup failed"
                    Send-DashboardEvent -Type "cycle_end" -TicketId $ticketId -Project $projectKey
                    exit 0
                }
            }
            else { Write-Log "  Review worktree: $workDir (detached at $($wt.sha) on '$($wt.branch)')" }
            # Deliberately NOT Set-TicketBranch. ticket.branch means "the branch this ticket owns",
            # and a review ticket owns none - the branch it reads is recorded on its review target,
            # which was written when the ticket was created and is not ours to change. Writing it
            # here would make the ticket look like the author of someone else's work to every
            # feature that reads that field, the PR dialog included.
        }
        else {
            if ($multiRepo) {
                Write-Log "  Workspace: $workDir (branch '$($wt.branch)'; repos: $((@($workMembers | ForEach-Object { if ($_.readOnly) { "$($_.dir) (read-only)" } else { $_.dir } })) -join ', '))"
            }
            else { Write-Log "  Worktree: $workDir (branch '$($wt.branch)')" }
            # Record both together: a branch whose worktree the dashboard cannot name is a branch
            # nobody can find later. Except on a worker host, whose worktree is on another machine:
            # the board host reads a ticket's worktree path as one of its own (analysis, the
            # steward's checks, the reaper), so it is told the branch and nothing else.
            if ($onHost) { Set-TicketBranch -TicketId $ticketId -Branch $wt.branch }
            else         { Set-TicketBranch -TicketId $ticketId -Branch $wt.branch -WorktreePath $wt.path }
        }
    }
    else {
        Write-Log "  Worktrees unavailable ($($wt.reason)) - running directly in $workDir."
    }
}

# Build this run's MCP config: the dashboard's ticket tools, plus - when auggie is installed and
# the repo path is real - Augment's codebase-retrieval scoped to THIS worktree, so the worker can
# semantically query the codebase instead of grinding grep/glob. Written per-run and passed
# with --strict-mcp-config so the worker sees exactly these servers (no ambient project configs).
$mcpServers = @{ tickets = @{ type = "http"; url = "$DashboardUrl/mcp" } }
# Which of those the run cannot honestly do its job without - checked against the session's opening
# event before the model is allowed to start. `tickets` is on every run because it is how a worker
# records anything at all; without it a run does its work and then has nowhere to put it. Servers
# NOT listed here are the ones a run degrades over rather than fails over: auggie's absence costs
# semantic search and buys grep, which is slower and still correct.
$requiredServers = @('tickets')
if ($repoDir -and (Get-Command auggie -ErrorAction SilentlyContinue)) {
    $mcpServers.auggie = @{
        type    = "stdio"
        command = "auggie"
        args    = @("--mcp", "-w", $workDir, "--wait-for-indexing")
    }
    # An npm-installed CLI is a .cmd shim on Windows, which only cmd can start.
    if ($OnWindows) { $mcpServers.auggie.args = @("/c", "auggie") + $mcpServers.auggie.args; $mcpServers.auggie.command = "cmd" }
    Write-Log "  Augment codebase-retrieval enabled ($workDir)"
}
# QA needs a real browser. Without it the qa-test skill quietly degrades to reading source code,
# and the QA shots (the captioned screenshots the ticket shows) can never be captured at all.
# Only qa-test gets it - the other phases would pay the startup cost for nothing. Nor does a
# code-review-only ticket: that run reads the diff and stops, so the browser would be a startup
# cost with nothing behind it, and its absence is what makes the skill's Part B unreachable by
# accident as well as by instruction.
#
# Captures go to a per-ticket directory in the dashboard's own data dir, NOT the repo's
# .playwright-mcp: not every project gitignores that path, and screenshots landing in the
# working tree would be swept into the ticket's branch by Save-WorkerLeftovers.
#
# --output-dir does two things: it is where the page-snapshot files go, AND it becomes one of the
# server's allowed write roots. That second part is what matters. A screenshot filename is
# resolved against the SERVER's working directory, which is the worker's cwd (the repo) - a bare
# 'shot-1.png' lands in the repo root, and the config's cwd field is ignored by the MCP client
# (verified). So the skill passes an absolute path inside this directory, which the allowed-root
# check accepts and which no longer depends on any working directory at all.
$qaShotDir = ""
$skipQaTesting = [bool]$Claim.ticket.skipQaTesting
# Both testing skills drive a browser: qa-test on our own branch, review-pr on somebody else's.
# The flag means the same thing on either - read the diff, do not stand the app up - so the browser
# is withheld the same way, which is what makes the skill's Part B unreachable by accident as well
# as by instruction.
$browserSkills = @('qa-test', 'review-pr')
if ($skill -in $browserSkills -and $skipQaTesting) {
    Write-Log "  Code-review-only ticket - no browser, no stack: this run reads the diff."
}
if ($skill -in $browserSkills -and -not $skipQaTesting) {
    $qaShotDir = Join-Path $DataRoot "qa-captures\$ticketId"
    New-Item -ItemType Directory -Path $qaShotDir -Force | Out-Null
    # The installed copy in data/playwright-mcp starts in a few seconds. `npx @latest` asks the npm
    # registry on every launch and, run from a worktree, also walks that project's own packages:
    # it took 25-70s on a quiet machine, so a busy one tipped past the 90s connect timeout and QA
    # tickets blocked on a healthy browser. npx stays as the fallback for a machine without the
    # install, which the Setup check flags.
    # A worker host's runner installs it while idle (runner.ps1, Start-PlaywrightInstall) and marks
    # the folder until it is done, so a run never starts on half of node_modules.
    $pwCli = Join-Path $DataRoot "playwright-mcp\node_modules\@playwright\mcp\cli.js"
    $pwBusy = Test-Path -LiteralPath (Join-Path $DataRoot "playwright-mcp\.installing")
    $pwArgs = @("--headless", "--isolated", "--output-dir", $qaShotDir)
    if ((Test-Path -LiteralPath $pwCli) -and -not $pwBusy) {
        $mcpServers.playwright = @{ type = "stdio"; command = "node"; args = @($pwCli) + $pwArgs }
    } else {
        Write-Log "  Playwright not installed in data/playwright-mcp - falling back to npx, which can be slow to start"
        $mcpServers.playwright = @{
            type    = "stdio"
            command = $(if ($OnWindows) { "cmd" } else { "npx" })
            args    = $(if ($OnWindows) { @("/c", "npx") } else { @() }) + @("--yes", "@playwright/mcp@latest") + $pwArgs
        }
    }
    # Required, not optional: Part B of qa-test is browser work and the skill blocks the ticket
    # when the browser is missing. That is the right call for the skill and the wrong place to
    # discover it, so this run refuses to start without one.
    $requiredServers += 'playwright'
    Write-Log "  Playwright browser configured (captures -> $qaShotDir)"
}
# A discovery's scout drives the product too, but on the terms the plan sets for it
# (docs/discovery-track-plan.md): the browser reaches the run's own site and nothing else
# (--allowed-origins), its screenshots and its recording land in this run's folder under the data
# root (Get-DiscoveryBrowserArgs, which also asks for the devtools caps that record), and the agent
# has no shell (see $discoveryTools below). browser_run_code_unsafe is refused on top: it runs code
# in the browser server's own Node process, which is a shell by another name.
$discoveryRunDir = ""
$discoverySite = ""
if ($isDiscovery -and (Test-DiscoveryDrives $skill)) {
    $disc = $Claim.project.discovery
    $slotStep = if ($Claim.project.stackPorts -and $Claim.project.stackPorts.slotStep) { [int]$Claim.project.stackPorts.slotStep } else { 0 }
    $slotNow = if ($null -ne $Claim.stackSlot) { [int]$Claim.stackSlot } else { 0 }
    $discoverySite = Get-DiscoverySiteUrl -SiteUrl "$($disc.siteUrl)" -Slot $slotNow -SlotStep $slotStep
    $discoveryRunDir = Join-Path (Join-Path (Join-Path $DataRoot 'discovery') "$ticketId") (Join-Path 'runs' (Get-Date -Format 'yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $discoveryRunDir -Force | Out-Null
    $pwCli = Join-Path $DataRoot "playwright-mcp/node_modules/@playwright/mcp/cli.js"
    $pwArgs = @(Get-DiscoveryBrowserArgs -RunDir $discoveryRunDir -Site $discoverySite)
    if (Test-Path -LiteralPath $pwCli) {
        $mcpServers.playwright = @{ type = "stdio"; command = "node"; args = @($pwCli) + $pwArgs }
    } else {
        $mcpServers.playwright = @{
            type    = "stdio"
            command = $(if ($OnWindows) { "cmd" } else { "npx" })
            args    = $(if ($OnWindows) { @("/c", "npx") } else { @() }) + @("--yes", "@playwright/mcp@latest") + $pwArgs
        }
    }
    $requiredServers += 'playwright'
    Write-Log "  $(if ($skill -eq 'recheck') { 'Recheck' } else { 'Scout' }) browser configured: $discoverySite only (captures -> $discoveryRunDir)"
}
# On a worker host every capture goes to the board host as it lands, for the whole run: the agent
# hands set_qa_shots this machine's path mid-run, and the board host looks for its own copy.
$qaMirror = $null
if ($onHost -and $qaShotDir) {
    $qaMirror = Start-QaCaptureMirror -DashboardUrl $DashboardUrl -Dir $qaShotDir -TicketId $ticketId -HostName $runHost -RunId $runId
    Write-Log "  Captures mirrored to the board host as they land."
}
# Named per TICKET, not per project. Two agents on the same project used to write this file over
# each other between one's write and the other's read, and the loser started its session pointed
# at the wrong worktree - an Augment index for someone else's branch, and a QA browser writing
# into someone else's capture directory. Each provider gets there its own way; see New-AgentToolSetup.
$toolSetup = New-AgentToolSetup -Provider $AgentProvider -Servers $mcpServers -RunDir $RunDir -Key "$projectKey-$ticketId" -Project $projectKey

# Some providers are configured through the environment rather than a flag. Setting it process-wide
# is safe precisely because this script IS one agent working one ticket - the isolation the fleet
# relies on is the process boundary, so there is nobody else in here to disturb.
foreach ($k in $toolSetup.Env.Keys) { Set-Item -Path "Env:$k" -Value $toolSetup.Env[$k] }

# The project's own environment (workerEnv in its config): what its tooling reads and the platform
# has no word for, such as one build cache shared by every worktree on this machine. Set after the
# provider's and before the platform's own WHETSTONE_* below, which Get-WorkerEnv refuses anyway.
$workerEnv = Get-WorkerEnv -Spec $Claim.project.workerEnv -CacheRoot (Join-Path $DataRoot 'cache') -ProjectKey $projectKey
foreach ($k in $workerEnv.Refused) { Write-Log "  workerEnv: $k is not a project's to set - ignored." }
foreach ($k in $workerEnv.Env.Keys) {
    if ($workerEnv.Dirs.Contains($k)) { New-Item -ItemType Directory -Force -Path $workerEnv.Env[$k] -ErrorAction SilentlyContinue | Out-Null }
    Set-Item -Path "Env:$k" -Value $workerEnv.Env[$k]
}
if ($workerEnv.Env.Count -gt 0) { Write-Log "  workerEnv: $(@($workerEnv.Env.Keys) -join ', ')" }
# On a worker host, turbo's remote cache is the board's (Get-TurboRemoteEnv): set after workerEnv,
# whose deny-list keeps these names the platform's.
$turboRemote = Get-TurboRemoteEnv -On ([bool]$Claim.project.sharedTurboCache) -OnHost $onHost -DashboardUrl $DashboardUrl -ProjectKey $projectKey
foreach ($k in $turboRemote.Keys) { Set-Item -Path "Env:$k" -Value $turboRemote[$k] }
if ($turboRemote.Count -gt 0) { Write-Log "  Turbo remote cache: $($turboRemote['TURBO_API'])" }

# Which run this is, for the hooks. A hook is a child of the agent CLI, which is a child of this
# process, so the environment is the one channel that reaches it without a file per run - and the
# same process-boundary argument as above makes setting it here safe. augment-hook.ps1 stamps these
# onto every Augment call it logs, which is what lets that log be read per ticket and per phase.
$env:WHETSTONE_TICKET_ID = "$ticketId"
$env:WHETSTONE_PROJECT   = "$projectKey"
$env:WHETSTONE_SKILL     = "$skill"
# Which of this machine's copies of the project's stack this run holds (0-based) - the claim's
# stackSlot, from the slot of the stack lease it took. 0 unless the machine runs more than one copy,
# which a worker host does only for a project that declares parallelStacks. How slot N chooses its
# compose project and ports is the project's to say; see {{STACK_NOTE}} in the prompt.
$stackSlot = 0
if ($null -ne $Claim.stackSlot) { $stackSlot = [int]$Claim.stackSlot }
$env:WHETSTONE_STACK_SLOT = "$stackSlot"
# On a worker host, the one address off this machine the guard lets a command reach: the board's
# own API, host and port exactly (see Test-LocalHost in worker-guard.ps1). Never set on the board
# host, where the board is localhost and needs no exception.
if ($onHost) {
    try { $boardUri = [Uri]$DashboardUrl; $env:WHETSTONE_BOARD_HOST = "$($boardUri.Host):$($boardUri.Port)" } catch { }
}
# Where this run says it is only waiting - for a lock one machine has one of, such as a project's
# one whole test suite at a time - so the orchestrator can lend its berth to a short phase meanwhile
# (data/heartbeat-lend.ps1 says what goes in it). The board host's orchestrator is the only reader,
# so a worker host's runs are not given one. Cleared now and when the run ends: a marker is this
# run's or nobody's.
$waitMarker = $null
if (-not $onHost -and $Agent -ge 1) {
    $waitMarker = Join-Path $RunDir "waiting-$Agent.json"
    Remove-Item -LiteralPath $waitMarker -Force -ErrorAction SilentlyContinue
    $env:WHETSTONE_WAIT_FILE = $waitMarker
}

# Implement and QA start on a branch brought up to date with the base (Update-BranchAtStart), so a
# conflict is found while a run that can deal with it is starting rather than after refinement. A
# project of one only: a workspace's repos each have their own base and are rebased at hand-off.
# On a worker host the mirrored base is refreshed first, as the hand-off rebase does.
# Never under PR review: a rebase rewrites the commits the reviewer read, so a branch there stays
# where it is and the hand-off only checks that it still merges (Test-ReviewBranchMerges).
$startRebaseNote = ''
if ($reviewedOn -and ($skill -in @('implement', 'qa-test'))) {
    Write-Log "  Start rebase skipped: the branch is under PR review."
    $runDetail.startRebase = 'skipped'
}
# Never on a catch-up either: its work is a merge commit, which a rebase would flatten. A slice that
# moved is merged into it by the implementation run, and the hand-off says whether it still merges.
if ($catchUpFrom -and -not $reviewedOn -and ($skill -in @('implement', 'qa-test'))) {
    Write-Log "  Start rebase skipped: the ticket is a slice's catch-up."
    $runDetail.startRebase = 'skipped'
}
# A worker host mirrors the ticket's base and the slice branches, which is not always what a catch-up
# merges in: a slice catching up with the project's base needs that base as the board host has it now.
if ($catchUpFrom -and $onHost -and $repoDir) {
    $fromSync = Sync-BoardRefs -RepoDir $repoDir -BaseBranch $catchUpFrom -MirrorSlices:$mirrorSlices
    if (-not $fromSync.ok) { Write-Log "  Could not refresh $catchUpFrom from the board host for the catch-up: $($fromSync.reason)" }
}
if ($repoDir -and -not $multiRepo -and -not $readsOnly -and -not $reviewedOn -and -not $catchUpFrom -and ($skill -in @('implement', 'qa-test')) -and $wt.path) {
    if ($onHost) {
        $resync = Sync-BoardRefs -RepoDir $repoDir -BaseBranch $effectiveBase -MirrorSlices:$mirrorSlices
        if (-not $resync.ok) { Write-Log "  Could not refresh the board host's base before the start rebase: $($resync.reason)" }
    }
    $start = Update-BranchAtStart -WorkDir $workDir -BaseBranch $effectiveBase -RepoDir $repoDir -MergeLocally $mergeLocally `
        -Resolver (Get-RebaseResolver -ProjectDir $projectDataDir)
    # For the run's record: how far behind the base the branch started, and what became of that.
    $runDetail.startRebase = if (-not $start) { 'skipped' }
                             elseif ($start.rebased) { 'rebased' }
                             elseif ($start.conflicts.Count -gt 0) { 'conflict' }
                             elseif ($start.reason) { 'skipped' }
                             else { 'current' }
    if ($start -and $null -ne $start.behind) { $runDetail.baseBehind = [int]$start.behind }
    if ($start -and $start.rebased) {
        Write-Log "  Rebased onto $($start.base) before this run ($($start.behind) commit(s) behind) -> $($start.sha)."
        Send-TicketComment -TicketId $ticketId -Body ("This branch was $($start.behind) commit(s) behind $($start.base), so the heartbeat rebased it before this $skill run. " +
            $(if (@($start.resolved).Count -gt 0) { "It conflicted only in $(@($start.resolved) -join ', '), which the project's rebase resolver settled: $(@($start.resolverSaid) -join ' ') It is now $($start.sha)." }
              else { "It replayed cleanly and is now $($start.sha)." }))
    }
    elseif ($start -and $start.conflicts.Count -gt 0) {
        $files = ($start.conflicts | ForEach-Object { "- $_" }) -join "`n"
        if ($skill -eq 'qa-test') {
            # Nothing QA proves on this branch would survive the conflict being resolved, so the
            # run is not spent: back to implementation now, as the hand-off rebase would have sent
            # it after QA and refinement had both run.
            Write-Log "  Branch conflicts with $($start.base) ($($start.conflicts.Count) file(s)) - sending back to implementation before QA runs."
            Send-TicketComment -TicketId $ticketId -Body "This branch is $($start.behind) commit(s) behind $($start.base) and no longer merges cleanly, so it is going back for implementation before QA spends a run on it. The branch is exactly as implementation left it. Conflicting files:`n`n$files`n`nResolve these against the current base; the ticket comes back through QA automatically."
            $null = Set-TicketPhase -TicketId $ticketId -Phase "NeedsImplementation" `
                -Reason "Branch conflicts with $($start.base) and cannot be merged as it stands."
            $cycleTimer.Stop()
            Send-CycleReport -TicketId $ticketId -Project $projectKey -Phase $phase -Skill $skill `
                -Resumed ([bool]$Claim.resumed) -Model $phaseModel -StartedAt $cycleStartedAt `
                -DurationSeconds $cycleTimer.Elapsed.TotalSeconds -Mutations 0 -Outcome "Completed" -Detail $runDetail
            Send-LeaseRelease -TicketId $ticketId -Reason "branch conflicts with the base"
            Send-DashboardEvent -Type "cycle_end" -TicketId $ticketId -Project $projectKey
            exit 0
        }
        Write-Log "  Branch conflicts with $($start.base) ($($start.conflicts.Count) file(s)) - this implement run is told to resolve it."
        $startRebaseNote = " This branch no longer merges cleanly with ``$($start.base)``: what landed there since it was cut conflicts with it in " +
            (($start.conflicts | ForEach-Object { "``$_``" }) -join ', ') + ". Resolving that is part of this run: bring the branch onto the base ref and settle each conflict so both this ticket's change and what landed on the base survive, then run the tests that cover those files, before you hand off. A ``git rebase`` that stops on a conflict continues with ``GIT_EDITOR=true git rebase --continue`` - without it, git waits for an editor nobody will close."
    }
    elseif ($start -and $start.reason) {
        Write-Log "  Start rebase skipped: $($start.reason)."
    }
}

# Which file this run is told holds the repo's code conventions. Resolved against the worktree, not
# assumed from the provider - see Get-ConventionsFile. The skills defer to whatever this names
# rather than spelling out a filename of their own, so there is one answer per run and the prompt
# and the skill cannot contradict each other.
$conventionsFile = Get-ConventionsFile -Provider $AgentProvider -WorkDir $workDir
Write-Log "  Conventions file: $conventionsFile"

# The ref the skills measure this branch against, named for them rather than left to each skill to
# work out: it is the same one the squash and the rebase below will use, and a worker that picked a
# different one would be counting other people's commits as its own.
#
# On a project of several repos there is one per repo, and the prompt's base-ref line points at the
# list {{REPOS_NOTE}} appends to it. On a project of one, that note is empty and the line reads as
# it always has.
if ($multiRepo -and $workMembers) {
    $reposNote = Format-ReposNote -Members $workMembers -Branch $wt.branch -MergeLocally $mergeLocally
    $baseRefLine = "one per repo, listed under **Repos** just below"
    Write-Log "  Base refs: $((@($workMembers | Where-Object { -not $_.readOnly } | ForEach-Object { "$($_.dir)=$(Resolve-BaseRef -RepoDir $_.path -BaseBranch $_.baseBranch -MergeLocally $mergeLocally)" })) -join ', ')"
}
else {
    $baseRefNow = if ($repoDir) { Resolve-BaseRef -RepoDir $workDir -BaseBranch $effectiveBase -MergeLocally $mergeLocally } else { $null }
    if (-not $baseRefNow) { $baseRefNow = $effectiveBase }
    Write-Log "  Base ref: $baseRefNow"
    $reposNote = ''
    $baseRefLine = "``$baseRefNow``"
}

# The branch is in a pull request someone has reviewed: said on the base-ref line, because it changes
# what "the base ref" is measured for. Empty otherwise, so every other run reads as it always has.
$reviewNote = Format-ReviewNote -ReviewedOn $reviewedOn
# A catch-up says so on the same line, for the same reason: it changes what a commit against the base ref is.
$reviewNote += Format-CatchUpNote -From $catchUpFrom -BaseRef $(if ($baseRefNow) { $baseRefNow } else { $effectiveBase })

# What this run should know about the state of its worktree, on the working-directory line: that
# speculate's install is still going beside it (Start-BackgroundSetup), or that implement starts on
# a branch that conflicts with the base (Update-BranchAtStart). Empty otherwise, so every other run's
# prompt reads as it always has.
$worktreeNote = $startRebaseNote
if ($setupJob) {
    $worktreeNote += " Its dependencies are still being installed in the background (``$($setupJob.commands -join ' && ')``) while you work, so they may be missing or half-written for the first minute or two. Reading code does not need them. Do not run the install yourself; if you truly need to run something that depends on them, wait and retry rather than concluding it is broken."
}

# Which machine this is, for the paths the ticket tools hand out (see HostDataMirror).
$hostNote = if ($onHost) {
    $boardRoot = "$($Claim.boardDataRoot)".Trim() -replace '\\', '/'
    $localRoot = "$DataRoot" -replace '\\', '/'
    "worker host ``$runHost``. The board runs on another machine. Any path a ticket tool gives you under ``$boardRoot`` is at the same place under ``$localRoot`` on this one: the ticket's attachments and the owner's files were copied here when this run started, and one that is missing reached the board after that - say so rather than guess at it. Captures you save in the screenshot directory reach the board on their own; hand ``set_qa_shots`` their path here, as usual."
} else {
    "the board host - every path a ticket tool gives you is on this machine."
}
$stackNote = if ($stackSlot -gt 0) {
    "$stackSlot. Another run that stands the product up - QA, a review, a scout, a recheck - may be using this machine's other copies of this project's stack right now. Bring the stack up as your skill says, but as slot ${stackSlot}: this project's conventions say how a slot chooses its compose project name and ports, and ``WHETSTONE_STACK_SLOT`` is set to $stackSlot. If they say nothing about stack slots, do not start the stack - ``add_comment`` that this run was given slot $stackSlot on a project with no rules for one, and ``set_phase`` to ``Blocked``."
} else {
    "0 - this machine's one copy of the stack, used exactly as your skill says."
}
# What else the run holds, by name. A project can take a resource only for the branches that need
# it (resourcePaths), so whether this run may boot, say, an emulator is a fact about this claim and
# not about the phase - and the skill can only follow a rule about it if the prompt says which.
$heldResources = @($Claim.leases | Where-Object { "$_" -and "$_" -notlike 'ticket:*' } |
    ForEach-Object { ("$_" -split '@')[0] })
# Said only when it holds something: a phase that takes no lease is not told to avoid anything, since
# what it may use without one (a scratch database, say) is its skill's to say.
if ($heldResources.Count -gt 0) {
    $stackNote += " This run holds: " + ((Format-HeldResources -Claim $Claim) -join ', ') +
        ". Anything your skill uses only under a lease that is not in that list belongs to another run right now - do not touch it."
    # A device resource of more than one slot (the machine's resourceCapacity): two runs may be on
    # it at once, each told which device is its own, from the project's deviceSlots.
    if (@($Claim.held | Where-Object { $_ -and "$($_.device)" }).Count -gt 0) {
        $stackNote += " Where a resource above says which device is yours, drive that device and only it, on every command, whatever your skill names for slot 0: another run may be driving that resource's other device right now."
    }
    $unnamed = @(Get-UnnamedDeviceSlots -Claim $Claim)
    if ($unnamed.Count -gt 0) {
        $stackNote += " This project names no device for this run's slot of " + (($unnamed | ForEach-Object { "``$_``" }) -join ', ') +
            ", so none is set up for it: do not boot or touch that device, whose slot-0 device another run may be using. If the run needs it, ``add_comment`` which resource and slot it was given, and ``set_phase`` to ``Blocked``."
    }
}

# The skill's own text, for the end of the prompt. Every run used to open the file itself as its
# first act, and a skill is 20-36k characters - more than one shell call hands back - so the read
# spilled to a temp file and took two or three more turns to page through, on every run of every
# phase. In the prompt it costs no turn at all. Read as UTF-8 explicitly: Get-Content in 5.1 reads
# a file without a BOM as the ANSI codepage and would mangle every dash and arrow in it. A skill
# that cannot be read is not fatal here - the prompt still names the file, and says to open it.
function Get-SkillText {
    param([string]$Path)
    if ($Path -and (Test-Path -LiteralPath $Path)) {
        try { return [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8).Trim() }
        catch { }
    }
    return "(The skill could not be included here. Open ``$($Path -replace '\\', '/')`` with your Read tool and follow it.)"
}

# A scout's product is brought up by the worker, before the session, because the scout has no shell
# to do it with: the project's discovery.prepare, in the worktree, told its slot and its site. A
# prepare that fails stops the run here - a scout pointed at a site that is not there would log
# the outage as the product's fault. So does a site that prepare called up and that is not: its
# own address is asked (Test-DiscoverySiteUp), and a site that fails is prepared once more from
# scratch before the run gives up, because a dev server that came up broken often comes up whole.
# Either way nothing has been scouted, and the block says the next run starts the site afresh -
# which is what tells whoever reads it (the steward, the owner) that a retry is a real answer.
$discoveryPrepared = $false
if ($isDiscovery -and (Test-DiscoveryDrives $skill)) {
    $prepareCmd = "$($Claim.project.discovery.prepare)".Trim()
    $teardownCmd = "$($Claim.project.discovery.teardown)".Trim()
    $env:WHETSTONE_SITE_URL = $discoverySite
    $stopBeforeScouting = {
        param([string]$Reason, [string]$Short)
        Write-Log "  $(($Reason -split "`n")[0]) - blocking ticket #$ticketId."
        Block-Ticket -TicketId $ticketId -Reason $Reason
        Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error $Short
        $cycleTimer.Stop()
        Send-CycleReport -TicketId $ticketId -Project $projectKey -Phase $phase -Skill $skill `
            -Resumed ([bool]$Claim.resumed) -Model $phaseModel -StartedAt $cycleStartedAt `
            -DurationSeconds $cycleTimer.Elapsed.TotalSeconds -Mutations 0 -Outcome "Error" -Detail $runDetail
        if ($teardownCmd) { $null = Invoke-SetupCommand -Command $teardownCmd -WorkDir $workDir -TimeoutMinutes 5 -StallMinutes 5 }
        Send-LeaseRelease -TicketId $ticketId -Reason $Short
        Send-DashboardEvent -Type "cycle_end" -TicketId $ticketId -Project $projectKey
        exit 0
    }
    $retryNote = "`n`nNothing was scouted. Every run starts the site afresh with discovery.prepare, so once the cause is fixed - or if it was a passing fault - returning the ticket to its queue is the whole answer."
    $prepare = {
        Write-Log "  Preparing the product for the scout: $prepareCmd"
        Invoke-SetupCommand -Command $prepareCmd -WorkDir $workDir -TimeoutMinutes 20 -StallMinutes 10
    }
    if ($prepareCmd -and $workDir) {
        $prep = & $prepare
        if ($prep.code -ne 0 -or $prep.timedOut -or $prep.stalled) {
            $why = if ($prep.timedOut) { "timed out" } elseif ($prep.stalled) { "printed nothing for 10 min" } else { "exited $($prep.code)" }
            & $stopBeforeScouting ("The product could not be brought up for this scout: discovery.prepare ($prepareCmd) $why." + (Format-OutputTail -Lines $prep.output) + $retryNote) "discovery.prepare failed"
        }
        $discoveryPrepared = $true
    }
    if ($discoverySite) {
        $up = Test-DiscoverySiteUp -Site $discoverySite
        if (-not $up.ok -and $discoveryPrepared) {
            Write-Log "  The site is not up after prepare ($($up.detail)); preparing it once more from scratch."
            if ($teardownCmd) { $null = Invoke-SetupCommand -Command $teardownCmd -WorkDir $workDir -TimeoutMinutes 5 -StallMinutes 5 }
            $prep = & $prepare
            $up = if ($prep.code -eq 0 -and -not $prep.timedOut -and -not $prep.stalled) { Test-DiscoverySiteUp -Site $discoverySite } else { @{ ok = $false; detail = "the second discovery.prepare exited $($prep.code)" } }
        }
        if (-not $up.ok) {
            $tail = if ($prep) { Format-OutputTail -Lines $prep.output } else { '' }
            & $stopBeforeScouting ("The product is not up for this scout: $($up.detail)$(if ($discoveryPrepared) { ', after discovery.prepare said it was, twice' })." + $tail + $retryNote) "discovery site not up"
        }
        Write-Log "  Site checked: $($up.detail)."
    }
}
if ($isDiscovery) {
    $trackRules += Format-DiscoveryNote -Skill $skill -Commit "$(if ($wt) { $wt.sha })" -Site $discoverySite -RunDir $discoveryRunDir `
        -MaxProposals ([int]$(if ($Claim.project.discovery.maxProposals) { $Claim.project.discovery.maxProposals } else { 6 })) `
        -Areas @($Claim.project.discovery.areas)
}

# The skill and the template are hashed as read, before anything is filled in, so the hash names the
# version of each - not this ticket's copy of it, which would differ on every run.
$promptTemplate = Get-Content -Path $PromptFile -Raw

# The notes that bear on this ticket, by its own words (Get-RelevantNotes): printed in the prompt so
# no run has to read the whole index to find them. What was handed over is recorded with the run.
$relevantNotes = @{ Keys = @(); Text = "" }
if ($memoryDir) {
    try {
        $relevantNotes = Get-RelevantNotes -MemoryDir $memoryDir -TicketId $ticketId `
            -Text ("$title`n$($Claim.ticket.description)")
    }
    catch { Write-Log "  Notes: could not pick this ticket's notes: $($_.Exception.Message)" }
}
$relevantNotesText = if (-not $memoryDir) { "(This project has no notes store.)" }
    elseif ($relevantNotes.Text) { $relevantNotes.Text }
    else { "(No note in this project's store matched this ticket's words. The index named in step 4 lists them all.)" }
if (@($relevantNotes.Keys).Count -gt 0) { Write-Log "  Notes in the prompt: $(@($relevantNotes.Keys) -join ', ')" }
$skillText = Get-SkillText -Path $skillFile
$runDetail.promptHash = Get-TextHash $promptTemplate
$runDetail.skillHash  = Get-TextHash $skillText

$prompt = $promptTemplate.
    Replace('{{CONVENTIONS_FILE}}', $conventionsFile).
    Replace('{{BASE_REF}}',    $baseRefLine).
    Replace('{{REPOS_NOTE}}',  $reposNote).
    Replace('{{REVIEW_NOTE}}', $reviewNote).
    Replace('{{TICKET_ID}}',   $ticketId).
    Replace('{{TITLE}}',       $title).
    Replace('{{PROJECT_KEY}}', $projectKey).
    Replace('{{PROJECT_NAME}}',$projectName).
    Replace('{{PHASE}}',       $phase).
    Replace('{{RESUMED}}',     $resumed).
    Replace('{{SKILL}}',       $skill).
    Replace('{{SKILL_FILE}}',  ($skillFile   -replace '\\', '/')).
    Replace('{{MEMORY_DIR}}',   $(if ($memoryDir)   { $memoryDir   -replace '\\', '/' } else { "(this project has no notes store)" })).
    Replace('{{MEMORY_INDEX}}', $(if ($memoryIndex) { $memoryIndex -replace '\\', '/' } else { "(this project has no notes store)" })).
    Replace('{{MASTER_NOTES}}',$masterNotesBlock).
    Replace('{{QA_SHOT_DIR}}', $(if ($qaShotDir) { $qaShotDir -replace '\\', '/' } else { "(not a QA phase)" })).
    Replace('{{ISSUE_CHANGES}}', $issueChanges).
    Replace('{{BLOCK_NOTE}}', $blockNote).
    Replace('{{OWNER_NOTES}}', $ownerNotes).
    Replace('{{TRACK_RULES}}', $trackRules).
    Replace('{{HOST_NOTE}}', $hostNote).
    Replace('{{STACK_NOTE}}', $stackNote).
    Replace('{{WORKTREE_NOTE}}', $worktreeNote).
    # Next to last, so a placeholder a note happens to quote is not filled in.
    Replace('{{RELEVANT_NOTES}}', $relevantNotesText).
    # Last, so nothing the skill happens to say is taken for a placeholder and rewritten.
    Replace('{{SKILL_TEXT}}', $skillText)

$mutations = 0
$summaryLines = @()
$rawLines = @()
$runLogLines = @()
$resultReceived = $false

# Filled in from the stream's closing "result" event. They stay $null when there is no such
# event, which is exactly what a timed-out or crashed run looks like.
$apiDurationSeconds = $null
$numTurns           = $null
$inputTokens        = $null
$outputTokens       = $null
$cacheReadTokens    = $null
$cacheCreateTokens  = $null
$resultIsError      = $false

# Where the run's context went. The totals above say how much was re-read; these say why: the
# largest prompt any one turn was sent, and what each tool call handed back. Gathered as the stream
# goes by rather than off the result event, so a run killed at the timeout still reports them -
# and that is the run most worth understanding.
$peakContextTokens = $null
# What the peak is measured against, and whether the run ran out of it: the window the CLI says its
# model had (claude only - the others report none, and a guessed window would warn wrongly), and how
# many times it compacted the conversation to fit. Zero is a fact a claude run knows; codex and gemini
# leave it unknown.
$contextWindow     = $null
$compactions       = if ($AgentProvider.Key -eq 'claude') { 0 } else { $null }
$toolCalls         = @{}
# The notes the agent opened with its Read tool, by key (Get-NoteKeyFromPath): what eviction and
# promotion count, recorded after the run with Add-NoteUsage.
$notesOpened       = New-Object 'System.Collections.Generic.HashSet[string]'
$toolResults       = New-Object System.Collections.Generic.List[object]

# Carries what the stream adapter has to remember between lines. Codex reports its accounting on a
# closing event that does not repeat the summary text, so the last message it sent is kept here.
$streamState = @{ LastMessage = $null }

# Worker watchdog. A stalled worker (silent hang, stuck build) must never freeze this agent forever.
# It ends the run at the wall-clock timeout, or sooner when the agent's stream has been silent for
# $WorkerStallMinutes - see Start-AgentWatchdog. It kills ONLY the agent session descended from THIS
# process, and what that session started - which is the whole reason an agent is its own process:
# when they all hung off the one orchestrator, this walk started at a shared root and one agent's
# timeout would have killed every other agent's session mid-run. The ticket is left in-progress and
# the dashboard's attempt cap blocks it if it keeps stalling.
#
# The process name is passed IN rather than hardcoded: a job cannot see $AgentProvider, and a
# watchdog matching the wrong executable is a watchdog that quietly never fires.
$activityFile = Join-Path $RunDir "activity.worker-$PID"
$workerTimer = [System.Diagnostics.Stopwatch]::StartNew()
# What the agent leaves running in its worktree is stopped when it ends; this is when it began.
$agentStartedAt = (Get-Date).AddSeconds(-5)
$watchdog = Start-AgentWatchdog -RootPid $PID -Pattern $AgentProvider.ProcessPattern `
    -TimeoutSeconds ([int]($WorkerTimeoutMinutes * 60)) -StallSeconds ([int]($WorkerStallMinutes * 60)) -ActivityFile $activityFile

# The prompt travels on stdin for both providers - see Get-AgentWorkerCommand for why it must not be
# an argument. The length goes in the log because a prompt that arrives short is otherwise invisible:
# the run still starts, the model still answers, and the only trace is work that quietly skipped a
# rule nobody can prove it was told. Compare it against the template if a run looks lobotomised.
$agentCmd = Get-AgentWorkerCommand -Provider $AgentProvider -Model $phaseModel -Prompt $prompt `
    -WorkDir $workDir -ToolSetup $toolSetup -ReasoningEffort $WorkerReasoningEffort
$agentArgs = $agentCmd.Args
# A discovery run has no shell and no editor where the provider can say so (Get-DiscoveryToolArgs).
if ($isDiscovery) { $agentArgs += @(Get-DiscoveryToolArgs -Provider $AgentProvider.Key -Skill $skill) }
Write-Log "  Prompt: $($prompt.Length) chars on stdin"

# Where this run's own work will show: each writable repo's worktree, the ref its diff is read
# against, and the commit it starts from - taken now, after the start rebase, so the commits a
# rebase replays are never counted as the run's. Prep is everything up to here: the claim, the
# worktree, the start rebase, the prompt.
$runPlaces = @()
if ($repoDir) {
    if ($multiRepo -and $workMembers) {
        $runPlaces = @($workMembers | Where-Object { -not $_.readOnly } | ForEach-Object {
            $ref = Resolve-BaseRef -RepoDir $_.path -BaseBranch $_.baseBranch -MergeLocally $mergeLocally
            @{ path = $_.path; dir = $_.dir; baseRef = $(if ($ref) { $ref } else { $_.baseBranch }) }
        })
    }
    else { $runPlaces = @(@{ path = $workDir; dir = $null; baseRef = $baseRefNow }) }
    foreach ($p in $runPlaces) { $p.startHead = "$(git -C $p.path rev-parse --verify --quiet HEAD 2>$null)".Trim() }
}
$runDetail.prepSeconds = [math]::Round($cycleTimer.Elapsed.TotalSeconds, 1)

# Up to two launches, and only ever for one reason: a required MCP server that did not come up.
#
# The failure this exists for is transient and silent. On 2026-08-25 a QA run was handed a config
# naming Playwright, logged that it had one, and started 22 seconds slower than its neighbours -
# the CLI waiting out the startup budget on a stdio server that never handshook. The session ran
# anyway with no browser, and four minutes later the model blocked the ticket over it. The same
# config connected all three servers on the next try.
#
# So the check runs where it is cheap. session_start arrives before the model's first token, which
# means a relaunch here throws away a process start and nothing else - no thinking, no tool calls,
# no tokens. Two attempts, because the point is to ride out a stall, not to grind on a config that
# is genuinely wrong; a server still missing on the second try is a real fault and is reported as
# one rather than handed to a model that will spend a full run rediscovering it.
$mcpAttempt  = 0
$mcpRelaunch = $false
$mcpMissing  = $null
$mcpHardFail = $null

Push-Location $workDir
try {
  while ($true) {
    $mcpAttempt++
    $mcpRelaunch = $false
    Update-AgentActivity -ActivityFile $activityFile
    $agentCmd.Stdin | & $agentCmd.Exe @agentArgs 2>&1 | ForEach-Object {
        Update-AgentActivity -ActivityFile $activityFile
        if ($resultReceived -or $mcpRelaunch) { return }
        $line = $_.ToString().TrimEnd()
        if (-not $line) { return }
        try {
            $event = $line | ConvertFrom-Json -ErrorAction Stop
            # Everything below this line is provider-agnostic: the adapter has already turned one
            # line of whichever CLI's stream into zero or more canonical events.
            $canonical = ConvertFrom-AgentEvent -Provider $AgentProvider -Event $event -State $streamState
            foreach ($e in $canonical) {
                switch ($e.Kind) {
                    "session_start" {
                        # Every server's status goes in the log whether or not anything is wrong.
                        # The line that says what a run actually HAS is worth more than the line
                        # that says what it was offered, and it is what makes "did this run have a
                        # browser?" answerable afterwards instead of inferable.
                        # Startup runs from the end of prep to the session the run went on with, so a
                        # relaunch over a missing server is counted in it rather than lost.
                        if ($e.SessionId)  { $runDetail.sessionId  = "$($e.SessionId)" }
                        if ($e.CliVersion) { $runDetail.cliVersion = "$($e.CliVersion)" }
                        $runDetail.startupSeconds = [math]::Round($cycleTimer.Elapsed.TotalSeconds - $runDetail.prepSeconds, 1)
                        $status = $e.ServerStatus
                        $withTools = $e.ServersWithTools
                        $shown = (($status.Keys | Sort-Object | ForEach-Object { "$_=$($status[$_])" }) -join ', ')
                        # A server the CLI never mentions is as absent as one that failed - it is
                        # named 'absent' rather than left blank so the log says which of the two.
                        #
                        # And 'connected' is not the same claim as 'usable'. A server can complete
                        # its handshake and still hand the session no tools, which is the shape the
                        # 2026-09-08 protocol regression took: `tickets` connected, none of its 21
                        # tools registered, and the run had no way to record a single thing it did.
                        # Only required servers are held to this - an optional one contributing
                        # nothing is a degraded run, not a failed launch.
                        $bad = @()
                        foreach ($name in $requiredServers) {
                            $st = if ($status.ContainsKey($name)) { $status[$name] } else { 'absent' }
                            if ($st -ne 'connected') { $bad += "$name ($st)" }
                            elseif ($withTools -and -not $withTools.ContainsKey($name)) { $bad += "$name (connected, no tools)" }
                        }
                        if ($bad.Count -eq 0) {
                            Write-Log "  MCP servers: $shown"
                        }
                        else {
                            $mcpMissing = ($bad -join ', ')
                            Write-Log "  MCP servers: $shown - REQUIRED not usable: $mcpMissing"
                            # Set the flag BEFORE the kill: the guard at the top of this block is
                            # what stops the dying session's remaining lines from being logged as
                            # if this run had said them.
                            $mcpRelaunch = $true
                            Stop-DescendantAgent -RootPid $PID -Pattern $AgentProvider.ProcessPattern
                        }
                    }
                    "tool_use" {
                        $toolName = $e.ToolName
                        $toolDetail = $e.Detail
                        $runLogLines += "> Tool: $toolName $toolDetail"
                        if ($e.Id) { $toolCalls[$e.Id] = @{ Tool = "$toolName"; Detail = "$toolDetail"; At = [DateTime]::UtcNow } }
                        if ($toolName -eq 'Read' -and $e.Path -and $memoryDir) {
                            $noteKey = Get-NoteKeyFromPath -Path $e.Path -MemoryDir $memoryDir
                            if ($noteKey) { [void]$notesOpened.Add($noteKey) }
                        }

                        # The feed is a human-readable story of the ticket's progress, so we only
                        # surface ticket mutations (phase moves, work/QA items, comments). Everything
                        # else - read-only exploration AND raw file edits - stays in the local run
                        # log for debugging but off the feed.
                        $isTicketMutation = $false
                        if ($toolName -like "mcp__tickets__*") {
                            $readOnly = @(
                                "mcp__tickets__get_ticket", "mcp__tickets__list_actionable_tickets",
                                "mcp__tickets__list_projects", "mcp__tickets__get_issue_context",
                                # Announcing which item it is about to work is not progress on the
                                # ticket - the matching set_work_item_done / set_qa_status is.
                                # Counting both would double every implement and QA run's change
                                # count and put a second row on the feed for every item, saying
                                # nothing the outcome row won't.
                                "mcp__tickets__start_work_item", "mcp__tickets__start_qa_item")
                            if ($toolName -notin $readOnly) { $mutations++; $isTicketMutation = $true }
                        }

                        if ($isTicketMutation) {
                            Write-Log "  > Tool: $toolName $toolDetail"
                            Send-DashboardEvent -Type "tool_call" -ToolName $toolName -Text $toolDetail -TicketId $ticketId -Project $projectKey
                        }
                        else {
                            Write-Log "  . $toolName $toolDetail"   # not shown in feed: local log only
                        }
                    }
                    "context" {
                        if ($null -eq $peakContextTokens -or $e.Tokens -gt $peakContextTokens) { $peakContextTokens = [int]$e.Tokens }
                    }
                    "compaction" {
                        $compactions = 1 + [int]$compactions
                        Write-Log ("  ! Context compacted ({0} so far){1}" -f $compactions,
                            $(if ($null -ne $e.PreTokens) { (" at {0:N0} tokens" -f [long]$e.PreTokens) } else { '' }))
                    }
                    "tool_result" {
                        $call = $toolCalls[$e.ToolUseId]
                        $toolResults.Add([pscustomobject]@{
                            tool   = if ($call) { $call.Tool } else { '(unknown)' }
                            detail = if ($call) { $call.Detail } else { '' }
                            chars  = [int]$e.Chars
                            images = [int]$e.Images
                            # From the call's line to its result's: how long the agent waited on it.
                            seconds = if ($call -and $call.At) { ([DateTime]::UtcNow - $call.At).TotalSeconds } else { $null }
                        })
                    }
                    "text" {
                        $e.Text -split "`n" | ForEach-Object {
                            $t = $_.TrimEnd()
                            if ($t) {
                                Write-Log "  | $t"
                                $runLogLines += $t
                                Send-DashboardEvent -Type "text_output" -Text $t -TicketId $ticketId -Project $projectKey
                            }
                        }
                    }
                    "thinking" {
                        # The model's reasoning - surfaced as its own quiet event so the feed
                        # reads like a session transcript, not just a list of actions.
                        $th = ($e.Text -replace "`r", "").Trim()
                        if ($th) {
                            Write-Log "  ~ (thinking) $($th.Substring(0, [Math]::Min(80, $th.Length)))"
                            Send-DashboardEvent -Type "thinking" -Text $th -TicketId $ticketId -Project $projectKey
                        }
                    }
                    "result" {
                        # The closing event carries the run's own accounting - duration, turns and
                        # token usage. Any of these may be null: not every provider reports every
                        # number, and a figure we were not given is left unknown rather than
                        # invented as a zero that would read as "this run was free".
                        # (Assignments inside ForEach-Object land in the enclosing scope, which is
                        # what $resultReceived and $mutations already rely on.)
                        if ($null -ne $e.DurationMs) { $apiDurationSeconds = [math]::Round(([double]$e.DurationMs) / 1000, 1) }
                        if ($null -ne $e.NumTurns)          { $numTurns          = [int]$e.NumTurns }
                        if ($null -ne $e.IsError)           { $resultIsError     = [bool]$e.IsError }
                        if ($null -ne $e.InputTokens)       { $inputTokens       = [int]$e.InputTokens }
                        if ($null -ne $e.OutputTokens)      { $outputTokens      = [int]$e.OutputTokens }
                        if ($null -ne $e.CacheReadTokens)   { $cacheReadTokens   = [int]$e.CacheReadTokens }
                        if ($null -ne $e.CacheCreateTokens) { $cacheCreateTokens = [int]$e.CacheCreateTokens }
                        if ($null -ne $e.ContextWindow)     { $contextWindow     = [int]$e.ContextWindow }

                        if ($e.Text) {
                            $e.Text -split "`n" | ForEach-Object {
                                $t = $_.TrimEnd()
                                if ($t) { Write-Log "  | $t"; $summaryLines += $t }
                            }
                            Send-DashboardEvent -Type "summary" -Text ($summaryLines -join "`n") -TicketId $ticketId -Project $projectKey
                        }
                        $resultReceived = $true
                        Stop-DescendantAgent -RootPid $PID -Pattern $AgentProvider.ProcessPattern
                    }
                }
            }
        }
        catch {
            Write-Log "  | $line"
            # What the CLI said outside its stream (stderr): kept for the checks after the run, which
            # need it when the CLI dies before it can send a result - a login that cannot sign in.
            if ($rawLines.Count -lt 40) { $rawLines += $line }
        }
    }
    if (-not $mcpRelaunch) { break }
    if ($mcpAttempt -ge 2) {
        $mcpHardFail = $mcpMissing
        break
    }
    Write-Log "  Relaunching the agent - attempt $($mcpAttempt + 1) of 2."
  }
}
finally { Pop-Location }

# Tear down the watchdog. If no result came back, the worker either crashed or was ended by the
# watchdog - record it on the ticket so it's visible; the attempt cap handles repeat offenders.
$workerTimer.Stop()
$watchdogFired = Receive-AgentWatchdog -Job $watchdog -ActivityFile $activityFile

# The agent's part ends here; everything after it is the hand-off. Its commits are counted now,
# before the nets below commit what it forgot or squash what it made.
$agentEndSeconds = $cycleTimer.Elapsed.TotalSeconds
if ($runPlaces.Count -gt 0) {
    $commits = 0; $counted = $false
    foreach ($p in $runPlaces) {
        if (-not $p.startHead) { continue }
        $n = "$(git -C $p.path rev-list --count "$($p.startHead)..HEAD" 2>$null)".Trim()
        if ($LASTEXITCODE -eq 0 -and $n -match '^\d+$') { $commits += [int]$n; $counted = $true }
    }
    if ($counted) { $runDetail.runCommits = $commits }
    # Where those commits are and what they touched - read now, before the squash below rewrites them.
    $own = Get-RunCommitRange -Places $runPlaces
    if ($own) {
        $runDetail.commitRanges = @($own.ranges)
        if ($own.files.Count -gt 0) { $runDetail.runFiles = @($own.files) }
    }
}

# Refused by the account's usage limit rather than failed - see Get-UsageLimitReset. Only an errored
# or near-silent run qualifies: a real run's summary can quote the phrase (a ticket about rate
# limits, say) and must not park the fleet for it.
$limitReset = $null
if ($resultIsError -or $summaryLines.Count -le 3) {
    $limitReset = Get-UsageLimitReset -Text ($summaryLines -join "`n")
}
if ($limitReset) {
    $limitText = ($summaryLines | Where-Object { $_ -match "(?i)hit your" } | Select-Object -First 1)
    $limitProvider = $AgentProvider.Key
    Write-Log "  USAGE LIMIT ($limitProvider): '$limitText' - nothing that runs on $limitProvider is claimed until $($limitReset.ToString('yyyy-MM-dd HH:mm')); this run does not count toward the attempt cap."
    try { Set-UsageLimitPause -Provider $limitProvider -ResetsAt $limitReset -Text $limitText -TicketId ([int]$ticketId) }
    catch { Write-Log "  Could not record the usage limit: $($_.Exception.Message)" }
    Send-AttemptRefund -TicketId $ticketId -Reason "the $limitProvider account's usage limit refused it ($limitText). Its phases resume after $($limitReset.ToString('yyyy-MM-dd HH:mm'))."
    Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error "Usage limit ($limitProvider) - paused until $($limitReset.ToString('HH:mm'))"
}

# Refused because this machine's Claude login cannot sign in - not a run that failed either. Read as
# one, it cost every ticket a worker host was given three runs of thirty seconds each and then a
# block, for a whole morning, while the host went on telling the board it could spend that account.
# So: mark the login dead on this machine (Set-ClaudeLoginDead), which the next check-in reports by
# leaving it out, give the attempt back, and put signing it in again on the owner's to-do list. A
# run the board chose the account for needs nothing more - the board chooses another, or says why
# the run waits. Otherwise this machine would only pick the same login again, so Claude is paused
# here as for a usage limit, until the mark lapses. Same guard as the limit: an errored or
# near-silent run only.
$authFailed = $false
if (-not $limitReset -and $AgentProvider.Key -eq 'claude' -and ($resultIsError -or $summaryLines.Count -le 3)) {
    $authFailed = Test-ClaudeAuthFailure -Text ((@($summaryLines) + @($rawLines)) -join "`n")
}
if ($authFailed) {
    $authText = (@($summaryLines) + @($rawLines) | Where-Object { Test-ClaudeAuthFailure -Text $_ } | Select-Object -First 1)
    if ("$authText".Length -gt 300) { $authText = "$authText".Substring(0, 300) }
    $loginDir = "$env:CLAUDE_CONFIG_DIR"
    $boardChose = [bool]($claudeChoice -and $claudeChoice.gated)
    $machine = if ($runHost) { $runHost } else { [Environment]::MachineName }
    $accountName = if ($boardChose -and "$($claudeChoice.account)") { "$($claudeChoice.account)" }
                   elseif ("$(Get-Global 'claudeAccount')".Trim()) { "$(Get-Global 'claudeAccount')".Trim() }
                   else { 'Default' }
    $who = Read-ClaudeIdentity -Path (Get-ClaudeProfilePath -ConfigDir $loginDir)
    $signedInAs = if ($who -and $who.email) { " ($($who.email))" } else { '' }
    $deadUntil = (Get-Date).AddMinutes(60)
    Write-Log "  CLAUDE LOGIN DEAD: '$authText' - the $accountName login on $machine is marked signed out until it is signed in again (or $($deadUntil.ToString('HH:mm'))); this run does not count toward the attempt cap."
    try { Set-ClaudeLoginDead -ConfigDir $loginDir -Until $deadUntil -Text $authText -TicketId ([int]$ticketId) }
    catch { Write-Log "  Could not mark the login: $($_.Exception.Message)" }
    if (-not $boardChose) {
        try { Set-UsageLimitPause -Provider 'claude' -ResetsAt $deadUntil -Text "The Claude login could not sign in: $authText" -TicketId ([int]$ticketId) }
        catch { Write-Log "  Could not pause Claude: $($_.Exception.Message)" }
    }
    Send-AttemptRefund -TicketId $ticketId -Reason "the $accountName Claude login on $machine could not sign in ($authText). It is marked signed out there until it is signed in again."
    Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error "Claude login $accountName on $machine cannot sign in"
    Send-TicketComment -TicketId $ticketId -Body "This run never started: the $accountName Claude login on $machine could not sign in (``$authText``). Nothing about the ticket is wrong, and the attempt was given back. The login is marked signed out on $machine, so it is not used there again until it is signed in; signing it in is on the owner's to-do list."
    if ($DashboardUrl) {
        $suffix = (Split-Path -Leaf (Get-ClaudeDeadLoginFile -ConfigDir $loginDir)) -replace '^claude-login-dead-|\.json$', ''
        $todo = @{
            ticketId = [int]$ticketId; kind = 'account'; by = 'worker'
            key = "claude-login:$($machine.ToLowerInvariant()):$suffix"
            title = "Sign Claude back in on $machine (the $accountName account)"
            body = "Runs on $machine fail before they start: its $accountName Claude login$signedInAs cannot sign in (``$authText``). " +
                   "Until it is signed in again the board does not use that login on $machine, so its work waits or goes elsewhere. " +
                   "On $machine, sign the CLI in to that login: ``claude /login``" +
                   $(if ($loginDir) { " with CLAUDE_CONFIG_DIR set to ``$loginDir``" } else { ' (the CLI''s own login)' }) +
                   ", or use Sign in beside the account in Whetstone's Settings when $machine is the board host. " +
                   "Done when ``claude -p `"say ok`"`` answers under that login; the next run there picks it up by itself."
        } | ConvertTo-Json -Compress
        try {
            $reply = Invoke-RestMethod -Uri "$DashboardUrl/api/owner-todos" -Method Post -ContentType $JsonContentType `
                -Body (ConvertTo-JsonBody $todo) -TimeoutSec 5
            Write-Log "  Owner to-do: $($reply.answer) $($reply.why)"
        }
        catch { Write-Log "  Could not put the sign-in on the owner's to-do list: $($_.Exception.Message)" }
    }
}

if ($mcpHardFail) {
    # Nothing ran, so there is nothing to report about the work - the ticket is parked on the
    # environment instead. Said here rather than left to the model on purpose: the model would
    # reach the same conclusion, but only after a full run's worth of reading the code it cannot
    # test, and it can only guess at WHY the server is missing. This knows.
    $detail = "This run was launched without the MCP tools it needs: $mcpHardFail. The heartbeat writes each run its own MCP config and checks the session's opening event against it - both that each required server connected AND that it actually contributed tools, because a server can do the first without the second. These failed that check on two consecutive launches, so no work was attempted and the branch is untouched. This is an environment fault on the machine running the fleet, not a problem with the ticket - unblock it once the server is serving its tools again, and nothing about the branch needs to change first."
    Write-Log "  BLOCKING #${ticketId}: required MCP server(s) never usable over 2 attempts: $mcpHardFail"
    Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error "Required MCP server(s) not usable: $mcpHardFail"
    Send-TicketComment -TicketId $ticketId -Body $detail
    Block-Ticket -TicketId $ticketId -Reason $detail
}
elseif (-not $resultReceived -and $watchdogFired -and $watchdogFired.Reason -eq 'stall') {
    $elapsedMin = [math]::Round($workerTimer.Elapsed.TotalMinutes, 1)
    $quietMin = $watchdogFired.Minutes
    Write-Log "  WORKER stalled: no output from the agent for ${quietMin}min (stall limit ${WorkerStallMinutes}min, elapsed ${elapsedMin}min) - terminated with everything it started."
    Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error "Worker stalled: silent for ${quietMin}min (elapsed ${elapsedMin}min)"
    Send-TicketComment -TicketId $ticketId -Body "Heartbeat worker went silent for $quietMin min - no output from the agent at all, which usually means one tool call (a command, a test run) never returned - and was terminated with everything it had started, after $elapsedMin min in all (stall limit $WorkerStallMinutes min). Ticket left in ${phase}; the next run resumes it, and the dashboard blocks it after repeated no-progress attempts. If one command legitimately runs longer than that, raise heartbeatWorkerStallMinutes."
}
elseif (-not $resultReceived) {
    $elapsedMin = [math]::Round($workerTimer.Elapsed.TotalMinutes, 1)
    Write-Log "  WORKER did not complete (elapsed ${elapsedMin}min, timeout ${WorkerTimeoutMinutes}min) - terminated."
    Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error "Worker did not complete (elapsed ${elapsedMin}min, timeout ${WorkerTimeoutMinutes}min)"
    Send-TicketComment -TicketId $ticketId -Body "Heartbeat worker did not finish this run (elapsed ${elapsedMin} min, timeout ${WorkerTimeoutMinutes} min) and was terminated. Ticket left in ${phase}; the dashboard blocks it after repeated no-progress attempts."
}

# Speculate's install, which ran beside the agent. Waited for here, however the run ended, so the
# worker never exits with it still writing - and before the leftover check, which must not see a
# half-written tree. A failure is not this run's to report: the marker stays, and the next phase
# sets the worktree up again in the foreground, blocking the ticket with the output if it fails there.
if ($setupJob) { $null = Wait-BackgroundSetup -Job $setupJob }

# Whatever the agent left running in its worktree - a background test suite, a dev server - outlives
# it, owned by nobody. A suite left so held a project's one-suite lock for forty minutes against the
# next run's (Stop-LeftoverProcesses says what counts). Only a worktree of the ticket's own: never the
# project's checkout or this folder, where a person's processes are.
if ($workDir -and $repoDir -and $workDir -ne $repoDir -and $workDir -ne $DataRoot -and $agentStartedAt) {
    try {
        $leftRunning = @(Stop-LeftoverProcesses -Folder $workDir -Since $agentStartedAt)
        if ($leftRunning.Count) {
            $what = ($leftRunning | Select-Object -First 6 | ForEach-Object { "$($_.ProcessId) $("$($_.CommandLine)".Substring(0, [Math]::Min(100, "$($_.CommandLine)".Length)))" }) -join '; '
            Write-Log "  Stopped $($leftRunning.Count) process(es) the $skill run left running in its worktree: $what"
        }
    }
    catch { Write-Log "  Could not look for processes left in the worktree: $($_.Exception.Message)" }
}
if ($waitMarker) { Remove-Item -LiteralPath $waitMarker -Force -ErrorAction SilentlyContinue }

# A review run must leave the branch EXACTLY as it found it, so none of the tidying below applies to
# one - and the leftover commit in particular would be actively destructive here. On every other
# track a dirty tree means a worker forgot to commit, and committing for it keeps the ticket moving.
# On this one the branch belongs to another developer: the same helper would write a commit onto a
# detached head off their work, from an agent that was told in three places not to change anything.
# So a dirty tree here is not a miss to paper over, it is the signal that the one rule of this phase
# was broken - reported on the ticket and left exactly where it is for a person to look at.
#
# On a workspace of several repos the root is not one, so each repo is asked - the one under review
# and every one beside it, which were there to be read just the same.
# The scout's product comes down again, whatever the run did.
if ($discoveryPrepared) {
    $teardownCmd = "$($Claim.project.discovery.teardown)".Trim()
    if ($teardownCmd) {
        Write-Log "  Taking the scout's product down: $teardownCmd"
        $down = Invoke-SetupCommand -Command $teardownCmd -WorkDir $workDir -TimeoutMinutes 5 -StallMinutes 5
        if ($down.code -ne 0) { Write-Log "  discovery.teardown exited $($down.code); the stack may still be up." }
    }
}
$readKind = if ($isDiscovery) { "discovery" } elseif ($isWalkthrough) { "walk-through" } else { "peer review" }
if ($repoDir -and $readsOnly) {
    $readPlaces = if ($multiRepo -and $workMembers) { @($workMembers | ForEach-Object { @{ dir = $_.dir; path = $_.path } }) }
                  else { @(@{ dir = ''; path = $workDir }) }
    foreach ($place in $readPlaces) {
        $dirty = @(Get-ReadTreeChanges -Path $place.path -Restore)
        if ($dirty.Count -eq 0) { continue }
        $names = ($dirty | Select-Object -First 10 | ForEach-Object { "- $($_.Trim())" }) -join "`n"
        $inRepo = if ($place.dir) { " in ``$($place.dir)``" } else { "" }
        Write-Log "  WARNING: $readKind run left $($dirty.Count) modified file(s)$inRepo in a worktree it was only supposed to read."
        Send-TicketComment -TicketId $ticketId -Body "This $readKind run modified $($dirty.Count) file(s)$inRepo in its worktree. It should not have: this phase reads only. Nothing was committed and nothing was pushed - the changes are still sitting in the worktree at ``$($place.path)`` for you to look at and discard.`n`n$names"
        Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error "A $readKind run left $($dirty.Count) modified file(s)$inRepo in its worktree"
    }
}
# The safety nets every cycle runs on what it leaves behind, for one repo: the leftover commit, and
# on refine the squash and the hand-off rebase. A project of one runs them once, on its worktree,
# and reads exactly as it always has; a project of several runs them for each writable repo, each
# comment and log line naming the repo it is about, and squashes and rebases only the repos the
# ticket touched (Get-TouchedMembers). The parameters take the names of the script variables the
# steps were written against, so on a project of one they are those very values.
function Invoke-HandOffNets {
    param([string]$WorkDir, [string]$RepoDir, [string]$EffectiveBase, [string]$Label = '', $Member = $null)
    $in = if ($Label) { "``$Label``: " } else { '' }

    # A catch-up that settled every conflict and stopped one command short: its merge is committed
    # as a merge, before the leftover net would keep and abort it as a stopped operation.
    if ($catchUpFrom) {
        $done = Complete-CatchUpMerge -WorkDir $workDir
        if ($done -and $done.ok) {
            Write-Log "  ${in}WARNING: $skill left its catch-up merge resolved but uncommitted - committed as $($done.sha)."
            Send-TicketComment -TicketId $ticketId -Body "${in}The $skill phase resolved the merge of ``$catchUpFrom`` and staged every file, but did not commit it. The heartbeat committed it as the merge it is ($($done.sha)), with git's own merge message."
        }
    }

    $leftovers = Save-WorkerLeftovers -WorkDir $workDir -TicketId $ticketId -Title $title `
        -IssueRef "$($Claim.issueCommitRef)" -Skill $skill
    if ($leftovers -and $leftovers.stopped) {
        $st = $leftovers.stopped
        Write-Log "  ${in}WARNING: $skill left a $($st.kind) stopped - kept as $($st.ref) and aborted; '$($st.branch)' is at $($st.head)."
        $where = if ($onHost) { " on worker host ``$runHost``" } else { '' }
        Send-TicketComment -TicketId $ticketId -Body "${in}The $skill phase ended with a ``git $($st.kind)`` stopped on its conflicts, so nothing was committed and nothing it had got to is on the branch. $(Format-StoppedGitOperation -Stopped $st -Where $where)"
    }
    elseif ($leftovers -and $leftovers.ok) {
        Write-Log "  ${in}WARNING: $skill left $($leftovers.files) file(s) uncommitted - committed as $($leftovers.sha) on '$($leftovers.branch)'."
        Send-TicketComment -TicketId $ticketId -Body "${in}The $skill phase finished without committing its work. The heartbeat committed the $($leftovers.files) leftover file(s) to '$($leftovers.branch)' as $($leftovers.sha) so the next phase can run. Worth a look: this is one catch-all commit, not the atomic per-work-item commits the skill asks for."
    }
    elseif ($leftovers -and $leftovers.reason) {
        Write-Log "  ${in}WARNING: $($leftovers.reason)."
        Send-TicketComment -TicketId $ticketId -Body "${in}The $skill phase ended with its worktree in a state the heartbeat could not tidy: $($leftovers.reason). Nothing was committed. The next phase undoes it before it starts, or blocks and says why."
    }
    elseif ($leftovers) {
        Write-Log "  ${in}WARNING: $skill left $($leftovers.files) file(s) uncommitted and the safety-net commit FAILED."
        Send-TicketComment -TicketId $ticketId -Body "${in}The $skill phase left $($leftovers.files) file(s) uncommitted on '$($leftovers.branch)' and the heartbeat could not commit them automatically. The next phase will block on branch setup until this is sorted out by hand."
    }

    # A catch-up is neither squashed nor rebased: its work is a merge commit, and both would make it
    # a plain one. At refinement's hand-off the branch is asked instead whether it has that shape and
    # still merges with its slice; a branch that does not goes back to implementation, which is the
    # phase that can make the merge again.
    if ($catchUpFrom) {
        if ($skill -ne 'refine') { return }
        if ($onHost) {
            $resync = Sync-BoardRefs -RepoDir $repoDir -BaseBranch $effectiveBase -MirrorSlices:$mirrorSlices
            if (-not $resync.ok) { Write-Log "  ${in}Could not refresh the board host's branches before the catch-up check: $($resync.reason)." }
        }
        $baseRef = Resolve-BaseRef -RepoDir $workDir -BaseBranch $effectiveBase -MergeLocally $mergeLocally
        if (-not $baseRef) { $baseRef = $effectiveBase }
        $shape = Test-CatchUpBranch -WorkDir $workDir -From $catchUpFrom -BaseRef $baseRef
        $why = $null
        if (-not $shape.holdsFrom) {
            $why = "The branch does not hold ``$catchUpFrom`` by a merge: it has nothing of it that ``$baseRef`` lacks. The work of this ticket is ``git merge --no-ff $catchUpFrom``, resolved and committed as a merge."
        }
        elseif (-not $shape.keepsSlice) {
            $why = "The branch no longer stands on ``$baseRef``'s own commits - it meets the slice only where the slice met ``$catchUpFrom``, which is what a rebase onto ``$catchUpFrom`` leaves. Reset it to the slice and make the merge again: ``git merge --no-ff $catchUpFrom``, never a rebase."
        }
        elseif ($shape.conflicts.Count -gt 0) {
            $files = ($shape.conflicts | ForEach-Object { "- $_" }) -join "`n"
            $why = "``$baseRef`` has moved by $($shape.behind) commit(s) since, and the branch no longer merges with it. Merge it in - ``git merge --no-ff $baseRef``, never a rebase - and resolve:`n`n$files"
        }
        elseif ($shape.behind -gt 0) {
            Write-Log "  ${in}Catch-up is $($shape.behind) behind $baseRef and merges cleanly - the steward merges the slice in before its merge."
        }
        if ($why) {
            $current = Get-TicketPhase -TicketId $ticketId
            if ($current -eq 'NeedsReview') {
                Write-Log "  ${in}Catch-up is not ready to merge - sending back to implementation."
                Send-TicketComment -TicketId $ticketId -Body "${in}This catch-up is going back for another implementation pass rather than to review. $why"
                Set-TicketPhase -TicketId $ticketId -Phase "NeedsImplementation" -Reason "The catch-up's branch is not a merge that is ready to land." | Out-Null
                $script:handOffSentBack = $true
            }
            else {
                Write-Log "  ${in}Catch-up is not ready to merge; ticket is already in $current - leaving it there."
                Send-TicketComment -TicketId $ticketId -Body "${in}Refinement had already sent this catch-up on to $current, so it stays there. For that pass: $why"
            }
        }
        return
    }

    # Under PR review the shape is different and so are both nets below: the reviewed commits stay,
    # the round is one commit on top (implementation makes it, refinement checks it), and nothing
    # is rebased - the branch is only asked whether it still merges, and a conflict is said and
    # left for the owner, because resolving it means rewriting what the reviewer read. A repo the
    # reviewer never saw (one this round touches for the first time) is squashed and rebased as usual.
    $seen = Get-ReviewedSha -ReviewedOn $reviewedOn -Dir $(if ($Member) { "$($Member.dir)" } else { '' })
    if ($seen) {
        if ($skill -in @('implement', 'refine')) {
            $round = Compress-ReviewRound -WorkDir $workDir -ReviewedSha $seen -Title $title `
                -IssueRef "$($Claim.issueCommitRef)" -BaseBranch $effectiveBase -MergeLocally $mergeLocally
            if ($round -and $round.ok) {
                $how = if ($round.rewroteReviewed) {
                    "It had written into the commit the reviewer saw ($($round.reviewed)) instead of on top of it, so the heartbeat put that commit back and made this round's changes one commit on top"
                } else {
                    "It left this round as $($round.from) commits on top of the commit the reviewer saw ($($round.reviewed)), so the heartbeat folded them into one"
                }
                $msg = if ($round.machineMessage) { " The heartbeat wrote its message, which names no change - rewrite it in the repo's own style before pushing." } else { " The round's first commit message was kept." }
                Write-Log "  ${in}WARNING: under PR review, $skill did not leave one round commit - reshaped to $($round.sha) on '$($round.branch)'."
                Send-TicketComment -TicketId $ticketId -Body "${in}This ticket is under PR review. $how ($($round.sha)), with the tree exactly as the $skill run left it.$msg"
            }
            elseif ($round) {
                Write-Log "  ${in}WARNING: under PR review, could not keep the branch to the reviewed commits plus one: $($round.reason)."
                Send-TicketComment -TicketId $ticketId -Body "${in}This ticket is under PR review, and its branch is not the reviewed commits plus one commit for this round. The heartbeat left it exactly as it is: $($round.reason)."
            }
        }
        if ($skill -eq 'refine') {
            if ($onHost) {
                $resync = Sync-BoardRefs -RepoDir $repoDir -BaseBranch $effectiveBase -MirrorSlices:$mirrorSlices
                if (-not $resync.ok) { Write-Log "  ${in}Could not refresh the board host's base before the merge check: $($resync.reason)." }
            }
            $merges = Test-ReviewBranchMerges -WorkDir $workDir -BaseBranch $effectiveBase -RepoDir $repoDir -MergeLocally $mergeLocally
            if ($merges -and $merges.conflicts.Count -gt 0) {
                $files = ($merges.conflicts | ForEach-Object { "- $_" }) -join "`n"
                Write-Log "  ${in}Under PR review and $($merges.behind) behind $($merges.base), and it conflicts ($($merges.conflicts.Count) file(s)) - not rebased; left for the owner."
                Send-TicketComment -TicketId $ticketId -Body "${in}This branch is $($merges.behind) commit(s) behind $($merges.base) and no longer merges cleanly with it. It is under PR review, so the heartbeat did not rebase it: that would rewrite the commits the reviewer read. How to settle it is yours to decide - a merge of the base into the branch keeps the reviewed commits, a rebase and force push replaces them (take the ticket out of review on its drawer first). Conflicting files:`n`n$files"
            }
            elseif ($merges -and $merges.behind -gt 0) {
                Write-Log "  ${in}Under PR review: $($merges.behind) behind $($merges.base), merges cleanly - not rebased."
            }
        }
        return
    }

    # One ticket, one commit. Refinement owns tidying the history and writing a good message;
    # this only fires when it did not, and says so on the ticket because a machine-written
    # message is exactly the thing a human should look at. On a project of several repos, one
    # commit per repo the ticket touched - a repo it left alone has nothing to squash or rebase.
    if ($skill -eq 'refine' -and (-not $Member -or @(Get-TouchedMembers -Members @($Member) -MergeLocally $mergeLocally).Count -gt 0)) {
        $squash = Compress-TicketCommits -WorkDir $workDir -TicketId $ticketId -Title $title `
            -IssueRef "$($Claim.issueCommitRef)" -BaseBranch $effectiveBase `
            -Summary "$($Claim.ticket.implementationSummary)" -MergeLocally $mergeLocally
        if ($squash -and $squash.ok) {
            Write-Log "  ${in}WARNING: refine left $($squash.from) commits - squashed into $($squash.sha) on '$($squash.branch)'."
            Send-TicketComment -TicketId $ticketId -Body "${in}Refinement finished without tidying the branch history, so the heartbeat squashed its $($squash.from) commits into one ($($squash.sha)), using this ticket's implementation summary as the commit body. Worth reading before this is merged - a summary written for the ticket is not always the right description for the repo's history."
        }
        elseif ($squash) {
            # Reaching here means the branch has more than one commit AND the net could not
            # collapse them - the invariant is broken and nobody downstream knows. A log line is
            # not where that belongs; the last time this went quiet it went quiet for weeks.
            Write-Log "  ${in}WARNING: refine left more than one commit and the heartbeat could not squash: $($squash.reason)."
            Send-TicketComment -TicketId $ticketId -Body "${in}This branch still has more than one commit after refinement, and the heartbeat could not collapse them automatically: $($squash.reason). Squash it by hand before merging - this pipeline's rule is one ticket, one commit."
        }

        # Last thing before the ticket goes to a human: make sure what they are about to merge
        # actually merges. Deliberately AFTER the squash - rebasing one commit is one patch, and
        # the conflicts it reports are the real ones rather than per-commit noise from the
        # intermediate states squashing has already thrown away. On a worker host the mirrored
        # base is refreshed first, so the rebase sees what was merged on the board host meanwhile.
        if ($onHost) {
            $resync = Sync-BoardRefs -RepoDir $repoDir -BaseBranch $effectiveBase -MirrorSlices:$mirrorSlices
            if (-not $resync.ok) { Write-Log "  ${in}Could not refresh the board host's base before the rebase: $($resync.reason) - rebasing onto the base as of the start of the run." }
        }
        $rebase = Update-BranchFromBase -WorkDir $workDir -BaseBranch $effectiveBase -RepoDir $repoDir `
            -MergeLocally $mergeLocally -Resolver (Get-RebaseResolver -ProjectDir $projectDataDir)
        if ($rebase) {
            # The ref it measured against, when it got far enough to pick one.
            $baseName = if ($rebase.base) { $rebase.base } else { $effectiveBase }
            if ($rebase.ok -and $rebase.rebased) {
                Write-Log "  ${in}Rebased '$($rebase.branch)' onto $baseName ($($rebase.behind) commit(s) behind) -> $($rebase.sha)."
                $how = if (@($rebase.resolved).Count -gt 0) {
                    "It conflicted only in $(@($rebase.resolved) -join ', '), which the project's rebase resolver settled: $(@($rebase.resolverSaid) -join ' ')"
                } else { "It replayed cleanly." }
                $rebaseSaid = "${in}This branch was $($rebase.behind) commit(s) behind $baseName, so the heartbeat rebased it before hand-off. $how The branch is now $($rebase.sha), sitting directly on top of the current base."
                # A replay git calls clean still has to build (Invoke-RebaseRecheck). One repo only:
                # a project's checks are written for its one tree, and a workspace of several has none here.
                $recheck = if (-not $Member) {
                    Invoke-RebaseRecheck -WorkDir $workDir -Checks @($Claim.project.rebaseChecks) -Setup @($Claim.project.worktreeSetup) `
                        -BaseRef $baseName -MergeBase "$($rebase.mergeBase)"
                } else { $null }
                if (-not $recheck) {
                    Send-TicketComment -TicketId $ticketId -Body "$rebaseSaid What you review is what would merge."
                }
                elseif ($recheck.ok) {
                    Write-Log "  ${in}Re-checked after the rebase: $(@($recheck.ran) -join ', ') passed."
                    Send-TicketComment -TicketId $ticketId -Body "$rebaseSaid $(@($recheck.ran) -join ', ') passed on the rebased branch. What you review is what would merge."
                }
                elseif ($recheck.fault) {
                    Write-Log "  ${in}Could not re-check after the rebase: $($recheck.fault)."
                    Send-TicketComment -TicketId $ticketId -Body "$rebaseSaid It could not be re-checked there, so nothing is proved either way: $($recheck.fault). The merge's own checks run on it before it merges.$($recheck.tail)"
                }
                else {
                    # The base moved under this ticket and the two no longer build together. Like a
                    # conflict, it is found while there is still a phase that can fix it.
                    $current = Get-TicketPhase -TicketId $ticketId
                    $fails = "'$($recheck.failed)' fails on the rebased branch: something the base brought in no longer fits this ticket's change, though git replayed it cleanly."
                    if ($current -eq 'NeedsReview') {
                        Write-Log "  ${in}'$($recheck.failed)' fails after the rebase - sending back to implementation."
                        Send-TicketComment -TicketId $ticketId -Body "$rebaseSaid $fails It is going back for another implementation pass rather than to review; the branch stays rebased, so fix it on top of the current base.$($recheck.tail)"
                        Set-TicketPhase -TicketId $ticketId -Phase "NeedsImplementation" `
                            -Reason "'$($recheck.failed)' fails after rebasing onto $baseName." | Out-Null
                        $script:handOffSentBack = $true
                    }
                    else {
                        Write-Log "  ${in}'$($recheck.failed)' fails after the rebase; ticket is already in $current - leaving it there."
                        Send-TicketComment -TicketId $ticketId -Body "$rebaseSaid $fails Refinement had already sent this ticket on to $current, so it stays there; this is one more thing for that pass.$($recheck.tail)"
                    }
                }
            }
            elseif ($rebase.ok) {
                Write-Log "  ${in}Branch is already up to date with $baseName."
            }
            elseif ($rebase.conflicts) {
                # The branch cannot merge. Finding this now is the entire point: there is still a
                # phase that can fix it, whereas a conflict discovered at merge time lands on a
                # person long after the worker that wrote the code has gone.
                $files = if ($rebase.conflicts.Count -gt 0) { ($rebase.conflicts | ForEach-Object { "- $_" }) -join "`n" } else { "(git did not name the files)" }
                $undone = "The rebase was undone - the branch is exactly as refinement left it."

                # Refinement picks its own hand-off, and only the one to NeedsReview means "this
                # is finished". If it already sent the ticket back for more work, that work will
                # come round through refinement again and be rebased then; overriding its
                # decision here would just be a second opinion nobody asked for - and from
                # anywhere but NeedsReview the move is not even legal.
                $current = Get-TicketPhase -TicketId $ticketId
                if ($current -eq 'NeedsReview') {
                    Write-Log "  ${in}Branch conflicts with $baseName ($($rebase.conflicts.Count) file(s)) - sending back to implementation."
                    Send-TicketComment -TicketId $ticketId -Body "${in}This branch is $($rebase.behind) commit(s) behind $baseName and no longer merges cleanly, so it is going back for another implementation pass rather than to review. $undone Conflicting files:`n`n$files`n`nResolve these against the current base; the ticket returns through QA and refinement automatically."
                    Set-TicketPhase -TicketId $ticketId -Phase "NeedsImplementation" `
                        -Reason "Branch conflicts with $baseName and cannot be merged as it stands." | Out-Null
                    $script:handOffSentBack = $true
                }
                elseif ($script:handOffSentBack) {
                    # Another repo of this ticket conflicted first and already sent it back, this
                    # run - not refinement, which the message below would otherwise blame.
                    Write-Log "  ${in}Branch conflicts with $baseName ($($rebase.conflicts.Count) file(s)) as well."
                    Send-TicketComment -TicketId $ticketId -Body "${in}This branch is $($rebase.behind) commit(s) behind $baseName and no longer merges cleanly either. Another repo of this ticket already sent it back for implementation, so this is one more thing to resolve on that pass. $undone Conflicting files:`n`n$files"
                }
                else {
                    Write-Log "  ${in}Branch conflicts with $baseName ($($rebase.conflicts.Count) file(s)); ticket is already in $current - leaving it there."
                    Send-TicketComment -TicketId $ticketId -Body "${in}This branch is $($rebase.behind) commit(s) behind $baseName and no longer merges cleanly. Refinement had already sent this ticket on to $current, so it stays there - the next pass through refinement will rebase it again. $undone Conflicting files:`n`n$files"
                }
            }
            else {
                Write-Log "  ${in}Staleness check skipped: $($rebase.reason)."
                Send-TicketComment -TicketId $ticketId -Body "${in}The heartbeat could not check this branch against ${baseName}: $($rebase.reason). Rebase it by hand before merging, or expect to resolve whatever has landed on the base since."
            }
        }
    }
}

# Whether the ticket is under PR review now, not when it was claimed: classifying a send-back as
# found in PR review turns it on during this very run, and the nets below have to see that.
if ($repoDir -and -not $readsOnly) {
    $fresh = Get-TicketReviewedOn -TicketId $ticketId
    if ($fresh.ok -and $fresh.reviewedOn -ne $reviewedOn) {
        Write-Log "  Under PR review is now '$($fresh.reviewedOn)' (was '$reviewedOn' at the claim)."
        $reviewedOn = $fresh.reviewedOn
    }
}

# Every cycle must leave its worktree clean - the next phase refuses to start on a dirty tree.
# Commit anything the worker forgot, loudly, so the ticket keeps moving and the miss is visible
# on the ticket rather than showing up as a confusing workspace failure one phase later.
$script:handOffSentBack = $false
if ($repoDir -and -not $readsOnly) {
    if ($multiRepo) {
        foreach ($m in @($workMembers | Where-Object { -not $_.readOnly })) {
            Invoke-HandOffNets -WorkDir $m.path -RepoDir $m.hub -EffectiveBase $m.baseBranch -Label $m.dir -Member $m
        }
        # A read-only repo with changes in it is never committed - there is no branch of the
        # ticket's there to commit onto - and the next phase refuses to start on it. Said now, on
        # the run that made them, rather than a phase later as a workspace failure.
        foreach ($m in @(Get-ReadOnlyFaults -Members $workMembers)) {
            $dirty = @(git -C $m.path status --porcelain 2>$null | Where-Object { $_ })
            $names = ($dirty | Select-Object -First 10 | ForEach-Object { "- $($_.Trim())" }) -join "`n"
            Write-Log "  WARNING: $skill left $($dirty.Count) changed file(s) in the read-only repo $($m.dir)."
            Send-TicketComment -TicketId $ticketId -Body "This $skill run changed $($dirty.Count) file(s) in ``$($m.dir)``, which this project keeps read-only: it is in the workspace to be read, and nothing in it is ever delivered. Nothing was committed. The changes are still in ``$($m.path)`` for you to look at and discard; the next phase will not start until that repo is clean.`n`n$names"
            Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error "Run changed the read-only repo $($m.dir)"
        }
    }
    else { Invoke-HandOffNets -WorkDir $workDir -RepoDir $repoDir -EffectiveBase $effectiveBase }

    # Under PR review and back in front of the owner: say what is new for the reviewer, repo by
    # repo, and whether pushing it is the fast-forward a round is meant to be - the owner pushes
    # by hand, and a push that turned out to need a force would lose the reviewer's threads.
    if ($reviewedOn -and (Get-TicketPhase -TicketId $ticketId) -eq 'NeedsReview') {
        $places = if ($multiRepo) { @($workMembers | Where-Object { -not $_.readOnly } | ForEach-Object { @{ dir = "$($_.dir)"; path = $_.path } }) }
                  else { @(@{ dir = ''; path = $workDir }) }
        $parts = @()
        foreach ($p in $places) {
            $seen = Get-ReviewedSha -ReviewedOn $reviewedOn -Dir $p.dir
            if (-not $seen) { continue }
            $rep = Get-ReviewRoundReport -WorkDir $p.path -ReviewedSha $seen
            $at = if ($p.dir) { "``$($p.dir)``: " } else { '' }
            $short = if ($seen.Length -gt 7) { $seen.Substring(0, 7) } else { $seen }
            $list = if ($rep.commits.Count -gt 0) { ($rep.commits | ForEach-Object { "- ``$_``" }) -join "`n" } else { "- nothing new since $short" }
            $push = switch ($rep.push) {
                'fast-forward' { "Pushing ``$($rep.branch)`` is a fast-forward of origin's copy - a plain ``git push``, no force." }
                'up-to-date'   { "origin already has it." }
                'not-pushed'   { "origin has no copy of ``$($rep.branch)`` yet." }
                'diverged'     { "**Pushing this is NOT a fast-forward:** origin's ``$($rep.branch)`` is at $($rep.remote.Substring(0, [Math]::Min(7, $rep.remote.Length))), which this branch no longer contains. Check what moved before forcing anything." }
                default        { "Whether pushing is a fast-forward could not be checked (origin did not answer)." }
            }
            $parts += "${at}new for the reviewer since $short`:`n$list`n$push"
        }
        if ($parts.Count -gt 0) {
            Send-TicketComment -TicketId $ticketId -Body ("This ticket is under PR review, so its reviewed commits are unchanged and this round sits on top of them.`n`n" + ($parts -join "`n`n"))
        }
    }
}

# The run is over: the capture mirror makes one last pass and stops.
if ($qaMirror) {
    $lastSent = Stop-QaCaptureMirror -Job $qaMirror -DashboardUrl $DashboardUrl -Dir $qaShotDir -TicketId $ticketId -HostName $runHost -RunId $runId
    Write-Log "  Capture mirror stopped ($lastSent sent on its last pass)."
}

# On a worker host, hand the branch back to the board host - after every safety net above has
# finished with it, and before the lease goes: the board host checks that this run still holds the
# ticket before it moves anything (see the branch accept route). A hand-back that fails blocks the
# ticket, because the work now exists on one machine only and the next run, on either, would not
# start from it.
if ($onHost -and $repoDir -and -not $readsOnly -and $wt -and $wt.branch) {
    # The branch, not HEAD: what the board host accepts is recorded here as agreed for the branch,
    # so the two have to be the same commit (Send-BranchToBoard). A HEAD the run left somewhere else
    # is kept under a ref and said, never sent.
    $branchRef = "refs/heads/$($wt.branch)"
    $tip = Get-RefSha -Dir $workDir -Ref $branchRef
    $headSha = Get-RefSha -Dir $workDir -Ref HEAD
    if ($headSha -and $headSha -ne $tip) {
        $keptAs = "refs/whetstone/stopped/$($wt.branch)/$($headSha.Substring(0, 8))"
        git -C $workDir update-ref $keptAs $headSha *> $null
        Write-Log "  WARNING: HEAD ($headSha) is not on '$($wt.branch)' ($tip) - handing back the branch; HEAD kept as $keptAs."
        Send-TicketComment -TicketId $ticketId -Body "This run on worker host ``$runHost`` ended with its worktree's HEAD at ``$($headSha.Substring(0, 8))``, which is not on ``$($wt.branch)``. The branch was handed back as it is, and that HEAD is kept on ``$runHost`` as ``$keptAs``. To look: ``git log --oneline $($wt.branch)..$keptAs`` in that clone."
    }
    if ($tip -and $tip -eq $boardStartSha) {
        Write-Log "  Nothing new on '$($wt.branch)' - nothing to hand back."
    }
    else {
        $why = $null
        $sent = Send-BranchToBoard -WorkDir $workDir -RunId $runId -Ref $branchRef
        if (-not $sent.ok) { $why = $sent.reason }
        else {
            $body = @{ runId = [int]$runId; branch = $wt.branch; sha = $sent.sha; incomingRef = $sent.ref; expectedOld = $boardStartSha } |
                ConvertTo-Json -Compress
            try {
                $null = Invoke-RestMethod -Uri "$DashboardUrl/api/tickets/$ticketId/branch/accept" -Method Post `
                    -ContentType $JsonContentType -Body (ConvertTo-JsonBody $body) -TimeoutSec 120
            }
            catch {
                $why = $_.Exception.Message
                $detail = Get-ApiError $_
                if ($detail) { $why = $detail }
            }
        }
        if ($why) {
            $reason = "Hand-back from worker host $runHost failed: $why"
            Write-Log "  $reason"
            Block-Ticket -TicketId $ticketId -Reason $reason
            Send-TicketComment -TicketId $ticketId -Body "This run was on worker host ``$runHost`` and could not hand its branch back to the board host: $why`n`nThe work is committed there, as ``$tip`` on ``$($wt.branch)``, and nowhere else. Ticket blocked so no run starts without it. Once the cause is fixed, unblock: the next run on that machine hands it back."
            Send-DashboardEvent -Type "error" -TicketId $ticketId -Project $projectKey -Error $reason
        }
        else {
            $null = Set-BranchHandedBack -RepoDir $repoDir -Branch $wt.branch -Sha $sent.sha
            Write-Log "  Handed '$($wt.branch)' back to the board host at $($sent.sha)."
        }
    }
}

# Record the run before the feed event, so a cycle is never counted twice if the agent is killed
# between the two. Reflection is deliberately outside the measured window: it is the dashboard
# learning about the run, not the run itself, and folding it in would make every phase look
# two minutes slower than it is.
$cycleTimer.Stop()
$outcome = if ($resultReceived) {
    if ($resultIsError) { "Error" } else { "Completed" }
}
# A stall is reported as a Timeout: the run was ended by the watchdog either way, and the log and
# the ticket comment say which limit it hit.
elseif ($watchdogFired -or $workerTimer.Elapsed.TotalMinutes -ge $WorkerTimeoutMinutes) { "Timeout" }
else { "Error" }

# How big the branch is as this run leaves it - the whole ticket's change against its base, not
# only this run's - and how long the hand-off took. Measured after the timer stops, so reading the
# diff is never counted as part of the run.
$runDetail.handoffSeconds = [math]::Round([math]::Max(0, $cycleTimer.Elapsed.TotalSeconds - $agentEndSeconds), 1)
if ($runPlaces.Count -gt 0) {
    $change = Get-BranchChangeStats -Places $runPlaces
    if ($change) {
        $runDetail.filesChanged = $change.files
        $runDetail.linesAdded   = $change.added
        $runDetail.linesRemoved = $change.removed
        $runDetail.changedFiles = @($change.paths)
    }
}

# The few results that account for most of what the run carried. Five, because the point is to name
# what to trim, and past the first handful a run's results are all the same small size. Left $null
# when the stream reported none (codex, gemini), so "not measured" never reads as "nothing returned".
$toolResultChars    = $null
$largestToolResults = $null
if ($toolResults.Count -gt 0) {
    $toolResultChars    = [int](($toolResults | Measure-Object -Property chars -Sum).Sum)
    $largestToolResults = @($toolResults | Sort-Object -Property chars, images -Descending | Select-Object -First 5 |
        Select-Object tool, detail, chars, images)
}
# Where the run's time went, by tool (Get-ToolTimings): on a machine where builds and tests are slow,
# this is what says which ones, without anyone having to read that machine's log.
$toolTimings = Get-ToolTimings -Results $toolResults

Send-CycleReport -TicketId $ticketId -Project $projectKey -Phase $phase -Skill $skill `
    -Resumed ([bool]$Claim.resumed) -Model $phaseModel -StartedAt $cycleStartedAt `
    -DurationSeconds $cycleTimer.Elapsed.TotalSeconds -Mutations $mutations -Outcome $outcome `
    -ApiDurationSeconds $apiDurationSeconds -NumTurns $numTurns `
    -InputTokens $inputTokens -OutputTokens $outputTokens `
    -CacheReadTokens $cacheReadTokens -CacheCreationTokens $cacheCreateTokens `
    -PeakContextTokens $peakContextTokens -ToolResultChars $toolResultChars `
    -LargestToolResults $largestToolResults -ContextWindowTokens $contextWindow -Compactions $compactions `
    -ToolTimings $toolTimings -Detail $runDetail

Write-Log ("  Cycle: {0} in {1}s ({2} turns, {3} in / {4} out tokens)" -f $outcome,
    [math]::Round($cycleTimer.Elapsed.TotalSeconds), $numTurns, $inputTokens, $outputTokens)
if ($null -ne $peakContextTokens) {
    Write-Log ("  Context: peak {0:N0} tokens in one turn{3}; {1} tool results, {2:N0} chars in all" -f $peakContextTokens,
        $toolResults.Count, $toolResultChars,
        $(if ($contextWindow) { (" of {0:N0} ({1:P0}), compacted {2}x" -f $contextWindow, ($peakContextTokens / $contextWindow), [int]$compactions) } else { '' }))
    foreach ($r in $largestToolResults) {
        $img = if ($r.images -gt 0) { " + $($r.images) image(s)" } else { "" }
        Write-Log ("    {0,9:N0} chars{1}  {2} {3}" -f $r.chars, $img, $r.tool, $r.detail)
    }
}
if ($toolTimings) {
    Write-Log ("  Tools: {0} calls, {1:N0}s waiting on them" -f $toolTimings.calls, $toolTimings.seconds)
    foreach ($t in @($toolTimings.byTool | Select-Object -First 5)) {
        Write-Log ("    {0,7:N0}s  {1,3}x  {2}" -f $t.seconds, $t.calls, $t.tool)
    }
}

# Release AFTER the safety nets above have finished with the worktree: the commit and squash
# steps still touch this ticket's workspace, and handing the QA stack to the next agent while
# this one is mid-rewrite is the exact collision leases exist to prevent. This is also what puts
# the TICKET back in play, so it must not happen a moment before this agent is done with it.
Send-LeaseRelease -TicketId $ticketId -Reason "cycle finished ($outcome)"

Send-DashboardEvent -Type "cycle_end" -TicketId $ticketId -Project $projectKey
# Reflection runs the same CLI against the same account, so after a limit it would only be refused too.
# Not on a worker host: what it writes belongs to the board host's project folder and notes store,
# and the copies a worker host is served are read-only (see ProjectKit). Its kit carries no
# reflect-prompt.md either, which would stop it on its own; this says so where it is decided.
if (-not $limitReset -and -not $onHost) {
    # Which notes this run used, before reflection's maintenance pass reads the log to decide what to
    # keep. Every run is recorded, with no notes too: that is the count a note's share is out of.
    if ($memoryDir) {
        Add-NoteUsage -ProjectDataDir $projectDataDir -TicketId $ticketId -Phase $skill `
            -Served @($relevantNotes.Keys) -Opened @($notesOpened)
    }
    Invoke-Reflection -ProjectDataDir $projectDataDir -RepoDir $workDir -RunLog $runLogLines `
        -MemoryDir $memoryDir -TicketId $ticketId -ProjectKey $projectKey `
        -IssueKey "$($Claim.ticket.issueKey)" -Branch "$($Claim.ticket.branch)" -NotesBudgetBytes $notesBudget

    # The owner's verdicts folded into the project's taste file, when enough of them wait
    # (docs/discovery-track-plan.md, step 4). Same command and the same place in the run as
    # reflection; the board says whether one is due, and writes what comes back.
    if ($DashboardUrl) {
        $foldCmd = Get-AgentReflectionCommand -Provider $ReflectProvider -Model $ReflectionModel -ReasoningEffort $ReflectEffort
        $foldDir = $workDir
        $null = Invoke-DiscoveryTasteFold -ProjectKey $projectKey -TicketId ([int]$ticketId) `
            -Board { param($Path, $Body)
                Invoke-RestMethod -Uri "$DashboardUrl$Path" -Method Post -ContentType 'application/json' `
                    -Body ([System.Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 5 -Compress))) -TimeoutSec 15 } `
            -Ask { param($Prompt) Invoke-AgentPrompt -Prompt $Prompt -Command $foldCmd -WorkDir $foldDir -TimeoutSec 180 -Tag 'taste-fold' } `
            -Log { param($m) Write-Log $m }
    }
}

# Last, because reflection is the final thing that runs the agent CLI and it needs the same setup.
# Some providers are configured by handing them a directory of their own, and for those that
# directory holds a COPY OF A LOGIN - so it does not outlive the run that needed it.
# Codex's usage report lives in that directory too, so it is copied out first - see Save-CodexUsage.
if ($AgentProvider.Key -eq 'codex' -and $toolSetup.Cleanup) { Save-CodexUsage -CodexHome $toolSetup.Cleanup }
if ($toolSetup.Cleanup -and (Test-Path $toolSetup.Cleanup)) {
    Remove-Item -Path $toolSetup.Cleanup -Recurse -Force -ErrorAction SilentlyContinue
}

exit 0

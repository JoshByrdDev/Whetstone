# ============================================================
# Shared ground for the orchestrator and its agents.
#
# The fleet is several PROCESSES now - one orchestrator plus up to three worker.ps1 agents - and
# both sides need the same config, the same log, and the same way of talking to the dashboard. This
# file is dot-sourced by both, so there is one definition of each rather than two that drift.
#
# Dot-sourced, not imported: these functions read $DashboardUrl and friends out of the calling
# script's scope, and every caller sets $DataRoot before sourcing this file.
#
# ASCII ONLY. PowerShell 5.1 parses .ps1 files as the system ANSI codepage, and a smart quote or a
# dash pasted in from anywhere else becomes a parse error on someone else's machine.
# ============================================================

# --- Which agent CLI we drive ---
#
# Sourced first so every helper below can ask the provider rather than assume one. The provider
# OBJECT is chosen at the bottom of this file, once the config and the log are both available.
. (Join-Path $DataRoot "providers.ps1")

# --- The notes store ---
#
# Reading, matching, writing and merging a project's durable facts. Sourced here rather than in
# worker.ps1 alone because the maintenance pass runs from the heartbeat, and both halves need the
# same view of what a note is. Depends on Add-Utf8Text and Invoke-WithMutex, which are defined below
# in this file - fine, because nothing in it runs at load time.
. (Join-Path $DataRoot "notes-store.ps1")

# --- Where notifications go ---
#
# Slack or ntfy, chosen in Settings and read live at each send. Depends on Write-Log and the config
# paths below; nothing in it runs at load time.
. (Join-Path $DataRoot "notifiers.ps1")

# --- Text encoding, before anything talks to a child process ---
#
# Everything this system reads comes out of the agent CLI, and both of them emit UTF-8. PowerShell 5.1 decodes
# a native process's stdout using the CONSOLE codepage (OEM 437/850 here) and encodes what it pipes
# to stdin as ASCII, so every arrow, dash and quote in a worker's output was being destroyed on the
# way in - before any file was written. That is what produced the run of `G??` sequences through the
# logs and the suggestions file: not a bad write, a bad read. The bytes on disk are what arrived.
#
# Every process in the fleet has to do this for itself - a child inherits none of it - which is why
# it lives here rather than in whichever script happened to need it first.
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
$OutputEncoding = New-Object System.Text.UTF8Encoding($false)

# --- Paths (every caller sets $DataRoot to the data/ root before sourcing this) ---
$PromptFile         = Join-Path $DataRoot "heartbeat-prompt.md"
$PromptStewardFile  = Join-Path $DataRoot "steward-prompt.md"
$StewardScript      = Join-Path $DataRoot "steward.ps1"
$WorkerScript       = Join-Path $DataRoot "worker.ps1"
$LockFile           = Join-Path $DataRoot "heartbeat.lock"
$StopFile           = Join-Path $DataRoot "heartbeat.stop"
# Written by the dashboard when work arrives that a sleeping orchestrator cannot see (a ticket
# filed, unblocked or sent back, a steward run falling due). It ends an idle sleep and nothing else.
$WakeFile           = Join-Path $DataRoot "heartbeat.wake"
$LogDir             = Join-Path $DataRoot "logs"
$RunDir             = Join-Path $DataRoot "run"
$GlobalDefaultsFile = Join-Path $DataRoot "config.defaults.json"
$GlobalConfigFile   = Join-Path $DataRoot "config.json"

# Which agent this process is: 0 for the orchestrator, 1..N for a worker. Stamped onto every event
# and every log line, because with three agents interleaved a line that does not say who wrote it
# is a line nobody can act on.
$script:AgentSlot = 0

# --- Global config (config.defaults.json, overridden by config.json) ---
$DashboardUrl            = "http://localhost:5338"
$BaseHeartbeatMinutes    = 3
$HeartbeatIdleMultiplier = 2
$HeartbeatMaxMinutes     = 60
$OffHoursStart           = "17:00"
$OffHoursEnd             = "06:30"
$WorkerTimeoutMinutes    = 120
# A run whose agent says nothing on its stream for this long is ended - see Start-AgentWatchdog. 0 = off.
$WorkerStallMinutes      = 30
# A worktree setup command (an install, a restore) is stopped, process tree and all, and the ticket
# blocked with its output, on whichever comes first: this long with nothing new printed, or this
# long in all. The watchdogs above only start with the agent, so without them a hung install - a
# package manager waiting at a prompt nobody will answer - held its berth for ever.
#
# Silence is the sign of a hang; time alone is not. The limit was once 20 minutes in all, and on a
# slow Windows worker host a fresh worktree's pnpm install was still adding packages, a few a
# second, when it was stopped - seven tickets blocked in a night, each of which went through on a
# retry only because the first attempt had linked most of node_modules. A package manager prints
# as it goes, so an install that is working never trips the stall limit; the ceiling is for one
# that keeps printing and never ends. Ten minutes of silence was too short for the same host with
# little memory left: pnpm prints nothing between "resolution step is skipped" and its first
# package while the machine swaps, and four tickets blocked there in twenty minutes. Global config:
# worktreeSetupStallMinutes (0 = off) and worktreeSetupTimeoutMinutes.
$WorktreeSetupStallMinutes   = 20
$WorktreeSetupTimeoutMinutes = 60
$BaseBranch              = "main"
$BranchPrefix            = ""
$HeartbeatWorkers        = 3

# The ceiling, mirrored from HeartbeatManager.MaxWorkers on the dashboard side. Both halves of the
# system clamp to it independently so a hand-edited config file cannot start an eleventh agent by
# going round whichever half happens to read the value first.
$MaxHeartbeatWorkers     = 10

# The berth a project's steward runs in, never counted against the worker limit. A steward is the
# thing that answers questions and signs work off, so making it wait for a free worker slot would
# have the fleet's own output queueing behind the fleet. One at a time across every project - it is
# a full session like the workers beside it.
#
# Slots read as places: 1..10 are this machine, and each worker host has a block of ten after that
# (11.., 21.., in the order the config lists them; WorkerHostConfig.FirstRemoteSlot and HostBlock).
# The steward is 99, outside every block - a block's berths stop at x8 - so it never sits in the
# middle of that numbering. Mirrored as WorkerHostConfig.StewardSlot in C#.
$StewardSlot             = 99

$globalDefaults = $null
$global         = $null
if (Test-Path $GlobalDefaultsFile) { try { $globalDefaults = Get-Content -Path $GlobalDefaultsFile -Raw | ConvertFrom-Json } catch {} }
if (Test-Path $GlobalConfigFile)   { try { $global   = Get-Content -Path $GlobalConfigFile   -Raw | ConvertFrom-Json } catch { Write-Host "WARNING: Failed to parse config.json - using defaults." -ForegroundColor Yellow } }

# A JSON list from the dashboard, as a list of its items. Windows PowerShell's Invoke-RestMethod
# (and ConvertFrom-Json) writes a JSON array to the pipeline as ONE object, so
# @(Invoke-RestMethod ...) is a list of one item that is the whole array - and since a property
# read on an array reads it from every element, $item.key quietly becomes every key joined. The
# steward's learned-facts fold ran that way for weeks: each run wrote all its facts as one note
# under a name made of every key, could not mark any of them placed, and wrote them all again
# under the next free number. Assign the response first, then pass it through this.
function ConvertTo-RestList {
    param($Response)
    if ($null -eq $Response) { return ,@() }
    return ,@($Response)
}

function Get-Global([string]$Name) {
    if ($global         -and $null -ne $global.$Name)         { return $global.$Name }
    if ($globalDefaults -and $null -ne $globalDefaults.$Name) { return $globalDefaults.$Name }
    return $null
}

if (Get-Global 'dashboardUrl')    { $DashboardUrl    = Get-Global 'dashboardUrl' }
if ($null -ne (Get-Global 'baseHeartbeatMinutes'))    { $BaseHeartbeatMinutes    = [int](Get-Global 'baseHeartbeatMinutes') }
if ($null -ne (Get-Global 'heartbeatIdleMultiplier')) { $HeartbeatIdleMultiplier = [double](Get-Global 'heartbeatIdleMultiplier') }
if ($null -ne (Get-Global 'heartbeatMaxMinutes'))     { $HeartbeatMaxMinutes     = [int](Get-Global 'heartbeatMaxMinutes') }
if (Get-Global 'offHoursStart')   { $OffHoursStart   = Get-Global 'offHoursStart' }
if (Get-Global 'offHoursEnd')     { $OffHoursEnd     = Get-Global 'offHoursEnd' }
if ($null -ne (Get-Global 'heartbeatWorkerTimeoutMinutes')) { $WorkerTimeoutMinutes = [int](Get-Global 'heartbeatWorkerTimeoutMinutes') }
if ($null -ne (Get-Global 'heartbeatWorkerStallMinutes'))   { $WorkerStallMinutes   = [int](Get-Global 'heartbeatWorkerStallMinutes') }
if ($null -ne (Get-Global 'worktreeSetupTimeoutMinutes'))   { $WorktreeSetupTimeoutMinutes = [double](Get-Global 'worktreeSetupTimeoutMinutes') }
if ($null -ne (Get-Global 'worktreeSetupStallMinutes'))     { $WorktreeSetupStallMinutes = [double](Get-Global 'worktreeSetupStallMinutes') }
if (Get-Global 'baseBranch') { $BaseBranch = Get-Global 'baseBranch' }
$configuredPrefix = Get-Global 'branchPrefix'; if ($null -ne $configuredPrefix) { $BranchPrefix = $configuredPrefix }
if ($null -ne (Get-Global 'heartbeatWorkers')) {
    $HeartbeatWorkers = [int](Get-Global 'heartbeatWorkers')
}
if ($HeartbeatWorkers -lt 1)                    { $HeartbeatWorkers = 1 }
if ($HeartbeatWorkers -gt $MaxHeartbeatWorkers) { $HeartbeatWorkers = $MaxHeartbeatWorkers }

# --- Which PowerShell starts the fleet's own scripts ---
#
# PowerShell 7 (pwsh), on Windows and macOS alike. Windows PowerShell 5.1 is not a fallback: where 7
# cannot be found this answers 'pwsh' by name, so the start fails loudly rather than running the
# fleet on a shell it no longer supports. Every Start-Process of a worker, steward, runner or hook
# asks here rather than naming one. Written twice and the two must agree: here, and PowerShellHost
# in C#. Kept parseable by 5.1 for as long as a heartbeat started on it may still dot-source this.
function Get-PsHost {
    $onWindows = ($PSVersionTable.PSEdition -ne 'Core') -or $IsWindows
    if (-not $onWindows) { return 'pwsh' }
    # The running 7 itself where this is one; otherwise one on PATH, or in its standard install
    # folder - a process started before 7 was installed still has the PATH it started with.
    if ($PSVersionTable.PSEdition -eq 'Core') { try { return (Get-Process -Id $PID).Path } catch { } }
    $cmd = Get-Command 'pwsh.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return $cmd.Source }
    if ($env:ProgramFiles) {
        $standard = Join-Path $env:ProgramFiles 'PowerShell\7\pwsh.exe'
        if (Test-Path -LiteralPath $standard) { return $standard }
    }
    return 'pwsh'
}
$PsHost = Get-PsHost

# The machine's processes, on any OS: Get-ProcessTable and Stop-ProcessTree.
. (Join-Path $PSScriptRoot 'process-table.ps1')

# Which Claude login a run spends: the config directory of the account Settings has switched to, or
# $null for the CLI's own. The dashboard reads the same two keys the same way (ClaudeAccounts.cs),
# and the two have to agree or its meter shows one account while the fleet spends another - so an
# entry with no directory is skipped here exactly as it is there, never guessed at.
function Get-ClaudeAccountDir {
    $active = "$(Get-Global 'claudeAccount')".Trim()
    if (-not $active) { return $null }
    foreach ($a in @(Get-Global 'claudeAccounts')) {
        if (-not $a) { continue }
        $dir = "$($a.configDir)".Trim()
        if ("$($a.name)".Trim() -ieq $active -and $dir) { return $dir }
    }
    return $null
}

# The file the CLI keeps a login's profile in - who it is signed in as. Beside the credentials for
# a login of its own; for the CLI's own login it is ~/.claude.json, one level up from them, unless a
# CLAUDE_CONFIG_DIR of the user's moves both. Written twice and the two must agree: here, and
# ClaudeAccounts.ProfileOf on the board.
function Get-ClaudeProfilePath {
    param([string]$ConfigDir)
    if ($ConfigDir) { return [IO.Path]::Combine($ConfigDir, '.claude.json') }
    if ($env:CLAUDE_CONFIG_DIR) { return [IO.Path]::Combine($env:CLAUDE_CONFIG_DIR, '.claude.json') }
    return [IO.Path]::Combine($(if ($env:USERPROFILE) { $env:USERPROFILE } else { $env:HOME }), '.claude.json')
}

# Where a login's credentials are: the same folder as its profile, except for the CLI's own login,
# whose credentials are in ~/.claude while its profile is beside that folder.
function Get-ClaudeCredentialsPath {
    param([string]$ConfigDir)
    if ($ConfigDir) { return [IO.Path]::Combine($ConfigDir, '.credentials.json') }
    if ($env:CLAUDE_CONFIG_DIR) { return [IO.Path]::Combine($env:CLAUDE_CONFIG_DIR, '.credentials.json') }
    return [IO.Path]::Combine($(if ($env:USERPROFILE) { $env:USERPROFILE } else { $env:HOME }), '.claude', '.credentials.json')
}

# The keychain item the CLI keeps a login in on macOS, where it does not write .credentials.json:
# 'Claude Code-credentials', plus '-' and the first 8 hex digits of the SHA-256 of the config folder
# when CLAUDE_CONFIG_DIR is set. Written twice and the two must agree: here, and
# ClaudeCredentialStore.KeychainService in C#.
function Get-ClaudeKeychainService {
    param([string]$ConfigDir)
    $secure = [Environment]::GetEnvironmentVariable('CLAUDE_SECURESTORAGE_CONFIG_DIR')
    if (-not $ConfigDir) { $ConfigDir = $env:CLAUDE_CONFIG_DIR }
    if ($null -ne $secure) { if ($secure -eq '') { return 'Claude Code-credentials' } ; $hashed = $secure }
    elseif (-not $ConfigDir) { return 'Claude Code-credentials' }
    else { $hashed = $ConfigDir }
    $bytes = [Text.Encoding]::UTF8.GetBytes($hashed.Normalize([Text.NormalizationForm]::FormC))
    $hex = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    return "Claude Code-credentials-$($hex.Substring(0, 8))"
}

# Whether a login's credential JSON can still sign in: a usable access token (present, and not past
# its expiresAt) or a usable refresh token (present, and not past its refreshTokenExpiresAt). Both
# times are milliseconds since the epoch, and one that is missing is taken as not expiring. Text that
# does not parse is taken as alive - a file caught mid-write by the CLI is not a logout.
#
# A login whose file was still there but could no longer sign in kept being reported to the board as
# one this machine could spend; every run the board gave it died at "Failed to authenticate" and the
# ticket was blocked after three of them. Written twice and the two must agree: here, and
# ClaudeCredentialStore.CanSignIn in C#.
function Test-ClaudeCredentialsAlive {
    param([string]$Text, [datetimeoffset]$Now = [datetimeoffset]::UtcNow)
    $o = $null
    try { $o = ($Text | ConvertFrom-Json -ErrorAction Stop).claudeAiOauth } catch { return $true }
    if (-not $o) { return $false }
    $nowMs = $Now.ToUnixTimeMilliseconds()
    $live = {
        param($token, $expires)
        if (-not "$token".Trim()) { return $false }
        $ms = 0L
        if ($null -eq $expires -or -not [long]::TryParse("$expires", [ref]$ms) -or $ms -le 0) { return $true }
        return $ms -gt $nowMs
    }
    return ((& $live $o.accessToken $o.expiresAt) -or (& $live $o.refreshToken $o.refreshTokenExpiresAt))
}

# --- A Claude login that failed to authenticate ---
#
# A login can be dead while its credentials still look fine - revoked, or signed in elsewhere since.
# The CLI says so only when a run starts ("Failed to authenticate"), so a worker that sees it marks the
# login here, on this machine, and Test-ClaudeLogin answers no for it until the mark lapses: when its
# credential file changes (signed in again), or after an hour, when one more run finds out whether it
# still fails. Per machine, never per account: the same account can be signed in fine elsewhere.
#
# Read where logins are reported - a worker host's check-in, so the board stops choosing that login
# for it. The board host's own fleet is held by the pause the worker writes beside the mark instead.
function Get-ClaudeDeadLoginFile {
    param([string]$ConfigDir)
    $service = Get-ClaudeKeychainService -ConfigDir $ConfigDir
    $suffix = if ($service -match '-([0-9a-f]{8})$') { $Matches[1] } else { 'default' }
    return (Join-Path $RunDir "claude-login-dead-$suffix.json")
}

# Whether a run's output is the CLI refusing to start because its login cannot sign in. Only asked
# of an errored or near-silent run, as the usage-limit text is, so a ticket about logins that quotes
# the words is never taken for one.
function Test-ClaudeAuthFailure {
    param([string]$Text)
    if (-not $Text) { return $false }
    return [bool]($Text -match '(?i)failed to authenticate|authentication_error|invalid api key|please run /login|oauth token (?:has )?(?:expired|been revoked|revoked)')
}

# The credential file's write time, as the mark records it; '' where there is none (a Mac keychain).
function Get-ClaudeCredentialsStamp {
    param([string]$ConfigDir)
    $path = Get-ClaudeCredentialsPath -ConfigDir $ConfigDir
    if (-not (Test-Path -LiteralPath $path)) { return '' }
    return "$((Get-Item -LiteralPath $path -Force).LastWriteTimeUtc.Ticks)"
}

function Set-ClaudeLoginDead {
    param([string]$ConfigDir, [datetime]$Until, [string]$Text, [int]$TicketId = 0)
    $mark = @{
        configDir = "$ConfigDir"; credentialsStamp = (Get-ClaudeCredentialsStamp -ConfigDir $ConfigDir)
        until = $Until.ToString('o'); text = "$Text"; ticketId = $TicketId; at = (Get-Date).ToString('o')
    }
    $mark | ConvertTo-Json -Compress | Set-Content -Path (Get-ClaudeDeadLoginFile -ConfigDir $ConfigDir) -Encoding UTF8
}

# Whether this machine has marked the login dead and the mark still holds. A lapsed mark is removed.
function Test-ClaudeLoginMarkedDead {
    param([string]$ConfigDir)
    $file = Get-ClaudeDeadLoginFile -ConfigDir $ConfigDir
    if (-not (Test-Path -LiteralPath $file)) { return $false }
    $mark = $null
    try { $mark = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json } catch { return $false }
    $until = $null
    try { $until = [datetime]$mark.until } catch { }
    if ($until -and $until -gt (Get-Date) -and "$($mark.credentialsStamp)" -eq (Get-ClaudeCredentialsStamp -ConfigDir $ConfigDir)) {
        return $true
    }
    Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
    return $false
}

# Whether the CLI has a login there that can still sign in: its credential file, or on macOS its
# keychain item, and not marked dead by a run on this machine (above). The file's tokens are read
# (Test-ClaudeCredentialsAlive); the keychain item is only asked whether it exists, without reading
# the secret, so on a Mac a login whose tokens ran out is caught by the mark alone.
# $script:ClaudeKeychainProbe replaces the keychain question in tests, which must not depend on who
# is signed in on the machine running them.
function Test-ClaudeLogin {
    param([string]$ConfigDir)
    if (Test-ClaudeLoginMarkedDead -ConfigDir $ConfigDir) { return $false }
    $path = Get-ClaudeCredentialsPath -ConfigDir $ConfigDir
    if (Test-Path -LiteralPath $path) {
        $text = $null
        try { $text = Get-Content -LiteralPath $path -Raw -Encoding UTF8 } catch { return $true }
        return (Test-ClaudeCredentialsAlive -Text $text)
    }
    # Off a Mac the file is the whole answer, and nothing below runs.
    if (-not $script:ClaudeKeychainProbe -and -not $IsMacOS) { return $false }
    $service = Get-ClaudeKeychainService -ConfigDir $ConfigDir
    if ($script:ClaudeKeychainProbe) { return [bool](& $script:ClaudeKeychainProbe $service) }
    $account = if ($env:USER -match '^[A-Za-z0-9._-]+$') { $env:USER } else { 'claude-code-user' }
    & /usr/bin/security find-generic-password -a $account -s $service *> $null
    return $LASTEXITCODE -eq 0
}

# Who a profile file says its login is, as @{ uuid; email }, or $null. Cached by the file's time:
# a runner asks on every check-in, and the CLI rewrites the file far less often than that.
$script:ClaudeIdentityCache = @{}
function Read-ClaudeIdentity {
    param([string]$Path)
    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return $null }
    $stamp = (Get-Item -LiteralPath $Path -Force).LastWriteTimeUtc
    $hit = $script:ClaudeIdentityCache[$Path]
    if ($hit -and $hit.Stamp -eq $stamp) { return $hit.Id }
    $id = $null
    try {
        $acct = (Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json).oauthAccount
        $uuid = "$($acct.accountUuid)".Trim()
        if ($uuid) {
            $email = "$($acct.emailAddress)".Trim()
            $id = @{ uuid = $uuid; email = $(if ($email) { $email } else { $null }) }
        }
    }
    catch {
        # Caught mid-write: keep the last answer rather than losing the account for a check-in.
        if ($hit) { return $hit.Id }
        return $null
    }
    $script:ClaudeIdentityCache[$Path] = @{ Stamp = $stamp; Id = $id }
    return $id
}

# Every Claude login this machine has signed in, and the account each is: the CLI's own, then each
# of claudeAccounts, skipped exactly as Get-ClaudeAccountDir skips them. A worker host reports these
# (identity only - never a folder or a token) so the board can tell which of its accounts this
# machine can spend, and an order naming an account is turned back into a folder here.
function Get-ClaudeLogins {
    $logins = New-Object System.Collections.ArrayList
    $seen = @{}
    $entries = @([pscustomobject]@{ name = 'Default'; configDir = $null })
    foreach ($a in @(Get-Global 'claudeAccounts')) {
        if (-not $a) { continue }
        $n = "$($a.name)".Trim(); $d = "$($a.configDir)".Trim()
        if ($n -and $d) { $entries += [pscustomobject]@{ name = $n; configDir = $d } }
    }
    foreach ($e in $entries) {
        if ($seen.ContainsKey($e.name.ToLowerInvariant())) { continue }
        $seen[$e.name.ToLowerInvariant()] = $true
        if (-not (Test-ClaudeLogin -ConfigDir $e.configDir)) { continue }
        $id = Read-ClaudeIdentity -Path (Get-ClaudeProfilePath -ConfigDir $e.configDir)
        if (-not $id) { continue }
        $null = $logins.Add([pscustomobject]@{ name = $e.name; configDir = $e.configDir; uuid = $id.uuid; email = $id.email })
    }
    # Unrolled: callers take it as @(Get-ClaudeLogins), which makes none an empty list.
    return $logins.ToArray()
}

if (-not (Test-Path $LogDir)) { New-Item -ItemType Directory -Path $LogDir -Force | Out-Null }
if (-not (Test-Path $RunDir)) { New-Item -ItemType Directory -Path $RunDir -Force | Out-Null }

# --- Cross-process serialisation ---

# Run a block with a machine-wide lock held. In-process locks were enough when the pipeline was one
# process; now the agents are separate processes that share a log file, a hub repo and a project's
# notes store, and nothing inside one of them can see the others at all.
#
# An abandoned mutex (its holder was killed mid-block) is treated as ACQUIRED, which is what the
# exception means: the lock is ours now. The alternative - refusing to proceed - would let one
# killed agent wedge a resource for every agent after it.
function Invoke-WithMutex {
    param([string]$Name, [scriptblock]$Body, [int]$TimeoutMs = 60000)

    $safe = ($Name -replace '[^A-Za-z0-9_-]', '-')
    $mutex = New-Object System.Threading.Mutex($false, "Local\CDH-$safe")
    $held = $false
    try {
        try { $held = $mutex.WaitOne($TimeoutMs) }
        catch [System.Threading.AbandonedMutexException] { $held = $true }
        return & $Body
    }
    finally {
        if ($held) { try { $mutex.ReleaseMutex() } catch { } }
        $mutex.Dispose()
    }
}

# --- Helpers ---

# Whether a process's command line is running exactly $Script - this checkout's copy of it, and not
# a file of the same name in another Whetstone checkout on the same machine.
#
# A machine can hold more than one: a board of its own, say, beside a worker host's checkout that
# runs workers for a board on another machine (docs/worker-hosts-plan.md). Every scan that adopts,
# kills or defers to a process by its script would otherwise reach across into the other one - a
# board starting up would take the runner's workers onto its own books, under ticket ids that mean
# something else here, or kill them for want of a slot.
#
# Only an absolute path to a different file is "not ours". A -File given relative to a working
# directory this process cannot see is counted as ours, which is what every scan did before: for a
# singleton guard the safe mistake is to defer, and nothing in the fleet launches one that way.
# A -Command line never matches - it is a person's diagnostic that mentions the name, not a run.
function Test-RunsScript {
    param([string]$CommandLine, [string]$Script)
    if (-not $CommandLine -or $CommandLine -like '*-Command*') { return $false }
    if ($CommandLine -notmatch '-File\s+(?:"([^"]+)"|(\S+))') { return $false }
    $file = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
    if ([IO.Path]::GetFileName($file) -ne [IO.Path]::GetFileName($Script)) { return $false }
    if (-not [IO.Path]::IsPathRooted($file)) { return $true }
    try { return [IO.Path]::GetFullPath($file).Equals([IO.Path]::GetFullPath($Script), [StringComparison]::OrdinalIgnoreCase) }
    catch { return $false }
}

# Append text as BOM-less UTF-8, safely for several processes at once.
#
# Bare Add-Content defaults to the system ANSI codepage on PowerShell 5.1, and everything written
# through here is model output - arrows, dashes, quotes - so every one of those characters was
# landing in the logs and the suggestions file as mojibake. Half a file of line noise is a file
# nobody reads, which is how a fortnight of reflection output quietly became unusable.
#
# UTF8Encoding($false) rather than -Encoding UTF8 because the 5.1 provider writes a BOM, and a BOM
# appearing partway down a file that is already being appended to is its own kind of corruption.
#
# The mutex is what makes the shared log survive a fleet: three agents narrating at once into one
# file would otherwise interleave mid-line, and the line most likely to be shredded is the long one
# - which is to say the error you are reading the log to find. Failures are swallowed: this is the
# logging path, and logging must never be what stops an agent.
function Add-Utf8Text {
    param([string]$Path, [string]$Text)
    Invoke-WithMutex -Name "file-$([System.IO.Path]::GetFileName($Path))" -TimeoutMs 15000 -Body {
        try { [System.IO.File]::AppendAllText($Path, $Text, (New-Object System.Text.UTF8Encoding($false))) }
        catch { }
    }
}

# One shared log for the whole fleet, with every line naming the agent that wrote it. Separate files
# per agent were the obvious alternative and the wrong one: what a person actually wants to read is
# the story of the machine over the last ten minutes, and that story is interleaved by nature.
function Write-Log {
    param([string]$Message)
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $who = if ($script:AgentSlot -gt 0) { "[a$($script:AgentSlot)] " } else { "[hb] " }
    $logMessage = "[$timestamp] $who$Message"
    Write-Host $logMessage
    $logFile = Join-Path $LogDir "heartbeat-$(Get-Date -Format 'yyyy-MM-dd').log"
    Add-Utf8Text -Path $logFile -Text ($logMessage + [Environment]::NewLine)
}

# Every JSON body sent to the board goes out as UTF-8 bytes, under this content type. Windows
# PowerShell 5.1 sends a string body as ISO-8859-1: a character past it (an em dash, a curly quote)
# arrives as a plain '-' or '?', and one inside it past ASCII (a section sign, a middle dot, a
# times sign) as a lone byte that is not UTF-8 at all, which the API's JSON reader refuses with a
# 400. Ticket text carries all of these, so a start order for a worker host - the whole claim, the
# ticket included - was refused for what its ticket said, and comments and events carrying one
# were silently dropped. Bytes are sent as they are.
$JsonContentType = 'application/json; charset=utf-8'
function ConvertTo-JsonBody {
    param([string]$Json)
    # The comma keeps the bytes one array: returned bare, PowerShell unrolls it into an object[]
    # of single bytes, which Invoke-RestMethod would send as text.
    return ,[System.Text.Encoding]::UTF8.GetBytes($Json)
}

# The API's own reason for refusing a call - the `error` of its JSON body - from the error record
# Invoke-RestMethod threw, or $null when it gave none. PowerShell 5.1 fills ErrorDetails only for a
# body with a Content-Length, and the API sends its refusals chunked, so the body is read from the
# response stream when ErrorDetails is empty. Without that a refused hand-back said only "(409)
# Conflict", and a dirty worktree on the board host was read as a hiccup and retried into QA.
function Get-ApiError {
    param($ErrorRecord)
    $text = $null
    if ($ErrorRecord.ErrorDetails -and $ErrorRecord.ErrorDetails.Message) { $text = $ErrorRecord.ErrorDetails.Message }
    else {
        try {
            $stream = $ErrorRecord.Exception.Response.GetResponseStream()
            if ($stream.CanSeek) { $stream.Position = 0 }
            $text = (New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)).ReadToEnd()
        } catch { }
    }
    if (-not $text) { return $null }
    try { $detail = ($text | ConvertFrom-Json).error; if ($detail) { return "$detail" } } catch { }
    return $null
}

# Post one event to the dashboard's feed. Stamped with this process's agent slot unless the caller
# names a different one, which the orchestrator does when it reports a slot it has just reaped.
function Send-DashboardEvent {
    param(
        [string]$Type, [string]$TicketId = $null, [string]$Phase = $null, [string]$Project = $null,
        [string]$ToolName = $null, [string]$Text = $null, [int]$DurationSeconds = 0, [string]$Error = $null,
        [int]$Agent = -1
    )
    if (-not $DashboardUrl) { return }
    try {
        $slot = if ($Agent -ge 0) { $Agent } else { $script:AgentSlot }
        $evt = @{ type = $Type; timestamp = (Get-Date).ToUniversalTime().ToString("o") }
        if ($slot -gt 0)      { $evt.agent          = $slot }
        if ($TicketId)        { $evt.ticketId       = $TicketId }
        if ($Phase)           { $evt.phase          = $Phase }
        if ($Project)         { $evt.project        = $Project }
        if ($ToolName)        { $evt.toolName       = $ToolName }
        if ($Text)            { $evt.text           = $Text }
        if ($DurationSeconds) { $evt.durationSeconds = $DurationSeconds }
        if ($Error)           { $evt.error          = $Error }
        $body = $evt | ConvertTo-Json -Compress
        Invoke-RestMethod -Uri "$DashboardUrl/api/events" -Method Post -ContentType $JsonContentType -Body (ConvertTo-JsonBody $body) -TimeoutSec 2 | Out-Null
    }
    catch { }  # fire-and-forget - the dashboard being down must never break the heartbeat
}

# Post a System comment on a local ticket (e.g. to record a worker timeout on the ticket itself).
function Send-TicketComment {
    param([string]$TicketId, [string]$Body)
    if (-not $DashboardUrl -or -not $TicketId) { return }
    try {
        $payload = @{ body = $Body; author = "System" } | ConvertTo-Json -Compress
        Invoke-RestMethod -Uri "$DashboardUrl/api/tickets/$TicketId/comments" -Method Post `
            -ContentType $JsonContentType -Body (ConvertTo-JsonBody $payload) -TimeoutSec 3 | Out-Null
    }
    catch { }
}

# Give back whatever shared resources this run was holding - the QA stack, the local DB, and the
# ticket itself. Keyed by ticket, so calling it twice is harmless and a run that died halfway is
# still tidied by the next thing that mentions the ticket. The lease expiry on the dashboard side is
# the backstop for the case where this never runs at all, so failing here delays a resource - it
# does not lose it.
function Send-LeaseRelease {
    param([string]$TicketId, [string]$Reason)
    if (-not $DashboardUrl -or -not $TicketId) { return }
    try {
        $body = @{ ticketId = [int]$TicketId; reason = $Reason } | ConvertTo-Json -Compress
        $r = Invoke-RestMethod -Uri "$DashboardUrl/api/heartbeat/leases/release" -Method Post `
            -ContentType $JsonContentType -Body (ConvertTo-JsonBody $body) -TimeoutSec 5
        if ($r.released -gt 0) { Write-Log "  Released $($r.released) resource lease(s)." }
    }
    catch { Write-Log "  (leases) release failed: $($_.Exception.Message)" }
}

# Hand back the attempt the last claim charged, for a run that was never given a chance to work: a
# provider that refused it, an order a worker host never received. See RefundAttemptAsync.
function Send-AttemptRefund {
    param([string]$TicketId, [string]$Reason)
    if (-not $DashboardUrl -or -not $TicketId) { return }
    try {
        $body = @{ ticketId = [int]$TicketId; reason = $Reason } | ConvertTo-Json -Compress
        Invoke-RestMethod -Uri "$DashboardUrl/api/heartbeat/refund-attempt" -Method Post `
            -ContentType $JsonContentType -Body (ConvertTo-JsonBody $body) -TimeoutSec 5 | Out-Null
    }
    catch { Write-Log "  Could not refund the attempt: $($_.Exception.Message)" }
}

# Record the branch and/or worktree on the ticket (narrow update; never touches title/desc/issue link).
function Set-TicketBranch {
    param([string]$TicketId, [string]$Branch, [string]$WorktreePath)
    if (-not $DashboardUrl) { return }
    try {
        $payload = @{}
        if ($Branch)       { $payload.branch       = $Branch }
        if ($WorktreePath) { $payload.worktreePath = $WorktreePath }
        if ($payload.Count -eq 0) { return }
        $body = $payload | ConvertTo-Json -Compress
        Invoke-RestMethod -Uri "$DashboardUrl/api/tickets/$TicketId/branch" -Method Post `
            -ContentType $JsonContentType -Body (ConvertTo-JsonBody $body) -TimeoutSec 5 | Out-Null
    }
    catch { Write-Log "  Could not record branch '$Branch' on ticket #${TicketId}: $($_.Exception.Message)" }
}

# Record what a review pass on a project of several repos checked out: each repo under review and
# its commit (Resolve-ReviewWorkspace's heads). True once the board has them. A board that predates
# the route answers 404 - a worker can run on newer scripts than the app it reports to, until that
# app is restarted - and the run goes ahead as it did before the route existed. Two tries, since a
# false here keeps the run from starting.
function Set-ReviewHeads {
    param([string]$TicketId, [object[]]$Heads)
    if (-not $DashboardUrl) { return $true }
    $body = @{ heads = @(@($Heads) | ForEach-Object { @{ dir = "$($_.dir)"; sha = "$($_.sha)" } }) } | ConvertTo-Json -Compress -Depth 4
    foreach ($try in 1..2) {
        try {
            Invoke-RestMethod -Uri "$DashboardUrl/api/tickets/$TicketId/review/heads" -Method Put `
                -ContentType $JsonContentType -Body (ConvertTo-JsonBody $body) -TimeoutSec 10 | Out-Null
            return $true
        }
        catch {
            $status = $null
            try { $status = [int]$_.Exception.Response.StatusCode } catch { }
            if ($status -eq 404) {
                Write-Log "  The board has no route for the repos under review yet (it predates these scripts); going ahead without recording them."
                return $true
            }
            Write-Log "  Could not record the repos under review on ticket #${TicketId} (try $try): $($_.Exception.Message)"
        }
    }
    return $false
}

# POST a phase move through the heartbeat's route, which records it as the System's. A board that
# predates that route answers 404 - a worker can run on newer scripts than the app it reports to,
# until that app is restarted - and then the people's route takes it rather than the move being lost.
function Send-TicketTransition {
    param([string]$TicketId, [string]$Body)
    try {
        Invoke-RestMethod -Uri "$DashboardUrl/api/heartbeat/tickets/$TicketId/transition" -Method Post `
            -ContentType $JsonContentType -Body (ConvertTo-JsonBody $Body) -TimeoutSec 5 | Out-Null
    }
    catch {
        $status = $null
        try { $status = [int]$_.Exception.Response.StatusCode } catch { }
        if ($status -ne 404) { throw }
        Invoke-RestMethod -Uri "$DashboardUrl/api/tickets/$TicketId/transition" -Method Post `
            -ContentType $JsonContentType -Body (ConvertTo-JsonBody $Body) -TimeoutSec 5 | Out-Null
    }
}

# Move a ticket to Blocked with a reason (used when branch enforcement fails before any work runs).
function Block-Ticket {
    param([string]$TicketId, [string]$Reason)
    if (-not $DashboardUrl) { return }
    try {
        $body = @{ toPhase = "Blocked"; reason = $Reason } | ConvertTo-Json -Compress
        Send-TicketTransition -TicketId $TicketId -Body $body
    }
    catch { Write-Log "  Could not block ticket #${TicketId}: $($_.Exception.Message)" }
}

# What phase is a ticket in right now? Needed because a worker chooses its own hand-off, so nothing
# outside it can assume where the ticket ended up after the run.
function Get-TicketPhase {
    param([string]$TicketId)
    if (-not $DashboardUrl -or -not $TicketId) { return $null }
    try {
        return "$((Invoke-RestMethod -Uri "$DashboardUrl/api/tickets/$TicketId" -TimeoutSec 5).phase)"
    }
    catch { return $null }
}

# Move a ticket to a phase the state machine allows from where it is. Distinct from Block-Ticket:
# this is the pipeline routing a ticket somewhere it can still be worked, not parking it for a human.
# Through the heartbeat's own route, which records the move as the System's - the board's route
# for people would record it as a person's, and the transition log would count it as one.
function Set-TicketPhase {
    param([string]$TicketId, [string]$Phase, [string]$Reason)
    if (-not $DashboardUrl) { return $false }
    try {
        $body = @{ toPhase = $Phase; reason = $Reason } | ConvertTo-Json -Compress
        Send-TicketTransition -TicketId $TicketId -Body $body
        return $true
    }
    catch {
        Write-Log "  Could not move ticket #${TicketId} to ${Phase}: $($_.Exception.Message)"
        return $false
    }
}

# Kill ONLY the agent process(es) descended from $RootPid. Never a global `Get-Process claude`,
# which would take down the user's interactive sessions - and, now that agents are siblings rather
# than one nested tree, would take down the other agents' in-flight work as well. Each agent passes
# its OWN $PID, so the blast radius is exactly one agent.
#
# $Pattern is one or more process-name patterns - the provider's, taken from its descriptor rather
# than hardcoded, because killing by the wrong name kills nothing and the watchdog then silently
# stops being a watchdog. More than one because an npm-installed CLI is a .cmd shim in front of
# node.exe, so the process actually holding the session is not named after the CLI at all.
function Stop-DescendantAgent {
    param([int]$RootPid, [string[]]$Pattern)
    if (-not $Pattern) { $Pattern = $script:AgentProcessPattern }
    if (-not $Pattern) { $Pattern = @('claude*') }
    $procs = @(Get-ProcessTable)
    if (-not $procs) { return }
    $childrenOf = @{}
    foreach ($p in $procs) {
        $k = [int]$p.ParentProcessId
        if (-not $childrenOf.ContainsKey($k)) { $childrenOf[$k] = @() }
        $childrenOf[$k] += $p
    }
    $stack = New-Object System.Collections.Stack
    $stack.Push([int]$RootPid)
    while ($stack.Count -gt 0) {
        $cur = $stack.Pop()
        if ($childrenOf.ContainsKey($cur)) {
            foreach ($c in $childrenOf[$cur]) {
                $cpid = [int]$c.ProcessId
                foreach ($pat in $Pattern) {
                    if ($c.Name -like $pat) { Stop-Process -Id $cpid -Force -ErrorAction SilentlyContinue; break }
                }
                $stack.Push($cpid)
            }
        }
    }
}

# --- The run watchdog: a wall clock, and a stall ---
#
# A run is ended for one of two reasons. The wall clock ($WorkerTimeoutMinutes) is the old one. The
# stall ($WorkerStallMinutes) exists because the wall clock alone let a worker sit for 50 minutes on
# one Bash call that never returned - past its own 580-second timeout, with no tool result and not
# one line on the stream - and it would have sat for 70 more had the heartbeat not been restarted.
#
# "Silent" means no line on the agent's stream: the pipeline that reads it touches $ActivityFile (at
# most every ten seconds, through Update-AgentActivity), and the job reads the file's write time. A
# legitimate run is never silent for long: claude's Bash tool caps a call at ten minutes before it
# backgrounds or kills it, and a subagent's turns stream like the parent's. The default is three
# times that cap; a project whose suite runs longer in one call has the setting.
#
# What it kills is every process matching the provider's pattern under $RootPid AND everything that
# process started. The hung call is a child of the agent (a shell, and the test runner under it), and
# killing only the agent leaves that tree running, holding a scratch database or a docker exec for
# nobody. Still confined to this one agent's descendants, for the reason Stop-DescendantAgent gives.
#
# The verdict - "timeout <min>" or "stall <min>" - is written to "$ActivityFile.verdict" BEFORE the
# kill, because the kill is what ends the stream: the worker reads it the moment the pipeline
# returns, while the job may still be stopping the rest of the tree. Receive-AgentWatchdog reads it.
function Start-AgentWatchdog {
    param([int]$RootPid, [string[]]$Pattern, [int]$TimeoutSeconds, [int]$StallSeconds, [string]$ActivityFile)
    if (-not $Pattern) { $Pattern = @('claude*') }
    Set-Content -Path $ActivityFile -Value '' -Encoding ASCII
    Start-Job -ScriptBlock {
        param($timeoutSec, $stallSec, $rootPid, $patterns, $activity, $tableScript)
        # A job is a process of its own, which has to load the process table for itself.
        . $tableScript
        $clock = [System.Diagnostics.Stopwatch]::StartNew()
        $verdict = $null
        while (-not $verdict) {
            Start-Sleep -Seconds 15
            if ($clock.Elapsed.TotalSeconds -ge $timeoutSec) { $verdict = 'timeout'; $quiet = $clock.Elapsed.TotalMinutes; break }
            if ($stallSec -gt 0) {
                try { $last = [System.IO.File]::GetLastWriteTimeUtc($activity) } catch { continue }
                $quiet = ([DateTime]::UtcNow - $last).TotalMinutes
                if ($quiet * 60 -ge $stallSec) { $verdict = 'stall' }
            }
        }
        Set-Content -Path "$activity.verdict" -Value "$verdict $([math]::Round($quiet, 1))" -Encoding ASCII
        $procs = @(Get-ProcessTable)
        if (-not $procs) { return }
        $childrenOf = @{}
        foreach ($p in $procs) { $k = [int]$p.ParentProcessId; if (-not $childrenOf.ContainsKey($k)) { $childrenOf[$k] = @() }; $childrenOf[$k] += $p }
        # Walk from the root; once a process matches the pattern, it and everything under it goes.
        $kill = New-Object System.Collections.Generic.List[int]
        $stack = New-Object System.Collections.Stack; $stack.Push(@([int]$rootPid, $false))
        while ($stack.Count -gt 0) {
            $cur, $doomed = $stack.Pop()
            if (-not $childrenOf.ContainsKey($cur)) { continue }
            foreach ($c in $childrenOf[$cur]) {
                $cpid = [int]$c.ProcessId
                $hit = $doomed
                if (-not $hit) { foreach ($pat in $patterns) { if ($c.Name -like $pat) { $hit = $true; break } } }
                if ($hit) { $kill.Add($cpid) }
                $stack.Push(@($cpid, $hit))
            }
        }
        foreach ($k in $kill) { Stop-Process -Id $k -Force -ErrorAction SilentlyContinue }
    } -ArgumentList $TimeoutSeconds, $StallSeconds, $RootPid, $Pattern, $ActivityFile, (Join-Path $PSScriptRoot 'process-table.ps1')
}

# Marks the agent's stream as alive. Called for every line the pipeline reads; writes at most every
# ten seconds, because a busy run emits hundreds of lines a minute and the job only needs minutes.
$script:AgentActivityClock = $null
function Update-AgentActivity {
    param([string]$ActivityFile)
    if ($script:AgentActivityClock -and $script:AgentActivityClock.Elapsed.TotalSeconds -lt 10) { return }
    try { [System.IO.File]::SetLastWriteTimeUtc($ActivityFile, [DateTime]::UtcNow) } catch { }
    $script:AgentActivityClock = [System.Diagnostics.Stopwatch]::StartNew()
}

# Stops the watchdog and returns why it ended the run: @{ Reason = 'timeout'|'stall'; Minutes = n },
# or $null when it never fired (the run closed itself, crashed, or was ended for another reason).
function Receive-AgentWatchdog {
    param($Job, [string]$ActivityFile)
    $out = $null
    if ($ActivityFile) { $out = Get-Content -LiteralPath "$ActivityFile.verdict" -ErrorAction SilentlyContinue | Select-Object -First 1 }
    if ($Job) {
        # A job that fired is let finish its kill (seconds); one still asleep is stopped outright.
        if ($out) { Wait-Job $Job -Timeout 30 | Out-Null }
        Stop-Job $Job -ErrorAction SilentlyContinue
        Remove-Job $Job -Force -ErrorAction SilentlyContinue
    }
    if ($ActivityFile) { Remove-Item -LiteralPath $ActivityFile, "$ActivityFile.verdict" -Force -ErrorAction SilentlyContinue }
    if ("$out" -match '^(timeout|stall) ([\d.]+)$') { return @{ Reason = $Matches[1]; Minutes = [double]$Matches[2] } }
    return $null
}

# --- The account's usage limit ---
#
# "You've hit your session limit - resets 8pm (America/Chicago)" is not a run that failed, it is a
# run that was never allowed to start, and it will be refused again every time until the reset. Read
# as an ordinary failure it cost #71 all three of its attempts inside a minute and parked it Blocked
# for two hours waiting on a human. So a worker that sees it writes the reset time here, gives its
# attempt back, and the orchestrator claims nothing that would run on that provider until the time
# has passed.
#
# One pause per provider, because each has its own account and its own limit: with implement on
# codex and qa-test on claude, claude's limit is no reason to stop implement. The file is named by
# the provider key; the one before pauses were per provider was always claude's, and is read as such.
$LegacyUsageLimitFile = Join-Path $RunDir "usage-limit.json"
function Get-UsageLimitFile([string]$Provider) { return (Join-Path $RunDir "usage-limit-$Provider.json") }

# --- Codex's own usage report ---
#
# Codex writes its rate-limit windows into each session's log (a token_count event carrying
# rate_limits: used_percent, window_minutes, resets_at) and nowhere a headless run prints them. A
# fleet run's log lives in its throwaway CODEX_HOME, which is deleted when the run ends - so before
# that, the last report is copied to run/usage-codex.json, where the dashboard's Codex meter reads it
# (CodexUsageService). Only a newer report replaces the one there. Never fails a run: it is a meter.
$CodexUsageFile = Join-Path $RunDir "usage-codex.json"

function Find-RateLimits {
    param($Obj)
    if ($null -eq $Obj -or $Obj -isnot [System.Management.Automation.PSCustomObject]) { return $null }
    foreach ($p in $Obj.PSObject.Properties) {
        if ($p.Name -eq 'rate_limits' -and $p.Value -is [System.Management.Automation.PSCustomObject]) { return $p.Value }
        $inner = Find-RateLimits $p.Value
        if ($inner) { return $inner }
    }
    return $null
}

function Save-CodexUsage {
    param([string]$CodexHome)
    try {
        $sessions = Join-Path $CodexHome 'sessions'
        if (-not (Test-Path $sessions)) { return }
        $file = Get-ChildItem -Path $sessions -Recurse -Filter '*.jsonl' -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        if (-not $file) { return }
        $lines = [System.IO.File]::ReadAllLines($file.FullName)
        for ($i = $lines.Count - 1; $i -ge 0; $i--) {
            if ($lines[$i] -notmatch '"rate_limits"\s*:\s*\{') { continue }
            $obj = $null
            try { $obj = $lines[$i] | ConvertFrom-Json } catch { continue }
            $limits = Find-RateLimits $obj
            if (-not $limits) { continue }
            $at = if ($obj.PSObject.Properties['timestamp'] -and "$($obj.timestamp)") { [datetimeoffset]"$($obj.timestamp)" } else { [datetimeoffset](Get-Date) }

            if (Test-Path $CodexUsageFile) {
                $held = $null
                try { $held = [datetimeoffset]"$((Get-Content $CodexUsageFile -Raw | ConvertFrom-Json).capturedAt)" } catch { }
                if ($held -and $held -ge $at) { return }
            }
            $json = @{ capturedAt = $at.ToString('o'); rate_limits = $limits } | ConvertTo-Json -Depth 8 -Compress
            $tmp = "$CodexUsageFile.$PID.tmp"
            [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
            Move-Item -Path $tmp -Destination $CodexUsageFile -Force
            return
        }
    }
    catch {
        if (Get-Command Write-Log -ErrorAction SilentlyContinue) { Write-Log "  Could not read Codex's usage report: $($_.Exception.Message)" }
    }
}

# Record that this provider's account refused a run, until $ResetsAt.
#
# For claude, also which login refused it: the config dir this run was started on ("" for the CLI's
# own). The board's smart switch (ClaudeAccountSwitcher) reads it to tell a limit on the account in
# force from one an older run hit on the account the fleet has already moved away from.
function Set-UsageLimitPause {
    param([string]$Provider, [datetime]$ResetsAt, [string]$Text, [int]$TicketId = 0)
    $pause = @{ provider = $Provider; resetsAt = $ResetsAt.ToString("o"); text = "$Text"; ticketId = $TicketId; at = (Get-Date).ToString("o") }
    if ($Provider -eq 'claude') { $pause.configDir = "$env:CLAUDE_CONFIG_DIR" }
    $pause | ConvertTo-Json -Compress | Set-Content -Path (Get-UsageLimitFile $Provider) -Encoding UTF8
}

# The reset time in a limit message, as local time; $null when the text is not a limit message at
# all. The zone in brackets is ignored and the clock read as this machine's: PS 5.1 cannot resolve an
# IANA zone name, and the CLI reports the reset in the zone of the machine it runs on. A limit whose
# time cannot be read still pauses - for an hour, which is wrong in the safe direction.
function Get-UsageLimitReset {
    param([string]$Text, [datetime]$Now = (Get-Date))
    if (-not $Text -or $Text -notmatch "(?i)hit your (?:[\w-]+ )?limit") { return $null }

    # Claude says "resets 8pm" or "resets Jan 2, 8pm"; codex says "try again at 3:42 PM" or "try
    # again at Oct 23rd, 2026 3:42 PM". The year is read past, not used: a reset is never far off.
    $rx = "(?i)(?:resets|try again at)\s+(?:(?<mon>[a-z]{3})[a-z]*\.?\s+(?<day>\d{1,2})(?:st|nd|rd|th)?,?\s+(?:\d{4},?\s+)?(?:at\s+)?)?(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ap>am|pm)"
    $m = [regex]::Match($Text, $rx)
    if (-not $m.Success) { return $Now.AddMinutes(60) }

    $hour = [int]$m.Groups['h'].Value % 12
    if ($m.Groups['ap'].Value -ieq 'pm') { $hour += 12 }
    $minute = if ($m.Groups['m'].Success) { [int]$m.Groups['m'].Value } else { 0 }

    if ($m.Groups['mon'].Success) {
        $month = [array]::IndexOf(@('jan','feb','mar','apr','may','jun','jul','aug','sep','oct','nov','dec'),
                                  $m.Groups['mon'].Value.ToLowerInvariant()) + 1
        if ($month -lt 1) { return $Now.AddMinutes(60) }
        $at = New-Object DateTime($Now.Year, $month, [int]$m.Groups['day'].Value, $hour, $minute, 0)
        if ($at -lt $Now.AddDays(-1)) { $at = $at.AddYears(1) }   # "resets Jan 2" read on Dec 30
        return $at
    }

    $at = $Now.Date.AddHours($hour).AddMinutes($minute)
    if ($at -le $Now) { $at = $at.AddDays(1) }
    return $at
}

# When this provider's runs may start again, or $null when they may start now. An expired pause is
# removed here, so nothing else has to remember to clean it up.
function Get-UsageLimitPause {
    param([string]$Provider)
    $files = @(Get-UsageLimitFile $Provider)
    if ($Provider -eq 'claude') { $files += $LegacyUsageLimitFile }
    $latest = $null
    foreach ($file in $files) {
        if (-not (Test-Path $file)) { continue }
        $until = $null
        try { $until = [datetime](Get-Content -Path $file -Raw | ConvertFrom-Json).resetsAt } catch { }
        if ($until -and $until -gt (Get-Date)) { if (-not $latest -or $until -gt $latest) { $latest = $until } }
        else { Remove-Item $file -Force -ErrorAction SilentlyContinue }
    }
    return $latest
}

# Every provider in use that is paused, as key -> resume time. Empty when nothing is.
function Get-PausedProviders {
    $paused = @{}
    foreach ($p in $AgentProvidersInUse) {
        $until = Get-UsageLimitPause -Provider $p.Key
        if ($until) { $paused[$p.Key] = $until }
    }
    return $paused
}

# The pipeline skills the orchestrator may claim while some providers are paused: those whose role
# runs on a provider that is not. Reflection and the steward are not claimed, so they are left out.
function Get-OpenSkills {
    param([hashtable]$Paused)
    return @($AgentRoleKeys | Where-Object { $_ -notin @('steward', 'reflection') } |
        Where-Object { -not $Paused.ContainsKey((Get-AgentRole -Role $_).Provider.Key) })
}

function Test-OffHours {
    $now = (Get-Date).TimeOfDay
    $start = [TimeSpan]::Parse($OffHoursStart)
    $end   = [TimeSpan]::Parse($OffHoursEnd)
    if ($start -gt $end) { return ($now -ge $start -or $now -lt $end) }   # crosses midnight
    else                 { return ($now -ge $start -and $now -lt $end) }
}

# --- Agent roles, resolved last ---
#
# There is no fleet-wide provider. Each kind of run - every pipeline phase by its SKILL name, the
# steward, and reflection - names its own provider, model and effort under `agentRoles` in global
# config, so implement can run on codex while qa-test stays on claude. The dashboard's own two runs
# (the Classroom and the improvement applier) are roles too, read in C# by AgentRoles.Resolve with
# the same fallbacks as Get-AgentRole below. The two must agree.
#
# A role absent from agentRoles is read from the settings that came before it (agentProvider,
# workerModel, phaseModels, reflectionModel, workerReasoningEffort), so a config file written before
# roles existed runs exactly as it did.
#
# Down here rather than up with the rest of the config because nothing above needs it, and because
# Get-AgentProvider comes from providers.ps1, which is sourced at the top.

# The roles the heartbeat runs, in pipeline order. Mirrors AgentRoles.HeartbeatRoles in C#, which a
# test there checks against this line.
$AgentRoleKeys = @('speculate', 'implement', 'qa-test', 'refine', 'review-pr', 'chart', 'scout', 'sift', 'recheck', 'steward', 'reflection')

# How hard a run thinks when its role does not say. Never "whatever the CLI defaults to": claude's
# default moves with the model (Opus 5 ran at high, Opus 5.5 at medium). Mirrors
# AgentProviderFactory.DefaultEffort.
$DefaultReasoningEffort = 'medium'

function Get-AgentRoleText {
    param($Value)
    if ($null -eq $Value -or $Value -isnot [string]) { return '' }
    return $Value.Trim()
}

# What one role runs: { Role, Provider (Get-AgentProvider's object), Model, Effort }, every gap
# filled. A model that is unmistakably another provider's is never handed to this one - it would
# fail every run with an error that says nothing about the setting that caused it.
function Get-AgentRole {
    param([string]$Role)

    $roles = Get-Global 'agentRoles'
    # Not Get-Prop, which reads a property as a string: the entry is an object.
    $entry = if ($roles -and $roles.PSObject.Properties[$Role]) { $roles.PSObject.Properties[$Role].Value } else { $null }
    if ($entry -isnot [System.Management.Automation.PSCustomObject]) { $entry = $null }

    $providerName = if ($entry) { Get-AgentRoleText $entry.provider } else { '' }
    if (-not $providerName) { $providerName = Get-AgentRoleText (Get-Global 'agentProvider') }
    $provider = Get-AgentProvider -Name $providerName

    $candidates = if ($entry) { @(Get-AgentRoleText $entry.model) }
        elseif ($Role -eq 'reflection') { @(Get-AgentRoleText (Get-Global 'reflectionModel')) }
        else {
            $phaseModels = Get-Global 'phaseModels'
            $override = if ($phaseModels) { Get-AgentRoleText (Get-Prop $phaseModels $Role) } else { '' }
            @($override, (Get-AgentRoleText (Get-Global 'workerModel')))
        }
    $model = if ($Role -eq 'reflection') { $provider.DefaultReflectModel } else { $provider.DefaultWorkerModel }
    foreach ($c in $candidates) {
        if ($c -and (Test-AgentModelBelongsTo -ProviderKey $provider.Key -Model $c)) { $model = $c; break }
    }

    $effort = if ($entry) { Get-AgentRoleText $entry.effort } else { '' }
    if (-not $effort) { $effort = Get-AgentRoleText (Get-Global 'workerReasoningEffort') }
    if (-not $effort) { $effort = $DefaultReasoningEffort }

    return [pscustomobject]@{ Role = $Role; Provider = $provider; Model = $model; Effort = $effort }
}

# Every provider some role runs on, once each. The orchestrator checks each one's CLI is installed,
# and reaps all of their processes - a stuck codex is as much a leak as a stuck claude.
$AgentProvidersInUse = @()
foreach ($r in $AgentRoleKeys) {
    $p = (Get-AgentRole -Role $r).Provider
    if (-not ($AgentProvidersInUse | Where-Object { $_.Key -eq $p.Key })) { $AgentProvidersInUse += $p }
}

# Read by Stop-DescendantAgent when a caller does not name a pattern - including the orchestrator,
# which reaps agents it did not launch.
$script:AgentProcessPattern = @($AgentProvidersInUse | ForEach-Object { $_.ProcessPattern } | Select-Object -Unique)

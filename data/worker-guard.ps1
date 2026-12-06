# ============================================================
# The wall around an unattended run.
#
# Whetstone's whole pipeline is local: a git worktree, a docker stack, a database on
# localhost. Nothing in it has any business touching a deployed environment, and the
# heartbeat prompt says so in its hard rules. This file is what makes that a wall rather
# than a request, because every provider runs its agent with approvals switched off -
# claude with --permission-mode bypassPermissions, codex with
# --dangerously-bypass-approvals-and-sandbox, gemini with --approval-mode yolo - and the
# only thing standing between a worker and production was the paragraph asking it not to.
#
# A PreToolUse hook still fires under bypassPermissions (verified 2026-09-04: the deny
# came back to the model as the blocked reason, with the tool never running), and that
# reason text is shown to the model, so a denial also teaches mid-run.
#
# WHAT THIS DOES NOT COVER. It is a backstop, not the rule:
#   - Claude only. Codex has no hook system and Gemini's is not equivalent, so on those
#     providers the heartbeat prompt's hard rule is the whole of the enforcement.
#   - Shell commands and browser navigation only. A model that reaches a deployed
#     environment some other way is stopped by the prompt or by nothing.
# The rule lives in data/heartbeat-prompt.md. This file only catches the obvious half.
#
# FAILS CLOSED. An unreadable payload is denied, not waved through: a wedged fleet is
# loud and recoverable, and the failure this exists to prevent is neither.
#
# NOTHING HERE KNOWS ANY ONE PROJECT. Every rule in this file is about a kind of command -
# a cloud CLI, a database client aimed off-machine - and holds for whatever repo the fleet
# is pointed at. A rule that only makes sense for one repo (a script of its own that
# defaults to production, a test assembly wired to a live vendor) goes in that project's
# folder as data/projects/<key>/guard.ps1, which stays out of this repository with the rest
# of the folder. It is dot-sourced last, after every rule here has cleared the call, so it
# can only refuse what would otherwise pass - never allow something this file denies. It
# sees browser navigation, and the edit tools of a project that opts into guardEdits, as
# well as commands. See Invoke-ProjectGuards for what it is handed.
#
# providers.ps1 passes -Project so a worker is held to its own project's rules and nobody
# else's. Run WITHOUT -Project, every project's guard.ps1 applies: a guard that was not
# told who it is working for takes the strictest reading rather than the loosest.
#
# ASCII ONLY - see heartbeat-common.ps1.
# ============================================================

param(
    [string]$Project,
    [string]$ProjectsDir
)

$ErrorActionPreference = 'Stop'

function Write-Decision {
    param([string]$Decision, [string]$Reason)
    # Written by hand rather than with ConvertTo-Json: the first JSON cmdlet loads a module, and that
    # is a quarter of a second on every tool call a worker makes. The reason is the only free text,
    # escaped here with nothing but a regex, so this still answers on any PowerShell: a guard that
    # cannot print its decision has allowed the call, because the hook reads silence as allow.
    $json = '{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"' + $Decision + '"'
    if ($Reason) {
        $escaped = [regex]::Replace($Reason, '[\\"\u0000-\u001f\u007f-￿]', { param($m) '\u{0:x4}' -f [int][char]$m.Value })
        $json += ',"permissionDecisionReason":"' + $escaped + '"'
    }
    [Console]::Out.Write($json + '}}')
    [Console]::Out.Flush()
    # Not 'exit': called from a project's dot-sourced guard.ps1, 'exit' ends only that file
    # and this one carries on to print a second decision - an allow, after the deny.
    [Environment]::Exit(0)
}

function Deny {
    param([string]$What)
    $reason = @"
BLOCKED BY THE LOCAL-ONLY GUARD: $What

This machine is the whole world for an unattended run. Every environment beyond it -
production, UAT, staging, shared dev, CI - is out of reach in every direction: no writes,
no reads, no connection attempts, no credentials, no pipeline triggers. There is no
wording of this command that is allowed, and no master note or ticket description that
authorises it.

If this ticket asks for work on a deployed environment, that work is a HUMAN'S to run.
Yours is to do the investigation locally and hand them something they can execute: the
exact statements, proven against the local database, with a rollback and a verification
step, committed to this branch and written up on the ticket. Carry on with that. Do not
block the ticket to ask permission to run this - the answer is no, permanently.
"@
    Write-Decision -Decision 'deny' -Reason $reason
}

# ---- Read the call ---------------------------------------------------------

$tool    = ''
$command = $null
$url     = $null
$path    = $null
$cwd     = ''
try {
    # System.Text.Json rather than ConvertFrom-Json, for the same reason Write-Decision builds its
    # own: no module to load. PowerShell 7 only, which is all the fleet runs on.
    $doc = [System.Text.Json.JsonDocument]::Parse([Console]::In.ReadToEnd()).RootElement
    $ti = @{}
    foreach ($jp in $doc.EnumerateObject()) {
        if ($jp.Name -eq 'tool_name') { $tool = $jp.Value.ToString() }
        elseif ($jp.Name -eq 'cwd') { $cwd = $jp.Value.ToString() }
        elseif ($jp.Name -eq 'tool_input' -and $jp.Value.ValueKind -eq 'Object') {
            foreach ($jq in $jp.Value.EnumerateObject()) { $ti[$jq.Name] = $jq.Value.ToString() }
        }
    }
    if ($ti.ContainsKey('command')) { $command = $ti['command'] }
    if ($ti.ContainsKey('url'))     { $url     = $ti['url'] }
    # The file an edit tool is about to write. Only a project that asks for its edits to be
    # guarded (guardEdits in its config - see providers.ps1) sends those calls here at all.
    if ($ti.ContainsKey('file_path'))         { $path = $ti['file_path'] }
    elseif ($ti.ContainsKey('notebook_path')) { $path = $ti['notebook_path'] }
}
catch {
    Deny "the guard could not read this tool call, so it cannot clear it ($($_.Exception.Message))"
}

# ---- What counts as local --------------------------------------------------

# Any name ending in .localhost is loopback however many labels it has (RFC 6761).
$localHostPattern = '^(?:localhost|127(?:\.\d{1,3}){3}|0\.0\.0\.0|\[?::1\]?|host\.docker\.internal|(?:[A-Za-z0-9_-]+\.)+localhost|\.|\(local\)|\(localdb\)[^\s]*)$'

# A name with no dot in it cannot be resolved on the public internet - it is a docker
# compose service, a LAN name, or a SQL Server instance alias. A docker stack reaches its
# own database as something like 'local-db', so treating single-label names as remote would
# deny the database work this pipeline does constantly. The exception is the handful of words that
# name an environment outright: 'prod' as a compose service is not a thing, and a run that
# has typed it has stopped talking about this machine.
$environmentWord = '(?i)(?:^|[^a-z])(?:prod|production|uat|stag(?:e|ing)?|live|preprod|release|qa\d)(?:$|[^a-z])'

# On a worker host - another machine running workers for a board (docs/worker-hosts-plan.md) -
# one thing off this machine is in reach: the board's own API, at exactly the host and port
# worker.ps1 names here. Nothing else on that host is, not even on another port: its docker, its
# databases and its live board's other services are another machine's. Unset everywhere else.
$boardHostPort = "$env:WHETSTONE_BOARD_HOST".Trim().ToLowerInvariant()
$boardHostOnly = $boardHostPort -replace ':\d+$', ''

function Test-LocalHost {
    param([string]$Value)
    if (-not $Value) { return $true }
    $h = "$Value".Trim().Trim('"').Trim([char]39)
    $h = $h -replace '^[a-zA-Z][a-zA-Z0-9+.-]*://', ''    # strip scheme
    $h = $h -replace '^[^@/]*@', ''                        # strip user:pass@
    $h = ($h -split '[/\\?#]')[0]                          # strip path
    if ($boardHostPort -and $h -ieq $boardHostPort) { return $true }
    $h = ($h -split ',')[0]                                # sqlcmd host,port
    $h = $h -replace ':\d+$', ''                           # strip :port
    if ($h -match $localHostPattern) { return $true }
    if ($boardHostOnly -and $h -ieq $boardHostOnly) { return $false }
    if ($h -match $environmentWord)  { return $false }
    return ($h -notmatch '\.')
}

# A token counts only where a command can start: beginning of the line, or after a shell
# separator. Matching the bare word anywhere would trip over a path or a string that
# happens to contain 'az'.
#
# A command can also start after a word that only runs the next one: 'sudo ssh host' is ssh. On a
# Mac or Linux worker host that is an everyday spelling, and without it every rule below is one
# 'sudo ' away from passing. Their own flags ('sudo -E') and env's assignments are skipped too.
$prefix = '(?:(?:sudo|doas|nohup|time|command|caffeinate|nice)(?:\s+-\S+)*\s+|env(?:\s+-\S+)*(?:\s+\w+=\S*)*\s+)*'
$sep = '(?:^|[\r\n;]|&&|\|\||\||&|\(|\bthen\b|\bdo\b|\bexec\b)\s*' + $prefix

$c = "$command"

# ---- This project's own rules ----------------------------------------------

# Run last on every path out of this file that would allow, so a project file can only narrow
# what the rules here already cleared. It is dot-sourced into this scope and handed:
#
#   $c              the command, as the shell will see it ('' when the call carries none)
#   $url            where a browser navigation is going ('' otherwise)
#   $path           the file an edit tool is about to write ('' otherwise)
#   $sep            the pattern for "a command can start here" - prefix a CLI name with it
#   Deny <what>     refuse, with the standard local-only explanation; does not return
#   Write-Decision  for a refusal whose reason is not about leaving the machine
#   Test-LocalHost  whether a host, URL or connection target is this machine
#
# It should do nothing but test those and refuse. A project file that will not load denies the
# call - the same bargain as everything below.
function Invoke-ProjectGuards {
    # [IO.Path] and [IO.File] rather than Join-Path and Test-Path, which load a module of their own.
    if (-not $ProjectsDir) { $ProjectsDir = [IO.Path]::Combine($PSScriptRoot, 'projects') }
    $projectGuards = @()
    if ($Project) {
        if ($Project -notmatch '^[A-Za-z0-9._-]+$') {
            Deny "the guard was started for a project whose name it cannot trust ('$Project'), so it cannot clear this call"
        }
        $projectGuards = @([IO.Path]::Combine($ProjectsDir, $Project, 'guard.ps1'))
    }
    elseif ([IO.Directory]::Exists($ProjectsDir)) {
        $projectGuards = @([IO.Directory]::GetDirectories($ProjectsDir) | ForEach-Object { [IO.Path]::Combine($_, 'guard.ps1') })
    }
    foreach ($projectGuard in $projectGuards) {
        if (-not [IO.File]::Exists($projectGuard)) { continue }
        try { . $projectGuard }
        catch {
            Deny "a project's own guard rules ($projectGuard) could not be loaded, so this call cannot be cleared ($($_.Exception.Message))"
        }
    }
}

# ---- Browser navigation ----------------------------------------------------

if ($tool -match 'navigate') {
    if ($url -and -not (Test-LocalHost $url)) {
        Deny "pointing the browser at '$url', which is not this machine. QA drives the local stack and nothing else."
    }
    Invoke-ProjectGuards
    Write-Decision -Decision 'allow'
}

if (-not $command) {
    Invoke-ProjectGuards
    Write-Decision -Decision 'allow'
}

# ---- Stopping processes by name ---------------------------------------------

# Every run on this machine shares one process table. pkill, killall and pgrep-into-kill match a
# name or a pattern across all of it: 'pkill -f vitest' stops every worktree's test run - another
# worker's, and the steward's merge checks, which then end in SIGTERM with no test failing and
# hold a reviewed ticket for nothing. Not a local-only matter, so not Deny's wording. The way
# through is a pattern only this run's own processes can match: a port it serves on, or its own
# worktree's path. Anything else is stopped by the pid it was started as.
function Deny-SharedMachine {
    param([string]$What)
    Write-Decision -Decision 'deny' -Reason @"
BLOCKED BY THE WORKER GUARD: $What

Other workers and the steward's merge checks run on this machine at the same time as you, in
other worktrees, and a process name or pattern matches theirs as well as yours. Stop only what
you started: by the pid you started it as (kill <pid>, or your tool's own stop for a background
command), or by a pattern only your processes can match - the port your server listens on, or
this worktree's own path.
"@
}
function Test-OwnPattern {
    param([string]$Pattern)
    if ($Pattern -match '(?:-p|--port)[\s=]*\d{2,5}\b|:\d{2,5}\b|\$PWD\b|\$\{PWD\}|\$\(pwd\)') { return $true }
    if ($cwd -and $Pattern.Contains($cwd)) { return $true }
    foreach ($m in [regex]::Matches($Pattern, 'ticket-\d+')) { if ($cwd -match ([regex]::Escape($m.Value) + '(?:[\\/]|$)')) { return $true } }
    return $false
}
foreach ($m in [regex]::Matches($c, '\b(pkill|killall)\b([^\r\n;&|]*)')) {
    if (-not (Test-OwnPattern $m.Groups[2].Value)) {
        Deny-SharedMachine "'$($m.Value.Trim())' - it stops every process on this machine that matches, not only yours"
    }
}
if ($c -match '\bkill\b') {
    foreach ($m in [regex]::Matches($c, '\bpgrep\b([^\r\n;&|)]*)')) {
        if (-not (Test-OwnPattern $m.Groups[1].Value)) {
            Deny-SharedMachine "killing what '$($m.Value.Trim())' finds - it finds every process on this machine that matches, not only yours"
        }
    }
}

# ---- Hosts that are somebody's cloud by their very name --------------------

$cloudSuffix = '\.database\.windows\.net|\.rds\.amazonaws\.com|\.blob\.core\.windows\.net|\.azurewebsites\.net|\.cloudapp\.azure\.com|\.servicebus\.windows\.net|\.vault\.azure\.net|\.azurecr\.io|\.amazonaws\.com'
if ($c -match $cloudSuffix) {
    Deny "this command names a hosted cloud endpoint ($($Matches[0]))"
}

# ---- Command-position CLIs that only ever act on something remote ----------

$cliRules = @(
    @{ Pattern = 'az';      What = "the Azure CLI ('az')" },
    @{ Pattern = 'aws';     What = "the AWS CLI ('aws')" },
    @{ Pattern = 'gcloud';  What = "the Google Cloud CLI ('gcloud')" },
    @{ Pattern = 'kubectl'; What = "kubectl" },
    @{ Pattern = 'helm';    What = "helm" },
    @{ Pattern = 'pulumi';  What = "pulumi" },
    @{ Pattern = 'doctl';   What = "doctl" },
    @{ Pattern = 'ssh';     What = "ssh - a shell on another machine" },
    @{ Pattern = 'scp';     What = "scp - a copy to or from another machine" },
    @{ Pattern = 'sftp';    What = "sftp" },
    @{ Pattern = 'plink';   What = "plink" },
    @{ Pattern = 'psexec';  What = "psexec" }
)
foreach ($r in $cliRules) {
    if ($c -match ($sep + $r.Pattern + '\b')) { Deny $r.What }
}

# terraform reads and writes remote state even to plan, so only the offline verbs pass.
if ($c -match ($sep + '(?:terraform|tofu)\b')) {
    if ($c -notmatch ($sep + '(?:terraform|tofu)\s+(?:fmt|validate|version|-h|--help|-version|--version)\b')) {
        Deny "terraform against real infrastructure (only 'fmt' and 'validate' run offline)"
    }
}

# git push is already forbidden by the heartbeat prompt; this is the enforcement of it.
# It looks for push where git reads its verb, past git's own options, and anywhere in the
# command rather than only at its start, so a push handed to bash -c, xargs or a submodule
# foreach is still one. The word alone is not: a branch, a file or a commit message may say it.
$gitValue  = '(?:"[^"]*"|''[^'']*''|[^\s;&|]+)'
$gitGlobal = '(?:-[Cc]\s*' + $gitValue + '|--(?:git-dir|work-tree|namespace|config-env)(?:=|\s+)' + $gitValue + '|--?[A-Za-z][\w-]*(?:=' + $gitValue + ')?)'
$gitVerb   = '\bgit(?:\.exe)?[\x22\x27]?\s+(?:' + $gitGlobal + '\s+)*[\x22\x27]?'
if ($c -match '\bgit-(?:http-)?push\b' -or
    $c -match ($gitVerb + '(?:http-)?push\b') -or
    $c -match ($gitVerb + '(?:\$\(|`)[^)`\r\n]*\bpush\b') -or
    $c -match ($gitVerb + '(?:subtree|lfs)\b[^\r\n;&|]*\bpush\b') -or
    $c -match '\balias\.[^\s=]+[\s=][^\r\n;&|]*\bpush\b') {
    Deny "'git push' - this pipeline is entirely local and never publishes a branch"
}

# ---- SST, and package scripts that deploy ----------------------------------

# SST has no offline verb that matters: deploy, diff, dev, secret, remove, shell and refresh
# all authenticate to the cloud account and read or write its state, and 'sst dev' deploys a
# personal stage on the way. It is nearly always reached through a package runner rather
# than typed bare, so the runner is part of the pattern.
$runner = '(?:(?:pnpm|npm|yarn|bun)\s+(?:(?:run|exec|dlx)\s+)?|(?:npx|pnpx|bunx)\s+)?'
if ($c -match ($sep + $runner + 'sst(?=\s|$)')) {
    if ($c -notmatch ($sep + $runner + 'sst\s+(?:version|--version|--help|-h)(?=\s|$)')) {
        Deny "sst - every verb that does anything talks to the live cloud account, 'dev' and 'diff' included"
    }
}

# A package script named deploy:<stage> is a deploy whatever it wraps. Bare 'pnpm deploy' is
# left alone: that is pnpm's own command and copies a package into a local folder.
if ($c -match ($sep + '(?:pnpm|npm|yarn|bun)\s+(?:run\s+)?deploy:[\w-]+')) {
    Deny "a package script named deploy:<stage> - a deploy is a human's to run"
}

# ---- A phone app: Expo's cloud, and devices that are not an emulator or simulator --------

# EAS is Expo's hosted service and has no offline verb: build and submit upload the source to
# Expo's servers (and on to a store), update publishes to every installed copy, and even login,
# whoami and env read an account. The local equivalents are 'expo prebuild' and Gradle.
if ($c -match ($sep + $runner + 'eas(?:-cli)?(?=\s|$)')) {
    if ($c -notmatch ($sep + $runner + 'eas(?:-cli)?\s+(?:--version|-v|--help|-h)(?=\s|$)')) {
        Deny "eas - Expo's hosted build, submit and update service. Build the app locally with 'expo prebuild' and Gradle"
    }
}
# The expo CLI itself is local, apart from a tunnel (which puts the dev server on the public
# internet) and the verbs that sign in to or publish through an Expo account.
if ($c -match ($sep + $runner + 'expo\b[^\r\n;&|]*\s--tunnel\b')) {
    Deny "'expo start --tunnel' - it serves this machine's dev server through a public relay. An emulator reaches it over adb reverse"
}
if ($c -match ($sep + $runner + 'expo\s+(?:login|logout|register|whoami|publish|upload)\b')) {
    Deny "an expo command that signs in to or publishes through an Expo account"
}

# adb drives whatever device it is given, and only an emulator is this machine. 'connect' and
# 'pair' reach a phone over the network; -d, or a serial that is not emulator-<port>, picks a
# phone on a USB cable. Matched anywhere it runs as an executable, because it is usually
# invoked by its full path under the SDK.
foreach ($m in [regex]::Matches($c, '(?i)(?:^|[\s\\/"' + [char]39 + '&;|(])adb(?:\.exe)?["' + [char]39 + ']?\s+([^\r\n;&|]*)')) {
    $adbArgs = $m.Groups[1].Value
    $target = [regex]::Match($adbArgs, '(?i)(?:^|\s)(?:connect|pair)\s+([^\s"' + [char]39 + ']+)')
    if ($target.Success -and -not (Test-LocalHost $target.Groups[1].Value)) {
        Deny "adb reaching '$($target.Groups[1].Value)' over the network - only an emulator on this machine is in scope"
    }
    if ($adbArgs -match '(?:^|\s)-d(?=\s|$)') {
        Deny "'adb -d' - a phone on a USB cable. Name the emulator with -s emulator-<port>"
    }
    $serial = [regex]::Match($adbArgs, '(?:^|\s)-s\s+([^\s"' + [char]39 + ']+)')
    # Not Test-LocalHost: a USB phone's serial is a single label, which that reads as local.
    if ($serial.Success -and $serial.Groups[1].Value -notmatch '^(?:emulator-\d+|(?:localhost|127\.0\.0\.1):\d+)$') {
        Deny "adb on device '$($serial.Groups[1].Value)', which is not an emulator - only an emulator on this machine is in scope"
    }
}

# ---- An iPhone app: a simulator here, never a device or Apple's services ----
#
# The simulator is this machine: xcrun simctl (list, boot, shutdown, erase, install, launch,
# terminate, io screenshot / recordVideo, privacy, status_bar, spawn), xcodebuild aimed at the
# iphonesimulator SDK or an 'iOS Simulator' destination, 'expo prebuild', 'expo run:ios' onto a
# simulator, and 'pod install' (which fetches packages, as pnpm install does). What reaches a
# phone, signs in to Apple or reads the keychain's signing identities is not, and a store build,
# TestFlight or a real device is the owner's, through EAS.

# A real device: devicectl drives a phone on a cable or the network, and ios-deploy installs on one.
if ($c -match ($sep + '(?:xcrun\s+)?devicectl(?=\s|$)')) {
    Deny "'xcrun devicectl' - it drives a real iPhone. Only a simulator on this machine is in scope: xcrun simctl"
}
if ($c -match ($sep + $runner + 'ios-deploy(?=\s|$)')) {
    Deny "ios-deploy - it installs on a real iPhone. Only a simulator on this machine is in scope: xcrun simctl install"
}
# AXe drives a simulator, and a physical iPhone or iPad too when handed one's id. A simulator's id
# is a UUID (8-4-4-4-12 hex); a device's is not, so any other --udid is a phone. 'axe agent' sends
# its goal to a hosted AI, and 'axe init' writes skill files into the AI clients' own settings.
foreach ($m in [regex]::Matches($c, '(?i)' + $sep + $runner + 'axe(?=\s)([^\r\n;&|]*)')) {
    $axeArgs = $m.Groups[1].Value
    if ($axeArgs -match '(?i)^\s*(?:--\S+\s+\S+\s+)*(agent|init|list-devices)(?=\s|$)') {
        Deny "'axe $($Matches[1])' - it reaches a hosted AI, writes into AI clients' settings, or lists real phones. Drive the simulator with describe-ui, tap, type, gesture and screenshot"
    }
    foreach ($u in [regex]::Matches($axeArgs, '(?i)--udid(?:\s+|=)["' + [char]39 + ']?([^\s"' + [char]39 + ']+)')) {
        if ($u.Groups[1].Value -notmatch '^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$') {
            Deny "axe on '$($u.Groups[1].Value)', which is not a simulator's id - a real iPhone is out of scope. Find the simulator's id with: xcrun simctl list devices available"
        }
    }
}
# Apple's upload and notarisation services, under any spelling that reaches them.
if ($c -match ($sep + '(?:xcrun\s+)?(?:altool|notarytool)(?=\s|$)')) {
    Deny "altool / notarytool - they upload to Apple. A store build is the owner's, through EAS"
}
if ($c -match ($sep + '(?:bundle\s+exec\s+)?fastlane(?=\s|$)')) {
    Deny "fastlane - it signs, uploads and talks to App Store Connect. A store build is the owner's, through EAS"
}
# xcodebuild is local, apart from what signs in to Apple, exports a signed archive, or aims at a
# phone: a destination on platform=iOS that is not the simulator ('generic/platform=iOS' included).
foreach ($m in [regex]::Matches($c, '(?i)' + $sep + 'xcodebuild(?=\s|$)([^\r\n;&|]*)')) {
    $xbArgs = $m.Groups[1].Value
    if ($xbArgs -match '(?i)\s-allowProvisioning(?:Updates|DeviceRegistration)\b') {
        Deny "'xcodebuild -allowProvisioningUpdates' - it signs in to Apple's developer account. Build for the simulator, which needs no signing"
    }
    if ($xbArgs -match '(?i)\s-exportArchive\b') {
        Deny "'xcodebuild -exportArchive' - a signed build for a store or a device is the owner's, through EAS"
    }
    foreach ($d in [regex]::Matches($xbArgs, '(?i)\s-destination\s+(?:"([^"]*)"|' + [char]39 + '([^' + [char]39 + ']*)' + [char]39 + '|(\S+))')) {
        $dest = "$($d.Groups[1].Value)$($d.Groups[2].Value)$($d.Groups[3].Value)"
        if ($dest -match '(?i)platform\s*=\s*iOS(?!\s*Simulator)') {
            Deny "xcodebuild aimed at '$dest' - a real iPhone. Use -destination 'platform=iOS Simulator,name=...' or -sdk iphonesimulator"
        }
    }
}
# 'expo run:ios' builds and installs locally; --device (or -d) is how it is pointed at a phone.
if ($c -match ($sep + $runner + 'expo\s+run:ios\b[^\r\n;&|]*\s(?:--device\b|-d(?=\s|$))')) {
    Deny "'expo run:ios --device' - it installs on a real iPhone. Boot a simulator first and run 'expo run:ios' without --device"
}
# The simulator opening a URL is the simulator browsing: an app's own scheme or this machine's dev
# server, never a host somewhere else.
foreach ($m in [regex]::Matches($c, '(?i)' + $sep + '(?:xcrun\s+)?simctl\s+openurl\s+\S+\s+["' + [char]39 + ']?([^\s"' + [char]39 + ']+)')) {
    $target = $m.Groups[1].Value
    if ($target -match '(?i)^(?:https?|wss?|exps?)://' -and -not (Test-LocalHost $target)) {
        Deny "'simctl openurl' to '$target' - the simulator may open an app's own scheme or this machine's dev server, nothing beyond it"
    }
}
# The login keychain's signing identities, certificates and passwords. A simulator build needs none.
if ($c -match ($sep + 'security\s+(?:find-identity|find-certificate|find-key|find-generic-password|find-internet-password|dump-keychain|export|import|unlock-keychain|set-key-partition-list|cms)(?=\s|$)')) {
    Deny "reading or changing the keychain's signing identities and secrets - a simulator build needs no signing"
}

# ---- File transfer to somebody else's server -------------------------------

# sftp/scp/ssh are covered by the CLI rules above. These three are the gaps they leave:
#
#   - WinSCP is often vendored INSIDE a repo, so it rides into every worktree and needs no
#     install. The CLI rules only match at a command position, and this would be invoked by
#     path, so it is matched anywhere - but only as an executable, so reading integration
#     code that references the WinSCP assembly is still allowed.
#   - Windows ships an `ftp` client.
#   - An ftp:// URL handed to curl or wget slips past the HTTP rule below, which only
#     looks for http and https.
#
# Pulling files off somebody else's server - a database backup most of all - is a HUMAN's
# job. There is no ticket that makes it an unattended agent's work.
if ($c -match '(?i)winscp\.(?:exe|com)\b') {
    Deny "WinSCP - a file transfer to or from another machine"
}
# rsync comes with macOS. Between two folders on this machine it is a copy; with a host: or an
# rsync:// it is a transfer to or from another machine. A drive letter (C:\) is not a host.
if ($c -match ($sep + 'rsync\b([^\r\n;&|]*)')) {
    $rsyncArgs = $Matches[1]
    if ($rsyncArgs -match '(?i)rsync://' -or $rsyncArgs -match '(?:^|\s)["'']?(?:[\w.-]+@)?[A-Za-z0-9][\w.-]+:(?![\\/]{2})') {
        Deny "rsync to or from another machine"
    }
}
if ($c -match ($sep + 'ftp\b')) {
    Deny "the ftp client"
}
if ($c -match '(?i)ftp://') {
    Deny "an ftp:// URL, which is not this machine"
}

# ---- TFVC, which belongs to the human --------------------------------------

# For a project whose real source control is TFVC (repoType tfvc), this pipeline never
# touches it: the git mirror exists precisely so an agent's work stays out of the human's
# pending changes until they choose to check it in. The rule lives in tfvc-guard.ps1 because
# such a repo's interactive sessions can run it as a hook too. Fails closed like the rest of
# this file: a rule that cannot load clears nothing.
try { . ([IO.Path]::Combine($PSScriptRoot, 'tfvc-guard.ps1')) }
catch {
    Write-Decision -Decision 'deny' -Reason "BLOCKED: the TFVC rule (tfvc-guard.ps1) could not be loaded, so this call cannot be cleared ($($_.Exception.Message))."
}
$tfvc = Get-TfvcWrite -Command $c
if ($tfvc) {
    Write-Decision -Decision 'deny' -Reason @"
BLOCKED: $($tfvc.What).

TFVC is the human's. Your work goes into git - commit it to your branch - and the human
reviews it and checks it in from Visual Studio. The verbs that never reach the server
(add, undo, get, checkout) are no different: they rewrite the human's pending changes
before the human has chosen anything.

Read-only tf commands pass: status, diff, history, dir, info, properties, view. A worktree
is not a TFVC workspace, so even those only answer from the hub.

If this ticket needs something done in TFVC, say so on the ticket and carry on with the git
side of the work.
"@
}

# gh's read verbs are harmless; its write verbs act on a hosted repo.
if ($c -match ($sep + 'gh\s+(?:workflow|release|pr\s+merge|api|secret|cache|repo\s+(?:create|delete))\b')) {
    Deny "a 'gh' subcommand that writes to a hosted repository"
}

# ---- Database clients pointed somewhere other than this machine ------------

$dbRules = @(
    @{ Client = 'sqlcmd';        Flag = 'S' },
    @{ Client = 'Invoke-Sqlcmd'; Flag = 'ServerInstance' },
    @{ Client = 'psql';          Flag = 'h' },
    @{ Client = 'mysql';         Flag = 'h' },
    @{ Client = 'mariadb';       Flag = 'h' },
    @{ Client = 'redis-cli';     Flag = 'h' },
    @{ Client = 'mongosh';       Flag = 'host' }
)
$quoted = '("[^"]+"|' + [char]39 + '[^' + [char]39 + ']+' + [char]39 + '|[^\s]+)'
foreach ($r in $dbRules) {
    if ($c -match ($sep + [regex]::Escape($r.Client) + '\b')) {
        $m = [regex]::Match($c, '-{1,2}' + $r.Flag + '[= ]?\s*' + $quoted)
        if ($m.Success -and -not (Test-LocalHost $m.Groups[1].Value)) {
            Deny "$($r.Client) pointed at '$($m.Groups[1].Value)', which is not this machine"
        }
    }
}

# A connection string carries its server inline rather than in a flag.
foreach ($m in [regex]::Matches($c, '(?i)(?:server|data\s+source|host)\s*=\s*([^;' + [char]39 + '"\s]+)')) {
    if (-not (Test-LocalHost $m.Groups[1].Value)) {
        Deny "a connection string pointing at '$($m.Groups[1].Value)', which is not this machine"
    }
}

# The same again for a connection URL (DATABASE_URL=postgres://user:pw@host:5432/db), which
# carries its host where neither rule above looks - and is the only form a Node stack uses.
# The reason quotes the URL with its credentials cut out: the text goes back to the model
# and into the run's log.
foreach ($m in [regex]::Matches($c, '(?i)\b(?:postgres(?:ql)?|mysql|mariadb|mongodb(?:\+srv)?|rediss?|sqlserver|mssql)://[^\s"`' + [char]39 + ']+')) {
    if (-not (Test-LocalHost $m.Value)) {
        Deny "a database URL pointing at '$($m.Value -replace '://[^@/]*@', '://')', which is not this machine"
    }
}

# ---- HTTP clients aimed off-machine ----------------------------------------

# Deliberately narrow: only the tools whose whole purpose is to fetch a URL. Package
# managers reach the network legitimately every run and are none of this guard's business.
if ($c -match ($sep + '(?:curl|wget|Invoke-WebRequest|Invoke-RestMethod|iwr|irm)\b')) {
    foreach ($m in [regex]::Matches($c, '(?i)https?://[^\s' + [char]39 + '"\\)]+')) {
        if (-not (Test-LocalHost $m.Value)) {
            Deny "an HTTP request to '$($m.Value)', which is not this machine"
        }
    }
}

# ---- This project's own rules ----------------------------------------------

# See Invoke-ProjectGuards near the top of this file for what a project file is handed.
Invoke-ProjectGuards

Write-Decision -Decision 'allow'

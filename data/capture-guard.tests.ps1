# Exercises data/capture-guard.ps1, the hook of a prototype screen run (Services/PrototypeScreens.cs):
# the browser tools a screen run uses every time (must pass), and everything else (must be denied) -
# other tools, the browser tools that reach this machine, and pages off the listed hosts, this
# machine's included.
#
#   pwsh -NoProfile -ExecutionPolicy Bypass -File data/capture-guard.tests.ps1
#
# ASCII ONLY - see heartbeat-common.ps1.
$guard = Join-Path $PSScriptRoot 'capture-guard.ps1'
$hosts = 'proto.example.net,design.example.com:8443'

$cases = @(
    # --- must ALLOW: finding a screen and photographing it ---
    @{ Expect='allow'; Tool='mcp__playwright__browser_navigate'; In=@{ url='https://proto.example.net/' } },
    @{ Expect='allow'; Tool='mcp__playwright__browser_navigate'; In=@{ url='https://proto.example.net/app/plans/42?tab=agreements' } },
    @{ Expect='allow'; Tool='mcp__playwright__browser_navigate'; In=@{ url='https://eu.proto.example.net/login' } },
    @{ Expect='allow'; Tool='mcp__playwright__browser_navigate'; In=@{ url='https://design.example.com:8443/board' } },
    @{ Expect='allow'; Tool='mcp__playwright__browser_snapshot'; In=@{} },
    @{ Expect='allow'; Tool='mcp__playwright__browser_click'; In=@{ element='Advisor Login'; ref='e12' } },
    @{ Expect='allow'; Tool='mcp__playwright__browser_type'; In=@{ ref='e3'; text='Copperfield' } },
    @{ Expect='allow'; Tool='mcp__playwright__browser_wait_for'; In=@{ time='2' } },
    @{ Expect='allow'; Tool='mcp__playwright__browser_take_screenshot'; In=@{ filename='s1.png'; fullPage='true' } },
    @{ Expect='allow'; Tool='mcp__playwright__browser_navigate_back'; In=@{} },
    @{ Expect='allow'; Tool='mcp__playwright__browser_tabs'; In=@{ action='list' } },
    # The run's answer, through --json-schema's own tool. Blocking it was a real run's failure.
    @{ Expect='allow'; Tool='StructuredOutput'; In=@{ screens='[]' } },

    # --- must DENY: pages off the listed hosts ---
    @{ Expect='deny'; Tool='mcp__playwright__browser_navigate'; In=@{ url='https://login.microsoftonline.com/' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_navigate'; In=@{ url='http://localhost:5338/api/tickets' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_navigate'; In=@{ url='http://127.0.0.1:3000/' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_navigate'; In=@{ url='file:///C:/Users/someone/.claude/.credentials.json' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_navigate'; In=@{ url='https://proto.example.net.evil.test/' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_navigate'; In=@{ url='https://notproto.example.net/' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_navigate'; In=@{ url='https://design.example.com/board' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_navigate'; In=@{ url='https://user:pw@proto.example.net/' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_navigate'; In=@{ url='javascript:alert(1)' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_navigate'; In=@{} },
    @{ Expect='deny'; Tool='mcp__playwright__browser_tabs'; In=@{ action='new'; url='https://example.org/' } },

    # --- must DENY: browser tools that reach this machine rather than the page ---
    @{ Expect='deny'; Tool='mcp__playwright__browser_run_code_unsafe'; In=@{ code='require("fs")' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_file_upload'; In=@{ paths='C:\secret.txt' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_set_storage_state'; In=@{ filename='C:\state.json' } },
    @{ Expect='deny'; Tool='mcp__playwright__browser_route'; In=@{ pattern='**' } },

    # --- must DENY: anything that is not the browser ---
    @{ Expect='deny'; Tool='Bash'; In=@{ command='ls' } },
    @{ Expect='deny'; Tool='Read'; In=@{ file_path='C:\Users\someone\.claude\.credentials.json' } },
    @{ Expect='deny'; Tool='WebFetch'; In=@{ url='https://proto.example.net/' } },
    @{ Expect='deny'; Tool='mcp__tickets__get_ticket'; In=@{ ticketId='1' } }
)

function Invoke-Guard {
    param([string]$Tool, [hashtable]$In, [string]$HostList)
    $payload = @{ tool_name = $Tool; tool_input = $In } | ConvertTo-Json -Compress -Depth 4
    $out = $payload | & pwsh -NoProfile -ExecutionPolicy Bypass -File $guard -Hosts $HostList
    try { return (($out | Out-String) | ConvertFrom-Json).hookSpecificOutput.permissionDecision } catch { return "unreadable: $out" }
}

$fail = 0; $total = 0
foreach ($t in $cases) {
    $total++
    $got = Invoke-Guard -Tool $t.Tool -In $t.In -HostList $hosts
    $what = "$($t.Tool) $(($t.In.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ' ')"
    if ($got -ne $t.Expect) {
        $fail++
        Write-Host ("FAIL  expected {0,-5} got {1,-5}  {2}" -f $t.Expect, $got, $what) -ForegroundColor Red
    }
    else { Write-Host ("ok    {0,-5}  {1}" -f $got, $what) -ForegroundColor DarkGray }
}

# Started with no hosts, nothing is a page it may open.
$total++
$got = Invoke-Guard -Tool 'mcp__playwright__browser_navigate' -In @{ url='https://proto.example.net/' } -HostList ''
if ($got -ne 'deny') { $fail++; Write-Host "FAIL  no hosts: expected deny, got $got" -ForegroundColor Red }
else { Write-Host "ok    deny   no hosts given" -ForegroundColor DarkGray }

Write-Host ""
if ($fail -eq 0) { Write-Host "ALL $total CASES PASSED" -ForegroundColor Green }
else { Write-Host "$fail of $total FAILED" -ForegroundColor Red; exit 1 }

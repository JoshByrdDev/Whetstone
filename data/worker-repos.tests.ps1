# Exercises data/worker-repos.ps1 - a ticket's workspace on a project of several repos - against
# real throwaway repositories: a folder holding three repos (each with a bare origin beside it), as
# a project's projectPath does, one of them readOnly.
#
# worker.ps1 cannot be dot-sourced, so its functions are lifted out of its syntax tree as
# worker-base.tests.ps1 does, with Write-Log collected here so a test can read what was logged.
#
#   pwsh -NoProfile -ExecutionPolicy Bypass -File data/worker-repos.tests.ps1
#
# ASCII ONLY - see heartbeat-common.ps1.

$ErrorActionPreference = 'Continue'
$worker = Join-Path $PSScriptRoot 'worker.ps1'

$script:log = New-Object System.Collections.Generic.List[string]
function Write-Log { param([string]$Message) [void]$script:log.Add($Message) }
function Invoke-WithMutex { param([string]$Name, [scriptblock]$Body, [int]$TimeoutMs) return & $Body }

# The ticket API, as heartbeat-common.ps1 would reach it, recorded instead of sent.
$script:comments = New-Object System.Collections.Generic.List[string]
$script:phase = 'NeedsReview'
function Send-TicketComment { param($TicketId, $Body) [void]$script:comments.Add($Body) }
function Send-DashboardEvent { param($Type, $TicketId, $Project, [Alias('Error')]$Err) }
function Get-TicketPhase { param($TicketId) return $script:phase }
function Set-TicketPhase { param($TicketId, $Phase, $Reason) $script:phase = $Phase; return $true }

$parseErrors = $null
$tree = [System.Management.Automation.Language.Parser]::ParseFile($worker, [ref]$null, [ref]$parseErrors)
foreach ($fn in $tree.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
    . ([scriptblock]::Create($fn.Extent.Text))
}
. (Join-Path $PSScriptRoot 'process-table.ps1')
. (Join-Path $PSScriptRoot 'worker-repos.ps1')
. (Join-Path $PSScriptRoot 'worker-board.ps1')
# The one function of providers.ps1 these tests ask, which decides the prompt's conventions file.
$providers = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'providers.ps1'), [ref]$null, [ref]$null)
foreach ($fn in $providers.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $args[0].Name -eq 'Get-ConventionsFile' }, $false)) {
    . ([scriptblock]::Create($fn.Extent.Text))
}

$env:GIT_TERMINAL_PROMPT = '0'
$root = Join-Path ([IO.Path]::GetTempPath()) ("whetstone-repos-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
$script:fail = 0
$script:total = 0

function Check {
    param([string]$What, $Got, $Want)
    $script:total++
    if ("$Got" -eq "$Want") { Write-Host "ok    $What" -ForegroundColor DarkGray }
    else { $script:fail++; Write-Host "FAIL  $What - expected '$Want', got '$Got'" -ForegroundColor Red }
}

function Set-Identity {
    param([string]$Dir)
    git -C $Dir config user.email 'test@example.com'
    git -C $Dir config user.name 'Test'
    git -C $Dir config commit.gpgsign false
}

function Add-Commit {
    param([string]$Dir, [string]$File, [string]$Subject)
    Add-Content -Path (Join-Path $Dir $File) -Value $Subject -Encoding ascii
    git -C $Dir add -A *> $null
    git -C $Dir commit -m $Subject *> $null
}

function Get-Sha { param([string]$Dir, [string]$Ref) return "$(git -C $Dir rev-parse --verify --quiet $Ref 2>$null)".Trim() }

# A repo at <project>\<name> with one pushed commit on main (and on any extra base named), a bare
# origin outside the project folder, and a .gitignore that keeps setup's own files out of status.
function New-Member {
    param([string]$Project, [string]$Name, [string[]]$Bases = @())
    $hub = Join-Path $Project $Name
    New-Item -ItemType Directory -Path $hub -Force | Out-Null
    git -C $hub init -b main *> $null
    Set-Identity $hub
    Set-Content -Path (Join-Path $hub '.gitignore') -Value 'setup-*.txt' -Encoding ascii
    Add-Commit -Dir $hub -File 'README.md' -Subject "init $Name"
    $origin = Join-Path (Split-Path $Project -Parent) "origins\$Name.git"
    git init --bare -b main $origin *> $null
    git -C $hub remote add origin $origin *> $null
    git -C $hub push -u origin main *> $null
    foreach ($b in $Bases) {
        git -C $hub checkout -q -b $b *> $null
        Add-Commit -Dir $hub -File "$b.txt" -Subject "only on $b"
        git -C $hub push -u origin $b *> $null
        git -C $hub checkout -q main *> $null
    }
    return $hub
}

# Someone else's commit landing on origin's <base>, as a merged PR does.
function Push-Upstream {
    param([string]$Hub, [string]$Base = 'main', [string]$Subject)
    $other = Join-Path $root ("other-" + [guid]::NewGuid().ToString("N").Substring(0, 6))
    git clone -q -b $Base (git -C $Hub remote get-url origin) $other *> $null
    Set-Identity $other
    Add-Commit -Dir $other -File 'upstream.txt' -Subject $Subject
    git -C $other push -q origin $Base *> $null
}

function Member {
    param([string]$Dir, [string]$Hub, [string]$Base = 'main', [string[]]$Setup = @(), [switch]$ReadOnly)
    return @{ dir = $Dir; hub = $Hub; baseBranch = $Base; setup = $Setup; copy = @(); readOnly = [bool]$ReadOnly }
}

function Open-Workspace {
    param([object[]]$Members, [string]$Branch, [string]$Skill = 'speculate', [string]$Review = '', [string[]]$ReviewRepos = @(),
        [bool]$MergeLocally = $false)
    return Resolve-Workspace -Members $Members -WorktreeRoot (Join-Path $root 'wt') -Skill $Skill -TicketId '7' `
        -RecordedBranch $Branch -IssueBranchToken '' -BranchPrefix '' -ReviewBranch $Review -ReviewRepos $ReviewRepos `
        -MergeLocally $MergeLocally -SetupTimeoutMinutes 2
}

function Find { param($Ws, [string]$Dir) return @($Ws.members | Where-Object { $_.dir -eq $Dir })[0] }
function Dirs { param([object[]]$Members) return (@($Members) | ForEach-Object { $_.dir }) -join ',' }

try {
    # ---- Get-RepoMembers ------------------------------------------------------
    Write-Host "== Get-RepoMembers"
    $single = @(Get-RepoMembers -Project ([pscustomobject]@{
        projectPath = 'C:\Repos\Alpha'; baseBranch = ''; worktreeSetup = @('npm ci'); worktreeCopyFiles = @('.env')
    }) -DefaultBase 'main')
    Check 'no repos: one member' $single.Count 1
    Check '... named nothing' $single[0].dir ''
    Check '... whose hub is projectPath' $single[0].hub 'C:\Repos\Alpha'
    Check '... with the global base when the project has none' $single[0].baseBranch 'main'
    Check '... and the project-level setup and copy' "$($single[0].setup)|$($single[0].copy)" 'npm ci|.env'
    Check 'the set of one is not several' (Test-MultiRepo $single) $false

    # A root this machine has: Join-Path refuses a drive that does not exist, and a Mac has no C:.
    $reposRoot = if ($IsWindows -or $PSVersionTable.PSEdition -ne 'Core') { 'C:\Repos\Alpha' } else { '/Repos/Alpha' }
    $several = @(Get-RepoMembers -Project ([pscustomobject]@{
        projectPath = $reposRoot; baseBranch = 'develop'; worktreeSetup = @('ignored')
        repos = @(
            [pscustomobject]@{ dir = 'alpha-web'; worktreeSetup = @('pnpm install', ''); path = 'D:\elsewhere\alpha-web' },
            [pscustomobject]@{ dir = 'alpha-api'; baseBranch = 'main' },
            [pscustomobject]@{ dir = 'alpha-infra'; readOnly = $true })
    }) -DefaultBase 'trunk')
    Check 'repos: one member each, in order' (Dirs $several) 'alpha-web,alpha-api,alpha-infra'
    Check "a member's path from the claim wins" $several[0].hub 'D:\elsewhere\alpha-web'
    Check '... else it is under projectPath' $several[1].hub ([IO.Path]::Combine($reposRoot, 'alpha-api'))
    Check "a member's base falls back to the project's" $several[0].baseBranch 'develop'
    Check '... and its own wins' $several[1].baseBranch 'main'
    Check 'empty setup entries are dropped' "$($several[0].setup)" 'pnpm install'
    Check 'project-level setup is not a member''s' $several[1].setup.Count 0
    Check 'readOnly is read' "$($several[0].readOnly),$($several[2].readOnly)" 'False,True'
    Check 'several are several' (Test-MultiRepo $several) $true
    Check 'one named repo is several too' (Test-MultiRepo @($several[1])) $true

    # A ticket based on its own branch (an open slice's, docs/slice-branches.md) is based on it in
    # every repo it writes to; a read-only repo keeps its own base, because it is only ever read.
    $sliceOne = @(Get-RepoMembers -Project ([pscustomobject]@{ projectPath = 'C:\Repos\Alpha'; baseBranch = 'develop' }) `
        -DefaultBase 'trunk' -TicketBase 'slice/13-cards')
    Check 'ticket base: the set of one takes it' $sliceOne[0].baseBranch 'slice/13-cards'
    $sliceSeveral = @(Get-RepoMembers -Project ([pscustomobject]@{
        projectPath = 'C:\Repos\Alpha'; baseBranch = 'develop'
        repos = @([pscustomobject]@{ dir = 'alpha-api'; baseBranch = 'main' }, [pscustomobject]@{ dir = 'alpha-infra'; readOnly = $true })
    }) -DefaultBase 'trunk' -TicketBase 'slice/13-cards')
    Check 'ticket base: a writable member takes it over its own' $sliceSeveral[0].baseBranch 'slice/13-cards'
    Check 'ticket base: a read-only member keeps its own' $sliceSeveral[1].baseBranch 'develop'
    Check 'no ticket base: as before' (@(Get-RepoMembers -Project ([pscustomobject]@{ projectPath = 'C:\Repos\Alpha'; baseBranch = 'develop' }) -DefaultBase 'trunk' -TicketBase '')[0].baseBranch) 'develop'

    # ---- The set of one is Resolve-Worktree ------------------------------------
    Write-Host "== the set of one"
    $soloHub = New-Member -Project (Join-Path $root 'solo') -Name 'repo'
    $solo = Open-Workspace -Members @((Member '' $soloHub -Setup @('echo ran> setup-ran.txt'))) -Branch 'jb/solo-1'
    Check 'speculate: ok' $solo.ok $true
    Check "the workspace is the branch's worktree, where it always was" $solo.path (Join-Path (Join-Path $root 'wt') 'jb-solo-1')
    Check '... on the branch' "$(git -C $solo.path rev-parse --abbrev-ref HEAD)" 'jb/solo-1'
    Check '... set up inline, as before' (Test-Path (Join-Path $solo.path 'setup-ran.txt')) $true
    Check 'its one member carries the path' "$(@($solo.members).Count):$((@($solo.members)[0]).path)" "1:$($solo.path)"
    $noBranch = Open-Workspace -Members @((Member '' $soloHub)) -Branch 'jb/solo-2' -Skill 'implement'
    Check 'outside speculate a missing branch is still an error' ($noBranch.reason -match 'no feature branch') $true

    # ---- Several: speculate -----------------------------------------------------
    Write-Host "== several repos: speculate"
    $project = Join-Path $root 'alpha'
    $web = New-Member -Project $project -Name 'alpha-web'
    $api = New-Member -Project $project -Name 'alpha-api' -Bases @('develop')
    $infra = New-Member -Project $project -Name 'alpha-infra'

    # Each setup waits for the other's to have started. One after the other, the first would wait
    # for a setup that had not begun and give up - so passing proves they ran at the same time.
    # In this machine's own setup shell: cmd on Windows, sh elsewhere.
    $onWin = $IsWindows -or $PSVersionTable.PSEdition -ne 'Core'
    $barrier = {
        param([string]$Mine, [string]$Theirs)
        if ($onWin) {
            "echo.> ..\$Mine.started& echo waiting for $Theirs& (for /l %i in (1,1,60) do @(if exist ..\$Theirs.started exit /b 0) & ping -n 2 127.0.0.1 >nul)& if not exist ..\$Theirs.started exit /b 5"
        } else {
            'touch ../{0}.started; echo waiting for {1}; i=0; while [ $i -lt 60 ]; do [ -f ../{1}.started ] && exit 0; sleep 1; i=$((i+1)); done; exit 5' -f $Mine, $Theirs
        }
    }
    $count = if ($onWin) { 'echo.>> setup-count.txt' } else { 'echo >> setup-count.txt' }
    $members = @(
        (Member 'alpha-web' $web -Setup @((& $barrier 'web' 'api'), $count)),
        (Member 'alpha-api' $api -Base 'develop' -Setup @((& $barrier 'api' 'web'), $count)),
        (Member 'alpha-infra' $infra -ReadOnly))
    $script:log.Clear()
    $started = Get-Date
    $ws = Open-Workspace -Members $members -Branch 'jb/PROJ-1'
    $took = ((Get-Date) - $started).TotalSeconds
    Check 'speculate: ok' $ws.ok $true
    if (-not $ws.ok) { Write-Host "      $($ws.reason)" -ForegroundColor Red }
    Check 'the workspace is named after the branch' $ws.path (Join-Path (Join-Path $root 'wt') 'jb-PROJ-1')
    Check 'every member is in it, in order' (Dirs $ws.members) 'alpha-web,alpha-api,alpha-infra'
    $wWeb = (Find $ws 'alpha-web').path; $wApi = (Find $ws 'alpha-api').path; $wInfra = (Find $ws 'alpha-infra').path
    Check "each under its own folder name" "$wWeb|$wApi|$wInfra" "$(Join-Path $ws.path 'alpha-web')|$(Join-Path $ws.path 'alpha-api')|$(Join-Path $ws.path 'alpha-infra')"
    Check 'web is on the branch' "$(git -C $wWeb rev-parse --abbrev-ref HEAD)" 'jb/PROJ-1'
    Check 'api is on the branch' "$(git -C $wApi rev-parse --abbrev-ref HEAD)" 'jb/PROJ-1'
    Check '... forked from its own base, not main' (Get-Sha $wApi HEAD) (Get-Sha $api origin/develop)
    Check 'web forked from main' (Get-Sha $wWeb HEAD) (Get-Sha $web origin/main)
    Check 'the readOnly member is detached' "$(git -C $wInfra symbolic-ref --quiet HEAD 2>$null)" ''
    Check '... at its base' (Get-Sha $wInfra HEAD) (Get-Sha $infra origin/main)
    Check '... and its hub has no such branch' "$(Test-BranchRef -RepoDir $infra -Name 'jb/PROJ-1')" ''
    Check 'setup ran in both, at the same time' ((Test-Path (Join-Path $wWeb 'setup-count.txt')) -and (Test-Path (Join-Path $wApi 'setup-count.txt'))) $true
    Check "... each job's lines carrying its repo's name" (@($script:log | Where-Object { $_ -match '\[alpha-web\].*waiting for api' }).Count -gt 0) $true
    Check '... and the other''s' (@($script:log | Where-Object { $_ -match '\[alpha-api\].*waiting for web' }).Count -gt 0) $true
    Check '... well inside the time either would have waited alone' ($took -lt 90) $true
    Check 'nothing is touched yet' (Dirs (Get-TouchedMembers -Members $ws.members)) ''

    # ---- Several: a later phase -------------------------------------------------
    Write-Host "== several repos: a later phase"
    Add-Commit -Dir $wWeb -File 'feature.txt' -Subject 'web: the feature'
    Push-Upstream -Hub $api -Base 'develop' -Subject 'api: merged by someone else'
    Push-Upstream -Hub $web -Subject 'web: merged by someone else'
    Push-Upstream -Hub $infra -Subject 'infra: merged by someone else'
    $webBefore = Get-Sha $wWeb HEAD

    $members[0].setup = @($count); $members[1].setup = @($count)
    $again = Open-Workspace -Members $members -Branch 'jb/PROJ-1' -Skill 'implement'
    Check 'implement: ok' $again.ok $true
    if (-not $again.ok) { Write-Host "      $($again.reason)" -ForegroundColor Red }
    Check 'the same workspace' $again.path $ws.path
    Check 'nothing was created this time' $again.created $false
    Check 'a touched member is not moved' (Get-Sha $wWeb HEAD) $webBefore
    Check '... and not set up again' @(Get-Content (Join-Path $wWeb 'setup-count.txt')).Count 1
    Check 'an untouched member is brought up to its base' (Get-Sha $wApi HEAD) (Get-Sha $api origin/develop)
    Check '... and set up again, since its lockfile may have moved' @(Get-Content (Join-Path $wApi 'setup-count.txt')).Count 2
    Check 'the readOnly member follows its base' (Get-Sha $wInfra HEAD) (Get-Sha $infra origin/main)
    Check 'touched: only web' (Dirs (Get-TouchedMembers -Members $again.members)) 'alpha-web'

    Set-Content -Path (Join-Path $wApi 'new-file.cs') -Value 'x' -Encoding ascii
    Check 'an untracked file touches a member' (Dirs (Get-TouchedMembers -Members $again.members)) 'alpha-web,alpha-api'
    Remove-Item (Join-Path $wApi 'new-file.cs')
    Check "setup's own ignored files do not" (Dirs (Get-TouchedMembers -Members $again.members)) 'alpha-web'

    # A repo added to "repos" mid-ticket joins with the branch, from its base.
    $docs = New-Member -Project $project -Name 'alpha-docs'
    $withDocs = @($members) + @((Member 'alpha-docs' $docs))
    $joined = Open-Workspace -Members $withDocs -Branch 'jb/PROJ-1' -Skill 'refine'
    Check 'a member added mid-ticket: ok' $joined.ok $true
    $wDocs = (Find $joined 'alpha-docs').path
    Check '... on the branch' "$(git -C $wDocs rev-parse --abbrev-ref HEAD)" 'jb/PROJ-1'
    Check '... at its base' (Get-Sha $wDocs HEAD) (Get-Sha $docs origin/main)
    Check '... untouched' (Dirs (Get-TouchedMembers -Members $joined.members)) 'alpha-web'

    # Work that has already landed upstream is nothing to deliver: its PR merged, as a merge commit.
    $merger = Join-Path $root 'merger'
    git clone -q (git -C $web remote get-url origin) $merger *> $null
    Set-Identity $merger
    git -C $merger fetch -q $web 'jb/PROJ-1' *> $null
    git -C $merger merge -q --no-ff -m 'Merged PR: the feature' FETCH_HEAD *> $null
    git -C $merger push -q origin main *> $null
    git -C $web fetch -q origin *> $null
    Check 'a branch whose commits are all in its base is untouched' (Dirs (Get-TouchedMembers -Members $joined.members)) ''

    # ---- The readOnly fault ------------------------------------------------------
    Write-Host "== a readOnly member with changes"
    Add-Content -Path (Join-Path $wInfra 'README.md') -Value 'edited' -Encoding ascii
    Check 'it is a fault' (Dirs (Get-ReadOnlyFaults -Members $joined.members)) 'alpha-infra'
    Check '... and never touched' (Dirs (Get-TouchedMembers -Members $joined.members)) ''
    $faulted = Open-Workspace -Members $withDocs -Branch 'jb/PROJ-1' -Skill 'implement'
    Check 'the next phase refuses to start' $faulted.ok $false
    Check '... naming the repo' ($faulted.reason -match '^alpha-infra: the read-only repo') $true
    Check '... as a fault' $faulted.fault $true
    git -C $wInfra checkout -q -- README.md *> $null
    Check 'cleaned by hand, it starts again' (Open-Workspace -Members $withDocs -Branch 'jb/PROJ-1' -Skill 'implement').ok $true

    # ---- What it refuses -----------------------------------------------------------
    Write-Host "== refusals"
    $none = Open-Workspace -Members $members -Branch 'jb/PROJ-2' -Skill 'implement'
    Check 'outside speculate, no member with the branch is an error' ($none.reason -match "no feature branch 'jb/PROJ-2' in any") $true
    Check 'a local merge is refused' ((Open-Workspace -Members $members -Branch 'x' -MergeLocally $true).reason -match 'mergeInsteadOfPr') $true

    $elsewhere = Join-Path $root 'elsewhere-web'
    git -C $web worktree move $wWeb $elsewhere *> $null
    $moved = Open-Workspace -Members $members -Branch 'jb/PROJ-1' -Skill 'implement'
    Check 'a member checked out outside the workspace is refused' ($moved.reason -match "^alpha-web: branch 'jb/PROJ-1' is checked out at .*outside this ticket's workspace") $true
    git -C $web worktree move $elsewhere $wWeb *> $null

    # ---- A branch renamed from the drawer ------------------------------------------------
    # The board's rename (RenameTicketBranchAsync) is git branch -m in each writable repo plus a
    # git worktree move of every repo's worktree into the folder the new name gives. A rename that
    # left the workspace under the old name blocked the next run; this is the layout it leaves now.
    Write-Host "== a branch renamed from the drawer"
    $first = Open-Workspace -Members $members -Branch 'jb/PROJ-3'
    Check 'a ticket to rename: ok' $first.ok $true
    foreach ($h in @($web, $api)) { git -C $h branch -m 'jb/PROJ-3' 'jb/PROJ-3-renamed' *> $null }
    $stale = Open-Workspace -Members $members -Branch 'jb/PROJ-3-renamed' -Skill 'implement'
    Check 'renamed with the workspace left behind, the next run is refused' ($stale.reason -match "outside this ticket's workspace") $true
    $renamedWs = Join-Path (Join-Path $root 'wt') (Get-WorktreeDirName 'jb/PROJ-3-renamed')
    New-Item -ItemType Directory -Path $renamedWs -Force | Out-Null
    foreach ($m in $members) { git -C $m.hub worktree move (Join-Path $first.path $m.dir) (Join-Path $renamedWs $m.dir) *> $null }
    $after = Open-Workspace -Members $members -Branch 'jb/PROJ-3-renamed' -Skill 'implement'
    Check 'with the workspace moved to the new name, it starts' $after.ok $true
    if (-not $after.ok) { Write-Host "      $($after.reason)" -ForegroundColor Red }
    Check '... in the moved workspace' $after.path $renamedWs
    Check '... making nothing new' $after.created $false
    Check '... every repo where it was moved to' "$(Get-FullPathKey (Find $after 'alpha-web').path)|$(Get-FullPathKey (Find $after 'alpha-infra').path)" "$(Get-FullPathKey (Join-Path $renamedWs 'alpha-web'))|$(Get-FullPathKey (Join-Path $renamedWs 'alpha-infra'))"

    # ---- A peer review ------------------------------------------------------------------
    # Somebody else's branch in alpha-api, forked from its own base, as their pull request has it.
    Write-Host "== a peer review"
    $theirs = Join-Path $root 'their-api'
    git clone -q -b develop (git -C $api remote get-url origin) $theirs *> $null
    Set-Identity $theirs
    git -C $theirs checkout -q -b someone/theirs *> $null
    Add-Commit -Dir $theirs -File 'theirs.txt' -Subject 'their change'
    git -C $theirs push -q -u origin someone/theirs *> $null

    # The same branch name in alpha-web too, but with nothing of its own yet: the author made it in
    # both and has only changed the API so far. That is not a pull request to review.
    $theirsWeb = Join-Path $root 'their-web'
    git clone -q -b main (git -C $web remote get-url origin) $theirsWeb *> $null
    Set-Identity $theirsWeb
    git -C $theirsWeb checkout -q -b someone/theirs *> $null
    git -C $theirsWeb push -q -u origin someone/theirs *> $null

    Check 'a review of a branch on origin nowhere is refused' ((Open-Workspace -Members $members -Branch '' -Review 'someone/nothing').reason -match "'someone/nothing' was not found on origin with commits of its own") $true
    Check '... and one that names no repo of the project' ((Open-Workspace -Members $members -Branch '' -Review 'someone/theirs' -ReviewRepos @('alpha-nope')).reason -match "'alpha-nope', which is not one") $true
    Check '... and one in a read-only repo' ((Open-Workspace -Members $members -Branch '' -Review 'someone/theirs' -ReviewRepos @('alpha-infra')).reason -match 'keeps read-only') $true

    $script:log.Clear()
    $rv = Open-Workspace -Members $members -Branch '' -Skill 'review-pr' -Review 'someone/theirs'
    Check 'a review that names no repo finds the one their branch has work in: ok' $rv.ok $true
    if (-not $rv.ok) { Write-Host "      $($rv.reason)" -ForegroundColor Red }
    Check '... in a workspace named after their branch' $rv.path (Join-Path (Join-Path $root 'wt') 'review-someone-theirs')
    Check '... holding every repo, in order' (Dirs $rv.members) 'alpha-web,alpha-api,alpha-infra'
    Check '... the one under review marked, and only it - not the repo where the branch has nothing' ((@($rv.members | Where-Object { $_.underReview } | ForEach-Object { $_.dir })) -join ',') 'alpha-api'
    $rApi = (Find $rv 'alpha-api').path; $rWeb = (Find $rv 'alpha-web').path; $rInfra = (Find $rv 'alpha-infra').path
    Check 'their repo is at their branch as origin has it' (Get-Sha $rApi HEAD) (Get-Sha $api origin/someone/theirs)
    Check '... and the sha it hands back is that commit' $rv.sha (Get-Sha $api origin/someone/theirs)
    Check '... and its heads name it, alone' ((@($rv.heads) | ForEach-Object { "$($_.dir)@$($_.sha)" }) -join ',') "alpha-api@$(Get-Sha $api origin/someone/theirs)"
    Check '... detached' "$(git -C $rApi symbolic-ref --quiet HEAD 2>$null)" ''
    Check '... with no local branch of theirs made' (Get-Sha $api 'refs/heads/someone/theirs') ''
    Check 'the others are at their bases' "$(Get-Sha $rWeb HEAD)|$(Get-Sha $rInfra HEAD)" "$(Get-Sha $web origin/main)|$(Get-Sha $infra origin/main)"
    Check '... detached too' "$(git -C $rWeb symbolic-ref --quiet HEAD 2>$null)" ''
    Check 'web and api set up together' "$(Test-Path (Join-Path $rWeb 'setup-count.txt'))|$(Test-Path (Join-Path $rApi 'setup-count.txt'))" 'True|True'

    $rnote = Format-ReposNote -Members $rv.members -Branch $rv.branch
    Check 'its repos note names the repo under review, at their branch and its own base' ($rnote -match "``alpha-api`` - \*\*under review\*\*: their branch ``someone/theirs`` at ``$(Get-Sha $api origin/someone/theirs)``, base ref ``origin/develop``") $true
    Check '... the others at their bases' (($rnote -match '`alpha-web` - at its base `origin/main`') -and ($rnote -match '`alpha-infra` - at its base `origin/main`')) $true
    Check '... and says comment paths are relative to that repo' ($rnote -match 'relative to `alpha-api`') $true
    Check '... and that the commit is recorded already' ($rnote -match 'do not call `set_reviewed_commit`') $true
    Check '... and nothing about committing' ($rnote -match 'Commit in every repo') $false

    # A repo the review names is under review whatever it holds: the owner said so.
    $named = Open-Workspace -Members $members -Branch '' -Skill 'review-pr' -Review 'someone/theirs' -ReviewRepos @('alpha-web')
    Check 'a named repo joins what is found' ((@($named.members | Where-Object { $_.underReview } | ForEach-Object { $_.dir })) -join ',') 'alpha-web,alpha-api'

    # The author pushes again, and opens the other half of the change in alpha-web: the next pass
    # reads both, together, in the workspace it already has.
    Add-Commit -Dir $theirs -File 'theirs.txt' -Subject 'their second change'
    git -C $theirs push -q origin someone/theirs *> $null
    Add-Commit -Dir $theirsWeb -File 'screen.txt' -Subject 'the screen that calls it'
    git -C $theirsWeb push -q origin someone/theirs *> $null
    $rv2 = Open-Workspace -Members $members -Branch '' -Skill 'review-pr' -Review 'someone/theirs' -ReviewRepos @('alpha-api')
    Check 'the next pass: ok' $rv2.ok $true
    if (-not $rv2.ok) { Write-Host "      $($rv2.reason)" -ForegroundColor Red }
    Check '... at their new commit' (Get-Sha $rApi HEAD) (Get-Sha $theirs HEAD)
    Check '... with the other half under review too' ((@($rv2.members | Where-Object { $_.underReview } | ForEach-Object { $_.dir })) -join ',') 'alpha-web,alpha-api'
    Check '... at their branch there' (Get-Sha $rWeb HEAD) (Get-Sha $theirsWeb HEAD)
    Check '... both in its heads, in config order' ((@($rv2.heads) | ForEach-Object { "$($_.dir)@$($_.sha)" }) -join ',') "alpha-web@$(Get-Sha $theirsWeb HEAD),alpha-api@$(Get-Sha $theirs HEAD)"
    Check '... in the same workspace, set up once' "$($rv2.path)|$((Get-Content (Join-Path $rApi 'setup-count.txt')).Count)" "$($rv.path)|1"
    $rnote2 = Format-ReposNote -Members $rv2.members -Branch $rv2.branch
    Check 'its repos note says the two are reviewed together' ($rnote2 -match '`alpha-web` and `alpha-api` are under review TOGETHER') $true
    Check '... and that comment paths start with their repo' ($rnote2 -match 'starts with its repo''s folder') $true
    Check '... and the read-only one is still only read' ($rnote2 -match '`alpha-infra` - at its base') $true

    # A run that changed a repo it was only given to read: the next pass will not start on it.
    Add-Content -Path (Join-Path $rInfra 'README.md') -Value 'edited by a review' -Encoding ascii
    $dirtyRv = Open-Workspace -Members $members -Branch '' -Skill 'review-pr' -Review 'someone/theirs'
    Check 'a changed context repo stops the next pass' ($dirtyRv.reason -match '^alpha-infra: the read-only repo .* has 1 changed file') $true
    Check '... as a fault' $dirtyRv.fault $true
    git -C $rInfra checkout -- README.md *> $null
    Add-Content -Path (Join-Path $rApi 'theirs.txt') -Value 'fixed it for them' -Encoding ascii
    $dirtyApi = Open-Workspace -Members $members -Branch '' -Skill 'review-pr' -Review 'someone/theirs'
    Check '... and so does a changed repo under review' ($dirtyApi.reason -match '^alpha-api: the review worktree .* has uncommitted changes') $true
    git -C $rApi checkout -- theirs.txt *> $null

    # ---- Setup that fails -----------------------------------------------------------
    Write-Host "== setup that fails"
    $bad = @(
        (Member 'alpha-web' $web -Setup @($(if ($onWin) { 'echo web broke& exit /b 3' } else { 'echo web broke; exit 3' }))),
        (Member 'alpha-api' $api -Base 'develop' -Setup @($(if ($onWin) { 'echo api broke& exit /b 4' } else { 'echo api broke; exit 4' }))),
        (Member 'alpha-infra' $infra -ReadOnly))
    $broken = Open-Workspace -Members $bad -Branch 'jb/PROJ-3'
    Check 'both failures block it' $broken.ok $false
    Check '... named together' (($broken.reason -split "`n")[0]) 'worktree setup failed in alpha-web, alpha-api'
    Check "... each with its own command and output" (($broken.reason -match 'alpha-web: worktree setup command failed \(exit 3\)') -and ($broken.reason -match 'api broke')) $true

    $fixed = @(
        (Member 'alpha-web' $web -Setup @($count)),
        (Member 'alpha-api' $api -Base 'develop' -Setup @($count)),
        (Member 'alpha-infra' $infra -ReadOnly))
    $retry = Open-Workspace -Members $fixed -Branch 'jb/PROJ-3' -Skill 'implement'
    Check 'the next run sets up what failed' $retry.ok $true
    Check '... in both' ((Test-Path (Join-Path (Find $retry 'alpha-web').path 'setup-count.txt')) -and (Test-Path (Join-Path (Find $retry 'alpha-api').path 'setup-count.txt'))) $true

    # ---- What setup can see --------------------------------------------------------------
    # worker.ps1 sets WHETSTONE_PROJECT_DIR before the workspace is prepared, so a setup command
    # can use what the project folder keeps. One repo's setup runs inline and several run as jobs,
    # which are processes of their own: both have to see it.
    Write-Host "== what setup can see"
    $env:WHETSTONE_PROJECT_DIR = Join-Path $root 'the-project-folder'
    $seeIt = if ($onWin) { 'echo %WHETSTONE_PROJECT_DIR%> setup-dir.txt' } else { 'echo "$WHETSTONE_PROJECT_DIR" > setup-dir.txt' }
    $seen = Open-Workspace -Members @((Member 'alpha-web' $web -Setup @($seeIt)), (Member 'alpha-api' $api -Base 'develop' -Setup @($seeIt))) -Branch 'jb/PROJ-6'
    Check 'parallel setup jobs see the project folder' ((Get-Content (Join-Path (Find $seen 'alpha-web').path 'setup-dir.txt')).Trim()) $env:WHETSTONE_PROJECT_DIR
    Check '... every one of them' ((Get-Content (Join-Path (Find $seen 'alpha-api').path 'setup-dir.txt')).Trim()) $env:WHETSTONE_PROJECT_DIR
    $one = Open-Workspace -Members @((Member '' $soloHub -Setup @($seeIt))) -Branch 'jb/solo-7'
    Check 'inline setup sees it too' ((Get-Content (Join-Path $one.path 'setup-dir.txt')).Trim()) $env:WHETSTONE_PROJECT_DIR
    Remove-Item Env:WHETSTONE_PROJECT_DIR

    # ---- The prompt -------------------------------------------------------------------
    Write-Host "== the prompt"
    Check 'worker.ps1 still parses' (@($tree.FindAll({ $true }, $false)).Count -gt 0 -and $parseErrors.Count -eq 0) $true
    $template = Get-Content -Path (Join-Path $PSScriptRoot 'heartbeat-prompt.md') -Raw
    Check 'the base-ref line takes its backticks from the worker' ($template -match '- \*\*Base ref:\*\* \{\{BASE_REF\}\} - the ref') $true
    Check '... and ends in the repos and review notes, so empty ones add nothing' ($template -match 'after you finish\.\{\{REPOS_NOTE\}\}\{\{REVIEW_NOTE\}\}\r?\n') $true
    Check 'a project of one has no repos note' "[$(Format-ReposNote -Members @((Member '' $soloHub)) -Branch 'jb/solo-1')]" '[]'
    $note = Format-ReposNote -Members $retry.members -Branch 'jb/PROJ-3'
    Check 'several: the note opens a bullet of its own' ($note -match "^`n- \*\*Repos:\*\*") $true
    Check "... naming each repo's own base ref" (($note -match '`alpha-web` - base ref `origin/main`') -and ($note -match '`alpha-api` - base ref `origin/develop`')) $true
    Check '... and the read-only one as read-only' ($note -match '`alpha-infra` - \*\*read-only\*\*') $true
    Check '... and the branch they share' ($note -match 'on branch `jb/PROJ-3`') $true

    # ---- Workspace files ----------------------------------------------------------------
    Write-Host "== workspace files"
    $kit = Join-Path $root 'kit'
    New-Item -ItemType Directory -Path (Join-Path $kit 'docs') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $kit 'alpha-web') -Force | Out-Null
    Set-Content -Path (Join-Path $kit 'CLAUDE.md') -Value '# the workspace' -Encoding ascii
    Set-Content -Path (Join-Path $kit 'docs\map.md') -Value 'map' -Encoding ascii
    Set-Content -Path (Join-Path $kit 'alpha-web\stray.txt') -Value 'x' -Encoding ascii
    $script:log.Clear()
    $n = Copy-WorkspaceFiles -From $kit -To $retry.path -Skip @('alpha-web', 'alpha-api', 'alpha-infra')
    Check 'the root files are copied, nested ones too' "$n $(Test-Path (Join-Path $retry.path 'CLAUDE.md')) $(Test-Path (Join-Path $retry.path 'docs\map.md'))" '2 True True'
    Check '... never into a repo' (Test-Path (Join-Path (Find $retry 'alpha-web').path 'stray.txt')) $false
    Check '... and the skip is logged' (@($script:log | Where-Object { $_ -match "stray.txt' is inside the repo 'alpha-web'" }).Count) 1
    Check 'a conventions file at the root is found there' (Get-ConventionsFile -Provider @{ ConventionsFile = 'CLAUDE.md' } -WorkDir $retry.path) 'CLAUDE.md'
    Check 'no kit, nothing copied' (Copy-WorkspaceFiles -From (Join-Path $root 'no-kit') -To $retry.path) 0

    # ---- The hand-off, per repo ------------------------------------------------------------
    # Invoke-HandOffNets as worker.ps1 calls it, with the script variables it reads.
    Write-Host "== the hand-off, per repo"
    $ticketId = '7'; $title = 'The feature'; $skill = 'refine'; $mergeLocally = $false; $onHost = $false
    $Claim = [pscustomobject]@{ issueCommitRef = 'AB#1'; ticket = [pscustomobject]@{ implementationSummary = 'Adds the feature.' } }
    $handoff = @(
        (Member 'alpha-web' $web),
        (Member 'alpha-api' $api -Base 'develop'),
        (Member 'alpha-infra' $infra -ReadOnly))
    $h = Open-Workspace -Members $handoff -Branch 'jb/PROJ-4'
    $hWeb = (Find $h 'alpha-web').path; $hApi = (Find $h 'alpha-api').path
    Add-Commit -Dir $hWeb -File 'one.txt' -Subject 'web: part one'
    Add-Commit -Dir $hWeb -File 'two.txt' -Subject 'web: part two'
    Set-Content -Path (Join-Path $hWeb 'left.txt') -Value 'forgotten' -Encoding ascii
    Push-Upstream -Hub $web -Subject 'web: landed meanwhile'
    git -C $web fetch -q origin *> $null
    $apiBefore = Get-Sha $hApi HEAD
    $script:comments.Clear(); $script:phase = 'NeedsReview'; $script:handOffSentBack = $false
    foreach ($m in @($h.members | Where-Object { -not $_.readOnly })) {
        Invoke-HandOffNets -WorkDir $m.path -RepoDir $m.hub -EffectiveBase $m.baseBranch -Label $m.dir -Member $m
    }
    Check 'the leftover file is committed' "$(git -C $hWeb status --porcelain)" ''
    Check '... and squashed with the rest into one commit' "$(git -C $hWeb rev-list --count origin/main..HEAD)" 1
    Check '... rebased onto the base that moved' "$(git -C $hWeb merge-base --is-ancestor origin/main HEAD; $LASTEXITCODE)" 0
    Check "every comment names the repo it is about" (@($script:comments | Where-Object { $_ -notmatch '^`alpha-web`: ' }).Count) 0
    Check '... and there are three: leftovers, squash, rebase' $script:comments.Count 3
    Check 'the untouched repo is left alone' (Get-Sha $hApi HEAD) $apiBefore

    # Both writable repos conflict with their bases: the first sends the ticket back, the second says so.
    $c = Open-Workspace -Members $handoff -Branch 'jb/PROJ-5'
    foreach ($pair in @(@($web, 'main', (Find $c 'alpha-web').path), @($api, 'develop', (Find $c 'alpha-api').path))) {
        Add-Commit -Dir $pair[2] -File 'README.md' -Subject 'the ticket edits the readme'
        $other = Join-Path $root ("clash-" + [guid]::NewGuid().ToString("N").Substring(0, 6))
        git clone -q -b $pair[1] (git -C $pair[0] remote get-url origin) $other *> $null
        Set-Identity $other
        Add-Commit -Dir $other -File 'README.md' -Subject 'so did someone else'
        git -C $other push -q origin $pair[1] *> $null
        git -C $pair[0] fetch -q origin *> $null
    }
    $script:comments.Clear(); $script:phase = 'NeedsReview'; $script:handOffSentBack = $false
    foreach ($m in @($c.members | Where-Object { -not $_.readOnly })) {
        Invoke-HandOffNets -WorkDir $m.path -RepoDir $m.hub -EffectiveBase $m.baseBranch -Label $m.dir -Member $m
    }
    Check 'a conflict sends the ticket back' $script:phase 'NeedsImplementation'
    Check '... named for the repo that conflicted first' (@($script:comments | Where-Object { $_ -match '^`alpha-web`: .*going back for another implementation pass' }).Count) 1
    Check "the second repo's conflict does not blame refinement" (@($script:comments | Where-Object { $_ -match '^`alpha-api`: .*Another repo of this ticket already sent it back' }).Count) 1

    # A project of one: no label, and every comment reads exactly as it always has.
    $soloWs = Open-Workspace -Members @((Member '' $soloHub)) -Branch 'jb/solo-1' -Skill 'refine'
    Add-Commit -Dir $soloWs.path -File 'a.txt' -Subject 'solo: one'
    Add-Commit -Dir $soloWs.path -File 'b.txt' -Subject 'solo: two'
    $script:comments.Clear()
    Invoke-HandOffNets -WorkDir $soloWs.path -RepoDir $soloHub -EffectiveBase 'main'
    Check 'a project of one: squashed' "$(git -C $soloWs.path rev-list --count origin/main..HEAD)" 1
    Check '... with the comment it always had' (@($script:comments)[0] -match '^Refinement finished without tidying the branch history') $true

    # ---- Under PR review, per repo --------------------------------------------------------------
    # The reviewer saw alpha-web; this round also touches alpha-api for the first time. The reviewed
    # repo keeps its commit and gets one on top, and is not rebased even though its base moved and
    # now conflicts; the repo the reviewer never saw is squashed as usual.
    Write-Host "== the hand-off under PR review"
    $u = Open-Workspace -Members $handoff -Branch 'jb/PROJ-6'
    $uWeb = (Find $u 'alpha-web').path; $uApi = (Find $u 'alpha-api').path
    Add-Commit -Dir $uWeb -File 'README.md' -Subject 'PROJ-6: the reviewed change'
    git -C $uWeb push -q origin 'jb/PROJ-6' *> $null
    $seenWeb = Get-Sha $uWeb HEAD
    Add-Commit -Dir $uWeb -File 'fix.txt' -Subject 'PROJ-6: Address review - rename the column'
    Add-Commit -Dir $uWeb -File 'fix.txt' -Subject 'fix-up'
    Add-Commit -Dir $uApi -File 'api.txt' -Subject 'api: one'
    Add-Commit -Dir $uApi -File 'api.txt' -Subject 'api: two'
    $other = Join-Path $root ("clash-" + [guid]::NewGuid().ToString("N").Substring(0, 6))
    git clone -q -b main (git -C $web remote get-url origin) $other *> $null
    Set-Identity $other
    Add-Commit -Dir $other -File 'README.md' -Subject 'someone else edits the readme'
    git -C $other push -q origin main *> $null
    git -C $web fetch -q origin *> $null
    $reviewedOn = "alpha-web@$seenWeb"
    $script:comments.Clear(); $script:phase = 'NeedsReview'; $script:handOffSentBack = $false
    foreach ($m in @($u.members | Where-Object { -not $_.readOnly })) {
        Invoke-HandOffNets -WorkDir $m.path -RepoDir $m.hub -EffectiveBase $m.baseBranch -Label $m.dir -Member $m
    }
    Check 'the reviewed repo: one round commit on the reviewed one' (Get-Sha $uWeb 'HEAD~1') $seenWeb
    Check "... keeping the round's message" "$(git -C $uWeb log -1 --format=%s)" 'PROJ-6: Address review - rename the column'
    Check '... not rebased onto the base that moved' "$(git -C $uWeb merge-base --is-ancestor origin/main HEAD; $LASTEXITCODE)" 1
    Check '... the conflict is said, not acted on' (@($script:comments | Where-Object { $_ -match '^`alpha-web`: .*did not rebase it' }).Count) 1
    Check '... and the ticket stays with the owner' $script:phase 'NeedsReview'
    Check 'the repo the reviewer never saw is squashed as usual' "$(git -C $uApi rev-list --count origin/develop..HEAD)" 1
    $reviewedOn = $null

    # ---- a tree that was only read: a generated file rewritten in its own line endings is no edit
    $eol = Join-Path $root 'eol'
    New-Item -ItemType Directory -Path $eol -Force | Out-Null
    git -C $eol init -b main *> $null
    Set-Identity -Dir $eol
    git -C $eol config core.autocrlf false
    [IO.File]::WriteAllText((Join-Path $eol 'routes.gen.ts'), "export const a = 1;`r`nexport const b = 2;`r`n")
    [IO.File]::WriteAllText((Join-Path $eol 'app.ts'), "one`r`n")
    git -C $eol add -A *> $null
    git -C $eol commit -q -m 'committed with CRLF' *> $null
    git -C $eol config core.autocrlf true
    # The tooling writes the same content back with LF, as a router's generator does on every build.
    [IO.File]::WriteAllText((Join-Path $eol 'routes.gen.ts'), "export const a = 1;`nexport const b = 2;`n")
    Check 'git status calls the rewritten file modified' (@(git -C $eol status --porcelain | Where-Object { $_ }).Count) 1
    Check 'a line-ending rewrite is not a change' (@(Get-ReadTreeChanges -Path $eol).Count) 0
    Check '... and is left alone unless asked' (@(git -C $eol status --porcelain | Where-Object { $_ }).Count) 1
    Check '... -Restore puts it back' (@(Get-ReadTreeChanges -Path $eol -Restore).Count) 0
    Check '... so the tree is clean for the next checkout' (@(git -C $eol status --porcelain | Where-Object { $_ }).Count) 0
    [IO.File]::WriteAllText((Join-Path $eol 'app.ts'), "two`r`n")
    [IO.File]::WriteAllText((Join-Path $eol 'new.ts'), "x`r`n")
    [IO.File]::WriteAllText((Join-Path $eol 'routes.gen.ts'), "export const a = 1;`nexport const b = 2;`n")
    $real = @(Get-ReadTreeChanges -Path $eol -Restore)
    Check 'a real edit and an untracked file still count, the rewrite does not' (($real | ForEach-Object { $_.Substring(3) } | Sort-Object) -join ',') 'app.ts,new.ts'
    git -C $eol checkout -q -- app.ts; Remove-Item (Join-Path $eol 'new.ts')
    [IO.File]::WriteAllText((Join-Path $eol 'app.ts'), "three`r`n"); git -C $eol add app.ts *> $null
    Check 'a staged edit counts' (@(Get-ReadTreeChanges -Path $eol).Count) 1
}
catch {
    # A check that throws skips every check after it, which would otherwise read as a pass.
    $script:fail++
    Write-Host "FAIL  the tests stopped early: $($_.Exception.Message)" -ForegroundColor Red
}
finally {
    Get-Job | Remove-Job -Force -ErrorAction SilentlyContinue
    # Worktree .git files are read-only on Windows; -Force is what removes them.
    Remove-Item -Path $root -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ""
if ($script:fail -eq 0) { Write-Host "ALL $($script:total) CHECKS PASSED" -ForegroundColor Green }
else { Write-Host "$($script:fail) of $($script:total) FAILED" -ForegroundColor Red }
exit $script:fail

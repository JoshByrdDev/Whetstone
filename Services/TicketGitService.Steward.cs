using System.Text.RegularExpressions;

namespace Whetstone.Services;

/// <summary>One unit of a project's plan, as committed on its base branch.</summary>
/// <param name="Number">The leading number of its file name: units are worked in this order.</param>
/// <param name="Agreed">A person has marked it agreed. Only an agreed unit may be worked.</param>
/// <param name="Draft">It says it is a draft: written, and waiting for its owner.</param>
/// <param name="Idea">Only an idea: a title and a paragraph, not yet drafted. Never agreed or a draft at once.</param>
public record PlanUnit(int Number, string File, bool Agreed, bool Draft, IReadOnlyList<string> Outcomes, string Text, bool Idea = false);

/// <summary>One outcome of a unit, with the sentence its spec gives it.</summary>
public record PlanOutcomeText(string Outcome, string Text);

/// <summary>The outcomes that stand under one heading of a unit's spec.</summary>
public record PlanGroup(string Heading, IReadOnlyList<PlanOutcomeText> Outcomes);

/// <summary>What a ticket's branch changes against its base, by name and by count.</summary>
/// <param name="Tip">The branch's head commit.</param>
/// <param name="ChangeId">
/// The change itself, as a hash of its diff with the line numbers and blob ids left out: the same
/// after a rebase that moved nothing of the ticket's own, different after any rework of it. What an
/// owner's clearance of a flag is tied to (<see cref="Whetstone.Models.StewardClearance"/>).
/// </param>
public record BranchChange(IReadOnlyList<string> Files, int Behind, int Ahead, string Stat, string BaseRef,
    string? Tip = null, string? ChangeId = null);

/// <summary>Outcome of bringing another branch into the base before a steward's run.</summary>
public record SliceSyncResult(string Answer, int Commits, IReadOnlyList<string> Files, string? Why);

/// <summary>Outcome of one command run on a ticket's worktree before it is merged.</summary>
/// <param name="Output">The last lines of what the check printed.</param>
/// <param name="Failures">
/// The lines from the WHOLE output that name what failed - a failing test, an assertion, a compiler
/// error - picked out because the tail alone often ends on a summary that names none of them.
/// </param>
/// <param name="RanAlone">Set on a check that passed only once its slow tests were run again on their
/// own (<see cref="StewardCheck.RerunSlow"/>): those test files. What goes on the record.</param>
public record CheckRun(bool Ok, bool TimedOut, string Output, IReadOnlyList<string>? Failures = null,
    IReadOnlyList<string>? RanAlone = null);

/// <summary>Runs one of a project's merge checks, as every place that runs them does.</summary>
public static class MergeCheckRuns
{
    /// <summary>The environment variable a <see cref="StewardCheck.RerunSlow"/> command is handed its
    /// test files in, separated by spaces. Each is a path as the runner printed it, which the
    /// pattern that finds it keeps to letters, digits and <c>@ . / \ -</c>, so it is safe unquoted.</summary>
    public const string SlowTestsVariable = "WHETSTONE_SLOW_TESTS";

    /// <summary>
    /// Set (to <c>1</c>) in every merge check's environment, and in nothing else's: this command is
    /// one a merge is waiting on, and a ticket reaches Done only through it. A project whose checks
    /// queue for something the machine has one of - one whole test suite at a time - can let a merge
    /// check go next rather than behind every worker's run, which once kept one merge waiting long
    /// enough that the steward's run ended first, twice, and the merge was thrown away both times.
    /// </summary>
    public const string MergeCheckVariable = "WHETSTONE_MERGE_CHECK";

    /// <summary>
    /// Run <paramref name="c"/> in <paramref name="dir"/>. When it fails only on tests that ran out of
    /// their own time and the project says how to run them alone, they are run again at once, and
    /// the answer is the re-run's: passed (with <see cref="CheckRun.RanAlone"/>), a real failure, or
    /// slow again. A re-run that names nothing failing proved nothing, so the first answer stands.
    /// </summary>
    public static async Task<CheckRun> RunMergeCheckAsync(this IStewardGit git, string dir, StewardCheck c,
        IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var timeout = TimeSpan.FromMinutes(c.TimeoutMinutes);
        env = new Dictionary<string, string>(env) { [MergeCheckVariable] = "1" };
        var run = await git.RunCheckAsync(dir, c.Run, timeout, env, ct);
        if (run.Ok || c.RerunSlow.Length == 0 || !CheckFailures.OnlySlow(run.Failures, c.SlowFault)) return run;
        var files = CheckFailures.TestFiles(run.Failures);
        if (files.Count == 0) return run;

        var alone = new Dictionary<string, string>(env) { [SlowTestsVariable] = string.Join(" ", files) };
        var again = await git.RunCheckAsync(dir, c.RerunSlow, timeout, alone, ct);
        if (again.Ok) return again with { RanAlone = files };
        return again.TimedOut || again.Failures is { Count: > 0 } ? again : run;
    }
}

/// <summary>A worktree the board made to run a merge's checks in, and how to give it back. <c>Dir</c> is null with <c>Error</c> when it could not be made.</summary>
public record CheckTree(string? Dir, Func<Task> Release, string? Error);

/// <summary>Picks out of a check's whole output the lines that say what failed.</summary>
public static class CheckFailures
{
    /// <summary>A terminal escape: colour and the like. Runners print them even into a pipe when a
    /// wrapper forces colour (turbo does), and every pattern below reads from the start of a line.</summary>
    private static readonly Regex Escape = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);

    /// <summary>A task runner's prefix on every line of a task's output: turbo's <c>@scope/pkg:task: </c>.</summary>
    private static readonly Regex TaskPrefix = new(@"^@?[\w.-]+(/[\w.-]+)?:[A-Za-z][\w:.-]*:\s", RegexOptions.Compiled);

    /// <summary>
    /// The line as the test runner wrote it: no colour, and no task runner's prefix in front. A
    /// vitest timeout run under turbo reaches here as <c>@scope/pkg:test: ESC[31m FAIL ...</c>, and
    /// read raw it named no test and was never seen as only slow - so every busy-machine flake went
    /// to the owner.
    /// </summary>
    public static string Bare(string line) => TaskPrefix.Replace(Plain(line), "", 1);

    /// <summary>The line without colour, its task runner's prefix kept: it says which package failed.</summary>
    public static string Plain(string line) => Escape.Replace(line, "");

    private static readonly System.Text.RegularExpressions.Regex Failing = new(
        @"(^\s*(FAIL|FAILED|not ok)\b)|(^\s*[\u25CF\u2715\u2717\u00D7\u274C]\s)|AssertionError|Assertion failed|" +
        @"\bExpected[: ]|\bReceived:|\berror (TS|CS)\d+|\b[1-9]\d* (failed|failing)\b|^\s*Error:|\bFailed [A-Za-z_.]+\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>A line that names one failing test: a runner's FAIL / not ok line, or a failure bullet.</summary>
    private static readonly System.Text.RegularExpressions.Regex Head = new(
        @"^\s*(FAIL|FAILED|not ok)\b|^\s*[●✕✗×❌]\s",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>What a failure other than a slow test prints: an assertion, a compiler error, an error
    /// thrown (a crashed worker included), unless it is the slow pattern's own "Error: Test timed out".</summary>
    private static readonly System.Text.RegularExpressions.Regex Real = new(
        @"AssertionError|Assertion failed|\bExpected[: ]|\bReceived:|\berror (TS|CS)\d+|^\s*\w*Error\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Whether every failing test in <paramref name="failures"/> (as <see cref="Pick"/> chose them)
    /// failed only by running out of its own time: each one names <paramref name="slowFault"/> on its
    /// line or the two after it, and nothing in them is an assertion, a compiler error or another error
    /// thrown. False when no
    /// failing test is named at all - then there is nothing to say it was only slow.
    /// </summary>
    public static bool OnlySlow(IReadOnlyList<string>? failures, string slowFault)
    {
        if (failures is not { Count: > 0 } f || string.IsNullOrWhiteSpace(slowFault)) return false;
        var slow = new System.Text.RegularExpressions.Regex(slowFault, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var bare = f.Select(Bare).ToList();
        if (bare.Any(l => Real.IsMatch(l) && !slow.IsMatch(l))) return false;
        var heads = Enumerable.Range(0, bare.Count).Where(i => Head.IsMatch(bare[i])).ToList();
        if (heads.Count == 0) return false;
        bool SaysSlow(int i) => Enumerable.Range(i, 3).Where(j => j < bare.Count).Any(j => slow.IsMatch(bare[j]));
        // A runner that lists each test as it finishes (vitest's "x name 20022ms") gives no reason
        // there: the reason is in its summary, on the same test's FAIL line. So a list line with no
        // file is only slow when a line that says so names the same test.
        var slowNames = heads.Where(SaysSlow).Select(i => Named(bare[i]).Name).ToHashSet(StringComparer.Ordinal);
        return heads.All(i => SaysSlow(i) || Named(bare[i]) is { File: null } n && slowNames.Contains(n.Name));
    }

    /// <summary>
    /// A failing test's line, as its file (null when the line names none) and its own name: what
    /// follows the last <c>&gt;</c>, without a duration after it. The same test's run-list line and
    /// its summary line agree on the name, which is how one is paired with the other.
    /// </summary>
    private static (string? File, string Name) Named(string head)
    {
        var rest = Head.Replace(head, "", 1).Trim();
        var file = TestFile.Match(rest);
        rest = Regex.Replace(rest, @"\s+\d+(\.\d+)?m?s$", "");
        var gt = rest.LastIndexOf(" > ", StringComparison.Ordinal);
        return (file.Success ? file.Value.Replace('\\', '/') : null, (gt >= 0 ? rest[(gt + 3)..] : rest).Trim());
    }

    /// <summary>
    /// The failing tests <paramref name="failures"/> (as <see cref="Pick"/> chose them) name, one per
    /// runner FAIL line or failure bullet: its test file where the line has one, else the line itself.
    /// What tells one flake from the same test failing again.
    /// </summary>
    public static IReadOnlyList<string> Tests(IReadOnlyList<string>? failures)
    {
        if (failures is not { Count: > 0 }) return Array.Empty<string>();
        var tests = new List<string>();
        foreach (var line in failures.Select(Bare))
        {
            if (!Head.IsMatch(line)) continue;
            var file = TestFile.Match(line);
            var name = file.Success ? file.Value.Replace('\\', '/') : Regex.Replace(Head.Replace(line, "", 1), @"\s+", " ").Trim();
            if (name.Length > 200) name = name[..200];
            if (name.Length > 0 && !tests.Contains(name, StringComparer.OrdinalIgnoreCase)) tests.Add(name);
        }
        return tests;
    }

    /// <summary>
    /// The test files the failing tests are in, for running them again: only where every failing test
    /// names its file. One that names none cannot be run on its own, so then there are none.
    /// </summary>
    public static IReadOnlyList<string> TestFiles(IReadOnlyList<string>? failures)
    {
        if (failures is not { Count: > 0 }) return Array.Empty<string>();
        var named = failures.Select(Bare).Where(l => Head.IsMatch(l)).Select(Named).ToList();
        var filed = named.Where(n => n.File is not null).ToList();
        // A run-list line with no file is the same test as a summary line that has one, or it
        // cannot be run on its own.
        if (filed.Count == 0 || named.Any(n => n.File is null && !filed.Any(x => x.Name == n.Name)))
            return Array.Empty<string>();
        return filed.Select(n => n.File!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A test file's path on a failing test's line, without the line number after it.</summary>
    private static readonly Regex TestFile = new(@"[\w@./\\-]+\.(test|spec|tests)\.[A-Za-z]+|[\w@./\\-]+Tests?\.cs",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Each line that names a failure, with the line after it for context, in order, each cut to a
    /// readable length and the whole held to <paramref name="max"/> lines.
    /// </summary>
    public static IReadOnlyList<string> Pick(IReadOnlyList<string> lines, int max = 60)
    {
        var picked = new List<string>();
        var taken = new HashSet<int>();
        for (var i = 0; i < lines.Count && picked.Count < max; i++)
        {
            if (!Failing.IsMatch(Bare(lines[i]))) continue;
            foreach (var j in new[] { i, i + 1 })
            {
                if (j >= lines.Count || !taken.Add(j) || picked.Count >= max) continue;
                var l = Plain(lines[j]).TrimEnd();
                picked.Add(l.Length > 300 ? l[..300] + " ..." : l);
            }
        }
        return picked;
    }
}

/// <summary>
/// The git a project's steward needs, and nothing else it could ask for.
/// <para>
/// Everything here reads the base branch as COMMITTED, in the hub, and the two things that write
/// (<see cref="CommitFileAsync"/>, and every merge) refuse unless the hub is on its
/// base branch with a clean tree - the same condition <see cref="MergeAsync"/> holds, for the same
/// reason: the hub is a person's checkout too, and nothing unattended moves it or commits over
/// work in progress.
/// </para>
/// </summary>
public partial class TicketGitService
{
    private (ProjectConfig Cfg, string Repo, string Base) HubOf(string projectKey)
    {
        var cfg = _registry.GetProjectConfig(projectKey);
        return (cfg, cfg.ProjectPath?.Trim().TrimEnd('\\', '/') ?? "", ResolveBaseBranch(cfg));
    }

    /// <summary>
    /// <see cref="HubOf"/> for one ticket's branch: its base is the ticket's own - its open slice's
    /// branch on a project with slice branches - so what the steward reads of a finished ticket
    /// (its change, its diff, how far behind it is) is measured against where it will merge.
    /// </summary>
    private async Task<(ProjectConfig Cfg, string Repo, string Base)> TicketHubOfAsync(string projectKey, string branch, CancellationToken ct)
    {
        var (cfg, repo, baseBranch) = HubOf(projectKey);
        var target = await ForTicketAsync(cfg, TargetsOf(cfg).FirstOrDefault(), branch, ct);
        return (cfg, repo, target?.BaseBranch ?? baseBranch);
    }

    /// <summary>Why the hub cannot be written to right now, or null when it can.</summary>
    private async Task<string?> HubNotWritableAsync(string repo, string baseBranch, CancellationToken ct)
    {
        if (!IsGitRepo(repo)) return $"There is no git repo at '{repo}'.";
        // One git process for the branch and the changes - each costs most of a second on a busy
        // machine, and an owner's answer waits on two of these checks - and the merge read off disk.
        var status = await GitAsync(repo, ct, "status", "--porcelain=v2", "--branch", "--untracked-files=no");
        if (!status.Ok) return Explain(status, $"could not read {repo}'s status");
        var lines = status.Stdout.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
        var head = lines.FirstOrDefault(l => l.StartsWith("# branch.head "))?["# branch.head ".Length..].Trim() ?? "";
        if (head != baseBranch)
            return $"{repo} is on '{(head.Length > 0 && head != "(detached)" ? head : "a detached HEAD")}', not '{baseBranch}'.";
        if (await GitDirAsync(repo, ct) is { } gitDir && File.Exists(Path.Combine(gitDir, "MERGE_HEAD")))
            return $"A merge is in progress in {repo}.";
        // v2's entries end in the path, after a fixed number of fields per kind (1 changed, 2 renamed, u unmerged).
        var dirty = lines.Where(l => !l.StartsWith('#')).Select(l => l[0] switch
        {
            '1' => l.Split(' ', 9).Last(),
            '2' => l.Split(' ', 10).Last().Split('\t')[0],
            'u' => l.Split(' ', 11).Last(),
            _ => l,
        }).ToList();
        return dirty.Count > 0
            ? $"{repo} has uncommitted changes: {string.Join(", ", dirty.Take(8))}"
            : null;
    }

    // A repo's git directory does not move, so it is asked for once. Worktrees and submodules keep
    // theirs somewhere other than <repo>/.git, which is why it is asked rather than assumed.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> GitDirs = new(StringComparer.OrdinalIgnoreCase);

    private async Task<string?> GitDirAsync(string repo, CancellationToken ct)
    {
        if (GitDirs.TryGetValue(repo, out var known)) return known;
        var r = await GitAsync(repo, ct, "rev-parse", "--absolute-git-dir");
        if (!r.Ok || r.Stdout.Trim() is not { Length: > 0 } dir) return null;
        return GitDirs[repo] = dir;
    }

    /// <summary>
    /// Cut <paramref name="branch"/> - a slice's own branch - from the base's local tip in the hub.
    /// <para>
    /// The local tip, because a slice branch is only made on a project that merges locally, where
    /// the local base is what every ticket lands on and origin's may be dozens of merges behind
    /// (<see cref="BaseRefAsync"/>). Only a ref is written, so nothing about the hub's checkout or
    /// its working tree has to be asked first. A branch already there is taken as cut - an agreement
    /// pressed twice, or one cut by hand - however far it has moved since, and never reset: a slice
    /// branch has tickets merged into it.
    /// </para>
    /// </summary>
    public async Task<(string? Sha, string? Refusal)> CutSliceBranchAsync(string projectKey, string branch, string? from = null,
        CancellationToken ct = default)
    {
        var (_, repo, projectBase) = HubOf(projectKey);
        // A slice built on another is cut from that one's tip (docs/slice-branches.md, section 3).
        var baseBranch = string.IsNullOrWhiteSpace(from) ? projectBase : from.Trim();
        if (!IsGitRepo(repo)) return (null, $"There is no git repo at '{repo}'.");
        if (!branch.StartsWith(SliceBranches.Prefix, StringComparison.Ordinal)
            || !(await GitAsync(repo, ct, "check-ref-format", "--branch", branch)).Ok)
            return (null, $"'{branch}' is not a slice branch's name.");

        var have = await GitAsync(repo, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}");
        if (have.Ok && have.Stdout.Trim() is { Length: > 0 } existing) return (existing, null);

        var tip = await GitAsync(repo, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{baseBranch}");
        if (!tip.Ok || tip.Stdout.Trim() is not { Length: > 0 } sha)
            return (null, $"The base branch '{baseBranch}' is not a local branch in {repo}, so there is nothing to cut '{branch}' from.");
        var cut = await GitAsync(repo, ct, "branch", "--no-track", branch, sha);
        if (!cut.Ok) return (null, Explain(cut, $"could not cut '{branch}'"));
        _log.LogInformation("Cut {Branch} from {Base} at {Sha} in {Repo}", branch, baseBranch, sha, repo);
        return (sha, null);
    }

    /// <summary>The base branch's head in the hub, or null when it cannot be read.</summary>
    public async Task<string?> BaseHeadAsync(string projectKey, CancellationToken ct = default)
    {
        var (cfg, repo, baseBranch) = HubOf(projectKey);
        // A project of several repos - only ever a feature-branch steward's - has a head per repo.
        // Read together, as one mark: any of them moving is the base moving. Null when any cannot
        // be read, which never rests.
        if (cfg.IsMultiRepo)
        {
            var heads = new List<string>();
            foreach (var target in TargetsOf(cfg).Where(t => !t.ReadOnly))
            {
                if (!IsGitRepo(target.Path)) return null;
                var h = await GitAsync(target.Path, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{target.BaseBranch}");
                if (!h.Ok) return null;
                heads.Add($"{target.Dir}@{h.Stdout.Trim()}");
            }
            return heads.Count == 0 ? null : string.Join(",", heads);
        }
        if (!IsGitRepo(repo)) return null;
        var r = await GitAsync(repo, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{baseBranch}");
        return r.Ok ? r.Stdout.Trim() : null;
    }

    /// <summary>
    /// The hub's local heads of <paramref name="branches"/>, in their order, read by one git process -
    /// asked on every heartbeat pass. Null for a branch that is not there or when the hub cannot be read.
    /// </summary>
    public async Task<IReadOnlyList<string?>> BranchHeadsAsync(string projectKey, IReadOnlyList<string> branches, CancellationToken ct = default)
    {
        var none = branches.Select(_ => (string?)null).ToList();
        if (branches.Count == 0) return none;
        var (_, repo, _) = HubOf(projectKey);
        if (!IsGitRepo(repo)) return none;
        var r = await GitAsync(repo, ct, new[] { "for-each-ref", "--format=%(refname) %(objectname)" }
            .Concat(branches.Select(b => $"refs/heads/{b}")).ToArray());
        if (!r.Ok) return none;
        var heads = r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split(' ', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
        return branches.Select(b => heads.TryGetValue($"refs/heads/{b}", out var sha) ? sha : null).ToList();
    }

    /// <summary>
    /// The project's slices: every spec in the configured folder, read from the base branch's last
    /// commit. Empty when the project names no slices folder or the folder does not exist yet.
    /// </summary>
    public async Task<IReadOnlyList<PlanUnit>> PlanAsync(string projectKey, CancellationToken ct = default)
    {
        var plan = _registry.GetProjectConfig(projectKey).Steward.Plan;
        var (_, repo, baseBranch) = HubOf(projectKey);
        if (!plan.Configured || !IsGitRepo(repo)) return Array.Empty<PlanUnit>();

        // A plan is read as committed, and the listing of its folder on the base names every file's
        // content by its blob id: one git process says whether anything in the plan changed. Keyed
        // on that rather than on the base's commit, because on a busy board the base moves with
        // every merge and almost none of those touch a slice - and on a loaded machine a git process
        // costs most of a second. The Steward page alone asks for the plan a dozen times on opening.
        var ls = await GitAsync(repo, ct, "ls-tree", $"refs/heads/{baseBranch}", $"{plan.UnitsDir}/");
        if (!ls.Ok) return Array.Empty<PlanUnit>();
        var key = string.Join('\n', repo, ls.Stdout, plan.UnitsDir, plan.UnitFile, plan.Agreed, plan.Draft, plan.Outcome, plan.Idea);
        if (PlanCache.TryGetValue(key, out var known)) return known;

        var (units, whole) = await ReadPlanAsync(repo, ls.Stdout, plan, ct);
        // A read that missed a file is answered as it stands but not kept: the next one tries again.
        if (whole)
        {
            if (PlanCache.Count > 64) PlanCache.Clear();
            PlanCache[key] = units;
        }
        return units;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<PlanUnit>> PlanCache = new();

    // A blob's text never changes, so a slice is read again only when its content does.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> BlobCache = new();

    /// <summary>
    /// The plan's units from a listing of its folder (<c>ls-tree</c>: mode, type, blob id, tab,
    /// path), and whether every file in it could be read.
    /// </summary>
    private async Task<(IReadOnlyList<PlanUnit> Units, bool Whole)> ReadPlanAsync(string repo, string listing, StewardPlan plan, CancellationToken ct)
    {
        var whole = true;
        var unitFile = new Regex(plan.UnitFile, RegexOptions.IgnoreCase);
        var units = new List<PlanUnit>();
        foreach (var line in listing.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0))
        {
            var tab = line.IndexOf('\t');
            var head = tab < 0 ? Array.Empty<string>() : line[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (head.Length < 3 || head[1] != "blob") continue;
            var (blob, path) = (head[2], line[(tab + 1)..]);
            var m = unitFile.Match(path[(path.LastIndexOf('/') + 1)..]);
            if (!m.Success || m.Groups.Count < 2 || !int.TryParse(m.Groups[1].Value, out var number)) continue;
            if (!BlobCache.TryGetValue(blob, out var text))
            {
                var show = await GitAsync(repo, ct, "cat-file", "blob", blob);
                if (!show.Ok) { whole = false; continue; }
                if (BlobCache.Count > 512) BlobCache.Clear();
                BlobCache[blob] = text = show.Stdout;
            }
            units.Add(ReadUnit(plan, number, path, text));
        }
        return (units.OrderBy(u => u.Number).ToList(), whole);
    }

    /// <summary>One spec's text as a unit. Agreed wins over draft: a spec cannot be both, and a
    /// stray "draft" further down an agreed one must not un-agree it.</summary>
    public static PlanUnit ReadUnit(StewardPlan plan, int number, string file, string text)
    {
        const RegexOptions o = RegexOptions.IgnoreCase | RegexOptions.Multiline;
        var agreed = Regex.IsMatch(text, plan.Agreed, o);
        var outcomes = Regex.Matches(text, plan.Outcome, RegexOptions.Multiline)
            .Select(m => m.Groups.Count > 1 ? m.Groups[1].Value : m.Value).Distinct().ToList();
        var draft = !agreed && Regex.IsMatch(text, plan.Draft, o);
        return new PlanUnit(number, file, agreed, draft, outcomes, text, !agreed && !draft && Regex.IsMatch(text, plan.Idea, o));
    }

    /// <summary>
    /// A draft spec's text with its status rewritten to agreed, or null when that cannot be done by
    /// rule. The bold run that says "draft" is replaced whole by the plan's agreed line, and the
    /// result has to read as agreed and not as a draft by the plan's own patterns - so a spec
    /// whose status is written some other way is left for its owner to edit by hand, never guessed at.
    /// </summary>
    public static string? MarkAgreed(StewardPlan plan, string text, DateTime day)
    {
        const RegexOptions o = RegexOptions.IgnoreCase | RegexOptions.Multiline;
        var m = Regex.Match(text, plan.Draft, o);
        if (!m.Success) return null;
        // The status is a bold run: from where the draft pattern starts to the "**" that closes it,
        // on the same line.
        var lineEnd = text.IndexOf('\n', m.Index);
        if (lineEnd < 0) lineEnd = text.Length;
        var from = m.Index + (m.Value.StartsWith("**") ? 2 : 0);
        var close = text.IndexOf("**", Math.Min(from, text.Length), StringComparison.Ordinal);
        if (close < 0 || close >= lineEnd) return null;

        var line = plan.AgreedLine.Replace("{date}", day.ToString("yyyy-MM-dd"));
        var marked = text[..m.Index] + line + text[(close + 2)..];
        var read = ReadUnit(plan, 0, "", marked);
        return read.Agreed && !Regex.IsMatch(marked, plan.Draft, o) ? marked : null;
    }

    /// <summary>
    /// <paramref name="text"/> with its agreed status line rewritten to say the slice was abandoned
    /// on <paramref name="day"/>, or null when the line cannot be found or the result would still read
    /// as agreed or as a draft - so nothing goes on filing against it.
    /// </summary>
    public static string? MarkAbandoned(StewardPlan plan, string text, DateTime day)
    {
        const RegexOptions o = RegexOptions.IgnoreCase | RegexOptions.Multiline;
        var m = Regex.Match(text, plan.Agreed, o);
        if (!m.Success) return null;
        var lineEnd = text.IndexOf('\n', m.Index);
        if (lineEnd < 0) lineEnd = text.Length;
        var from = m.Index + (m.Value.StartsWith("**") ? 2 : 0);
        var close = text.IndexOf("**", Math.Min(from, text.Length), StringComparison.Ordinal);
        if (close < 0 || close >= lineEnd) return null;

        var marked = text[..m.Index] + $"**Status: abandoned {day:yyyy-MM-dd}.**" + text[(close + 2)..];
        var read = ReadUnit(plan, 0, "", marked);
        return !read.Agreed && !read.Draft && !read.Idea ? marked : null;
    }

    /// <summary>
    /// An agreed spec's text with a <c>Built on: slice N</c> line set just above its status line, in
    /// the same blockquote when the status is quoted - or null when there is no agreed status line,
    /// or the result would not read as agreed and built on <paramref name="parent"/> alone.
    /// </summary>
    public static string? MarkBuiltOn(StewardPlan plan, string text, int parent)
    {
        const RegexOptions o = RegexOptions.IgnoreCase | RegexOptions.Multiline;
        var m = Regex.Match(text, plan.Agreed, o);
        if (!m.Success) return null;
        var lineStart = m.Index == 0 ? 0 : text.LastIndexOf('\n', m.Index - 1) + 1;
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var quoted = text[lineStart..m.Index].TrimStart().StartsWith('>');
        var line = quoted ? $"> **Built on: slice {parent}.**{nl}>{nl}" : $"**Built on: slice {parent}.**{nl}{nl}";
        var marked = text[..lineStart] + line + text[lineStart..];
        return ReadUnit(plan, 0, "", marked).Agreed && SliceBranches.ParentsNamed(marked).SequenceEqual(new[] { parent })
            ? marked : null;
    }

    /// <summary>A unit's own name: its spec's first heading, or its file name when it has none.</summary>
    public static string UnitTitle(PlanUnit unit)
    {
        var m = Regex.Match(unit.Text, @"^#\s+(.+?)\s*$", RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value.Trim() : Path.GetFileNameWithoutExtension(unit.File);
    }

    /// <summary>
    /// A unit's outcomes as its spec lays them out: each with its sentence, under the heading it
    /// stands beneath. An id is taken once, where it is first defined, as <see cref="ReadUnit"/>
    /// counts it. An outcome's sentence runs on over the lines that continue its bullet.
    /// </summary>
    public static IReadOnlyList<PlanGroup> UnitGroups(StewardPlan plan, PlanUnit unit)
    {
        var outcome = new Regex(plan.Outcome);
        var groups = new List<(string Heading, List<PlanOutcomeText> Outcomes)>();
        var seen = new HashSet<string>();
        var heading = "";
        (string Id, System.Text.StringBuilder Text)? open = null;

        void Close()
        {
            if (open is not { } o) return;
            if (groups.Count == 0 || groups[^1].Heading != heading) groups.Add((heading, new()));
            groups[^1].Outcomes.Add(new(o.Id, Regex.Replace(o.Text.ToString(), @"\s+", " ").Trim()));
            open = null;
        }

        foreach (var raw in unit.Text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var h = Regex.Match(line, @"^#{1,6}\s+(.+?)\s*$");
            var m = outcome.Match(line);
            if (h.Success) { Close(); heading = h.Groups[1].Value; }
            else if (m.Success)
            {
                Close();
                var id = m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
                if (seen.Add(id)) open = (id, new System.Text.StringBuilder(line[(m.Index + m.Length)..]));
            }
            // A blank line or the next bullet ends the sentence; an indented line carries it on.
            else if (open is not null && line.Length > 0 && char.IsWhiteSpace(line[0]) && line.Trim().Length > 0
                     && !Regex.IsMatch(line, @"^\s*[-*]\s")) open.Value.Text.Append(' ').Append(line.Trim());
            else Close();
        }
        Close();
        return groups.Select(g => new PlanGroup(g.Heading, g.Outcomes)).ToList();
    }

    /// <summary>
    /// What <paramref name="branch"/> changes against the project's base ref, or null when the
    /// branch does not exist. The base ref is the same one a worker forks from and a person reviews
    /// against (<see cref="BaseRefAsync"/>).
    /// </summary>
    public async Task<BranchChange?> BranchChangeAsync(string projectKey, string branch, CancellationToken ct = default)
    {
        if (_registry.GetProjectConfig(projectKey).IsMultiRepo) return await ReposChangeAsync(projectKey, branch, ct);
        var (cfg, repo, baseBranch) = await TicketHubOfAsync(projectKey, branch, ct);
        if (string.IsNullOrWhiteSpace(branch) || !IsGitRepo(repo)) return null;
        if (!(await GitAsync(repo, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}")).Ok) return null;
        var baseRef = await BaseRefAsync(repo, cfg, baseBranch, ct);
        if (baseRef is null) return null;

        var range = $"{baseRef}...{branch}";
        var files = (await GitAsync(repo, ct, "diff", "--name-only", "--no-renames", range)).Stdout
            .Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var (behind, ahead) = await CountAsync(repo, baseRef, branch, ct);
        var stat = (await GitAsync(repo, ct, "diff", "--shortstat", range)).Stdout.Trim();
        var tip = (await GitAsync(repo, ct, "rev-parse", $"refs/heads/{branch}")).Stdout.Trim();
        var diff = await GitAsync(repo, ct, TimeSpan.FromSeconds(60), "diff", "--no-renames", "--no-color", range);
        return new BranchChange(files, behind, ahead, stat, baseRef, tip, diff.Ok ? ChangeIdOf(diff.Stdout) : null);
    }

    /// <summary>
    /// The change id of what <paramref name="branch"/> does to <paramref name="paths"/> alone, against
    /// the same base ref as <see cref="BranchChangeAsync"/>. What a clearance of a flag about files
    /// is tied to (<see cref="Whetstone.Models.StewardClearance.PathsChangeId"/>).
    /// </summary>
    public async Task<string?> PathsChangeIdAsync(string projectKey, string branch, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        if (_registry.GetProjectConfig(projectKey).IsMultiRepo)
        {
            if (paths.Count == 0) return null;
            var each = new List<string>();
            foreach (var r in await TicketReposAsync(projectKey, branch, ct))
            {
                var mine = paths.Where(p => p.StartsWith(r.Dir + "/", StringComparison.Ordinal)).Select(p => p[(r.Dir.Length + 1)..]).ToList();
                if (mine.Count == 0) continue;
                var pathArgs = new List<string> { "diff", "--no-renames", "--no-color", $"--src-prefix=a/{r.Dir}/", $"--dst-prefix=b/{r.Dir}/",
                    $"{r.BaseRef}...{branch}", "--" };
                pathArgs.AddRange(mine.Select(p => ":(literal)" + p));
                var d = await GitAsync(r.Path, ct, TimeSpan.FromSeconds(60), pathArgs.ToArray());
                if (!d.Ok) return null;
                each.Add(d.Stdout);
            }
            var joined = string.Concat(each);
            return joined.Trim().Length > 0 ? ChangeIdOf(joined) : null;
        }
        var (cfg, repo, baseBranch) = await TicketHubOfAsync(projectKey, branch, ct);
        if (paths.Count == 0 || string.IsNullOrWhiteSpace(branch) || !IsGitRepo(repo)) return null;
        if (!(await GitAsync(repo, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}")).Ok) return null;
        var baseRef = await BaseRefAsync(repo, cfg, baseBranch, ct);
        if (baseRef is null) return null;
        var args = new List<string> { "diff", "--no-renames", "--no-color", $"{baseRef}...{branch}", "--" };
        args.AddRange(paths.Select(p => ":(literal)" + p));
        var diff = await GitAsync(repo, ct, TimeSpan.FromSeconds(60), args.ToArray());
        return diff.Ok && diff.Stdout.Trim().Length > 0 ? ChangeIdOf(diff.Stdout) : null;
    }

    /// <summary>One repo of a ticket's change on a project of several: where it is, and what it is measured against.</summary>
    private sealed record TicketRepo(string Dir, string Path, string BaseRef);

    /// <summary>
    /// The repos of a project of several that <paramref name="branch"/> has commits in, ahead of its
    /// own base ref for that ticket (<see cref="ForTicketAsync"/>, <see cref="BaseRefAsync"/>) - the
    /// committed half of <see cref="TouchedAsync"/>'s rule, because what a steward reads of a ticket
    /// is what is committed. Read-only repos never are; a repo without the branch is not in it.
    /// </summary>
    private async Task<IReadOnlyList<TicketRepo>> TicketReposAsync(string projectKey, string branch, CancellationToken ct)
    {
        var cfg = _registry.GetProjectConfig(projectKey);
        var found = new List<TicketRepo>();
        if (string.IsNullOrWhiteSpace(branch)) return found;
        foreach (var target in TargetsOf(cfg).Where(t => !t.ReadOnly))
        {
            if (!IsGitRepo(target.Path)) continue;
            if (!(await GitAsync(target.Path, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}")).Ok) continue;
            var mine = await ForTicketAsync(cfg, target, branch, ct) ?? target;
            if (await BaseRefAsync(target.Path, cfg, mine.BaseBranch, ct) is not { } baseRef) continue;
            var (_, ahead) = await CountAsync(target.Path, baseRef, branch, ct);
            if (ahead > 0) found.Add(new TicketRepo(target.Dir, target.Path, baseRef));
        }
        return found;
    }

    /// <summary>
    /// <see cref="BranchChangeAsync"/> on a project of several repos: every repo the ticket has
    /// commits in, read as one change. Files name their repo first (<c>alpha-api/src/Foo.cs</c>); the
    /// counts add up, except behind, which is the most any one repo is behind; the tip is every
    /// repo's, <c>dir@sha</c> joined like <see cref="Models.QaItem.VerifiedOn"/>; the change id is of
    /// the diffs together, each with its repo in its paths. Null when the branch is in none of them;
    /// a branch with no commits anywhere is a change of nothing, as on a project of one.
    /// </summary>
    private async Task<BranchChange?> ReposChangeAsync(string projectKey, string branch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(branch)) return null;
        var cfg = _registry.GetProjectConfig(projectKey);
        var anywhere = false;
        foreach (var target in TargetsOf(cfg).Where(t => !t.ReadOnly && IsGitRepo(t.Path)))
            if ((await GitAsync(target.Path, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}")).Ok) { anywhere = true; break; }
        if (!anywhere) return null;

        var repos = await TicketReposAsync(projectKey, branch, ct);
        if (repos.Count == 0) return new BranchChange(Array.Empty<string>(), 0, 0, "", "", null, null);

        var files = new List<string>();
        var stats = new List<string>();
        var tips = new List<string>();
        var bases = new List<string>();
        var diffs = new System.Text.StringBuilder();
        int behind = 0, ahead = 0;
        foreach (var r in repos)
        {
            var range = $"{r.BaseRef}...{branch}";
            files.AddRange((await GitAsync(r.Path, ct, "diff", "--name-only", "--no-renames", range)).Stdout
                .Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Select(l => $"{r.Dir}/{l}"));
            var (b, a) = await CountAsync(r.Path, r.BaseRef, branch, ct);
            behind = Math.Max(behind, b);
            ahead += a;
            stats.Add($"{r.Dir}: {(await GitAsync(r.Path, ct, "diff", "--shortstat", range)).Stdout.Trim()}");
            tips.Add($"{r.Dir}@{(await GitAsync(r.Path, ct, "rev-parse", $"refs/heads/{branch}")).Stdout.Trim()}");
            bases.Add($"{r.Dir}:{r.BaseRef}");
            var d = await GitAsync(r.Path, ct, TimeSpan.FromSeconds(60), "diff", "--no-renames", "--no-color",
                $"--src-prefix=a/{r.Dir}/", $"--dst-prefix=b/{r.Dir}/", range);
            if (d.Ok) diffs.Append(d.Stdout);
        }
        var all = diffs.ToString();
        return new BranchChange(files, behind, ahead, string.Join("; ", stats), string.Join(",", bases), string.Join(",", tips),
            all.Length > 0 ? ChangeIdOf(all) : null);
    }

    /// <summary>
    /// A diff's identity across rebases, like <c>git patch-id</c>: the hunk headers' line numbers and
    /// the <c>index</c> lines' blob ids are what a rebase moves without changing the change.
    /// </summary>
    public static string ChangeIdOf(string diff)
    {
        var kept = diff.Replace("\r\n", "\n").Split('\n')
            .Where(l => !l.StartsWith("index ", StringComparison.Ordinal))
            .Select(l => l.StartsWith("@@", StringComparison.Ordinal) ? Regex.Replace(l, @"^@@[^@]*@@", "@@") : l);
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", kept)));
        return Convert.ToHexString(hash)[..40].ToLowerInvariant();
    }

    /// <summary>
    /// The branch's change as one diff, cut at <paramref name="maxChars"/>. For one file when
    /// <paramref name="path"/> is given - which is how a reader gets the rest of a diff that was cut.
    /// </summary>
    public async Task<(string Text, bool Cut, int Length)?> BranchDiffAsync(
        string projectKey, string branch, string? path, int maxChars, CancellationToken ct = default)
    {
        if (_registry.GetProjectConfig(projectKey).IsMultiRepo)
        {
            if (string.IsNullOrWhiteSpace(branch)) return null;
            var repos = await TicketReposAsync(projectKey, branch, ct);
            if (repos.Count == 0) return null;
            var wanted = path?.Trim().Replace('\\', '/');
            var text = new System.Text.StringBuilder();
            foreach (var rp in repos)
            {
                // A path names its repo first on a project of several; the diff's own paths do too.
                string? inRepo = null;
                if (!string.IsNullOrEmpty(wanted))
                {
                    if (!wanted.StartsWith(rp.Dir + "/", StringComparison.Ordinal)) continue;
                    inRepo = wanted[(rp.Dir.Length + 1)..];
                }
                var diffArgs = new List<string> { "diff", $"--src-prefix=a/{rp.Dir}/", $"--dst-prefix=b/{rp.Dir}/", $"{rp.BaseRef}...{branch}" };
                if (inRepo is not null) { diffArgs.Add("--"); diffArgs.Add(inRepo); }
                var d = await GitAsync(rp.Path, ct, TimeSpan.FromSeconds(60), diffArgs.ToArray());
                if (!d.Ok) return null;
                text.Append(d.Stdout);
            }
            var all = text.ToString();
            return all.Length > maxChars ? (all[..maxChars], true, all.Length) : (all, false, all.Length);
        }
        var (cfg, repo, baseBranch) = await TicketHubOfAsync(projectKey, branch, ct);
        if (string.IsNullOrWhiteSpace(branch) || !IsGitRepo(repo)) return null;
        var baseRef = await BaseRefAsync(repo, cfg, baseBranch, ct);
        if (baseRef is null) return null;
        var args = new List<string> { "diff", $"{baseRef}...{branch}" };
        if (!string.IsNullOrWhiteSpace(path)) { args.Add("--"); args.Add(path.Trim()); }
        var r = await GitAsync(repo, ct, TimeSpan.FromSeconds(60), args.ToArray());
        if (!r.Ok) return null;
        return r.Stdout.Length > maxChars ? (r.Stdout[..maxChars], true, r.Stdout.Length) : (r.Stdout, false, r.Stdout.Length);
    }

    /// <summary>
    /// Write one file in the hub and commit exactly that file to the base branch. Returns the new
    /// commit, "unchanged" when the file already said this, or a refusal.
    /// </summary>
    public async Task<(string? Sha, bool Unchanged, string? Refusal)> CommitFileAsync(
        string projectKey, string relativePath, string content, string message, CancellationToken ct = default)
    {
        var (_, repo, baseBranch) = HubOf(projectKey);
        if (await HubNotWritableAsync(repo, baseBranch, ct) is { } no) return (null, false, no);

        var rel = relativePath.Replace('\\', '/').TrimStart('/');
        var full = Path.GetFullPath(Path.Combine(repo, rel));
        if (!full.StartsWith(Path.GetFullPath(repo) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return (null, false, $"'{relativePath}' is outside the repo.");

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content.Replace("\r\n", "\n").TrimEnd() + "\n", ct);
        await GitAsync(repo, ct, "add", "--", rel);
        if ((await GitAsync(repo, ct, "diff", "--cached", "--quiet", "--", rel)).Ok) return (null, true, null);

        var commit = await GitAsync(repo, ct, "commit", "-m", message, "--", rel);
        if (!commit.Ok)
        {
            // Leave nothing staged or half-written behind: the hub was clean when this began.
            await GitAsync(repo, ct, "reset", "--quiet", "--", rel);
            await GitAsync(repo, ct, "checkout", "--", rel);
            return (null, false, Explain(commit, "could not commit the file"));
        }
        // The commit says its own id ("[main 1a2b3c4] message"), which saves a process; asked for
        // only when the line is not there to read.
        var said = Regex.Match(commit.Stdout, @"^\[\S+(?: \([^)]*\))? ([0-9a-f]{7,40})\]", RegexOptions.Multiline);
        return (said.Success ? said.Groups[1].Value : (await GitAsync(repo, ct, "rev-parse", "--short", "HEAD")).Stdout.Trim(), false, null);
    }

    /// <summary>Whether <paramref name="worktree"/> is checked out at the tip of <paramref name="branch"/>.</summary>
    public async Task<bool> WorktreeAtTipAsync(string projectKey, string worktree, string branch, CancellationToken ct = default)
    {
        var (_, repo, _) = HubOf(projectKey);
        if (!Directory.Exists(worktree) || !IsGitRepo(repo)) return false;
        var tip = await GitAsync(repo, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}");
        var at = await GitAsync(worktree, ct, "rev-parse", "HEAD");
        return tip.Ok && at.Ok && tip.Stdout.Trim() == at.Stdout.Trim();
    }

    /// <summary>
    /// A worktree of the board's own at the tip of <paramref name="branch"/>, made ready the way a
    /// worker's is (the project's <c>worktreeCopyFiles</c>, then its <c>worktreeSetup</c>), for a
    /// merge's checks when the ticket has no worktree here to run them in. That is every ticket a
    /// worker host built - its worktree is on another machine, and by design the board is never told
    /// where - and any whose worktree was removed by hand.
    /// <para>
    /// Detached, so it never holds the branch; under the worktree root, beside the tickets' own; and
    /// given back by <c>Release</c>, which the caller runs once the checks are over.
    /// </para>
    /// </summary>
    public async Task<CheckTree> CheckTreeAsync(string projectKey, string branch, CancellationToken ct = default)
    {
        static Task None() => Task.CompletedTask;
        var (cfg, repo, _) = HubOf(projectKey);
        if (!IsGitRepo(repo)) return new(null, None, $"There is no git repo at '{repo}'.");
        var root = cfg.ResolvedWorktreeRoot;
        if (string.IsNullOrWhiteSpace(root)) return new(null, None, $"{cfg.DisplayName} has no worktree root.");
        var tip = await GitAsync(repo, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}^{{commit}}");
        if (!tip.Ok) return new(null, None, $"There is no branch '{branch}' in {repo}.");
        return await CheckTreeAtAsync(projectKey, branch, tip.Stdout.Trim(), ct);
    }

    /// <summary>
    /// The same tree at a commit no branch points at yet - a slice's catch-up merge, checked before
    /// its branch is moved to it. <paramref name="label"/> names the tree's folder, so one left by a
    /// run that never gave it back is the one the next check of that branch clears.
    /// </summary>
    public Task<CheckTree> CheckTreeAtAsync(string projectKey, string label, string sha, CancellationToken ct = default)
    {
        var (cfg, repo, _) = HubOf(projectKey);
        return CheckTreeInAsync(projectKey, cfg, repo, "", cfg.WorktreeCopyFiles, cfg.WorktreeSetup, label, sha, ct);
    }

    /// <summary>
    /// The same tree in one repo of a project of several, named by its folder, at a commit no branch
    /// points at yet - a feature merge's commit in that repo, checked before it is pushed. Made ready
    /// with that repo's own <c>worktreeCopyFiles</c> and <c>worktreeSetup</c>, as a worker's is.
    /// On a project of one, an empty <paramref name="repoDir"/> names its one repo.
    /// </summary>
    public Task<CheckTree> RepoCheckTreeAtAsync(string projectKey, string repoDir, string label, string sha, CancellationToken ct = default)
    {
        var cfg = _registry.GetProjectConfig(projectKey);
        if (!cfg.IsMultiRepo) return CheckTreeAtAsync(projectKey, label, sha, ct);
        var member = cfg.Repos.FirstOrDefault(m => string.Equals(m.Dir, repoDir, StringComparison.OrdinalIgnoreCase));
        if (member is null)
            return Task.FromResult(new CheckTree(null, () => Task.CompletedTask, $"{cfg.DisplayName} has no repo named '{repoDir}'."));
        return CheckTreeInAsync(projectKey, cfg, member.HubPath(cfg.ProjectPath ?? ""), member.Dir, member.WorktreeCopyFiles, member.WorktreeSetup,
            $"{member.Dir}-{label}", sha, ct);
    }

    private async Task<CheckTree> CheckTreeInAsync(string projectKey, ProjectConfig cfg, string repo, string repoDir, IReadOnlyList<string> copyFiles,
        IReadOnlyList<string> setup, string label, string sha, CancellationToken ct)
    {
        static Task None() => Task.CompletedTask;
        if (!IsGitRepo(repo)) return new(null, None, $"There is no git repo at '{repo}'.");
        var root = cfg.ResolvedWorktreeRoot;
        if (string.IsNullOrWhiteSpace(root)) return new(null, None, $"{cfg.DisplayName} has no worktree root.");
        var branch = label;

        var dir = Path.Combine(root, "merge-check-" + Regex.Replace(branch, @"[^A-Za-z0-9._-]", "-"));
        // One left by a run that never got to give it back.
        await Task.Run(() => DropCheckTree(repo, dir), ct);
        Directory.CreateDirectory(root);
        if (await Task.Run(() => _worktrees.AddDetached(repo, dir, sha), ct) is { } refused)
            return new(null, None, $"Could not check out {branch} to check it: {refused}");

        Task Release() => Task.Run(() => DropCheckTree(repo, dir));

        foreach (var rel in copyFiles.Where(f => !string.IsNullOrWhiteSpace(f)))
        {
            try { CopyInto(Path.Combine(repo, rel.Trim()), Path.Combine(dir, rel.Trim())); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not copy {File} into the check tree {Dir}", rel, dir); }
        }

        // The same ceiling, and the same default, as a worker's setup ($WorktreeSetupTimeoutMinutes
        // in heartbeat-common.ps1). A worker also stops an install that goes quiet; this one runs on
        // the board host, which has never been the slow machine, so the ceiling alone stands here.
        var minutes = _registry.GetGlobalConfig().TryGetValue("worktreeSetupTimeoutMinutes", out var m)
            && m.ValueKind == System.Text.Json.JsonValueKind.Number && m.TryGetDouble(out var mm) && mm > 0 ? mm : 60;
        // The project's own folder, as a worker's setup has it (WHETSTONE_PROJECT_DIR in worker.ps1):
        // a setup command names a file kept there - a compose file that moves the stack's ports, say.
        var setupEnv = new Dictionary<string, string> { ["WHETSTONE_PROJECT_DIR"] = _registry.Paths.ProjectDir(projectKey) };
        foreach (var cmd in setup.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            var run = await RunCheckAsync(dir, cmd, TimeSpan.FromMinutes(minutes), setupEnv, ct);
            if (run.Ok) continue;
            await Release();
            return new(null, None, $"'{cmd}' failed setting up the check tree{(run.TimedOut ? $" (did not finish in {minutes} minutes)" : "")}:\n{run.Output}");
        }
        return new(dir, Release, null);
    }

    private void DropCheckTree(string repo, string dir)
    {
        if (!Directory.Exists(dir)) return;
        var r = _worktrees.Remove(repo, dir, force: true);
        // Not a worktree git knows of (it pruned it): what is left is only the board's own scratch.
        if (!r.Removed && Directory.Exists(dir))
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not remove the check tree {Dir}", dir); }
    }

    private static void CopyInto(string from, string to)
    {
        if (File.Exists(from))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to, overwrite: true);
            return;
        }
        if (!Directory.Exists(from)) return;
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target, overwrite: true);
        }
    }

    /// <summary>
    /// Run one of a project's merge checks in <paramref name="dir"/>. The output is the tail of
    /// both streams, which is where a failing test run says what failed.
    /// </summary>
    /// <param name="env">Added to the check's environment: a merge names the base it checks against (<see cref="StewardService.BaseRefVariable"/>).</param>
    public async Task<CheckRun> RunCheckAsync(string dir, string command, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? env = null, CancellationToken ct = default)
    {
        // The machine's own shell, as a project's stack commands are run (ProjectStackService):
        // a project's checks are written for the machine it is worked on. On Windows the command
        // line is raw text, `/d /s /c "<command>"`, as ShellStart and a worker's setup write it:
        // an argument list would escape each quote in the command as \", which cmd.exe passes on
        // as it is, so a quoted path reached the program with the quotes still in it.
        var r = OperatingSystem.IsWindows()
            ? await RunAsync("cmd.exe", dir, timeout, env, ct, psi => psi.Arguments = $"/d /s /c \"{command}\"", "/c")
            : await RunAsync("/bin/sh", dir, timeout, env, ct, "-c", command);
        var lines = $"{r.Stdout}\n{r.Stderr}".Split('\n').Select(l => CheckFailures.Plain(l).TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
        return new CheckRun(r.Ok, r.ExitCode == -1 && r.Stderr.Contains("did not finish"),
            string.Join("\n", lines.Skip(Math.Max(0, lines.Count - 40))),
            r.Ok ? null : CheckFailures.Pick(lines));
    }
}

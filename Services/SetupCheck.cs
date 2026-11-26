using System.Diagnostics;
using Whetstone.Services.Walkthrough;

namespace Whetstone.Services;

/// <summary>One thing a fresh install needs, and whether this machine has it.</summary>
/// <param name="State">ok, missing (it will fail), or warn (it will work less well, or needs a restart).</param>
/// <param name="Required">False for a feature that degrades without it rather than stopping.</param>
/// <param name="Fix">What to run or change, or null when there is nothing to do.</param>
public sealed record SetupItem(string Key, string Label, string State, bool Required, string Detail, string? Fix);

/// <summary>
/// The setup check on the System page: the dependencies a new machine gets wrong and that fail
/// quietly when they do. Each item says what it is for, so a missing one reads as a consequence,
/// not a bare "not found". <c>docs/setup.md</c> is the same list for a person reading before the
/// first run; the two should name the same things.
/// <para>
/// Everything is looked up the way the fleet will look it up: the dashboard's own PATH, which the
/// heartbeat and every worker inherit. A tool installed after the dashboard started is on the
/// user's PATH but not that one, so it is reported as needing a restart rather than as missing.
/// </para>
/// </summary>
public class SetupCheckService
{
    /// <summary>The ways this check looks at the machine, swapped out in tests.</summary>
    public sealed record Probe(
        Func<string, string?> FindOnFleetPath,
        Func<string, string?> FindOnUserPath,
        Func<string?, string, string?> GitConfig,
        Func<string?> NarratorUnavailable,
        Func<string?> HeartbeatStartupError,
        Func<bool> PlaywrightInstalled,
        // Null while the API-credits setting is off, which needs nothing on this machine.
        Func<(int Keys, string? RunnerUnavailable)?>? ApiCredits = null,
        // Where PowerShell 7 is, on PATH or in its install folder; null asks the fleet's PATH alone.
        Func<string?>? Pwsh = null,
        // The projects that capture prototype links, and why this machine cannot; null while none does.
        Func<(IReadOnlyList<string> Projects, string? Unavailable)?>? PrototypeCapture = null,
        // The projects that can be scouted, where this machine's ffmpeg is, and whether the browser
        // has its own recorder; null while no project can be scouted.
        Func<(IReadOnlyList<string> Projects, string? Ffmpeg, bool Recorder)?>? DiscoveryVideo = null,
        // Each project with intake set up, its config's problems, and what the poller last saw of
        // each source (docs/intake-plan.md); null or empty while no project has intake.
        Func<IReadOnlyList<IntakeSetup>>? Intake = null,
        // The projects whose resources name ios:simulator, and this machine's Xcode as read; null skips the row.
        Func<(IReadOnlyList<string> Projects, IosToolchain Ios, bool Windows)>? IphoneSimulator = null,
        // Whether AXe, which a QA run taps and types into the simulator with, is on the fleet's PATH;
        // null leaves it unchecked.
        Func<bool>? SimulatorDriver = null,
        // Each device resource this machine gives more than one slot (resourceCapacity), with the
        // devices each project leasing it names per slot; null or empty while none has more than one.
        Func<IReadOnlyList<DeviceSlotSetup>>? DeviceSlots = null);

    /// <summary>
    /// A device resource of more than one slot on this machine: how many, the devices each project
    /// that leases it names for its slots (<c>deviceSlots</c>), and, for this Mac's simulator, the
    /// names that are no simulator here (null where that is not checked).
    /// </summary>
    public sealed record DeviceSlotSetup(string Resource, int Slots,
        IReadOnlyList<(string Project, IReadOnlyList<string> Devices)> Projects, IReadOnlyList<string>? NotOnThisMachine);

    /// <summary>One project's intake, as the Setup check reads it: never a live call to the queue, only the poller's last word.</summary>
    public sealed record IntakeSetup(string Project, bool Enabled, IReadOnlyList<string> Problems,
        IReadOnlyList<(string Source, Intake.IntakeSourceState? State)> Sources);

    private static readonly Dictionary<string, (string Name, string Install)> Clis = new()
    {
        ["claude"] = ("Claude Code", "npm install -g @anthropic-ai/claude-code, then: claude auth login"),
        ["codex"] = ("Codex CLI", "npm install -g @openai/codex, then sign in with: codex"),
        ["gemini"] = ("Gemini CLI", "npm install -g @google/gemini-cli, then sign in with: gemini"),
    };

    private readonly ProjectRegistry _registry;
    private readonly DashboardPaths _paths;
    private readonly Probe _probe;

    public SetupCheckService(ProjectRegistry registry, DashboardPaths paths, Narrator narrator, HeartbeatManager heartbeat,
        BoardDevices devices, Intake.IIntakeSettings? intakeSettings = null, Intake.IntakeStatus? intakeStatus = null)
        : this(registry, paths, new Probe(
            name => FindOnPath(name, Environment.GetEnvironmentVariable("PATH")),
            name => FindOnPath(name, UserPath()),
            RunGitConfig,
            narrator.Unavailable,
            () => heartbeat.StartupError,
            () => File.Exists(paths.PlaywrightMcpCli),
            () => ClaudeApiCredits.Read(registry.GetGlobalConfig()) is { Enabled: true } s
                ? (s.Keys.Count, ClaudeApiCredits.RunnerUnavailable(paths))
                : null,
            // FindPwsh answers only on Windows - elsewhere "pwsh" by name is what is started - so off
            // Windows the check asks PATH itself, or a Mac would always show pwsh missing.
            () => OperatingSystem.IsWindows()
                ? PowerShellHost.FindPwsh(Environment.GetEnvironmentVariable("PATH"),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))
                : FindOnPath("pwsh", Environment.GetEnvironmentVariable("PATH")),
            () => registry.Projects.Where(k => SafeCapture(registry, k)).ToList() is { Count: > 0 } capturing
                ? (capturing, NodePageCapturer.UnavailableAt(paths))
                : null,
            () => registry.Projects.Where(k => SafeScout(registry, k)).ToList() is { Count: > 0 } scouting
                ? (scouting, Ffmpeg.Find(registry.GetGlobalConfig()), PlaywrightRecorderInstalled())
                : null,
            () => intakeSettings is null ? [] : registry.Projects
                .Select(k => (Key: k, Cfg: intakeSettings.For(k)))
                .Where(p => p.Cfg.Enabled || p.Cfg.Sources.Count > 0 || p.Cfg.Problems.Count > 0)
                .Select(p => new IntakeSetup(p.Key, p.Cfg.Enabled, p.Cfg.Problems,
                    p.Cfg.Sources.Select(s => (s.Name, intakeStatus?.Of(p.Key, s.Name))).ToList()))
                .ToList(),
            () => (registry.Projects.Where(k => SafeNamesSimulator(registry, k)).ToList(), devices.Ios(), OperatingSystem.IsWindows()),
            () => FindOnPath("axe", Environment.GetEnvironmentVariable("PATH")) is not null,
            () => DeviceSlotsOnThisMachine(registry, () => devices.Ios().Has
                ? SimulatorParse.AvailableNames(MachineProbe.RunProcess("xcrun", "simctl list devices available -j"))
                : null)))
    { }

    public SetupCheckService(ProjectRegistry registry, DashboardPaths paths, Probe probe) =>
        (_registry, _paths, _probe) = (registry, paths, probe);

    /// <summary>
    /// One project's intake: configured, the credential answers, the queue is not backing up. Read
    /// from the poller's last pass, so the check itself never reaches the project's cloud account.
    /// </summary>
    public static SetupItem IntakeItem(IntakeSetup i)
    {
        const string Fix = "Settings → the project → Intake: check the queue URL, region and credential, then Test connection.";
        var key = $"intake-{i.Project}";
        var label = $"Intake ({i.Project})";
        if (i.Problems.Count > 0)
            return new SetupItem(key, label, "warn", false, "Its intake config has problems, so those sources are not read: " + string.Join(" ", i.Problems), Fix);
        if (!i.Enabled)
            return new SetupItem(key, label, "ok", false, "Set up and switched off: nothing is read.", null);
        if (i.Sources.Count == 0)
            return new SetupItem(key, label, "warn", false, "Switched on with no source, so nothing is read.", Fix);
        var notes = new List<string>();
        var state = "ok";
        foreach (var (name, st) in i.Sources)
        {
            if (st is null) { notes.Add($"{name}: not polled yet (the poller starts shortly after the board)."); continue; }
            if (st.LastError is { } err) { state = "warn"; notes.Add($"{name}: the last poll failed: {err}"); continue; }
            if (st.Queue?.Waiting is { } w && w >= Intake.IntakeStatus.BackingUpAt)
            { state = "warn"; notes.Add($"{name}: {w} messages waiting - the queue is backing up."); continue; }
            notes.Add($"{name}: answers{(st.Queue?.Waiting is { } n ? $", {n} waiting" : "")}.");
        }
        return new SetupItem(key, label, state, false, string.Join(" ", notes), state == "ok" ? null : Fix);
    }

    public IReadOnlyList<SetupItem> Run()
    {
        var cfg = _registry.GetGlobalConfig();
        // Every role, the dashboard's own two included: an analysis on a missing CLI fails as surely
        // as a worker does, it just does not stop the heartbeat.
        var roles = AgentRoles.All
            .Select(r => (Role: r, Provider: AgentRoles.Resolve(cfg, r).Provider))
            .ToList();
        var configs = _registry.Projects
            .Select(k => (Key: k, Config: SafeConfig(k)))
            .Where(p => p.Config is not null)
            .ToList();
        // Every repo a worker commits in, so a project of several is asked about each of them.
        var projects = configs
            .SelectMany(p => p.Config!.Repos.Select(m =>
                (Key: m.Dir.Length == 0 ? p.Key : $"{p.Key}/{m.Dir}", Path: m.HubPath(p.Config.ProjectPath))))
            .Where(p => !string.IsNullOrEmpty(p.Path))
            .ToList();
        var folders = _registry.Projects
            .Select(k => (Key: k, Repo: ProjectRepo.Read(_paths.ProjectDir(k))))
            .ToList();
        var layouts = configs
            .Select(p => (p.Key, Problems: RepoLayout.Problems(p.Config!, RepoLayout.Disk)))
            .ToList();
        return Evaluate(_probe, roles, projects, folders, layouts);
    }

    /// <summary>The check itself, over whatever the probe reports. Public for tests.</summary>
    public static IReadOnlyList<SetupItem> Evaluate(Probe probe,
        IReadOnlyList<(string Role, string Provider)> roles, IReadOnlyList<(string Key, string Path)> projects,
        IReadOnlyList<(string Key, ProjectRepo.State Repo)>? folders = null,
        IReadOnlyList<(string Key, IReadOnlyList<string> Problems)>? layouts = null)
    {
        var items = new List<SetupItem>();

        // ---- the heartbeat's own refusal: the reason the board says Stopped and nothing else ----
        if (probe.HeartbeatStartupError() is { } refused)
            items.Add(new SetupItem("heartbeat", "Heartbeat", "missing", true,
                "The last start was refused: " + refused,
                "Fix what it names, then start the heartbeat again."));

        // ---- agent CLIs, one per provider some role runs on ----
        foreach (var group in roles.GroupBy(r => r.Provider))
        {
            var (name, install) = Clis.TryGetValue(group.Key, out var c) ? c : (group.Key, $"Install the {group.Key} CLI");
            var needs = string.Join(", ", group.Select(g => g.Role));
            items.Add(Tool(probe, group.Key, $"{name} ({group.Key})", required: true,
                found: $"Runs: {needs}.",
                missing: $"These roles run on it and will fail: {needs}. The heartbeat refuses to start without it.",
                install + ". Or move those roles to another provider in Settings."));
        }

        // ---- PowerShell 7: what the fleet runs on ----
        items.Add(PowerShell7(probe));

        // ---- git, and who its commits are by ----
        var git = Tool(probe, "git", "git", required: true,
            found: "Worktrees, branches and diffs.",
            missing: "Nothing in the pipeline works without it.",
            "Install Git for Windows: https://git-scm.com/download/win");
        items.Add(git);
        if (git.State == "ok") items.Add(Identity(probe, projects));

        // ---- Node: QA's browser, and the narrator's runtime ----
        var node = Tool(probe, "node", "Node.js", required: true,
            found: "QA and PR review drive a browser on it.",
            missing: "QA and PR review cannot open a browser, so QA tickets go to Blocked. Walkthroughs cannot be voiced.",
            "Install Node.js LTS: https://nodejs.org");
        items.Add(node);
        if (node.State == "ok")
        {
            var npx = Tool(probe, "npx", "npx", required: true,
                found: "Fetches the Playwright browser server (@playwright/mcp) when data/playwright-mcp is not installed.",
                missing: "Node is here but npx is not, so QA cannot start its browser.",
                "Reinstall Node.js with npm included.");
            if (npx.State != "ok") items.Add(npx);

            // Installed once, so a QA run starts its browser in seconds. Through `npx @latest` every
            // launch asks the npm registry first, which took long enough on a busy machine to miss
            // the 90s connect timeout and block QA tickets on a healthy browser.
            items.Add(probe.PlaywrightInstalled()
                ? new SetupItem("playwright", "QA browser (Playwright)", "ok", false, "Installed in data/playwright-mcp; QA starts it directly.", null)
                : new SetupItem("playwright", "QA browser (Playwright)", "warn", false,
                    "QA fetches its browser through npx at every launch, which can take over a minute and block QA tickets when it times out.",
                    "Run npm install once in data/playwright-mcp."));
        }

        // ---- the board's screenshots of prototype links, only once a project names hosts for them ----
        if (probe.PrototypeCapture?.Invoke() is { } capture)
        {
            var who = string.Join(", ", capture.Projects);
            items.Add(capture.Unavailable is { } why
                ? new SetupItem("prototype-capture", "Prototype screenshots", "warn", false,
                    $"Switched on for {who}, but no link can be captured: {why}. Every ticket that links a prototype blocks to ask its owner for screenshots.",
                    "Run npm install once in data/playwright-mcp (the same install QA's browser uses). Chrome or Edge must be installed.")
                : new SetupItem("prototype-capture", "Prototype screenshots", "ok", false,
                    $"The board captures the prototype links {who} allow, so workers can read them as attachments.", null));
        }

        // ---- a discovery's video, only once a project can be scouted ----
        if (probe.DiscoveryVideo?.Invoke() is { } video)
            items.Add(DiscoveryVideo(video.Projects, video.Ffmpeg, video.Recorder));

        // ---- intake: a project's production reports filed as tickets, only once one has it set up ----
        foreach (var intake in probe.Intake?.Invoke() ?? [])
            items.Add(IntakeItem(intake));

        // ---- an iPhone simulator, which only matters once a project's runs lease one ----
        if (probe.IphoneSimulator?.Invoke() is { } sim)
            items.Add(IphoneSimulator(sim.Projects, sim.Ios, sim.Windows, probe.SimulatorDriver?.Invoke()));

        // ---- a device two runs can share: a device set up for each slot ----
        if (probe.DeviceSlots?.Invoke() is { Count: > 0 } slots)
            items.Add(DeviceSlotsItem(slots));

        // ---- the narrator ----
        var narrator = probe.NarratorUnavailable();
        items.Add(narrator is null
            ? new SetupItem("narrator", "Walkthrough voice-over", "ok", false, "Classroom walkthroughs can be voiced: as they are written, or on demand, as each project says.", null)
            : new SetupItem("narrator", "Walkthrough voice-over", "warn", false,
                "Walkthroughs play with captions only: " + narrator,
                "Run npm install once in data/narrator (the first voiced walkthrough also downloads a ~90MB voice model)."));

        // ---- the Agent SDK runner, only once the API-credits setting is switched on ----
        if (probe.ApiCredits?.Invoke() is { } credits)
            items.Add(credits switch
            {
                { RunnerUnavailable: { } why } => new SetupItem("api-credits", "Dashboard runs on API credits", "warn", false,
                    "Switched on, but every dashboard run is on plan usage: " + why,
                    "Run npm install once in data/agent-sdk."),
                { Keys: 0 } => new SetupItem("api-credits", "Dashboard runs on API credits", "warn", false,
                    "Switched on with no key saved, so every dashboard run is on plan usage.",
                    "Add a Console API key in Settings, from an organization your plan is linked to."),
                _ => new SetupItem("api-credits", "Dashboard runs on API credits", "ok", false,
                    $"The runner is installed and {credits.Keys} key{(credits.Keys == 1 ? " is" : "s are")} saved.", null),
            });

        // ---- uv: runs the analytics refresh (dbt over DuckDB) behind the Metrics page ----
        items.Add(Tool(probe, "uv", "uv (Metrics analytics)", required: false,
            found: "Refreshes the Metrics page's analytics (docs/analytics.md).",
            missing: "The Metrics page shows only the board's own simple numbers: no time split, rework by cause, tool time or version trends.",
            "Install uv (winget install astral-sh.uv), restart Whetstone, then open Metrics. The first refresh installs dbt and DuckDB, so it needs internet once."));

        // ---- each project folder's own repo: its skills and config exist nowhere else ----
        if (folders is { Count: > 0 }) items.Add(Folders(folders));

        // ---- where each project's code is: a repo, or a set of them ----
        if (layouts is { Count: > 0 }) items.Add(Layouts(layouts));

        return items;
    }

    /// <summary>
    /// The Discovery track's video: the browser records a scout with Playwright's own ffmpeg, and the
    /// board cuts each proposal's clip with this machine's. Without the first a run is not recorded;
    /// without the second there are recordings but no clips. Either way the screenshots stand, so it
    /// is a warning, never required.
    /// </summary>
    public static SetupItem DiscoveryVideo(IReadOnlyList<string> projects, string? ffmpeg, bool recorder)
    {
        const string label = "Discovery video (ffmpeg)";
        var who = string.Join(", ", projects);
        const string recorderFix = "Run node node_modules/playwright/cli.js install ffmpeg once in data/playwright-mcp.";
        const string ffmpegFix = "Install ffmpeg (brew install ffmpeg, or winget install Gyan.FFmpeg), restart Whetstone, or set ffmpegPath in data/config.json.";
        if (ffmpeg is not null && recorder)
            return new SetupItem("ffmpeg", label, "ok", false,
                $"Scouts on {who} are recorded, and each proposal gets a clip cut from the run. {ffmpeg}", null);
        if (ffmpeg is null && !recorder)
            return new SetupItem("ffmpeg", label, "warn", false,
                $"Scouts on {who} are not recorded and nothing can cut clips: proposals show screenshots only, and the drawer says so.",
                recorderFix + " " + ffmpegFix);
        if (!recorder)
            return new SetupItem("ffmpeg", label, "warn", false,
                $"The browser has no recorder, so scouts on {who} run without video: proposals show screenshots only.", recorderFix);
        return new SetupItem("ffmpeg", label, "warn", false,
            $"Scouts on {who} are recorded, but there is no ffmpeg to cut clips with: the drawer plays the whole recording and says clips are not set up.", ffmpegFix);
    }

    /// <summary>
    /// Xcode, an iOS runtime and the licence, for a project whose runs lease <c>ios:simulator</c>
    /// (docs/ios-simulator-plan.md, section 1). Never required: a machine without it is passed over
    /// by those runs (MachineDevices), and a Mac that has it takes them. With no project naming it,
    /// it reads as not needed - never as a failure. The fixes are said, not run: installing Xcode
    /// and accepting its licence need the owner's password. <paramref name="axe"/> is whether AXe is
    /// on the fleet's PATH (null: not checked): <c>simctl</c> boots, installs and screenshots, but
    /// only AXe taps and types, so without it a run can boot the simulator and not drive it.
    /// </summary>
    public static SetupItem IphoneSimulator(IReadOnlyList<string> projects, IosToolchain ios, bool windows, bool? axe = null)
    {
        const string key = "ios-simulator", label = "iPhone simulator (Xcode)";
        var who = string.Join(", ", projects);
        if (projects.Count == 0)
            return new SetupItem(key, label, "ok", false,
                ios.Has ? "Not needed: no project's runs lease ios:simulator. This Mac could take them."
                        : "Not needed: no project's runs lease ios:simulator.", null);
        if (!ios.Mac)
            return new SetupItem(key, label, "warn", false,
                (windows ? "The iPhone simulator is macOS-only, so this Windows machine never takes " : "The iPhone simulator is macOS-only, so this machine never takes ") +
                $"a run of {who} that needs it. Such a run goes to a Mac worker host with Xcode, and waits while there is none.",
                "Add a Mac with Xcode as a worker host (docs/worker-host-setup.md).");
        if (ios.Has && axe == false)
            return new SetupItem(key, label, "warn", false,
                $"Runs of {who} that lease ios:simulator can boot one here (Xcode at {ios.XcodePath}), but nothing " +
                "can tap or type into it: AXe is not on the fleet's PATH, so a QA run that drives the app stops as Blocked.",
                "brew trust --formula cameroncooke/axe/axe, then brew install cameroncooke/axe/axe.");
        if (ios.Has)
            return new SetupItem(key, label, "ok", false,
                $"Runs of {who} that lease ios:simulator can boot one here: Xcode at {ios.XcodePath}, " +
                $"{ios.Runtimes} iOS runtime{(ios.Runtimes == 1 ? "" : "s")}, licence accepted" +
                (axe == true ? ", and AXe to drive it." : "."), null);
        var gaps = ios.Gaps();
        return new SetupItem(key, label, "warn", false,
            $"Runs of {who} that lease ios:simulator are passed over here, because {string.Join("; ", gaps.Select(g => g.What))}. " +
            "They go to a Mac worker host that has one, and wait while there is none.",
            string.Join(" Then: ", gaps.Select(g => g.Fix)));
    }

    /// <summary>
    /// A device resource this machine gives more than one slot (<c>resourceCapacity</c>), so two
    /// runs can hold it at once - which is only safe when each slot is its own device. Each project
    /// that leases it names one per slot (<c>deviceSlots</c>), and that device exists. A slot with no
    /// device is not a failure, it is a run told to block: so it warns, and says how to set one up.
    /// </summary>
    public static SetupItem DeviceSlotsItem(IReadOnlyList<DeviceSlotSetup> slots)
    {
        const string key = "device-slots", label = "Device slots";
        var notes = new List<string>();
        var fixes = new List<string>();
        var state = "ok";
        foreach (var r in slots)
        {
            foreach (var (project, devices) in r.Projects)
            {
                var named = devices.Take(r.Slots).ToList();
                if (named.Count < r.Slots)
                {
                    state = "warn";
                    notes.Add($"{r.Resource} has {r.Slots} slots here, and {project} names a device for {named.Count}: " +
                        $"a run of {project} on slot {named.Count} is told none is set up for it, and blocks if it needs one.");
                    fixes.Add($"Name a device for every slot of {r.Resource} under deviceSlots in data/projects/{project}/project.defaults.json, or lower resourceCapacity in data/config.json.");
                }
                else
                    notes.Add($"{r.Resource} has {r.Slots} slots here; {project} drives {string.Join(", ", named)}.");
            }
            if (r.NotOnThisMachine is { Count: > 0 } missing)
            {
                state = "warn";
                notes.Add($"No simulator here is called {string.Join(" or ", missing.Select(m => $"\"{m}\""))}, so a run given that slot cannot boot it.");
                fixes.AddRange(missing.Select(m => $"xcrun simctl create \"{m}\" \"<device type, from xcrun simctl list devicetypes>\""));
            }
        }
        return new SetupItem(key, label, state, false, string.Join(" ", notes), fixes.Count == 0 ? null : string.Join(" Then: ", fixes.Distinct()));
    }

    /// <summary>
    /// This machine's device resources of more than one slot, read from <c>resourceCapacity</c>:
    /// a gated device (<see cref="MachineDevices"/>) or one any project names under <c>deviceSlots</c>,
    /// with each project that leases it. <paramref name="simulators"/> reads the names of this Mac's
    /// available simulators, or null where there are none to read; asked only when the simulator has slots.
    /// </summary>
    public static IReadOnlyList<DeviceSlotSetup> DeviceSlotsOnThisMachine(ProjectRegistry registry, Func<IReadOnlyCollection<string>?> simulators)
    {
        var result = new List<DeviceSlotSetup>();
        try
        {
            if (!registry.GetGlobalConfig().TryGetValue("resourceCapacity", out var caps) || caps.ValueKind != System.Text.Json.JsonValueKind.Object)
                return result;
            var configs = registry.Projects.Select(k => (Key: k, Cfg: SafeProjectConfig(registry, k))).Where(p => p.Cfg is not null).ToList();
            foreach (var cap in caps.EnumerateObject())
            {
                if (cap.Value.ValueKind != System.Text.Json.JsonValueKind.Number || cap.Value.GetDouble() < 2) continue;
                var resource = cap.Name;
                if (MachineDevices.For(resource) is null && !configs.Any(p => p.Cfg!.NamesDevicesFor(resource))) continue;
                var leasing = configs.Where(p => p.Cfg!.PhaseResources.Values.Any(v => v.Contains(resource)) || p.Cfg!.ResourcePaths.ContainsKey(resource)).ToList();
                if (leasing.Count == 0) continue;
                var slots = (int)cap.Value.GetDouble();
                var perProject = leasing.Select(p => (p.Key, (IReadOnlyList<string>)Enumerable.Range(0, slots)
                    .Select(i => p.Cfg!.DeviceFor(resource, i)).TakeWhile(d => d is not null).Select(d => d!).ToList())).ToList();
                var names = resource == MachineDevices.IosSimulator ? simulators() : null;
                IReadOnlyList<string>? missing = names is not null
                    ? perProject.SelectMany(p => p.Item2).Distinct().Where(n => !names.Contains(n)).ToList()
                    : null;
                result.Add(new DeviceSlotSetup(resource, slots, perProject, missing));
            }
        }
        catch { /* a malformed config is another row's to report */ }
        return result;
    }

    private static ProjectConfig? SafeProjectConfig(ProjectRegistry registry, string key)
    {
        try { return registry.GetProjectConfig(key); }
        catch { return null; }
    }

    /// <summary>
    /// Whether Playwright's own ffmpeg - the one its browsers record video with - is installed where
    /// Playwright looks: PLAYWRIGHT_BROWSERS_PATH, else the per-user cache.
    /// </summary>
    public static bool PlaywrightRecorderInstalled()
    {
        var root = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH") is { Length: > 0 } custom && custom != "0"
            ? custom
            : OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright")
                : OperatingSystem.IsMacOS()
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "ms-playwright")
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "ms-playwright");
        try { return Directory.Exists(root) && Directory.EnumerateDirectories(root, "ffmpeg-*").Any(); }
        catch { return false; }
    }

    /// <summary>
    /// Whether each project's code is somewhere a worktree can be made of it. Required, because a
    /// project with a problem here has its tickets passed over by every claim until it is fixed,
    /// and a passed-over ticket says nothing on the board.
    /// </summary>
    private static SetupItem Layouts(IReadOnlyList<(string Key, IReadOnlyList<string> Problems)> layouts)
    {
        const string label = "Project repos";
        var broken = layouts.Where(l => l.Problems.Count > 0).ToList();
        if (broken.Count > 0)
            return new SetupItem("project-repos", label, "missing", true,
                string.Join(" ", broken.SelectMany(b => b.Problems.Select(p => $"{b.Key}: {p}"))) +
                " Until then no ticket of theirs is claimed.",
                $"Fix projectPath or repos in data/projects/{broken[0].Key}/project.json.");

        return new SetupItem("project-repos", label, "ok", true,
            "Every project points at a git repo, or a set of them.", null);
    }

    private static SetupItem Folders(IReadOnlyList<(string Key, ProjectRepo.State Repo)> folders)
    {
        const string label = "Project folders backed up";
        var unversioned = folders.Where(f => !f.Repo.Versioned).Select(f => f.Key).ToList();
        var local = folders.Where(f => f.Repo.Versioned && f.Repo.Remote is null).Select(f => f.Key).ToList();
        if (unversioned.Count == 0 && local.Count == 0)
            return new SetupItem("project-folders", label, "ok", false,
                "Every project folder is its own repo with a remote.", null);

        var detail = new List<string>();
        if (unversioned.Count > 0)
            detail.Add($"No git history of their own: {string.Join(", ", unversioned)}.");
        if (local.Count > 0)
            detail.Add($"No remote, so this machine holds the only copy of their skills: {string.Join(", ", local)}.");
        var key = (unversioned.Count > 0 ? unversioned : local)[0];
        var fix = unversioned.Count > 0
            ? "See \"Each project folder is its own repo\" in docs/setup.md."
            : $"Create an empty private repo, then: git -C data/projects/{key} remote add origin <its URL>, and git -C data/projects/{key} push -u origin HEAD";
        return new SetupItem("project-folders", label, "warn", false, string.Join(" ", detail), fix);
    }

    private static SetupItem Tool(Probe probe, string exe, string label, bool required, string found, string missing, string fix)
    {
        if (probe.FindOnFleetPath(exe) is { } at)
            return new SetupItem(exe, label, "ok", required, $"{found} {at}", null);
        if (probe.FindOnUserPath(exe) is { } later)
            return new SetupItem(exe, label, "warn", required,
                $"Installed at {later}, but after Whetstone started, so neither it nor the heartbeat can see it yet.",
                "Restart Whetstone (Start-Whetstone.bat). Stop the heartbeat first.");
        return new SetupItem(exe, label, required ? "missing" : "warn", required, missing, fix);
    }

    // Required: the fleet runs on PowerShell 7 and nothing else, on Windows and macOS alike
    // (PowerShellHost). Windows PowerShell 5.1 is not a fallback.
    private static SetupItem PowerShell7(Probe probe)
    {
        const string label = "PowerShell 7 (pwsh)";
        const string found = "The heartbeat, every worker and the guard hook run on it.";
        const string missing = "The heartbeat, workers, steward and guard hook cannot start without it. Windows PowerShell 5.1 is not a fallback.";
        const string fix = "winget install --id Microsoft.PowerShell --installer-type wix (the MSI, not the Store build), then restart Whetstone. On a Mac: brew install powershell.";
        if (probe.Pwsh is null) return Tool(probe, "pwsh", label, required: true, found, missing, fix);
        return probe.Pwsh() is { } at
            ? new SetupItem("pwsh", label, "ok", true, $"{found} {at}", null)
            : new SetupItem("pwsh", label, "missing", true, missing, fix);
    }

    private static SetupItem Identity(Probe probe, IReadOnlyList<(string Key, string Path)> projects)
    {
        const string fix = "git config --global user.name \"Your Name\" and git config --global user.email you@example.com";
        // Workers commit in worktrees of each project's repo, so the identity that counts is the one
        // git resolves there - a repo-level setting is as good as a global one.
        if (projects.Count == 0)
        {
            var name = probe.GitConfig(null, "user.name");
            var email = probe.GitConfig(null, "user.email");
            return name is not null && email is not null
                ? new SetupItem("git-identity", "git identity", "ok", true, $"Commits as {name} <{email}>.", null)
                : new SetupItem("git-identity", "git identity", "missing", true,
                    "No global user.name / user.email. Every worker commit will fail with \"tell me who you are\".", fix);
        }

        var lacking = projects
            .Where(p => probe.GitConfig(p.Path, "user.name") is null || probe.GitConfig(p.Path, "user.email") is null)
            .Select(p => p.Key)
            .ToList();
        if (lacking.Count == 0)
        {
            var first = projects[0];
            return new SetupItem("git-identity", "git identity", "ok", true,
                $"Commits as {probe.GitConfig(first.Path, "user.name")} <{probe.GitConfig(first.Path, "user.email")}>.", null);
        }
        return new SetupItem("git-identity", "git identity", "missing", true,
            $"No user.name / user.email in {string.Join(", ", lacking)}. Worker commits there will fail with \"tell me who you are\".", fix);
    }

    private static bool SafeCapture(ProjectRegistry registry, string key)
    {
        try { return registry.GetProjectConfig(key).PrototypeCapture.IsOn; }
        catch { return false; }
    }

    private static bool SafeNamesSimulator(ProjectRegistry registry, string key)
    {
        try { return MachineDevices.NamedBy(registry.GetProjectConfig(key)).Contains(MachineDevices.IosSimulator); }
        catch { return false; }
    }

    private static bool SafeScout(ProjectRegistry registry, string key)
    {
        try { return registry.GetProjectConfig(key).Discovery.CanScout; }
        catch { return false; }
    }

    private ProjectConfig? SafeConfig(string key)
    {
        try { return _registry.GetProjectConfig(key); }
        catch { return null; }
    }

    // ---- the real machine ----

    /// <summary>
    /// Where a bare command name resolves on a PATH-style list, the way PowerShell's Get-Command does
    /// for the heartbeat: each directory in order, each PATHEXT extension in order. Null when nowhere.
    /// Off Windows there is no PATHEXT and a program is its bare name, so that is what is looked for
    /// unless <paramref name="pathExt"/> says otherwise.
    /// </summary>
    public static string? FindOnPath(string name, string? searchPath, string? pathExt = null)
    {
        var exts = (pathExt is null && !OperatingSystem.IsWindows()
                ? new[] { "" }
                : (pathExt ?? Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Append(".ps1");
        foreach (var dir in (searchPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in exts)
            {
                try
                {
                    // PATHEXT is upper case; the files on disk almost never are, and this is shown.
                    var candidate = Path.Combine(Environment.ExpandEnvironmentVariables(dir), name + ext.ToLowerInvariant());
                    if (File.Exists(candidate)) return candidate;
                }
                catch { /* a malformed PATH entry is just not the one */ }
            }
        }
        return null;
    }

    /// <summary>The PATH a new process would get now: machine then user, as saved in the registry.</summary>
    private static string UserPath()
    {
        if (!OperatingSystem.IsWindows()) return Environment.GetEnvironmentVariable("PATH") ?? "";
        return string.Join(Path.PathSeparator, new[]
        {
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
        }.Where(p => !string.IsNullOrEmpty(p)));
    }

    /// <summary>One git config value as git resolves it in a repo (or globally, for null), or null.</summary>
    private static string? RunGitConfig(string? repo, string key)
    {
        try
        {
            var psi = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            if (repo is null) psi.ArgumentList.Add("config"); else { psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(repo); psi.ArgumentList.Add("config"); }
            if (repo is null) psi.ArgumentList.Add("--global");
            psi.ArgumentList.Add("--get");
            psi.ArgumentList.Add(key);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd().Trim();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return null; }
            return p.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch { return null; }
    }
}

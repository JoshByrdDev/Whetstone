using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Whetstone.Api;
using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// Each machine's hardware, load and suggested slot counts (docs/machine-limits-plan.md): the
/// parsers on captured macOS and Docker output (the same files data/machine-info.tests.ps1 reads),
/// the board host's own probe on a pretend Mac, the inventory kept only on change, and the
/// suggestion rules - hardware, learned, ceilings, and run speed split into model and machine time.
/// </summary>
public class MachineLimitsTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<DashboardDbContext> _options;
    private static readonly DateTime Now = new(2026, 11, 11, 12, 0, 0, DateTimeKind.Utc);
    private static readonly MachineLimitsConfig Cfg = new();

    public MachineLimitsTests()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        _options = new DbContextOptionsBuilder<DashboardDbContext>().UseSqlite(_conn).Options;
        using var ctx = new DashboardDbContext(_options);
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private DashboardDbContext Db() => new(_options);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Whetstone.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(RepoRoot(), "data", "machine-fixtures", name));

    // ---- Parsers: the same answers data/machine-info.tests.ps1 checks ----

    [Fact]
    public void The_mac_parsers_read_the_shared_fixtures_as_the_PowerShell_collector_does()
    {
        Assert.Equal(8640, MachineParse.VmStatAvailableMb(Fixture("mac-vm_stat.txt")));
        Assert.Equal(1536, MachineParse.SwapUsedMb(Fixture("mac-swapusage.txt")));
        Assert.Equal(42.5, MachineParse.TopCpuPct(Fixture("mac-top.txt")));
        Assert.Equal(239.6, MachineParse.DfFreeGb(Fixture("mac-df.txt")));
        Assert.Equal(460.4, MachineParse.DfTotalGb(Fixture("mac-df.txt")));
        Assert.Equal("SSD", MachineParse.DiskutilKind(Fixture("mac-diskutil.txt")));
        Assert.Equal((8, 7836L), MachineParse.DockerInfo(Fixture("docker-info.txt")));
        Assert.Equal((1660L, 7838L), MachineParse.DockerStats(Fixture("docker-stats.txt")));
    }

    [Fact]
    public void No_docker_is_no_reading_and_docker_with_nothing_running_is_zero()
    {
        Assert.Equal((null, null), MachineParse.DockerStats(null));
        Assert.Equal((0L, null), MachineParse.DockerStats(""));
    }

    [Theory]
    [InlineData(1, MachinePressure.Normal)]
    [InlineData(2, MachinePressure.Warn)]
    [InlineData(4, MachinePressure.Critical)]
    public void Mac_pressure_levels_map_to_the_shared_three(int level, int want) =>
        Assert.Equal(want, MachinePressure.FromMacLevel(level));

    [Fact]
    public void Windows_pressure_is_derived_from_what_is_available()
    {
        Assert.Equal(MachinePressure.Normal, MachinePressure.FromAvailable(4000, 10000));
        Assert.Equal(MachinePressure.Warn, MachinePressure.FromAvailable(800, 10000));
        Assert.Equal(MachinePressure.Critical, MachinePressure.FromAvailable(400, 10000));
    }

    // ---- The board host's probe, on a pretend Mac ----

    private static MachineProbe.Runner FakeMac(Dictionary<string, string> extra) => (file, args) =>
    {
        var key = $"{file} {args}".Trim();
        var known = new Dictionary<string, string>
        {
            ["sysctl -n hw.perflevel0.physicalcpu"] = "4\n", ["sysctl -n hw.perflevel1.physicalcpu"] = "6\n",
            ["sysctl -n machdep.cpu.brand_string"] = "Apple M5\n", ["sysctl -n hw.physicalcpu"] = "10\n",
            ["sysctl -n hw.logicalcpu"] = "10\n", ["sysctl -n hw.memsize"] = "51539607552\n",
            ["sw_vers -productVersion"] = "26.1\n", ["uname -m"] = "arm64\n",
            ["sysctl -n vm.swapusage"] = Fixture("mac-swapusage.txt"),
            ["sysctl -n kern.memorystatus_vm_pressure_level"] = "4\n",
            ["vm_stat"] = Fixture("mac-vm_stat.txt"), ["top -l 2 -n 0 -s 1"] = Fixture("mac-top.txt"),
        };
        foreach (var kv in extra) known[kv.Key] = kv.Value;
        if (known.TryGetValue(key, out var v)) return v;
        if (file == "df") return Fixture("mac-df.txt");
        if (file == "diskutil") return Fixture("mac-diskutil.txt");
        if (file == "docker" && args.StartsWith("info")) return Fixture("docker-info.txt");
        if (file == "docker" && args.StartsWith("stats")) return Fixture("docker-stats.txt");
        if (file == "/bin/sh" && args.Contains("node --version")) return "v22.11.0\n";
        return null;
    };

    [Fact]
    public void The_board_probe_reads_a_mac_as_the_runner_does()
    {
        var probe = new MachineProbe("/Users/me/data", docker: true, FakeMac(new()), mac: true, windows: false);
        var inv = probe.Inventory();
        Assert.Equal("Apple M5", inv.CpuModel);
        Assert.Equal((4, 6), (inv.PerfCores, inv.EffCores));
        Assert.Equal(49152, inv.RamMb);
        Assert.Equal(("macOS", "26.1", "arm64"), (inv.Os, inv.OsVersion, inv.Arch));
        Assert.Equal("SSD", inv.DiskKind);
        Assert.Equal((8, 7836L), (inv.DockerCpus, inv.DockerMemMb));
        Assert.Equal("22.11.0", inv.Tools!["node"]);
        Assert.False(inv.Tools.ContainsKey("pnpm"));

        var load = probe.Load(Now);
        Assert.Equal(42.5, load.CpuPct);
        Assert.Equal(8640, load.MemAvailMb);
        Assert.Equal(1536, load.SwapUsedMb);
        Assert.Equal(MachinePressure.Critical, load.Pressure);
        Assert.Equal(1660, load.DockerMemUsedMb);
        // Docker is read on the first of every few samples, not every minute.
        Assert.Null(probe.Load(Now.AddMinutes(1)).DockerMemUsedMb);
    }

    [Fact]
    public void An_intel_mac_reports_no_core_split_and_a_qa_copy_reads_no_docker()
    {
        var probe = new MachineProbe("/x", docker: false, FakeMac(new()
        {
            ["sysctl -n hw.perflevel0.physicalcpu"] = "", ["sysctl -n hw.perflevel1.physicalcpu"] = "",
        }), mac: true, windows: false);
        var inv = probe.Inventory();
        Assert.Null(inv.PerfCores);
        Assert.Null(inv.EffCores);
        Assert.Null(inv.DockerMemMb);
        Assert.Null(probe.Load(Now).DockerMemUsedMb);
    }

    // ---- Inventory, kept as a history of changes ----

    private static MachineInventoryReport Report(long ram = 16384, params (string, string)[] tools) =>
        new(CpuModel: "Example CPU", PhysicalCores: 6, LogicalCores: 12, RamMb: ram, Os: "Windows",
            Tools: tools.ToDictionary(t => t.Item1, t => t.Item2));

    [Fact]
    public async Task The_same_hardware_moves_last_seen_and_a_change_opens_a_new_row()
    {
        using (var db = Db())
        {
            Assert.True(await MachineInventoryStore.RecordAsync(db, "bravo-host", Report(16384, ("node", "22.1.0"), ("git", "2.4")), Now));
            // The same tools in another order are the same report.
            Assert.False(await MachineInventoryStore.RecordAsync(db, "bravo-host", Report(16384, ("git", "2.4"), ("node", "22.1.0")), Now.AddHours(1)));
            Assert.True(await MachineInventoryStore.RecordAsync(db, "bravo-host", Report(32768, ("git", "2.4"), ("node", "22.1.0")), Now.AddDays(2)));
        }
        using var read = Db();
        var rows = await read.MachineInventories.OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal((Now, Now.AddHours(1)), (rows[0].FirstSeen, rows[0].LastSeen));
        Assert.Equal(32768, rows[1].RamMb);
        Assert.Equal(Now.AddDays(2), rows[1].FirstSeen);
        Assert.Equal("22.1.0", MachineInventoryStore.Read(rows[1])!.Tools!["node"]);
    }

    [Fact]
    public async Task A_check_in_holds_the_load_and_keeps_the_hardware()
    {
        var book = new MachineLoadBook();
        using (var db = Db())
            await WorkerHostEndpoints.RecordMachineAsync(db, book, "bravo-host", Report(), new MachineLoadReport(CpuPct: 50), Now);
        Assert.Equal(50, book.Get("bravo-host", Now.AddMinutes(1))!.CpuPct);
        // A machine that stopped reporting has no load now, not its last one.
        Assert.Null(book.Get("bravo-host", Now.AddMinutes(10)));
        using var read = Db();
        Assert.Equal(1, await read.MachineInventories.CountAsync(m => m.Place == "bravo-host"));
    }

    // ---- Rule A: hardware alone ----

    [Fact]
    public void Hardware_alone_for_a_48GB_mac_mini_is_limited_by_its_cores()
    {
        var inv = new MachineInventoryReport(PerfCores: 4, EffCores: 6, PhysicalCores: 10, RamMb: 48 * 1024);
        var (value, why) = MachineLimits.FromHardware(inv, Cfg, WorkerHostConfig.MaxSlots);
        // Memory: (48 - 7.2) / 2.5 = 16. CPU: 4 + 6 * 0.5 = 7, one kept back = 6.
        Assert.Equal(6, value);
        Assert.Contains(why, w => w.Contains("4 performance + 6 efficiency"));
    }

    [Fact]
    public void Hardware_alone_for_a_16GB_six_core_machine_is_limited_by_memory()
    {
        var inv = new MachineInventoryReport(PhysicalCores: 6, LogicalCores: 12, RamMb: 16 * 1024);
        Assert.Equal(4, MachineLimits.FromHardware(inv, Cfg, 10).Value);
    }

    [Fact]
    public void No_report_is_no_hardware_suggestion() =>
        Assert.Null(MachineLimits.FromHardware(null, Cfg, 10).Value);

    [Fact]
    public void QA_on_hardware_is_sized_by_dockers_memory_and_never_above_the_berths()
    {
        var inv = new MachineInventoryReport(DockerMemMb: 24 * 1024);
        Assert.Equal(6, MachineLimits.QaFromHardware(inv, Cfg, 6).Value);   // (24 - 1) / 3 = 7, held to 6
        Assert.Equal(2, MachineLimits.QaFromHardware(new(DockerMemMb: 7836), Cfg, 6).Value);
        Assert.Null(MachineLimits.QaFromHardware(new(), Cfg, 6).Value);
    }

    // ---- Rule B: learned from the machine's own minutes ----

    private static List<MachineLoadSample> Minutes(Func<int, double> cpu, Func<int, long> availMb, int perLevel = 120, int[]? levels = null,
        string place = "bravo-host", long totalMb = 32768)
    {
        var list = new List<MachineLoadSample>();
        var at = Now.AddDays(-3);
        foreach (var n in levels ?? new[] { 1, 2, 3, 4 })
            for (var i = 0; i < perLevel; i++)
                list.Add(new MachineLoadSample
                {
                    Place = place, At = at = at.AddMinutes(1), Busy = n,
                    CpuPct = cpu(n) + (i % 10) - 5, MemAvailMb = availMb(n) + (i % 7) * 10, MemTotalMb = totalMb,
                });
        return list;
    }

    [Fact]
    public void Learning_waits_for_enough_busy_minutes()
    {
        var few = Minutes(n => 20 + 15 * n, _ => 20000, perLevel: 30);
        var (value, conf, why) = MachineLimits.FromLoad(few, null, Cfg, 8);
        Assert.Null(value);
        Assert.Equal("low", conf);
        Assert.Contains(why, w => w.Contains("learning needs"));
    }

    [Fact]
    public void Learning_finds_where_cpu_would_pass_its_ceiling()
    {
        // The median: 20 + 15n passes 85% a little past 4.
        var samples = Minutes(n => 20 + 15 * n, _ => 20000);
        var (value, conf, why) = MachineLimits.FromLoad(samples, null, Cfg, 8);
        Assert.Equal(4, value);
        Assert.Equal("medium", conf);
        Assert.Contains(why, w => w.StartsWith("CPU (median) rises"));
    }

    [Fact]
    public void A_machine_whose_builds_peg_the_cpu_is_not_read_as_full_at_one()
    {
        // Every count has its minutes at 100% (a build), but the middle of them is half used and
        // rises slowly. A p90 read 100% everywhere and put the line past the ceiling at none.
        var samples = Minutes(n => 40 + 8 * n, _ => 20000);
        foreach (var s in samples.Where((_, i) => i % 5 == 0)) s.CpuPct = 100;
        var (value, _, _) = MachineLimits.FromLoad(samples, null, Cfg, 10);
        Assert.True(value >= 4, $"suggested {value}");
    }

    [Fact]
    public void Learning_finds_where_memory_would_reach_the_reserve()
    {
        // Available falls 4GB a berth from 24GB: reaches the 4GB floor at 5. The floor alone, not a
        // share of the machine's memory, because available memory already leaves the system out.
        var samples = Minutes(_ => 30, n => (long)((24 - 4 * n) * 1024));
        var (value, _, why) = MachineLimits.FromLoad(samples, null, Cfg, 8);
        Assert.Equal(5, value);
        Assert.Contains(why, w => w.Contains("4GB free at"));
    }

    [Fact]
    public void A_big_machine_is_not_full_before_its_first_berth()
    {
        // 56GB: the old 15% reserve was 8.4GB, above what one berth leaves in its worst minutes,
        // so the line crossed it at none. Against the 4GB floor, 7.5GB falling 0.5GB a berth reaches it at 7.
        var samples = Minutes(_ => 30, n => (long)((7.5 - 0.5 * n) * 1024), totalMb: 56 * 1024);
        Assert.Equal(7, MachineLimits.FromLoad(samples, null, Cfg, 10).Value);
    }

    [Fact]
    public void An_idle_machine_is_not_extrapolated_far_past_what_it_has_seen()
    {
        var samples = Minutes(_ => 12, _ => 20000, levels: new[] { 1, 2, 3 });
        var (value, _, why) = MachineLimits.FromLoad(samples, null, Cfg, 10);
        Assert.Equal(5, value);
        Assert.Contains(why, w => w.Contains("hardly moves"));
        Assert.Contains(why, w => w.StartsWith("Nothing measured here limits it yet"));

        // A line that would allow far more is held to twice the busiest seen.
        var gentle = Minutes(n => 10 + 2 * n, _ => 20000, levels: new[] { 1, 2, 3 });
        var held = MachineLimits.FromLoad(gentle, null, Cfg, 10);
        Assert.Equal(6, held.Value);
        Assert.Contains(held.Why, w => w.StartsWith("Held to 6"));
    }

    [Fact]
    public void QA_is_learned_from_what_a_stack_adds_to_docker()
    {
        var list = new List<MachineLoadSample>();
        var at = Now.AddHours(-10);
        foreach (var q in new[] { 0, 1, 2 })
            for (var i = 0; i < 10; i++)
                list.Add(new MachineLoadSample
                {
                    Place = "bravo-host", At = at = at.AddMinutes(5), Busy = q + 1,
                    PhasesJson = q == 0 ? "{\"Implementing\":1}" : $"{{\"QaTesting\":{q},\"Implementing\":1}}",
                    DockerMemUsedMb = 1024 + q * 3 * 1024, DockerMemLimitMb = 16 * 1024,
                });
        // 16GB * 0.9 = 14.4; (14.4 - 1) / 3 = 4.4.
        Assert.Equal(4, MachineLimits.QaFromLoad(list, Cfg, 8).Value);
    }

    // ---- Rule C: ceilings ----

    private static int? NoBusy(DateTime _) => null;

    /// <summary>Minutes at one busy count, the first <paramref name="bad"/> of them made bad by <paramref name="make"/>.</summary>
    private static List<MachineLoadSample> Level(int busy, int minutes, int bad, Action<MachineLoadSample, int> make, DateTime? from = null)
    {
        var at = from ?? Now.AddDays(-2);
        return Enumerable.Range(0, minutes).Select(i =>
        {
            var s = new MachineLoadSample { At = at.AddMinutes(i), Busy = busy, Pressure = MachinePressure.Normal, MemAvailMb = 20000, SwapUsedMb = 1000 };
            if (i < bad) make(s, i);
            return s;
        }).ToList();
    }

    [Fact]
    public void Pressure_through_a_good_share_of_a_counts_minutes_caps_one_below_it()
    {
        var samples = Level(2, 100, 5, (s, _) => s.Pressure = MachinePressure.Warn)
            .Concat(Level(5, 60, 20, (s, _) => s.Pressure = MachinePressure.Warn, Now.AddDays(-1))).ToList();
        var c = Assert.Single(MachineLimits.Ceilings(samples, Array.Empty<DateTime>(), NoBusy, Cfg, Now));
        Assert.Equal(4, c.Cap);
        Assert.Contains("With 5 berth(s) busy", c.Why);
        Assert.Contains("33% of 60 minutes", c.Why);
    }

    [Fact]
    public void One_stretch_of_pressure_is_not_the_machines_size()
    {
        // Twenty minutes at warning with one run going, in a week of them - what one run did one hour.
        var samples = Level(1, 400, 20, (s, _) => s.Pressure = MachinePressure.Warn);
        Assert.Empty(MachineLimits.Ceilings(samples, Array.Empty<DateTime>(), NoBusy, Cfg, Now));
        // A blip at critical, likewise.
        Assert.Empty(MachineLimits.Ceilings(Level(5, 40, 1, (s, _) => s.Pressure = MachinePressure.Critical), Array.Empty<DateTime>(), NoBusy, Cfg, Now));
    }

    [Fact]
    public void Critical_pressure_needs_a_smaller_share_than_warning()
    {
        var samples = Level(3, 100, 12, (s, _) => s.Pressure = MachinePressure.Critical);
        Assert.Equal(2, Assert.Single(MachineLimits.Ceilings(samples, Array.Empty<DateTime>(), NoBusy, Cfg, Now)).Cap);
    }

    [Fact]
    public void Swap_growing_with_memory_to_spare_is_no_sign()
    {
        var samples = Level(4, 60, 60, (s, i) => s.SwapUsedMb = 1000 + i * 100);
        Assert.Empty(MachineLimits.Ceilings(samples, Array.Empty<DateTime>(), NoBusy, Cfg, Now));
    }

    [Fact]
    public void Swap_growing_under_the_floor_caps_below_its_busy_count()
    {
        var samples = Level(4, 60, 60, (s, i) => { s.SwapUsedMb = 1000 + i * 100; s.MemAvailMb = 2000; });
        var c = Assert.Single(MachineLimits.Ceilings(samples, Array.Empty<DateTime>(), NoBusy, Cfg, Now));
        Assert.Equal(3, c.Cap);
        Assert.Contains("swapping under 4GB free", c.Why);
    }

    [Fact]
    public void A_machine_short_of_memory_with_one_run_is_held_at_one()
    {
        var samples = Level(1, 200, 120, (s, _) => s.Pressure = MachinePressure.Critical);
        Assert.Equal(1, Assert.Single(MachineLimits.Ceilings(samples, Array.Empty<DateTime>(), NoBusy, Cfg, Now)).Cap);
    }

    [Fact]
    public void A_setup_timeout_caps_below_how_busy_the_machine_was_and_lapses_after_a_week()
    {
        var timeouts = new[] { Now.AddHours(-5), Now.AddHours(-4), Now.AddDays(-9) };
        var c = Assert.Single(MachineLimits.Ceilings(Array.Empty<MachineLoadSample>(), timeouts, _ => 6, Cfg, Now));
        Assert.Equal(5, c.Cap);
        Assert.Contains("timed out 2 time(s)", c.Why);
    }

    [Fact]
    public void Docker_near_its_limit_caps_qa()
    {
        var samples = new List<MachineLoadSample>
        {
            new() { At = Now.AddHours(-1), Busy = 3, DockerMemUsedMb = 7500, DockerMemLimitMb = 7838, PhasesJson = "{\"QaTesting\":2,\"Implementing\":1}" },
        };
        var c = Assert.Single(MachineLimits.Ceilings(samples, Array.Empty<DateTime>(), NoBusy, Cfg, Now));
        Assert.True(c.Qa);
        Assert.Equal(1, c.Cap);
    }

    [Fact]
    public void A_nearly_full_worktree_drive_holds_the_berths_at_what_is_busy()
    {
        var samples = new List<MachineLoadSample> { new() { At = Now.AddMinutes(-1), Busy = 2, DiskFreeGb = 9.5 } };
        Assert.Equal(2, Assert.Single(MachineLimits.Ceilings(samples, Array.Empty<DateTime>(), NoBusy, Cfg, Now)).Cap);
    }

    [Fact]
    public void A_timeout_comment_names_its_host()
    {
        Assert.Equal("bravo-host", MachineLimitsService.PlaceOfComment(
            "Heartbeat could not prepare a git worktree for this ticket on worker host `bravo-host`. Ticket blocked.\n\nworktree setup command timed out after 20 min"));
        Assert.Equal(CapacityPlaces.Board, MachineLimitsService.PlaceOfComment(
            "Heartbeat could not prepare a git worktree for this ticket. Ticket blocked.\n\nworktree setup command timed out after 20 min"));
        // The block reason a timeout also leaves names no machine, and is not a second timeout anywhere.
        Assert.Null(MachineLimitsService.PlaceOfComment(
            "Blocked: Workspace setup failed (implement): worktree setup command timed out after 20 min and was stopped: pnpm install"));
        Assert.Null(MachineLimitsService.PlaceOfComment("Heartbeat could not prepare a git worktree for this ticket. It failed (exit 1)."));
        // A setup that went quiet for its stall limit is the same warning sign as one that ran out of time.
        Assert.Equal("bravo-host", MachineLimitsService.PlaceOfComment(
            "Heartbeat could not prepare a git worktree for this ticket on worker host `bravo-host`. Ticket blocked.\n\nworktree setup command printed nothing for 10 min and was stopped: pnpm install"));
    }

    // ---- Run speed: model time against machine time ----

    /// <summary>
    /// Runs on one machine at 0..maxOthers others at once, each level in its own stretch of time so
    /// the overlap is exact: k+1 runs started together, each lasting the same.
    /// </summary>
    private static List<RunTiming> Runs(int maxOthers, Func<int, double> modelPerTurn, Func<int, double> machinePerTurn, int turns = 30)
    {
        var list = new List<RunTiming>();
        var at = Now.AddDays(-10);
        for (var k = 0; k <= maxOthers; k++)
            for (var rep = 0; rep < 6; rep++)
            {
                var api = modelPerTurn(k) * turns;
                var dur = api + machinePerTurn(k) * turns;
                for (var r = 0; r <= k; r++)
                    list.Add(new RunTiming("bravo-host", at, at.AddSeconds(dur), dur, api, turns, 0, 0));
                at = at.AddSeconds(dur + 60);
            }
        return list;
    }

    [Fact]
    public void A_slowdown_that_is_model_time_is_called_so()
    {
        var speed = MachineLimits.Speed(Runs(4, k => 25 + 9 * k, _ => 1), Cfg)!;
        Assert.Equal("model", speed.Bound);
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, speed.Points.Select(p => p.Others));
        Assert.Equal(26, speed.Points[0].SecPerTurn);
        Assert.Contains("waiting on the model", speed.Summary);
    }

    [Fact]
    public void A_model_bound_slowdown_does_not_lower_the_suggestion_but_a_machine_bound_one_does()
    {
        var inv = new MachineInventoryReport(PhysicalCores: 16, RamMb: 64 * 1024);
        var model = MachineLimits.Suggest("bravo-host", 6, 2, 8, inv, Array.Empty<MachineLoadSample>(), Array.Empty<DateTime>(), NoBusy,
            Runs(5, k => 25 + 12 * k, _ => 1), Cfg, Now);
        Assert.Equal(8, model.Workers.Suggested);   // hardware: min(22, 15) held to 8
        Assert.Equal("hardware", model.Workers.Basis);

        var machine = MachineLimits.Suggest("bravo-host", 6, 2, 8, inv, Array.Empty<MachineLoadSample>(), Array.Empty<DateTime>(), NoBusy,
            Runs(5, _ => 20, k => 5 + 15 * k), Cfg, Now);
        Assert.Equal("machine", machine.Speed!.Bound);
        Assert.True(machine.Workers.Suggested < 8);
        Assert.Equal(machine.Speed.MostWork, machine.Workers.Suggested);
    }

    [Fact]
    public void A_knee_the_model_made_does_not_lower_a_machine_bound_curve()
    {
        // Machine time grows steadily, so the curve is machine-bound end to end; but the one step
        // where throughput flattens (1 -> 2 others) is the model's, slow that week.
        var model = new[] { 15.0, 15, 23, 11, 11 };
        var speed = MachineLimits.Speed(Runs(4, k => model[k], k => 2 + 0.7 * k), Cfg)!;
        Assert.Equal("machine", speed.Bound);
        Assert.Equal(2, speed.MostWork);
        Assert.Equal("model", speed.KneeBound);

        var inv = new MachineInventoryReport(PhysicalCores: 16, RamMb: 64 * 1024);
        var s = MachineLimits.Suggest("bravo-host", 3, 1, 8, inv, Array.Empty<MachineLoadSample>(), Array.Empty<DateTime>(), NoBusy,
            Runs(4, k => model[k], k => 2 + 0.7 * k), Cfg, Now);
        Assert.Equal(8, s.Workers.Suggested);
        Assert.Contains(s.Workers.Reasons, r => r.Contains("model time, which fewer berths here would not fix"));
    }

    [Fact]
    public void Both_speed_points_are_found()
    {
        // Time per turn doubles at 3 others; throughput 1, 1.6, 2.0, 2.0, 2.0.
        var spt = new[] { 20.0, 25, 30, 40, 50 };
        var speed = MachineLimits.Speed(Runs(4, k => spt[k] - 1, _ => 1), Cfg)!;
        Assert.Equal(3, speed.MostWork);   // past 3 at once, one more adds under 12%
        Assert.Equal(4, speed.Fastest);    // 4 at once is the last at no more than 2x alone
    }

    [Fact]
    public void A_ceiling_outranks_what_was_learned()
    {
        var samples = Minutes(n => 20 + 15 * n, _ => 20000);
        samples.AddRange(Enumerable.Range(0, 30).Select(i => new MachineLoadSample
        {
            Place = "bravo-host", At = Now.AddHours(-1).AddMinutes(i), Busy = 3, Pressure = MachinePressure.Critical, CpuPct = 65,
        }));
        var s = MachineLimits.Suggest("bravo-host", 6, 2, 8, null, samples, Array.Empty<DateTime>(), NoBusy, Array.Empty<RunTiming>(), Cfg, Now);
        Assert.Equal(2, s.Workers.Suggested);
        Assert.Equal("ceiling", s.Workers.Basis);
        Assert.Equal("high", s.Workers.Confidence);
        Assert.Equal(6, s.Workers.Set);
    }

    // ---- A place that changed machines ----

    private static MachineInventory Inv(DateTime first, long? ram, int? cores, string? os) =>
        new() { Place = CapacityPlaces.Board, FirstSeen = first, LastSeen = first.AddHours(1), RamMb = ram, PhysicalCores = cores, Os = os };

    [Fact]
    public void A_place_that_became_another_machine_reads_from_when_it_did()
    {
        var moved = Now.AddDays(-5);
        var rows = new[]
        {
            Inv(Now.AddDays(-12), 16188, 6, "Windows"),
            Inv(Now.AddDays(-11), 16188, 6, "Windows"),
            Inv(moved, 49152, 15, "macOS"),
            Inv(Now.AddDays(-2), 49152, 15, "macOS"),
        };
        var (since, before) = MachineLimitsService.MachineSince(rows);
        Assert.Equal(moved, since);
        Assert.Equal(16188, before!.RamMb);
    }

    [Fact]
    public void A_report_with_a_field_missing_is_still_the_same_machine()
    {
        var rows = new[]
        {
            Inv(Now.AddDays(-12), null, null, null),
            Inv(Now.AddDays(-11), 56980, 12, "Windows"),
            Inv(Now.AddDays(-10), 56980, null, "Windows"),
            Inv(Now.AddDays(-2), 56980, 12, "Windows"),
        };
        Assert.Equal((null, null), MachineLimitsService.MachineSince(rows));
    }

    [Fact]
    public async Task The_route_leaves_out_what_the_previous_machine_measured()
    {
        var root = Path.Combine(Path.GetTempPath(), "whetstone-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "config.json"), new JsonObject { ["heartbeatWorkers"] = 3 }.ToJsonString());
        var moved = Now.AddDays(-4);
        using (var db = Db())
        {
            await MachineInventoryStore.RecordAsync(db, CapacityPlaces.Board, new MachineInventoryReport(PhysicalCores: 6, RamMb: 16 * 1024), Now.AddDays(-10));
            await MachineInventoryStore.RecordAsync(db, CapacityPlaces.Board, new MachineInventoryReport(PerfCores: 4, EffCores: 6, PhysicalCores: 10, RamMb: 48 * 1024), moved);
            // The old machine was short of memory at every minute it ran anything.
            db.MachineLoadSamples.AddRange(Level(1, 200, 200, (s, _) => s.Pressure = MachinePressure.Critical, Now.AddDays(-6))
                .Select(s => { s.Place = CapacityPlaces.Board; return s; }));
            await db.SaveChangesAsync();
        }
        using var read = Db();
        var svc = new MachineLimitsService(read, new ProjectRegistry(new DashboardPaths(root)));
        var json = System.Text.Json.JsonSerializer.SerializeToNode(await svc.ReadAsync(Now), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var board = json["machines"]!.AsArray()[0]!;
        Assert.Equal(0, board["samples"]!.GetValue<int>());
        Assert.Equal(6, board["workers"]!["suggested"]!.GetValue<int>());   // the Mac's hardware, uncapped
        Assert.StartsWith("Only the minutes since", board["workers"]!["reasons"]!.AsArray()[0]!.GetValue<string>());
    }

    // ---- The route's reading, and the switch ----

    [Fact]
    public async Task The_machines_route_reads_every_configured_machine_with_auto_off_by_default()
    {
        var root = Path.Combine(Path.GetTempPath(), "whetstone-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var config = new JsonObject
        {
            ["heartbeatWorkers"] = 3,
            ["workerHosts"] = new JsonArray(new JsonObject { ["name"] = "bravo-host", ["slots"] = 6, ["stackCopies"] = 2 }),
        };
        File.WriteAllText(Path.Combine(root, "config.json"), config.ToJsonString());
        using (var db = Db())
        {
            db.Tickets.Add(new Ticket { Id = 1, ProjectKey = "alpha", Title = "t" });
            await db.SaveChangesAsync();
            await MachineInventoryStore.RecordAsync(db, "bravo-host", new MachineInventoryReport(PerfCores: 4, EffCores: 6, RamMb: 48 * 1024, DockerMemMb: 8 * 1024), Now);
            db.Comments.Add(new Comment { TicketId = 1, CreatedAt = Now.AddHours(-1),
                Body = "Blocked: Workspace setup failed (implement): worktree setup command timed out after 20 min" });
            db.Comments.Add(new Comment { TicketId = 1, CreatedAt = Now.AddHours(-1),
                Body = "Heartbeat could not prepare a git worktree for this ticket on worker host `bravo-host`.\n\nworktree setup command timed out after 20 min" });
            db.CapacitySamples.Add(new CapacitySample { Place = "bravo-host", At = Now.AddHours(-1), Slots = 6, Busy = 5 });
            await db.SaveChangesAsync();
        }
        using var read = Db();
        var svc = new MachineLimitsService(read, new ProjectRegistry(new DashboardPaths(root)));
        var json = System.Text.Json.JsonSerializer.SerializeToNode(await svc.ReadAsync(Now), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        Assert.False(json["auto"]!.GetValue<bool>());
        var machines = json["machines"]!.AsArray();
        Assert.Equal(new[] { CapacityPlaces.Board, "bravo-host" }, machines.Select(m => m!["place"]!.GetValue<string>()));
        var host = machines[1]!;
        Assert.Equal(6, host["workers"]!["set"]!.GetValue<int>());
        // Hardware says 6; the timeout with 5 busy caps it at 4.
        Assert.Equal(4, host["workers"]!["suggested"]!.GetValue<int>());
        Assert.Equal("ceiling", host["workers"]!["basis"]!.GetValue<string>());
        Assert.Equal(2, host["qa"]!["suggested"]!.GetValue<int>());
        Assert.Equal(3, machines[0]!["workers"]!["set"]!.GetValue<int>());
        Assert.Null(machines[0]!["workers"]!["suggested"]);
        // The host's block-reason comment did not make a timeout on the board host too.
        Assert.DoesNotContain(machines[0]!["workers"]!["reasons"]!.AsArray(), r => r!.GetValue<string>().Contains("timed out"));
    }

    [Fact]
    public void The_auto_switch_is_read_from_config_and_off_without_it()
    {
        Assert.False(MachineLimitsConfig.Read(new Dictionary<string, System.Text.Json.JsonElement>()).Auto);
        var on = System.Text.Json.JsonDocument.Parse("{\"auto\":true,\"berthGb\":3}").RootElement;
        var c = MachineLimitsConfig.Read(new Dictionary<string, System.Text.Json.JsonElement> { [MachineLimitsConfig.ConfigKey] = on });
        Assert.True(c.Auto);
        Assert.Equal(3, c.BerthGb);
        Assert.Equal(4, c.ReserveGbMin);
    }
}

/// <summary>What a runner's check-in body binds to on the board, from the JSON the runner really sends.</summary>
public class MachineCheckinBindingTests
{
    [Fact]
    public void A_runner_check_in_carries_its_hardware_and_load_through_to_the_board()
    {
        const string body = """
            {"commit":"abc","runs":[],"waitSeconds":20,"dataRoot":"/w/data",
             "load":{"at":"2026-11-11T21:26:55.5028859Z","cpuPct":73.0,"memAvailMb":4574,"memTotalMb":16188,"swapUsedMb":1821,"pressure":0,"diskFreeGb":250.1,"netInKbps":null,"netOutKbps":null,"dockerMemUsedMb":345,"dockerMemLimitMb":7843},
             "inventory":{"cpuModel":"Example CPU","physicalCores":6,"logicalCores":12,"perfCores":null,"effCores":null,"ramMb":16188,"os":"Windows","osVersion":"11 25H2 (build 26200)","arch":"x64","diskKind":"SSD","diskTotalGb":930.5,"dockerCpus":12,"dockerMemMb":7843,"tools":{"node":"22.22.1","pwsh":"7.6.10"}}}
            """;
        var req = System.Text.Json.JsonSerializer.Deserialize<HostCheckinRequest>(body,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Equal(73.0, req.Load!.CpuPct);
        Assert.Equal(4574, req.Load.MemAvailMb);
        Assert.Equal(16188, req.Inventory!.RamMb);
        Assert.Equal("22.22.1", req.Inventory.Tools!["node"]);
        Assert.Null(req.WindowsPowerShell);
    }

    [Fact]
    public async Task A_runner_still_on_Windows_PowerShell_shows_as_one_until_it_moves()
    {
        var req = System.Text.Json.JsonSerializer.Deserialize<HostCheckinRequest>(
            """{"commit":"abc","runs":[],"psVersion":"5.1.26100.1","windowsPowerShell":true}""",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var cfg = WorkerHostConfig.Read(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
            """{ "workerHosts": [{ "name": "bravo-host", "slots": 3, "projects": ["alpha"] }] }""")!);
        var svc = new WorkerHostService(() => cfg, () => "abc", () => DateTime.UtcNow);
        await svc.CheckInAsync("bravo-host", "abc", Array.Empty<HostRun>(), null, TimeSpan.Zero,
            psVersion: req.PsVersion, windowsPowerShell: req.WindowsPowerShell ?? false);
        var h = svc.Snapshot().Single(x => x.Name == "bravo-host");
        Assert.True(h.WindowsPowerShell);
        Assert.Equal("5.1.26100.1", h.PsVersion);

        await svc.CheckInAsync("bravo-host", "abc", Array.Empty<HostRun>(), null, TimeSpan.Zero, psVersion: "7.6.10");
        Assert.False(svc.Snapshot().Single(x => x.Name == "bravo-host").WindowsPowerShell);
    }
}

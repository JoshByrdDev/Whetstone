using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Whetstone.Models;
using Whetstone.Persistence;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// A machine-wide device with more than one slot: the machine's <c>resourceCapacity</c> gives
/// <c>ios:simulator</c> (or any device) a second slot, the project's <c>deviceSlots</c> says which
/// device each slot means, a claimed run is told its own, and a freed shared simulator lease shuts
/// down only its own slot's device - never the other run's.


/// </summary>
public class MachineDevicesSlotTests : IDisposable
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(150);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "whetstone-devslots-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<DashboardDbContext> _options;
    private readonly ProjectRegistry _registry;

    public MachineDevicesSlotTests()
    {
        var dir = Path.Combine(_root, "projects", "alpha");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "project.defaults.json"), """
            { "displayName": "alpha", "projectPath": "/nowhere/alpha", "parallelStacks": true,
              "deviceSlots": { "ios:simulator": ["Phone A", "Phone B"], "android:emulator": ["avd_a"] } }
            """);
        var bdir = Path.Combine(_root, "projects", "bravo");
        Directory.CreateDirectory(bdir);
        File.WriteAllText(Path.Combine(bdir, "project.defaults.json"), """{ "displayName": "bravo", "projectPath": "/nowhere/bravo" }""");
        File.WriteAllText(Path.Combine(_root, "config.json"),
            """{ "stackCopies": 2, "resourceCapacity": { "ios:simulator": 2, "android:emulator": 2 } }""");
        _registry = new ProjectRegistry(new DashboardPaths(_root));

        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        _options = new DbContextOptionsBuilder<DashboardDbContext>().UseSqlite(_conn).Options;
        using var ctx = new DashboardDbContext(_options);
        ctx.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _conn.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private sealed class FakeSimctl
    {
        public List<(string Udid, string Name)> Booted = new();
        public List<string> Shutdowns = new();
        public string? Run(string file, string args)
        {
            if (args == "simctl list devices booted -j")
                return JsonSerializer.Serialize(new { devices = new Dictionary<string, object[]>
                {
                    ["com.apple.CoreSimulator.SimRuntime.iOS-27-2"] = Booted.Select(d => (object)new { udid = d.Udid, name = d.Name, state = "Booted" }).ToArray(),
                } });
            if (args.StartsWith("simctl shutdown ")) { var u = args["simctl shutdown ".Length..]; Shutdowns.Add(u); Booted.RemoveAll(d => d.Udid == u); return ""; }
            return null;
        }
    }

    private async Task<int> Ticket(string project = "alpha")
    {
        await using var ctx = new DashboardDbContext(_options);
        var t = new Ticket { ProjectKey = project, Title = "phone", Phase = TicketPhase.NeedsQa, UpdatedAt = DateTime.UtcNow.AddHours(-1) };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t.Id;
    }

    [Fact]
    public void A_device_resource_gets_its_slots_from_the_machines_resource_capacity()
    {
        using var ctx = new DashboardDbContext(_options);
        var leases = new ResourceLeaseService(ctx, _registry);
        Assert.Equal(2, leases.CapacityFor(MachineDevices.IosSimulator));
        Assert.Equal(2, leases.CapacityFor("android:emulator"));
        // A worker host's simulator is that machine's one, whatever the board host's capacity says.
        Assert.Equal(1, leases.CapacityFor("ios:simulator@bravo-host"));
    }

    [Fact]
    public void A_project_says_which_device_each_slot_means_and_nothing_past_its_list()
    {
        var cfg = _registry.GetProjectConfig("alpha");
        Assert.Equal("Phone A", cfg.DeviceFor(MachineDevices.IosSimulator, 0));
        Assert.Equal("Phone B", cfg.DeviceFor(MachineDevices.IosSimulator, 1));
        Assert.Equal("Phone A", cfg.DeviceFor("ios:simulator@bravo-host", 0));
        Assert.Null(cfg.DeviceFor("android:emulator", 1));
        Assert.Null(cfg.DeviceFor("alpha:app-stack", 0));
        Assert.True(cfg.NamesDevicesFor("android:emulator"));
        Assert.False(cfg.NamesDevicesFor("alpha:app-stack"));
        Assert.Null(_registry.GetProjectConfig("bravo").DeviceFor(MachineDevices.IosSimulator, 0));
    }

    [Fact]
    public async Task Two_runs_hold_the_simulator_at_once_and_each_is_told_its_own_device()
    {
        var first = await Ticket();
        var second = await Ticket();
        await using var ctx = new DashboardDbContext(_options);
        var leases = new ResourceLeaseService(ctx, _registry);
        var svc = new TicketService(ctx, leases: leases, registry: _registry);
        string[] Qa(string p, string s) => new[] { $"{p}:app-stack", "android:emulator", MachineDevices.IosSimulator };

        var a = await svc.ClaimNextAsync(null, (_, _) => true, 3, Qa, Ttl);
        var b = await svc.ClaimNextAsync(null, (_, _) => true, 3, Qa, Ttl);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Equal(new[] { first, second }.Order(), new[] { a!.Ticket.Id, b!.Ticket.Id }.Order());

        var aSim = a.Held!.Single(h => h.Resource == MachineDevices.IosSimulator);
        var bSim = b.Held!.Single(h => h.Resource == MachineDevices.IosSimulator);
        Assert.Equal(("Phone A", 0), (aSim.Device, aSim.Slot));
        Assert.Equal(("Phone B", 1), (bSim.Device, bSim.Slot));
        Assert.True(bSim.IsDevice);
        // The emulator's second slot names no device: the run is told so, and to leave it alone.
        var bEmu = b.Held!.Single(h => h.Resource == "android:emulator");
        Assert.Equal((1, (string?)null, true), (bEmu.Slot, bEmu.Device, bEmu.IsDevice));
        // The stack is not a device, and its slot is the Stack slot line's.
        Assert.False(b.Held!.Single(h => h.Resource == "alpha:app-stack").IsDevice);
        Assert.Equal(1, b.StackSlot);
    }

    [Fact]
    public async Task A_freed_shared_lease_shuts_down_its_own_slots_device_and_not_the_other_runs()
    {
        var sim = new FakeSimctl { Booted = { ("AAAA-0001", "Owner Phone") } };
        var reset = new SimulatorReset(sim.Run, Path.Combine(_root, "leases"), enabled: true);
        var t1 = await Ticket();
        var t2 = await Ticket();
        await using var ctx = new DashboardDbContext(_options);
        var leases = new ResourceLeaseService(ctx, _registry, reset);

        Assert.NotNull(await leases.TryAcquireAllAsync(new[] { MachineDevices.IosSimulator }, t1, "qa-test", Ttl));
        sim.Booted.Add(("BBBB-0002", "Phone A"));                  // the first run boots slot 0's
        Assert.NotNull(await leases.TryAcquireAllAsync(new[] { MachineDevices.IosSimulator }, t2, "qa-test", Ttl));
        sim.Booted.Add(("CCCC-0003", "Phone B"));                  // the second boots slot 1's

        await leases.ReleaseForTicketAsync(t1, "done");
        Assert.Equal(new[] { "BBBB-0002" }, sim.Shutdowns);          // not the second run's, not the owner's

        await leases.ReleaseForTicketAsync(t2, "done");
        Assert.Equal(new[] { "BBBB-0002", "CCCC-0003" }, sim.Shutdowns);
        Assert.Equal(new[] { "AAAA-0001" }, sim.Booted.Select(d => d.Udid));
    }

    [Fact]
    public async Task A_shared_lease_whose_slot_names_no_device_shuts_down_nothing()
    {
        var sim = new FakeSimctl();
        var reset = new SimulatorReset(sim.Run, Path.Combine(_root, "leases"), enabled: true);
        var t = await Ticket("bravo");                               // bravo names no devices
        await using var ctx = new DashboardDbContext(_options);
        var leases = new ResourceLeaseService(ctx, _registry, reset);

        await leases.TryAcquireAllAsync(new[] { MachineDevices.IosSimulator }, t, "qa-test", Ttl);
        sim.Booted.Add(("DDDD-0004", "Someone Else's"));
        await leases.ReleaseForTicketAsync(t);
        Assert.Empty(sim.Shutdowns);
    }

    [Fact]
    public void A_lease_written_down_before_slots_still_shuts_down_what_its_run_booted()
    {
        var dir = Path.Combine(_root, "old-leases");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "41.json"), """["AAAA-0001"]""");
        var sim = new FakeSimctl { Booted = { ("AAAA-0001", "x"), ("EEEE-0005", "y") } };
        var reset = new SimulatorReset(sim.Run, dir, enabled: true);
        Assert.Equal(new[] { "EEEE-0005" }, reset.Released(new[] { new ResourceLease { Id = 41, ResourceKey = MachineDevices.IosSimulator } }));
    }

    [Fact]
    public void The_slot_rule_is_pure()
    {
        var now = new[] { new SimulatorParse.BootedDevice("AAAA-1", "Phone A"), new SimulatorParse.BootedDevice("BBBB-2", "Phone B") };
        Assert.Equal(new[] { "AAAA-1", "BBBB-2" }, SimulatorReset.ToShutDown(Array.Empty<string>(), now, shared: false, device: null));
        Assert.Equal(new[] { "BBBB-2" }, SimulatorReset.ToShutDown(Array.Empty<string>(), now, shared: true, device: "Phone B"));
        Assert.Empty(SimulatorReset.ToShutDown(Array.Empty<string>(), now, shared: true, device: null));
        // Booted before the lease, it is not the run's, even when its name is the slot's.
        Assert.Empty(SimulatorReset.ToShutDown(new[] { "bbbb-2" }, now, shared: true, device: "Phone B"));
    }

    [Fact]
    public void Booted_devices_are_read_with_their_names_from_the_runners_fixture()
    {
        var file = Path.Combine(RepoRoot(), "data", "machine-fixtures", "mac-simctl-booted.json");
        var named = SimulatorParse.BootedNamed(File.ReadAllText(file));
        Assert.Equal(new[] { new SimulatorParse.BootedDevice("3F1C2B9A-6D7E-4A10-9B2C-0E5D8A7F6B41", "iPhone 18 Pro") }, named);
        Assert.Equal(named.Select(d => d.Udid), SimulatorParse.Booted(File.ReadAllText(file)));
    }

    // ---- The Setup check -----------------------------------------------------------------

    private void AlphaLeases(string deviceSlots) =>
        File.WriteAllText(Path.Combine(_root, "projects", "alpha", "project.defaults.json"), $$"""
            { "displayName": "alpha", "projectPath": "/nowhere/alpha", "parallelStacks": true,
              "phaseResources": { "qa-test": ["app-stack", "android:emulator", "ios:simulator"] },
              "deviceSlots": {{deviceSlots}} }
            """);

    [Fact]
    public void The_setup_check_lists_each_device_of_more_than_one_slot_with_the_devices_named_for_it()
    {
        AlphaLeases("""{ "ios:simulator": ["Phone A", "Phone B"], "android:emulator": ["avd_a", "avd_b"] }""");
        var slots = SetupCheckService.DeviceSlotsOnThisMachine(new ProjectRegistry(new DashboardPaths(_root)), () => new[] { "Phone A", "Phone B" });
        Assert.Equal(new[] { "ios:simulator", "android:emulator" }.Order(), slots.Select(s => s.Resource).Order());
        var item = SetupCheckService.DeviceSlotsItem(slots);
        Assert.Equal("ok", item.State);
        Assert.Contains("alpha drives Phone A, Phone B", item.Detail);
        Assert.Null(item.Fix);
    }

    [Fact]
    public void A_slot_with_no_device_or_a_simulator_that_is_not_here_warns_with_the_fix()
    {
        AlphaLeases("""{ "ios:simulator": ["Phone A", "Phone B"], "android:emulator": ["avd_a"] }""");
        var slots = SetupCheckService.DeviceSlotsOnThisMachine(new ProjectRegistry(new DashboardPaths(_root)), () => new[] { "Phone A" });
        var item = SetupCheckService.DeviceSlotsItem(slots);
        Assert.Equal("warn", item.State);
        Assert.False(item.Required);
        Assert.Contains("alpha names a device for 1", item.Detail);
        Assert.Contains("\"Phone B\"", item.Detail);
        Assert.Contains("xcrun simctl create \"Phone B\"", item.Fix);
        Assert.Contains("deviceSlots", item.Fix);
    }

    [Fact]
    public void A_device_of_one_slot_is_not_listed_and_the_simulators_are_not_read_for_it()
    {
        AlphaLeases("""{ "ios:simulator": ["Phone A"] }""");
        File.WriteAllText(Path.Combine(_root, "config.json"), """{ "resourceCapacity": { "ios:simulator": 1 } }""");
        var read = false;
        var slots = SetupCheckService.DeviceSlotsOnThisMachine(new ProjectRegistry(new DashboardPaths(_root)), () => { read = true; return null; });
        Assert.Empty(slots);
        Assert.False(read);
    }

    [Fact]
    public void Available_simulator_names_are_read_from_simctl()
    {
        var json = """
            { "devices": { "com.apple.CoreSimulator.SimRuntime.iOS-27-2": [
                { "name": "Phone A", "udid": "A", "isAvailable": true, "state": "Shutdown" },
                { "name": "Gone", "udid": "B", "isAvailable": false, "state": "Shutdown" } ] } }
            """;
        Assert.Equal(new[] { "Phone A" }, SimulatorParse.AvailableNames(json));
        Assert.Empty(SimulatorParse.AvailableNames("not json"));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Whetstone.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}

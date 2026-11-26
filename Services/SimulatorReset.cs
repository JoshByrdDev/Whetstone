using System.Text.Json;
using Whetstone.Models;

namespace Whetstone.Services;

/// <summary>
/// The board host's simulator hygiene (docs/ios-simulator-plan.md, section 3). A run killed
/// mid-flight leaves its simulator booted with its build installed, so when a lease on this
/// machine's <c>ios:simulator</c> is freed - by the run finishing, by the reaper, by an expiry or by
/// an orchestrator's start-up reset - the simulators that run booted are shut down before anyone
/// else can take the lease.
/// <para>
/// Only those it booted. A Mac board host is also its owner's Mac, and a simulator the owner had
/// open when the run took the lease is theirs: what was booted then is written down at acquisition,
/// in the run folder so an API restart (the commonest way a run dies) does not forget it, and is
/// left alone. A lease with nothing written down - taken before this existed - shuts down nothing.
/// </para>
/// <para>
/// Two runs can hold the simulator at once where the machine's <c>resourceCapacity</c> gives it
/// more than one slot, and then "booted since the lease was taken" includes the other run's
/// device. So a shared lease shuts down only the simulator its slot names - the project's
/// <c>deviceSlots</c>, matched by its name in <c>simctl</c> - and a shared lease whose slot names
/// none shuts down nothing. A lease of capacity one is the whole machine's, as before.
/// </para>
/// <para>
/// A worker host's lease (<c>ios:simulator@bravo-host</c>) is that machine's simulator, and its
/// runner does the same there (<c>Stop-NewSimulators</c>, data/machine-info.ps1). The project
/// skill's first step - shut down, then erase or reinstall - stands either way.
/// </para>
/// </summary>
public class SimulatorReset
{
    private readonly MachineProbe.Runner _run;
    private readonly string _dir;
    private readonly bool _enabled;
    private readonly ILogger<SimulatorReset>? _log;

    public SimulatorReset(DashboardPaths paths, QaIsolation isolation, ILogger<SimulatorReset> log)
        : this(MachineProbe.RunProcess, Path.Combine(paths.RunDir, "device-leases"),
               // A QA copy starts no simulator and must not stop the live fleet's.
               OperatingSystem.IsMacOS() && !isolation.On, log) { }

    public SimulatorReset(MachineProbe.Runner run, string dir, bool enabled, ILogger<SimulatorReset>? log = null) =>
        (_run, _dir, _enabled, _log) = (run, dir, enabled, log);

    /// <summary>Whether a lease is this machine's simulator: <c>ios:simulator</c>, never a worker host's.</summary>
    public static bool IsBoardSimulator(string resourceKey) =>
        resourceKey == MachineDevices.IosSimulator;

    private string FileFor(int leaseId) => Path.Combine(_dir, $"{leaseId}.json");

    /// <summary>
    /// What a lease is told at acquisition: whether another run may hold the same resource at once
    /// (its capacity is above one), and the device its slot names for the run's project, if any.
    /// </summary>
    public sealed record Slot(bool Shared, string? Device)
    {
        public static readonly Slot Alone = new(false, null);
    }

    /// <summary>What was written down for a lease: the booted UDIDs then, and its slot.</summary>
    private sealed record Record(string[] Before, bool Shared, string? Device);

    /// <summary>
    /// Write down what was booted as each simulator lease was taken, and which slot it is.
    /// Called once the leases are saved. <paramref name="slotOf"/> null: every lease is alone.
    /// </summary>
    public void Acquired(IEnumerable<ResourceLease> leases, Func<ResourceLease, Slot>? slotOf = null)
    {
        if (!_enabled) return;
        foreach (var l in leases.Where(l => IsBoardSimulator(l.ResourceKey)))
        {
            try
            {
                var booted = SimulatorParse.Booted(_run("xcrun", "simctl list devices booted -j"));
                var slot = slotOf?.Invoke(l) ?? Slot.Alone;
                Directory.CreateDirectory(_dir);
                File.WriteAllText(FileFor(l.Id), JsonSerializer.Serialize(new Record(booted.ToArray(), slot.Shared, slot.Device)));
            }
            catch (Exception ex) { _log?.LogWarning(ex, "Could not record the simulators booted before lease {Lease}", l.Id); }
        }
    }

    /// <summary>
    /// Shut down what each freed simulator lease booted. Called before the release is saved, so
    /// nobody holds the lease while its simulator is still going down. Returns the UDIDs shut down.
    /// </summary>
    public IReadOnlyList<string> Released(IEnumerable<ResourceLease> leases)
    {
        var stopped = new List<string>();
        if (!_enabled) return stopped;
        foreach (var l in leases.Where(l => IsBoardSimulator(l.ResourceKey)))
        {
            var file = FileFor(l.Id);
            try
            {
                if (!File.Exists(file)) continue;
                var rec = Read(File.ReadAllText(file));
                var now = SimulatorParse.BootedNamed(_run("xcrun", "simctl list devices booted -j"));
                foreach (var udid in ToShutDown(rec.Before, now, rec.Shared, rec.Device))
                {
                    _run("xcrun", $"simctl shutdown {udid}");
                    stopped.Add(udid);
                }
                File.Delete(file);
                if (stopped.Count > 0)
                    _log?.LogInformation("Lease {Lease} on {Key} freed: shut down {Count} simulator(s) its run booted", l.Id, l.ResourceKey, stopped.Count);
            }
            catch (Exception ex) { _log?.LogWarning(ex, "Could not shut down the simulators lease {Lease} booted", l.Id); }
        }
        return stopped;
    }

    /// <summary>A record as written; one written before slots existed is the bare list of UDIDs, and alone.</summary>
    private static Record Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
            return new(JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>(), false, null);
        return JsonSerializer.Deserialize<Record>(json) ?? new(Array.Empty<string>(), false, null);
    }

    /// <summary>The simulators booted now that were not when the lease was taken. Pure, for the tests.</summary>
    public static IReadOnlyList<string> ToShutDown(IEnumerable<string> before, IEnumerable<string> now)
    {
        var kept = before.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A UDID is hex and dashes; anything else is not something to put on a command line.
        return now.Where(u => !kept.Contains(u) && u.All(c => char.IsAsciiHexDigit(c) || c == '-')).Distinct().ToList();
    }

    /// <summary>
    /// As above, for a lease that knows its slot. Alone, every new one. Shared, only the new one
    /// named <paramref name="device"/> - the others may be another run's - and none without a name.
    /// </summary>
    public static IReadOnlyList<string> ToShutDown(IEnumerable<string> before, IEnumerable<SimulatorParse.BootedDevice> now,
        bool shared, string? device)
    {
        var mine = !shared ? now : device is null ? Enumerable.Empty<SimulatorParse.BootedDevice>()
            : now.Where(d => string.Equals(d.Name.Trim(), device.Trim(), StringComparison.Ordinal));
        return ToShutDown(before, mine.Select(d => d.Udid));
    }
}

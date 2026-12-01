using Whetstone.Models;

namespace Whetstone.Services;

/// <summary>
/// Open slices that are waiting on nothing the board knows of. A slice with an outcome that only
/// another project could build sat like this: nothing to file, nothing asked, the reason repeated
/// in each run's summary, and its walk-through - and every slice waiting on its release - held with
/// it. The spec's words cannot be read for the cause, but this is a fact: outcomes left, no open
/// ticket of the slice, no question waiting, no to-do, no parent still open. The run that is shown
/// one files for it or asks about it (data/steward-prompt.md).
/// </summary>
public partial class StewardService
{
    /// <summary>One slice nothing is in hand for, and the outcomes it has left.</summary>
    public sealed record StalledSlice(int Unit, IReadOnlyList<string> Outcomes, string Note);

    private async Task<List<StalledSlice>> StalledAsync(ProjectConfig cfg, IReadOnlyList<PlanUnit> plan,
        IReadOnlyList<StewardOutcome> states, IReadOnlyList<Ticket> mine, IReadOnlyList<StewardQuestion> waiting,
        IReadOnlyList<OwnerTask> todos, CancellationToken ct)
    {
        var stalled = new List<StalledSlice>();
        foreach (var open in await OpenSlicesAsync(cfg, ct))
        {
            // A slice built on another waits for what its parent has not built yet.
            if (open.From is not null) continue;
            if (plan.FirstOrDefault(u => u.Number == open.Unit && u.Agreed) is not { } u) continue;
            var its = mine.Where(t => t.PlanUnit == open.Unit).ToList();
            if (its.Any(t => t.Phase != TicketPhase.Done)) continue;
            var ids = its.Select(t => t.Id).ToHashSet();
            bool About(int? unit, int? ticket) => unit == open.Unit || ticket is { } id && ids.Contains(id);
            if (waiting.Any(q => About(q.PlanUnit, q.TicketId)) || todos.Any(t => t.IsOpen && About(t.Unit, t.TicketId))) continue;
            var walk = WalkthroughOf(cfg.Steward.Plan, u);
            var left = u.Outcomes.Where(o => o != walk
                && states.FirstOrDefault(s => s.Unit == u.Number && s.Outcome == o)?.State != StewardOutcomeState.Done).ToList();
            if (left.Count == 0) continue;
            stalled.Add(new StalledSlice(open.Unit, left,
                "No ticket of it is open and nothing about it is asked. File what can be built here, call Done what is, "
                + "and ask the owner about what this project cannot build: saying so in the run's summary reaches nobody."));
        }
        return stalled;
    }
}

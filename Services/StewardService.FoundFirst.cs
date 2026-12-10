using Microsoft.EntityFrameworkCore;
using Whetstone.Models;

namespace Whetstone.Services;

public partial class StewardService
{
    /// <summary>
    /// Let a ticket a run found on another start before it: switch off the board's hold that makes
    /// it wait for its finder to merge (<see cref="TicketDependencyService.HoldForFinderAsync"/>).
    /// <para>
    /// That hold is right while the finder can merge on its own. It deadlocks when the finder's merge
    /// is held for the very thing the found ticket fixes - a test the finder does not touch failing in
    /// its merge check, with the fix filed on it - because then each waits on the other and nothing is
    /// ever claimed. Before this the steward could only put "remove the wait" on the owner's list.
    /// </para>
    /// <para>
    /// The limits are what make it the board's own move undone rather than a new power: only a
    /// <see cref="DependencyOrigin.FoundOn"/> hold (never one a person or the tracker made), only on the
    /// ticket it was found on, only while that finder is at NeedsReview with a merge check failed on the
    /// record, and switched off rather than deleted, so it reads as overruled - the same as a person
    /// putting the found ticket first from the drawer.
    /// </para>
    /// </summary>
    public async Task<StewardReply> PutFoundFirstAsync(string projectKey, int ticketId, string because, CancellationToken ct = default)
    {
        var (cfg, off) = await WritableAsync(projectKey);
        if (cfg is null) return off!;
        if (string.IsNullOrWhiteSpace(because) || because.Trim().Length < 40)
            return Refuse("bad-request", "Say why the finder cannot merge first: the check that failed, and how this ticket fixes it.");
        var (t, no) = await TicketOfAsync(projectKey, ticketId);
        if (t is null) return no!;
        if (t.FoundOn is not int finderId)
            return Refuse("refused", $"Ticket {ticketId} was not found on another ticket, so there is no finder's hold to lift.");

        var hold = await _db.TicketDependencies.FirstOrDefaultAsync(d => d.TicketId == ticketId
            && d.BlockerTicketId == finderId && d.Origin == DependencyOrigin.FoundOn && d.Override != false, ct);
        if (hold is null)
            return Refuse("not-waiting", $"Ticket {ticketId} is not waiting on #{finderId}: there is no hold of the board's to lift. "
                + "A wait a person or the tracker added is theirs, not the board's.");

        var finder = await _db.Tickets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == finderId, ct);
        if (finder is null || finder.Phase != TicketPhase.NeedsReview)
            return Refuse("refused", $"#{finderId} is {(finder is null ? "gone" : $"in {finder.Phase}")}, not held at NeedsReview. "
                + $"The hold is lifted only while the finder's merge waits on something; otherwise #{ticketId} waits for it as the board meant.");
        var failedMark = $"{CheckFailedMark} at ";
        var rerunMark = $"{RerunMark} at ";
        var mergeHeld = await _db.StewardEntries.AsNoTracking().AnyAsync(e => e.ProjectKey == projectKey
            && e.Kind == StewardEntryKind.Call && e.TicketId == finderId
            && (e.Text.StartsWith(failedMark) || e.Text.StartsWith(rerunMark)), ct);
        if (!mergeHeld)
            return Refuse("refused", $"No merge check of #{finderId} has failed on the record, so nothing says it needs #{ticketId} first. "
                + "Merge it, and the found ticket follows on its own.");

        if (cfg.StewardMode == StewardMode.Propose)
            return Proposed($"let #{ticketId} start before #{finderId}: {Head(because, 200)}");

        hold.Override = false;
        hold.Note = $"switched off by the steward: #{finderId}'s merge needs #{ticketId} first";
        _db.StewardEntries.Add(new StewardEntry
        {
            ProjectKey = projectKey, Kind = StewardEntryKind.Call, TicketId = ticketId,
            Text = $"Put #{ticketId} ahead of #{finderId}, which it was found on: {Head(because, 400)}",
        });
        await _db.SaveChangesAsync(ct);
        await _tickets.AddCommentAsync(ticketId,
            $"No longer waits for #{finderId} to merge: #{finderId}'s merge needs this one first.\n\n{because.Trim()}", AuthorKind.Steward);
        _heartbeat?.Wake();
        return new StewardReply("put-first", $"Ticket {ticketId} no longer waits for #{finderId} and can be claimed now. "
            + $"#{finderId} stays at NeedsReview: merge it once #{ticketId} has merged.", new { dependency = hold.Id });
    }
}

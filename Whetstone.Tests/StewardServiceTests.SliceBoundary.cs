using Whetstone.Models;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>docs/slice-branches.md, section 8: a slice holds only its own project's work, and one nothing is in hand for shows.</summary>
public partial class StewardServiceTests
{
    private async Task<int> Elsewhere()
    {
        await using var ctx = NewCtx();
        var t = new Ticket { ProjectKey = "bravo", Title = "Another project's", Phase = TicketPhase.NeedsImplementation };
        ctx.Tickets.Add(t);
        await ctx.SaveChangesAsync();
        return t.Id;
    }

    [Fact]
    public async Task A_ticket_filed_for_a_slice_cannot_depend_on_another_projects()
    {
        var other = await Elsewhere();
        await Begin();
        var r = await In(s => s.CreateAsync("alpha", Draft() with { DependsOn = new[] { other } }));
        Assert.Equal("bad-request", r.Answer);
        Assert.Contains("question for the owner", r.Why);
        await using var ctx = NewCtx();
        Assert.DoesNotContain(ctx.Tickets, t => t.ProjectKey == "alpha");
    }

    [Fact]
    public async Task A_ticket_waiting_on_another_project_is_not_linked_to_a_slice()
    {
        var id = await Loose();
        var other = await Elsewhere();
        int dep;
        await using (var ctx = NewCtx()) dep = (await new TicketDependencyService(ctx).AddLocalAsync(id, null, other, null))!.Id;

        var r = await In(s => s.LinkTicketAsync(id, 1, new[] { "A1" }));
        Assert.Equal("other-project", r.Answer);
        Assert.Contains("is bravo's", r.Why);
        Assert.Null((await Reload(id)).PlanUnit);

        await using (var ctx = NewCtx()) await new TicketDependencyService(ctx).SetOverrideAsync(dep, false, null);
        Assert.Equal("linked", (await In(s => s.LinkTicketAsync(id, 1, new[] { "A1" }))).Answer);
    }

    private async Task<bool> Stalled() => Json(await In(s => s.StatusAsync("alpha"))).Contains("\"stalled\":[");

    [Fact]
    public async Task An_open_slice_with_nothing_in_hand_is_shown_until_it_is_filed_or_asked_about()
    {
        Assert.False(await Stalled()); // agreed with no branch: not an open slice here
        await OpenSlice(1, "slice/01-first");
        await Built(1, "A1");
        Assert.True(await Stalled());

        var open = await Built(1, "A2", TicketPhase.NeedsImplementation);
        Assert.False(await Stalled());
        await using (var ctx = NewCtx()) { ctx.Tickets.Remove(ctx.Tickets.Single(t => t.Id == open)); await ctx.SaveChangesAsync(); }
        Assert.True(await Stalled());

        await Begin();
        var asked = await In(s => s.AskAsync("alpha", new StewardAsk("other-project-a2", "Take A2 out of the slice?", "Another project builds it.",
            new List<BlockOption> { new("Take it out", "Built there instead", true), new("A stand-in here", "Built here in part") },
            "The walk-through", null, null, null, Array.Empty<int>(), Slice: 1)));
        Assert.Equal("asked", asked.Answer);
        Assert.False(await Stalled());
    }

    [Fact]
    public async Task A_released_slice_a_child_of_an_open_one_and_a_finished_one_are_not_stalled()
    {
        await OpenSlice(1, "slice/01-first", released: true);
        Assert.False(await Stalled());
        await using (var ctx = NewCtx())
        {
            var row = ctx.StewardUnits.Single(u => u.Unit == 1);
            (row.ReleasedAt, row.ParentUnit) = (null, 3);
            await ctx.SaveChangesAsync();
        }
        await OpenSlice(3, "slice/03-parent");
        Assert.False(await Stalled());
    }

    [Fact]
    public async Task An_outcome_taken_out_by_the_owners_answer_is_called_done_and_the_slice_is_not_held()
    {
        await OpenSlice(1, "slice/01-first");
        await Begin();
        var left = (await _git.PlanAsync("alpha")).Single(u => u.Number == 1).Outcomes.Where(o => !o.StartsWith('Z')).ToList();
        Assert.True(await Stalled());
        foreach (var o in left)
            Assert.Equal("recorded", (await In(s => s.SetOutcomeAsync("alpha", 1, o, "Done", false, "Taken out of the slice by #7."))).Answer);
        Assert.False(await Stalled());
    }
}

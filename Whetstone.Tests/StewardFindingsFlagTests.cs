using Whetstone.Models;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// The steward's "not ruled out" flag reads the findings of the analysis the last refinement pass
/// was handed, as the hand-off gate does. An earlier analysis's findings cannot be ruled on -
/// <c>rule_on_finding</c> refuses them - so counting them would hold up every merge with a flag
/// nothing can clear.
/// </summary>
public class StewardFindingsFlagTests
{
    private static Ticket WithFindings() => new()
    {
        Id = 1,
        GateAnalysisId = 2,
        GateFindings =
        {
            new GateFinding { Id = 10, AnalysisId = 1, Order = 0, Title = "earlier, never ruled" },
            new GateFinding { Id = 11, AnalysisId = 2, Order = 0, Title = "current, ruled out", Ruling = GateRuling.NotADefect },
            new GateFinding { Id = 12, AnalysisId = 2, Order = 1, Title = "current, owner decides", Ruling = GateRuling.OwnerDecides },
        },
    };

    private static readonly BranchChange Change = new(Array.Empty<string>(), 0, 1, "", "main");

    [Fact]
    public void Only_the_current_analysis_findings_raise_the_flag()
    {
        var flag = StewardFlags.BuiltIn(new StewardConfig(), WithFindings(), Change, null)
            .Single(f => f.Flag == "independent-findings-open");
        Assert.Equal(new[] { "current, owner decides" }, flag.Detail);
    }

    [Fact]
    public void Earlier_findings_alone_raise_nothing()
    {
        var t = WithFindings();
        t.GateFindings.RemoveAll(f => f.AnalysisId == 2);
        Assert.DoesNotContain(StewardFlags.BuiltIn(new StewardConfig(), t, Change, null), f => f.Flag == "independent-findings-open");
    }
}

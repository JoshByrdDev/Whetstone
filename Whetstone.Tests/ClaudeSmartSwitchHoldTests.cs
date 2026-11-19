using System.Text.Json.Nodes;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// The switch's hold on this machine's Claude runs: when every account on the list is past its
/// thresholds, Claude's usage-limit pause is written so the heartbeat claims no Claude phase - the
/// rule worker hosts were already held to. Lifted the moment an account has room, and never at the
/// expense of a limit a run actually hit.
/// </summary>
public class ClaudeSmartSwitchHoldTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);

    private static readonly IReadOnlyList<ClaudeAccount> Accounts = new[]
    {
        new ClaudeAccount(ClaudeAccounts.DefaultName, null),
        new ClaudeAccount("Second", "C:/logins/second"),
        new ClaudeAccount("Third", "C:/logins/third"),
    };

    private static SmartSwitchSettings Chain(params string[] names) =>
        new(true, names.Select(n => new SmartSwitchRung(n, 95, 90)).ToList());

    private static AccountReading Reading(double session, double weekly, DateTimeOffset? sessionReset = null,
        DateTimeOffset? weeklyReset = null, DateTimeOffset? blocked = null) =>
        new(Now.AddMinutes(-1), new[]
        {
            new UsageLimit("session", "session", "Session", session, "normal", sessionReset ?? Now.AddHours(2), true),
            new UsageLimit("weekly_all", "weekly", "Weekly", weekly, "normal", weeklyReset ?? Now.AddDays(3), false),
        }, blocked);

    private static DateTimeOffset? Closed(SmartSwitchSettings s, string current, Dictionary<string, AccountReading> r,
        Func<ClaudeAccount, bool>? login = null) =>
        ClaudeSmartSwitch.ClosedUntil(s, Accounts, login ?? (_ => true), r, current, Now);

    private readonly string _run = Path.Combine(Path.GetTempPath(), "whetstone-hold-" + Guid.NewGuid().ToString("N"));
    private string PausePath => Path.Combine(_run, "usage-limit-claude.json");

    public ClaudeSmartSwitchHoldTests() => Directory.CreateDirectory(_run);
    public void Dispose() { try { Directory.Delete(_run, true); } catch { } }

    [Fact]
    public void One_account_with_room_holds_nothing()
    {
        Assert.Null(Closed(Chain("Default", "Second"), "Default", new()
        {
            ["Default"] = Reading(95, 10),
            ["Second"] = Reading(10, 10),
        }));
    }

    [Fact]
    public void Every_account_past_its_thresholds_holds_until_the_first_comes_back()
    {
        var until = Closed(Chain("Default", "Second"), "Second", new()
        {
            ["Default"] = Reading(10, 96, weeklyReset: Now.AddDays(2)),
            ["Second"] = Reading(91, 10, sessionReset: Now.AddHours(3)),
        });
        Assert.Equal(Now.AddHours(3), until);
    }

    [Fact]
    public void An_account_held_by_both_windows_comes_back_when_the_later_resets()
    {
        var until = Closed(Chain("Default"), "Default", new()
        {
            ["Default"] = Reading(91, 96, sessionReset: Now.AddHours(1), weeklyReset: Now.AddDays(2)),
        });
        Assert.Equal(Now.AddDays(2), until);
    }

    [Fact]
    public void A_limit_a_run_hit_holds_too()
    {
        var until = Closed(Chain("Default"), "Default", new()
        {
            ["Default"] = Reading(10, 10, blocked: Now.AddHours(4)),
        });
        Assert.Equal(Now.AddHours(4), until);
    }

    [Fact]
    public void An_account_with_no_login_does_not_count_as_room()
    {
        var until = Closed(Chain("Default", "Second"), "Default",
            new() { ["Default"] = Reading(95, 10) },
            login: a => a.Name != "Second");
        Assert.NotNull(until);
    }

    [Fact]
    public void An_account_in_force_off_the_list_is_not_held()
    {
        Assert.Null(Closed(Chain("Default", "Second"), "Third", new()
        {
            ["Default"] = Reading(95, 10),
            ["Second"] = Reading(95, 10),
        }));
    }

    [Fact]
    public void Off_holds_nothing()
    {
        Assert.Null(Closed(Chain("Default") with { Enabled = false }, "Default", new() { ["Default"] = Reading(99, 99) }));
    }

    [Fact]
    public void A_reset_with_no_time_holds_for_an_hour()
    {
        var r = new AccountReading(Now, new[] { new UsageLimit("weekly_all", "weekly", "Weekly", 100, "critical", null, true) });
        Assert.Equal(Now.AddHours(1), Closed(Chain("Default"), "Default", new() { ["Default"] = r }));
    }

    [Fact]
    public void The_hold_is_written_as_claudes_pause_and_lifted_when_there_is_room()
    {
        Assert.Equal(ClaudeAccountSwitcher.HoldChange.Held, ClaudeAccountSwitcher.HoldClaude(_run, Now.AddHours(2), Now));
        var node = JsonNode.Parse(File.ReadAllText(PausePath))!;
        Assert.Equal(ClaudeAccountSwitcher.HoldSource, node["source"]!.GetValue<string>());
        Assert.Equal(Now.AddHours(2), DateTimeOffset.Parse(node["resetsAt"]!.GetValue<string>()));

        Assert.Equal(ClaudeAccountSwitcher.HoldChange.None, ClaudeAccountSwitcher.HoldClaude(_run, Now.AddHours(2), Now));
        Assert.Equal(ClaudeAccountSwitcher.HoldChange.Lifted, ClaudeAccountSwitcher.HoldClaude(_run, null, Now));
        Assert.False(File.Exists(PausePath));
    }

    [Fact]
    public void A_limit_a_run_hit_is_neither_overwritten_nor_lifted()
    {
        var run = """{"provider":"claude","resetsAt":"2026-10-31T20:00:00+00:00","text":"hit your limit","configDir":""}""";
        File.WriteAllText(PausePath, run);

        Assert.Equal(ClaudeAccountSwitcher.HoldChange.None, ClaudeAccountSwitcher.HoldClaude(_run, Now.AddHours(2), Now));
        Assert.Equal(run, File.ReadAllText(PausePath));
        Assert.Equal(ClaudeAccountSwitcher.HoldChange.None, ClaudeAccountSwitcher.HoldClaude(_run, null, Now));
        Assert.True(File.Exists(PausePath));
    }

    [Fact]
    public void A_run_pause_that_has_lapsed_gives_way_to_the_hold()
    {
        File.WriteAllText(PausePath, """{"provider":"claude","resetsAt":"2026-10-31T11:00:00+00:00"}""");
        Assert.Equal(ClaudeAccountSwitcher.HoldChange.Held, ClaudeAccountSwitcher.HoldClaude(_run, Now.AddHours(2), Now));
    }
}

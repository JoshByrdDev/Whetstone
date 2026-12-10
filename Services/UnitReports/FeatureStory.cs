using System.Text.RegularExpressions;
using Whetstone.Models;
using Whetstone.Services.Tracker;

namespace Whetstone.Services.UnitReports;

/// <summary>
/// What a feature was for: the lines a feature report rules on, as a slice's outcomes are for a
/// slice's. A feature branch is named after the tracker item it delivers - <c>feature/PROJ-123-name</c>,
/// <c>feature/4333-name</c> - so that item's description and acceptance criteria are what its owner
/// agreed. Where the item cannot be read (no tracker, no key in the name, the tracker not answering)
/// the feature is ruled on the tickets it was split into, one line each: weaker, and said so.
/// </summary>
public static class FeatureStory
{
    /// <param name="Key">The tracker item read, or null when the tickets stood in for it.</param>
    /// <param name="Title">The item's summary, else the branch's own name.</param>
    /// <param name="Spec">The text a reader is shown as "what was asked": the item's, or the tickets' titles.</param>
    /// <param name="Lines">What the coverage rules on.</param>
    public record Story(string? Key, string Title, string Spec, IReadOnlyList<DescriptionSegmenter.Segment> Lines);

    /// <summary>
    /// The tracker key a feature branch is named after: the last part of the name, up to its slug.
    /// <c>feature/PROJ-7-saved-addresses</c> is <c>PROJ-7</c>; <c>feature/4333-agreement-signing</c> is <c>4333</c>.
    /// </summary>
    public static string? KeyIn(string feature)
    {
        var last = feature.Replace('\\', '/').TrimEnd('/').Split('/')[^1];
        var m = Regex.Match(last, @"^(?:[A-Za-z][A-Za-z0-9]*-\d+|\d+)(?=$|[-_.])");
        return m.Success ? m.Value : null;
    }

    public static async Task<Story> ReadAsync(IIssueTracker? tracker, string feature, IReadOnlyList<Ticket> tickets,
        ILogger log, CancellationToken ct = default)
    {
        if (tracker is { IsConfigured: true } && tracker.NormalizeKey(KeyIn(feature)) is { } key)
        {
            try
            {
                if (await tracker.GetIssueAsync(key, ct) is { } issue)
                {
                    var role = string.IsNullOrWhiteSpace(issue.Type) ? "feature" : issue.Type!.Trim().ToLowerInvariant();
                    var map = DescriptionSegmenter.Compose(new[]
                    {
                        new DescriptionSegmenter.Source(issue.Key, role, issue.Description),
                        new DescriptionSegmenter.Source(issue.Key, role, issue.AcceptanceCriteria),
                    });
                    if (map.Segments.Any(s => !DescriptionSegmenter.IsStructural(s.Kind)))
                    {
                        var spec = string.Join("\n\n", new[] { issue.Description, issue.AcceptanceCriteria is { Length: > 0 } ac ? "Acceptance criteria:\n" + ac : null }
                            .Where(x => !string.IsNullOrWhiteSpace(x)));
                        return new Story(issue.Key, string.IsNullOrWhiteSpace(issue.Summary) ? feature : issue.Summary!.Trim(), spec, map.Segments);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug(ex, "Could not read {Key} for the report on {Feature}", key, feature);
            }
        }
        return FromTickets(feature, tickets);
    }

    /// <summary>The feature ruled on the tickets it was split into: one line per ticket, in filing order.</summary>
    public static Story FromTickets(string feature, IReadOnlyList<Ticket> tickets)
    {
        var lines = tickets.OrderBy(t => t.Id)
            .Select((t, i) => new DescriptionSegmenter.Segment($"S{i + 1}", "item",
                string.IsNullOrWhiteSpace(t.Title) ? $"#{t.Id}" : t.Title!.Trim(), 0, t.IssueKey, t.IssueKey is null ? null : "story"))
            .ToList();
        var spec = "No story could be read for this feature, so it is ruled on the tickets it was split into:\n"
            + string.Join("\n", lines.Select(l => $"- {l.Text}"));
        return new Story(null, feature, spec, lines);
    }
}

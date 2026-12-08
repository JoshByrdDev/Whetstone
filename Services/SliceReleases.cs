using System.Collections.Concurrent;

namespace Whetstone.Services;

/// <summary>
/// The slice releases the board is making, held apart from the request that asked for one.
/// <para>
/// A release brings the slice up to the base, runs the merge checks on it and merges - minutes,
/// not a request's worth. It used to run on the request's own cancellation token, so a tab closed
/// or reloaded mid-check killed the check and the release refused as if it had timed out; and a
/// page left and come back to had no way to know one was still going. Here it runs in its own
/// scope on no request's token, one per slice at a time, and what it answered is kept a while so
/// the page that comes back can say so (<c>GET /api/steward/plan/releasing</c>).
/// </para>
/// </summary>
public sealed class SliceReleases
{
    /// <summary>How long a finished release's answer is kept for a page that was away.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(30);

    private readonly Func<string, int, IReadOnlyList<int>?, Task<StewardReply>> _release;
    private readonly ConcurrentDictionary<(string Project, int Unit), Entry> _all = new();

    public SliceReleases(IServiceScopeFactory scopes) : this(async (project, unit, promote) =>
    {
        using var scope = scopes.CreateScope();
        var steward = scope.ServiceProvider.GetRequiredService<StewardService>();
        return await steward.OwnerReleasesUnitAsync(project, unit, true, promote, CancellationToken.None);
    }) { }

    /// <summary>For tests: what a release does, in place of the steward's.</summary>
    public SliceReleases(Func<string, int, IReadOnlyList<int>?, Task<StewardReply>> release) => _release = release;

    private sealed class Entry
    {
        public required DateTime StartedAt { get; init; }
        public required Task<StewardReply> Work { get; set; }
        public DateTime? FinishedAt { get; set; }
    }

    /// <summary>One slice's release as a page sees it: still going, or what it answered.</summary>
    public sealed record Status(int Unit, DateTime StartedAt, bool Running, DateTime? FinishedAt,
        string? Answer, string? Why, object? Data);

    /// <summary>
    /// Release the slice, or join the release of it already under way. The answer is the release's
    /// own; <paramref name="wait"/> only stops the caller waiting for it, never the release.
    /// </summary>
    public Task<StewardReply> ReleaseAsync(string projectKey, int unit, IReadOnlyList<int>? promote,
        CancellationToken wait = default)
    {
        var key = (projectKey, unit);
        Entry entry;
        lock (_all)
        {
            if (!_all.TryGetValue(key, out entry!) || entry.Work.IsCompleted)
            {
                entry = new Entry { StartedAt = DateTime.UtcNow, Work = null! };
                var started = entry;
                entry.Work = Task.Run(async () =>
                {
                    try { return await _release(projectKey, unit, promote); }
                    catch (Exception ex)
                    {
                        return new StewardReply("refused", $"The release stopped on an error: {ex.Message}");
                    }
                    finally
                    {
                        started.FinishedAt = DateTime.UtcNow;
                    }
                });
                _all[key] = entry;
            }
        }
        return entry.Work.WaitAsync(wait);
    }

    /// <summary>The project's releases that are going, or finished within <see cref="KeptFor"/>.</summary>
    public IReadOnlyList<Status> For(string projectKey)
    {
        var now = DateTime.UtcNow;
        var list = new List<Status>();
        foreach (var ((project, unit), e) in _all)
        {
            if (project != projectKey) continue;
            if (e.FinishedAt is { } done && now - done > KeptFor)
            {
                _all.TryRemove(new KeyValuePair<(string, int), Entry>((project, unit), e));
                continue;
            }
            var r = e.Work.IsCompletedSuccessfully ? e.Work.Result : null;
            list.Add(new Status(unit, e.StartedAt, !e.Work.IsCompleted, r is null ? null : e.FinishedAt, r?.Answer, r?.Why, r?.Data));
        }
        return list.OrderBy(s => s.Unit).ToList();
    }
}

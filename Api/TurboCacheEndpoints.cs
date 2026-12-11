using Whetstone.Services;

namespace Whetstone.Api;

/// <summary>
/// Turborepo's remote-cache API, one per project, on the board's own address: a worker host's
/// <c>worker.ps1</c> points <c>TURBO_API</c> at <c>http://&lt;board&gt;/api/turbo/&lt;key&gt;</c>, and turbo
/// appends the <c>/v8/...</c> paths below. See <see cref="TurboCache"/> for what is stored where.
/// <para>
/// The token turbo sends is not checked: nothing on this machine authenticates, and what keeps
/// other machines out is the firewall rule for the board's one LAN address (<see cref="LanBinding"/>).
/// Analytics events are accepted and dropped, and the team/slug query is ignored - the project in
/// the path is the whole scope.
/// </para>
/// </summary>
public static class TurboCacheEndpoints
{
    public const string Prefix = "/api/turbo/{key}/v8/artifacts";

    public static void MapTurboCacheEndpoints(this WebApplication app)
    {
        app.MapGet(Prefix + "/status", (HttpContext ctx, string key, TurboCache cache) => cache.StatusAsync(ctx, key));

        // Cache hit and miss events, for Vercel's dashboard. Nothing here reads them.
        app.MapPost(Prefix + "/events", () => Results.Ok());

        app.MapMethods(Prefix + "/{hash}", new[] { HttpMethods.Get, HttpMethods.Head },
            (HttpContext ctx, string key, string hash, TurboCache cache) => cache.ServeAsync(ctx, key, hash));

        app.MapPut(Prefix + "/{hash}",
            (HttpContext ctx, string key, string hash, TurboCache cache) => cache.StoreAsync(ctx, key, hash));
    }
}

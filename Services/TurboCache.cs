using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;

namespace Whetstone.Services;

/// <summary>
/// A project's Turborepo cache, served by the board's own API as turbo's remote cache
/// (<c>/api/turbo/&lt;key&gt;/v8/artifacts/...</c>, <see cref="Api.TurboCacheEndpoints"/>), so a worker
/// host's turbo fetches the task results the board host or another machine already produced. It is
/// the board's API at the board's address, because that is the one address a worker host may reach
/// (docs/worker-hosts-plan.md): no second service, no second port.
/// <para>
/// What it serves is the folder the board host's own workers already use as their local cache -
/// the project's <c>TURBO_CACHE_DIR</c> in <c>workerEnv</c>, under <c>{machineCache}</c>
/// (<c>data/cache/&lt;key&gt;/turbo</c> unless the project names another folder there). Turbo's remote
/// body and its local file are the same bytes: an artifact is uploaded as exactly the
/// <c>&lt;hash&gt;.tar.zst</c> turbo writes locally, and a local hit needs only that file and
/// <c>&lt;hash&gt;-meta.json</c> (<c>{"hash","duration"}</c>; the manifest is rebuilt on restore). So
/// an upload is stored as those two files, the meta last, and the board host's workers hit on what a
/// worker host built without going through HTTP at all.
/// </para>
/// <para>
/// Off unless the project's machine-local <c>sharedTurboCache</c> is on
/// (<see cref="ProjectConfig.SharedTurboCache"/>). A QA copy never serves a real cache: it serves a
/// stand-in, <c>turbo-standin/&lt;key&gt;/</c> in its own throwaway data folder, whatever the project
/// names - so the copy can prove the round trip and still reach nothing outside itself.
/// </para>
/// </summary>
public sealed partial class TurboCache
{
    /// <summary>The largest artifact accepted. A task's outputs past this are not worth a LAN round trip.</summary>
    public const long DefaultMaxArtifactBytes = 512L * 1024 * 1024;

    /// <summary>Where a QA copy keeps the stand-in cache, under its own data root.</summary>
    public const string StandInFolder = "turbo-standin";

    private readonly DashboardPaths _paths;
    private readonly ProjectRegistry _registry;
    private readonly QaIsolation _isolation;

    public long MaxArtifactBytes { get; }

    public TurboCache(DashboardPaths paths, ProjectRegistry registry, QaIsolation isolation, long maxArtifactBytes = DefaultMaxArtifactBytes)
    {
        _paths = paths;
        _registry = registry;
        _isolation = isolation;
        MaxArtifactBytes = maxArtifactBytes;
    }

    // Turbo's task hashes are hex (16 characters today); anything else names no artifact, and a hash
    // is a file name here, so nothing but hex ever reaches a path.
    [GeneratedRegex("^[0-9a-fA-F]{8,64}$")]
    private static partial Regex HashShape();

    /// <summary>The hash as a file name (lower case), or null when it is not one.</summary>
    public static string? NormalizeHash(string? hash) =>
        hash is not null && HashShape().IsMatch(hash) ? hash.ToLowerInvariant() : null;

    /// <summary>
    /// The folder this board serves for <paramref name="key"/>, or null when it serves none: no such
    /// enabled project, or its shared cache is off.
    /// </summary>
    public string? Folder(string key)
    {
        if (!_registry.IsEnabled(key)) return null;
        var cfg = _registry.GetProjectConfig(key);
        if (!cfg.SharedTurboCache) return null;
        if (_isolation.On) return Path.Combine(_paths.DataRoot, StandInFolder, key);
        return MachineFolder(cfg, _paths.DataRoot, key);
    }

    /// <summary>
    /// The board host's own cache folder for a project: its workerEnv's <c>TURBO_CACHE_DIR</c> with
    /// <c>{machineCache}</c> made <c>&lt;data root&gt;/cache/&lt;key&gt;</c>, as <c>Get-WorkerEnv</c> in
    /// worker.ps1 makes it - or <c>&lt;data root&gt;/cache/&lt;key&gt;/turbo</c> when the project names no
    /// such folder, or one that climbs out of its machine cache.
    /// </summary>
    public static string MachineFolder(ProjectConfig cfg, string dataRoot, string key)
    {
        var cache = Path.GetFullPath(Path.Combine(dataRoot, "cache", key));
        var fallback = Path.Combine(cache, "turbo");
        if (!cfg.WorkerEnv.TryGetValue("TURBO_CACHE_DIR", out var spec) || !spec.Contains("{machineCache}")) return fallback;
        var dir = Path.GetFullPath(spec.Replace("{machineCache}", cache));
        var inside = dir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return inside.StartsWith(cache.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? dir : fallback;
    }

    private static string ArtifactPath(string folder, string hash) => Path.Combine(folder, hash + ".tar.zst");
    private static string MetaPath(string folder, string hash) => Path.Combine(folder, hash + "-meta.json");

    private static Task Error(HttpContext ctx, int status, string error)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { error });
    }

    /// <summary><c>GET /v8/artifacts/status</c>: whether this project's cache is served.</summary>
    public Task StatusAsync(HttpContext ctx, string key)
    {
        if (!_registry.IsEnabled(key)) return Error(ctx, 404, $"No project '{key}'.");
        return ctx.Response.WriteAsJsonAsync(new { status = Folder(key) is null ? "disabled" : "enabled" });
    }

    /// <summary><c>GET</c> and <c>HEAD /v8/artifacts/{hash}</c>: the artifact, or 404 when there is none.</summary>
    public async Task ServeAsync(HttpContext ctx, string key, string hash)
    {
        if (Folder(key) is not { } folder) { await Error(ctx, 404, $"'{key}' has no shared turbo cache on this board."); return; }
        if (NormalizeHash(hash) is not { } h) { await Error(ctx, 400, "Not a turbo hash."); return; }
        var artifact = ArtifactPath(folder, h);
        var meta = MetaPath(folder, h);
        // The meta is written last, by turbo and by StoreAsync alike: without it the artifact may
        // still be arriving, and turbo's own local cache would call it a miss too.
        if (!File.Exists(artifact) || !File.Exists(meta)) { ctx.Response.StatusCode = 404; return; }

        FileStream stream;
        try { stream = new FileStream(artifact, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true); }
        catch (IOException) { ctx.Response.StatusCode = 404; return; }
        await using (stream)
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/octet-stream";
            ctx.Response.ContentLength = stream.Length;
            ctx.Response.Headers["x-artifact-duration"] = ReadDuration(meta).ToString();
            if (HttpMethods.IsHead(ctx.Request.Method)) return;
            await stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
        }
    }

    /// <summary>
    /// <c>PUT /v8/artifacts/{hash}</c>: store an upload as turbo's own local cache would, the artifact
    /// first and the meta last, each renamed into place whole. An artifact already here is kept: a
    /// hash names its contents, and a file a worker may be reading is not replaced under it.
    /// </summary>
    public async Task StoreAsync(HttpContext ctx, string key, string hash)
    {
        if (Folder(key) is not { } folder) { await Error(ctx, 404, $"'{key}' has no shared turbo cache on this board."); return; }
        if (NormalizeHash(hash) is not { } h) { await Error(ctx, 400, "Not a turbo hash."); return; }
        var tooBig = $"An artifact over {MaxArtifactBytes / (1024 * 1024)}MB is not cached here.";
        if (ctx.Request.ContentLength is { } declared && declared > MaxArtifactBytes) { await Error(ctx, 413, tooBig); return; }
        // Kestrel's own limit (30MB) would refuse a large artifact first, with no sentence; this route
        // counts for itself instead.
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;

        var artifact = ArtifactPath(folder, h);
        var meta = MetaPath(folder, h);
        if (File.Exists(artifact) && File.Exists(meta))
        {
            await ctx.Request.Body.CopyToAsync(Stream.Null, ctx.RequestAborted);
            await Accepted(ctx);
            return;
        }

        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $"{h}.{Guid.NewGuid():N}.part");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                {
                    total += read;
                    if (total > MaxArtifactBytes)
                    {
                        output.Close();
                        File.Delete(temp);
                        await Error(ctx, 413, tooBig);
                        return;
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
                }
            }
            long duration = long.TryParse(ctx.Request.Headers["x-artifact-duration"].ToString(), out var d) && d >= 0 ? d : 0;
            File.Move(temp, artifact, overwrite: true);
            var metaTemp = Path.Combine(folder, $"{h}-meta.{Guid.NewGuid():N}.part");
            await File.WriteAllTextAsync(metaTemp, JsonSerializer.Serialize(new { hash = h, duration }));
            File.Move(metaTemp, meta, overwrite: true);
        }
        catch (IOException) when (File.Exists(artifact) && File.Exists(meta))
        {
            // Another upload of the same hash won the rename: what it stored is the same artifact.
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* a leftover .part is only bytes */ }
        }
        await Accepted(ctx);
    }

    private static Task Accepted(HttpContext ctx)
    {
        ctx.Response.StatusCode = 202;
        return ctx.Response.WriteAsJsonAsync(new { urls = Array.Empty<string>() });
    }

    private static long ReadDuration(string meta)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(meta));
            return doc.RootElement.TryGetProperty("duration", out var d) && d.TryGetInt64(out var ms) ? ms : 0;
        }
        catch { return 0; }
    }
}

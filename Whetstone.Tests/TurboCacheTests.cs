using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// A project's Turborepo cache served as turbo's remote cache (<see cref="TurboCache"/>,
/// <c>/api/turbo/&lt;key&gt;/v8/artifacts/...</c>): an upload lands as the two files turbo's own local
/// cache reads, what is there is served back, and nothing but a hex hash of a project that switched
/// it on ever reaches a path.
/// </summary>
public class TurboCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "whetstone-turbo-" + Guid.NewGuid().ToString("N")[..8]);
    private const string Hash = "553d7390f9e06386";

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private void Project(string key, string? local = """{ "sharedTurboCache": true }""", string? workerEnv = null)
    {
        var dir = Path.Combine(_root, "projects", key);
        Directory.CreateDirectory(dir);
        var env = workerEnv is null ? "" : $$""", "workerEnv": {{workerEnv}}""";
        var repo = Path.Combine(_root, "repos", key).Replace("\\", "/");
        File.WriteAllText(Path.Combine(dir, "project.defaults.json"), $$"""{ "projectPath": "{{repo}}"{{env}} }""");
        if (local is not null) File.WriteAllText(Path.Combine(dir, "project.json"), local);
    }

    private TurboCache Cache(bool isolated = false, long max = TurboCache.DefaultMaxArtifactBytes)
    {
        var paths = new DashboardPaths(_root);
        var isolation = new QaIsolation(isolated);
        return new TurboCache(paths, new ProjectRegistry(paths, isolation), isolation, max);
    }

    private string Folder(string key) => Path.Combine(_root, "cache", key, "turbo");

    private static DefaultHttpContext Request(string method, byte[]? body = null, bool declareLength = true, long? duration = null)
    {
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        ctx.Request.Method = method;
        ctx.Response.Body = new MemoryStream();
        if (body is not null)
        {
            ctx.Request.Body = new MemoryStream(body);
            if (declareLength) ctx.Request.ContentLength = body.Length;
        }
        if (duration is not null) ctx.Request.Headers["x-artifact-duration"] = duration.ToString();
        return ctx;
    }

    private static byte[] Body(HttpContext ctx) => ((MemoryStream)ctx.Response.Body).ToArray();

    private static string Text(HttpContext ctx) => Encoding.UTF8.GetString(Body(ctx));

    [Fact]
    public async Task An_upload_is_served_back_and_lands_as_turbos_own_local_files()
    {
        Project("alpha");
        var cache = Cache();
        var artifact = Enumerable.Range(0, 200_000).Select(i => (byte)(i * 7)).ToArray();

        var put = Request("PUT", artifact, duration: 1234);
        await cache.StoreAsync(put, "alpha", Hash);
        Assert.Equal(202, put.Response.StatusCode);

        // The two files turbo's local cache reads, so the board host's own workers hit on it too.
        Assert.Equal(artifact, File.ReadAllBytes(Path.Combine(Folder("alpha"), Hash + ".tar.zst")));
        using (var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder("alpha"), Hash + "-meta.json"))))
        {
            Assert.Equal(Hash, meta.RootElement.GetProperty("hash").GetString());
            Assert.Equal(1234, meta.RootElement.GetProperty("duration").GetInt64());
        }
        Assert.Empty(Directory.GetFiles(Folder("alpha"), "*.part"));

        var get = Request("GET");
        await cache.ServeAsync(get, "alpha", Hash);
        Assert.Equal(200, get.Response.StatusCode);
        Assert.Equal(artifact, Body(get));
        Assert.Equal("1234", get.Response.Headers["x-artifact-duration"].ToString());

        var head = Request("HEAD");
        await cache.ServeAsync(head, "alpha", Hash);
        Assert.Equal(200, head.Response.StatusCode);
        Assert.Equal(artifact.Length, head.Response.ContentLength);
        Assert.Empty(Body(head));
    }

    [Fact]
    public async Task What_a_local_turbo_run_left_is_served_as_it_is()
    {
        Project("alpha");
        Directory.CreateDirectory(Folder("alpha"));
        File.WriteAllBytes(Path.Combine(Folder("alpha"), Hash + ".tar.zst"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(Folder("alpha"), Hash + "-meta.json"),
            $$"""{"hash":"{{Hash}}","duration":632,"sha":null,"dirty_hash":"0796"}""");

        var get = Request("GET");
        await Cache().ServeAsync(get, "alpha", Hash.ToUpperInvariant());
        Assert.Equal(200, get.Response.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, Body(get));
        Assert.Equal("632", get.Response.Headers["x-artifact-duration"].ToString());
    }

    [Fact]
    public async Task A_missing_hash_is_a_miss()
    {
        Project("alpha");
        var cache = Cache();
        var get = Request("GET");
        await cache.ServeAsync(get, "alpha", Hash);
        Assert.Equal(404, get.Response.StatusCode);

        // An artifact without its meta may still be arriving, and turbo's own cache calls it a miss.
        Directory.CreateDirectory(Folder("alpha"));
        File.WriteAllBytes(Path.Combine(Folder("alpha"), Hash + ".tar.zst"), [1]);
        var half = Request("HEAD");
        await cache.ServeAsync(half, "alpha", Hash);
        Assert.Equal(404, half.Response.StatusCode);
    }

    [Theory]
    [InlineData("..%2F..%2Fsecrets")]
    [InlineData("../../secrets")]
    [InlineData("553d7390f9e0638z")]
    [InlineData("abc")]
    [InlineData("553d7390f9e06386.tar.zst")]
    public async Task A_hash_that_is_not_hex_is_refused_and_names_no_file(string hash)
    {
        Project("alpha");
        var cache = Cache();
        var put = Request("PUT", [1, 2, 3]);
        await cache.StoreAsync(put, "alpha", hash);
        Assert.Equal(400, put.Response.StatusCode);
        var get = Request("GET");
        await cache.ServeAsync(get, "alpha", hash);
        Assert.Equal(400, get.Response.StatusCode);
        Assert.False(Directory.Exists(Folder("alpha")) && Directory.EnumerateFileSystemEntries(Folder("alpha")).Any());
    }

    [Fact]
    public async Task An_artifact_over_the_cap_is_refused_and_leaves_nothing()
    {
        Project("alpha");
        var cache = Cache(max: 10);

        var declared = Request("PUT", new byte[11]);
        await cache.StoreAsync(declared, "alpha", Hash);
        Assert.Equal(413, declared.Response.StatusCode);

        // Chunked, with no length to refuse up front: counted as it arrives.
        var chunked = Request("PUT", new byte[11], declareLength: false);
        await cache.StoreAsync(chunked, "alpha", Hash);
        Assert.Equal(413, chunked.Response.StatusCode);
        Assert.Empty(Directory.GetFiles(Folder("alpha")));

        var atCap = Request("PUT", new byte[10]);
        await cache.StoreAsync(atCap, "alpha", Hash);
        Assert.Equal(202, atCap.Response.StatusCode);
    }

    [Fact]
    public async Task A_project_that_has_not_switched_it_on_serves_nothing()
    {
        Project("alpha", local: null);
        Project("bravo", local: """{ "sharedTurboCache": false }""");
        var cache = Cache();
        foreach (var key in new[] { "alpha", "bravo" })
        {
            var put = Request("PUT", [1, 2, 3]);
            await cache.StoreAsync(put, key, Hash);
            Assert.Equal(404, put.Response.StatusCode);
            var get = Request("GET");
            await cache.ServeAsync(get, key, Hash);
            Assert.Equal(404, get.Response.StatusCode);
            var status = Request("GET");
            await cache.StatusAsync(status, key);
            Assert.Contains("\"disabled\"", Text(status));
            Assert.False(Directory.Exists(Folder(key)));
        }
    }

    [Fact]
    public async Task No_project_by_that_name_is_not_found()
    {
        Project("alpha");
        var status = Request("GET");
        await Cache().StatusAsync(status, "..");
        Assert.Equal(404, status.Response.StatusCode);
        var get = Request("GET");
        await Cache().ServeAsync(get, "charlie", Hash);
        Assert.Equal(404, get.Response.StatusCode);
    }

    [Fact]
    public async Task The_status_says_enabled_when_it_is_on()
    {
        Project("alpha");
        var status = Request("GET");
        await Cache().StatusAsync(status, "alpha");
        Assert.Equal(200, status.Response.StatusCode);
        Assert.Contains("\"enabled\"", Text(status));
    }

    [Fact]
    public async Task An_artifact_already_here_is_kept()
    {
        Project("alpha");
        var cache = Cache();
        await cache.StoreAsync(Request("PUT", [1, 2, 3], duration: 5), "alpha", Hash);
        var again = Request("PUT", [9, 9], duration: 7);
        await cache.StoreAsync(again, "alpha", Hash);
        Assert.Equal(202, again.Response.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(Folder("alpha"), Hash + ".tar.zst")));
    }

    [Fact]
    public void The_folder_is_the_one_the_board_hosts_workers_use()
    {
        var data = Path.Combine(_root, "data");
        ProjectConfig Cfg(string? turboDir) => new()
        {
            Name = "alpha",
            WorkerEnv = turboDir is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["TURBO_CACHE_DIR"] = turboDir },
        };
        var cache = Path.GetFullPath(Path.Combine(data, "cache", "alpha"));
        Assert.Equal(Path.Combine(cache, "turbo"), TurboCache.MachineFolder(Cfg(null), data, "alpha"));
        Assert.Equal(Path.Combine(cache, "tc"), TurboCache.MachineFolder(Cfg("{machineCache}/tc"), data, "alpha"));
        // A folder that climbs out of the project's machine cache, or is not under it at all, is not served.
        Assert.Equal(Path.Combine(cache, "turbo"), TurboCache.MachineFolder(Cfg("{machineCache}/../bravo/turbo"), data, "alpha"));
        Assert.Equal(Path.Combine(cache, "turbo"), TurboCache.MachineFolder(Cfg("C:/elsewhere/turbo"), data, "alpha"));
    }

    [Fact]
    public async Task A_qa_copy_serves_a_stand_in_never_the_projects_cache()
    {
        Project("alpha", workerEnv: """{ "TURBO_CACHE_DIR": "{machineCache}/turbo" }""");
        var cache = Cache(isolated: true);
        Assert.Equal(Path.Combine(_root, TurboCache.StandInFolder, "alpha"), cache.Folder("alpha"));

        await cache.StoreAsync(Request("PUT", [4, 5]), "alpha", Hash);
        Assert.True(File.Exists(Path.Combine(_root, TurboCache.StandInFolder, "alpha", Hash + ".tar.zst")));
        Assert.False(Directory.Exists(Folder("alpha")));
    }

    [Fact]
    public void The_setting_is_off_unless_set_true()
    {
        Project("alpha", local: null);
        Project("bravo");
        Project("charlie", local: """{ "sharedTurboCache": "yes" }""");
        var registry = new ProjectRegistry(new DashboardPaths(_root));
        Assert.False(registry.GetProjectConfig("alpha").SharedTurboCache);
        Assert.True(registry.GetProjectConfig("bravo").SharedTurboCache);
        Assert.False(registry.GetProjectConfig("charlie").SharedTurboCache);
    }
}

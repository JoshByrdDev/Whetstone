using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Whetstone.Mcp;
using Whetstone.Services;
using Xunit;

namespace Whetstone.Tests;

/// <summary>
/// The prototype's code, read by the board (<see cref="PrototypeSourceService"/>): which hosts it
/// fetches from, how it follows a bundle's imports, what it caps, what it keeps, and what a phase
/// is handed. Every fetch goes through a stand-in handler: no test reaches the network.
/// </summary>
public class PrototypeSourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ccd-source-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly DashboardPaths _paths;

    public PrototypeSourceTests() => _paths = new DashboardPaths(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>A site in memory: URL to (status, content type, body), and every request it was asked.</summary>
    private sealed class Site : HttpMessageHandler
    {
        public readonly Dictionary<string, (HttpStatusCode Status, string Type, string Body)> Pages = new();
        public readonly List<HttpRequestMessage> Asked = new();

        public Site Page(string url, string body, string type = "text/javascript", HttpStatusCode status = HttpStatusCode.OK)
        {
            Pages[url] = (status, type, body);
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request);
            if (!Pages.TryGetValue(request.RequestUri!.AbsoluteUri, out var p))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var res = new HttpResponseMessage(p.Status) { Content = new StringContent(p.Body, Encoding.UTF8, p.Type) };
            if ((int)p.Status is >= 300 and < 400) res.Headers.Location = new Uri(p.Body);
            return Task.FromResult(res);
        }
    }

    private const string Home = "https://proto.example.net/";
    private const string OnHosts = """{ "prototypeCapture": { "hosts": ["proto.example.net"], "home": "https://proto.example.net/", "requestOrigins": ["https://backend.example.org"] } }""";

    private PrototypeSourceService Service(Site? site, string? projectJson = OnHosts, bool isolated = false)
    {
        if (projectJson is not null)
        {
            var dir = Path.Combine(_paths.ProjectsDir, "alpha");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "project.json"), projectJson);
        }
        var iso = new QaIsolation(isolated);
        var transport = new PrototypeSourceTransport(_paths, iso);
        if (site is not null) transport.Override = () => site;
        return new PrototypeSourceService(_paths, new ProjectRegistry(_paths, iso), iso, transport, NullLogger<PrototypeSourceService>.Instance);
    }

    private static Site Vite() => new Site()
        .Page(Home, """
            <!doctype html><html><head><title>Proto</title>
            <script type="module" crossorigin src="/assets/index-a1b2.js"></script>
            <link rel="modulepreload" crossorigin href="/assets/vendor-c3d4.js">
            </head><body><div id="root"></div></body></html>
            """, "text/html")
        .Page("https://proto.example.net/assets/index-a1b2.js",
            """import{r as e}from"./vendor-c3d4.js";const Sign=()=>__vitePreload(()=>import("./SignPage-e5f6.js"),__vite__mapDeps([0,1]));function __vite__mapDeps(i,m=__vite__mapDeps,d=(m.f||(m.f=["assets/SignPage-e5f6.js","assets/Dialog-0a0b.js"])))=>i.map(i=>d[i]);const cdn="https://cdn.other.example.com/lib.js";""")
        .Page("https://proto.example.net/assets/vendor-c3d4.js", "export const r=1;")
        .Page("https://proto.example.net/assets/SignPage-e5f6.js",
            """import{D as d}from"./Dialog-0a0b.js";export default function P({plan:p}){return p.status==="awaiting"&&p.viewerIsSigner?jsx("button",{className:"btn",onClick:()=>d.open(),children:"Review and sign"}):null}""")
        .Page("https://proto.example.net/assets/Dialog-0a0b.js",
            """export const D={open(){show({title:"Before you sign",body:"By continuing you agree to sign electronically.",confirm:"I agree"})}};""");

    // ---- Where it reads from ----------------------------------------------------

    [Fact]
    public async Task It_follows_scripts_static_and_lazy_imports_and_preload_lists_on_the_listed_hosts_only()
    {
        var site = Vite();
        var (bundle, why) = await Service(site).EnsureAsync("alpha");

        Assert.Null(why);
        Assert.Equal(new[]
        {
            Home,
            "https://proto.example.net/assets/index-a1b2.js",
            "https://proto.example.net/assets/vendor-c3d4.js",
            "https://proto.example.net/assets/SignPage-e5f6.js",
            "https://proto.example.net/assets/Dialog-0a0b.js",
        }, bundle!.Files.Select(f => f.Url));

        // The chunk on another host is counted and never asked for.
        Assert.Equal(1, bundle.SkippedOffHost);
        Assert.Contains("https://cdn.other.example.com", bundle.OffHostExamples);
        Assert.All(site.Asked, r => Assert.Equal("proto.example.net", r.RequestUri!.Host));
    }

    [Fact]
    public async Task Requests_are_plain_gets_with_no_cookie_or_credential()
    {
        var site = Vite();
        await Service(site).EnsureAsync("alpha");

        Assert.NotEmpty(site.Asked);
        Assert.All(site.Asked, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.False(r.Headers.Contains("Cookie"));
            Assert.Null(r.Headers.Authorization);
        });
    }

    [Fact]
    public async Task A_redirect_off_the_listed_hosts_is_not_followed()
    {
        var site = new Site()
            .Page(Home, "https://login.elsewhere.example.org/signin", "text/plain", HttpStatusCode.Found);
        var (bundle, why) = await Service(site).EnsureAsync("alpha");

        Assert.Null(bundle);
        Assert.Contains("not one of the project's prototype hosts", why);
        Assert.Single(site.Asked);
    }

    [Fact]
    public async Task Request_origins_are_not_hosts_to_read_from()
    {
        var site = Vite().Page("https://proto.example.net/assets/vendor-c3d4.js", """import "https://backend.example.org/sdk.js";export const r=1;""");
        var (bundle, _) = await Service(site).EnsureAsync("alpha");

        Assert.DoesNotContain(bundle!.Files, f => f.Url.Contains("backend.example.org"));
        Assert.DoesNotContain(site.Asked, r => r.RequestUri!.Host == "backend.example.org");
    }

    [Fact]
    public void Import_paths_resolve_against_the_importer_the_site_or_the_page()
    {
        var importer = new Uri("https://proto.example.net/assets/chunks/a.js");
        var page = new Uri("https://proto.example.net/app/");
        var found = PrototypeSourceService.Imports(
            """import"./b.js";import("../c.js");export*from"/d.mjs";const m=["assets/e.js","react","x.css"];""", importer, page)
            .Select(u => u.AbsoluteUri).ToList();

        Assert.Equal(new[]
        {
            "https://proto.example.net/assets/chunks/b.js",
            "https://proto.example.net/assets/c.js",
            "https://proto.example.net/d.mjs",
            "https://proto.example.net/app/assets/e.js",
        }.OrderBy(x => x), found.OrderBy(x => x));
    }

    // ---- What it will not read ----------------------------------------------------

    [Fact]
    public async Task A_home_page_with_no_scripts_is_not_readable_and_says_so()
    {
        var site = new Site().Page(Home, "<html><body><form action=/login><input name=user></form></body></html>", "text/html");
        var reply = await Service(site).SearchAsync("alpha", new[] { "Review and sign" });

        Assert.Null(reply.Refusal);
        Assert.Contains("not readable", reply.NotReadable);
        Assert.Contains("names no scripts", reply.NotReadable);
    }

    [Fact]
    public async Task A_home_page_behind_a_sign_in_is_not_readable()
    {
        var site = new Site().Page(Home, "no", "text/html", HttpStatusCode.Unauthorized);
        var reply = await Service(site).SearchAsync("alpha", new[] { "Review and sign" });

        Assert.Contains("asks for a sign-in", reply.NotReadable);
    }

    [Fact]
    public async Task A_page_where_a_script_should_be_is_not_kept()
    {
        var site = Vite().Page("https://proto.example.net/assets/vendor-c3d4.js", "<html>index</html>", "text/html");
        var (bundle, _) = await Service(site).EnsureAsync("alpha");

        Assert.DoesNotContain(bundle!.Files, f => f.Url.EndsWith("vendor-c3d4.js"));
    }

    [Fact]
    public async Task A_project_with_no_hosts_or_no_home_is_refused_as_the_screens_are()
    {
        var none = await Service(new Site(), """{ "name": "alpha" }""").SearchAsync("alpha", new[] { "Review and sign" });
        Assert.Contains("prototypeCapture.hosts", none.Refusal);

        var noHome = await Service(new Site(), """{ "prototypeCapture": { "hosts": ["proto.example.net"] } }""").SearchAsync("alpha", new[] { "Review and sign" });
        Assert.Contains("prototypeCapture.home", noHome.Refusal);
    }

    [Fact]
    public async Task A_qa_copy_reads_no_real_prototype()
    {
        // No override: the copy's own transport, with no stand-in folder.
        var reply = await Service(null, isolated: true).SearchAsync("alpha", new[] { "Review and sign" });

        Assert.Contains(QaIsolation.EnvVar, reply.Refusal);
        Assert.Contains(PrototypeSourceTransport.StandInFolder, reply.Refusal);
        Assert.False(Directory.Exists(PrototypeSourceService.DirFor(_paths, "alpha")));
    }

    [Fact]
    public async Task A_qa_copy_reads_the_stand_in_prototype_from_its_own_folder()
    {
        var site = Path.Combine(_paths.DataRoot, PrototypeSourceTransport.StandInFolder, "proto.example.net");
        Directory.CreateDirectory(Path.Combine(site, "assets"));
        File.WriteAllText(Path.Combine(site, "index.html"), """<script type="module" src="/assets/main.js"></script>""");
        File.WriteAllText(Path.Combine(site, "assets", "main.js"), """const t="Review and sign";""");

        var reply = await Service(null, isolated: true).SearchAsync("alpha", new[] { "Review and sign" });

        Assert.Null(reply.Refusal);
        Assert.Null(reply.NotReadable);
        Assert.Equal("https://proto.example.net/assets/main.js", Assert.Single(Assert.Single(reply.Finds).Hits).File);
    }

    // ---- Caps -----------------------------------------------------------------------

    [Fact]
    public async Task The_walk_stops_at_the_file_cap_and_says_it_is_partial()
    {
        var site = new Site().Page(Home, """<script src="/c0.js"></script>""", "text/html");
        for (var i = 0; i < PrototypeSourceService.MaxFiles + 20; i++)
            site.Page($"https://proto.example.net/c{i}.js", $"import(\"./c{i + 1}.js\");");

        var (bundle, _) = await Service(site).EnsureAsync("alpha");

        Assert.Equal(PrototypeSourceService.MaxFiles, bundle!.Files.Count);
        Assert.Contains($"{PrototypeSourceService.MaxFiles} files", bundle.Partial);
        Assert.True(site.Asked.Count <= PrototypeSourceService.MaxFiles + 1);
    }

    [Fact]
    public async Task A_file_larger_than_the_board_reads_is_skipped()
    {
        var site = Vite().Page("https://proto.example.net/assets/vendor-c3d4.js", new string('x', PrototypeSourceService.MaxFileBytes + 10));
        var (bundle, _) = await Service(site).EnsureAsync("alpha");

        Assert.DoesNotContain(bundle!.Files, f => f.Url.EndsWith("vendor-c3d4.js"));
        Assert.Contains(bundle.Files, f => f.Url.EndsWith("Dialog-0a0b.js"));
    }

    // ---- Keeping it ----------------------------------------------------------------

    [Fact]
    public async Task A_repeat_search_costs_nothing_and_a_redeploy_is_read_afresh()
    {
        var site = Vite();
        var now = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var svc = Service(site);
        svc.Now = () => now;

        await svc.SearchAsync("alpha", new[] { "Review and sign" });
        var first = site.Asked.Count;
        await svc.SearchAsync("alpha", new[] { "Before you sign" });
        Assert.Equal(first, site.Asked.Count);

        // Later, the same build: one look at the home page, nothing else.
        now = now.AddMinutes(30);
        await svc.SearchAsync("alpha", new[] { "Review and sign" });
        Assert.Equal(first + 1, site.Asked.Count);

        // A new build names a new entry script: read afresh, and the old copy is gone.
        now = now.AddMinutes(30);
        site.Page(Home, """<script type="module" src="/assets/index-ffff.js"></script>""", "text/html")
            .Page("https://proto.example.net/assets/index-ffff.js", """const t="Sign now";""");
        var reply = await svc.SearchAsync("alpha", new[] { "Sign now" });
        Assert.Single(Assert.Single(reply.Finds).Hits);
        Assert.Single(Directory.EnumerateDirectories(PrototypeSourceService.DirFor(_paths, "alpha")));

        // A new board process finds it on disk too.
        var again = Service(site);
        again.Now = () => now.AddMinutes(31);
        var before = site.Asked.Count;
        await again.SearchAsync("alpha", new[] { "Sign now" });
        Assert.Equal(before + 1, site.Asked.Count);
    }

    // ---- What a phase is handed -------------------------------------------------------

    [Fact]
    public async Task Each_string_comes_back_with_the_code_around_it_and_its_file()
    {
        var reply = await Service(Vite()).SearchAsync("alpha", new[] { "Review and sign", "before you sign", "Not on the page" });

        var sign = reply.Finds[0];
        Assert.Equal("as written", sign.MatchedAs);
        var hit = Assert.Single(sign.Hits);
        Assert.Equal("https://proto.example.net/assets/SignPage-e5f6.js", hit.File);
        Assert.Contains("/*>>*/Review and sign/*<<*/", hit.Code);
        Assert.Contains("p.viewerIsSigner", hit.Code);

        Assert.Equal("ignoring case", reply.Finds[1].MatchedAs);
        Assert.Empty(reply.Finds[2].Hits);
        Assert.Null(reply.Finds[2].MatchedAs);
        Assert.Equal(5, reply.Source!.Files);
    }

    [Fact]
    public void A_snippet_is_capped_and_loosened_without_breaking_strings()
    {
        var code = "a();" + new string('x', 5000) + "function f(){if(x){g(\"a;{b}\",{})}return \"Review and sign\";}" + new string('y', 5000);
        var at = code.IndexOf("Review and sign", StringComparison.Ordinal);

        var pretty = PrototypeSourceService.Snippet(code, at, "Review and sign".Length, 800, pretty: true);
        Assert.Contains("\"a;{b}\"", pretty);
        Assert.Contains("{\n", pretty);
        Assert.Contains(",{})", pretty);
        Assert.InRange(pretty.Length, 400, 1000);

        var raw = PrototypeSourceService.Snippet(code, at, "Review and sign".Length, 800, pretty: false);
        Assert.DoesNotContain("\n", raw);
        Assert.Equal(800 + "Review and sign".Length + "/*>>*//*<<*/".Length, raw.Length);
    }

    [Fact]
    public void An_apostrophe_is_found_as_a_bundle_escapes_it()
    {
        var (how, hits) = PrototypeSourceService.Locate(new[] { "t('You\\'re signing as the plan sponsor')" }, "You're signing");
        Assert.Single(hits);
        Assert.Contains("\\'", how);
    }

    [Fact]
    public async Task Hits_per_string_are_capped_and_the_rest_counted()
    {
        var many = string.Join(";", Enumerable.Range(0, 12).Select(i => $"{new string(' ', 300)}x{i}=\"Review and sign\""));
        var site = Vite().Page("https://proto.example.net/assets/vendor-c3d4.js", many);
        var reply = await Service(site).SearchAsync("alpha", new[] { "Review and sign" }, context: 400, hitsPerString: 3);

        var f = Assert.Single(reply.Finds);
        Assert.Equal(3, f.Hits.Count);
        Assert.Equal(10, f.MoreHits);
    }

    [Fact]
    public async Task Too_many_or_too_short_strings_are_refused()
    {
        var svc = Service(Vite());
        Assert.NotNull((await svc.SearchAsync("alpha", Enumerable.Range(0, 9).Select(i => $"label {i}").ToArray())).Refusal);
        Assert.NotNull((await svc.SearchAsync("alpha", new[] { "ok" })).Refusal);
        Assert.NotNull((await svc.SearchAsync("alpha", Array.Empty<string>())).Refusal);
    }

    [Fact]
    public void A_screen_that_could_not_be_taken_points_at_the_source()
    {
        var note = TicketTools.ScreensNote(new[]
        {
            new PrototypeScreenService.Screen("s1", "Signing dialog", "The dialog", "Speculating", DateTime.UtcNow,
                PrototypeScreenService.Failed, Error: "it appears only after accepting the consent"),
        })!;
        Assert.Contains("read_prototype_source", note);
        Assert.Contains("ask the owner", note);
    }
}

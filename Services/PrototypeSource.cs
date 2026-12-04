using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Whetstone.Services;

/// <summary>
/// The HTTP a prototype's source is fetched through. Real fetches go out on a handler that keeps
/// no cookies, sends no credentials and follows no redirect by itself (the service follows one
/// only to a listed host). A QA copy is handed no network handler at all: it reads a stand-in
/// prototype from its own data folder, <c>prototype-standin/&lt;host&gt;/&lt;path&gt;</c>, and
/// refuses when there is none - as intake's stand-in queue stands in for a project's real one.
/// </summary>
public sealed class PrototypeSourceTransport(DashboardPaths paths, QaIsolation isolation)
{
    public const string StandInFolder = "prototype-standin";

    private static readonly Lazy<HttpMessageHandler> Network = new(() => new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        Credentials = null,
        PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });

    /// <summary>Set by a test to hand back its own handler, so no test ever reaches the network.</summary>
    public Func<HttpMessageHandler?>? Override { get; set; }

    /// <summary>The handler to fetch through, or why there is none here.</summary>
    public (HttpMessageHandler? Handler, string? Refused) For()
    {
        if (Override?.Invoke() is { } o) return (o, null);
        if (isolation.On)
        {
            var dir = Path.Combine(paths.DataRoot, StandInFolder);
            return Directory.Exists(dir)
                ? (new FolderStandIn(dir), null)
                : (null, QaIsolation.Refusal("reading a prototype's code off this machine") +
                         $" A QA copy reads a stand-in prototype from {StandInFolder}/<host>/ in its data folder instead.");
        }
        return (Network.Value, null);
    }

    /// <summary>A prototype served from a folder: <c>&lt;dir&gt;/&lt;host[_port]&gt;/&lt;path&gt;</c>, <c>index.html</c> for a folder.</summary>
    public sealed class FolderStandIn(string dir) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var u = request.RequestUri!;
            var host = u.IsDefaultPort ? u.Host : $"{u.Host}_{u.Port}";
            var rel = Uri.UnescapeDataString(u.AbsolutePath).TrimStart('/');
            if (rel.Length == 0 || rel.EndsWith('/')) rel += "index.html";
            var root = Path.GetFullPath(Path.Combine(dir, host)) + Path.DirectorySeparatorChar;
            var file = Path.GetFullPath(Path.Combine(root, rel));
            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(file)), RequestMessage = request };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue(
                Path.GetExtension(file).ToLowerInvariant() switch
                {
                    ".html" or ".htm" => "text/html",
                    ".js" or ".mjs" => "text/javascript",
                    _ => "application/octet-stream",
                });
            return Task.FromResult(res);
        }
    }
}

/// <summary>
/// A project's prototype, read as code: the front end its home page serves, fetched by the board
/// and searched for the words a ticket names (<c>read_prototype_source</c>).
/// <para>
/// A screen run (<see cref="PrototypeScreenService"/>) only looks, so a screen that appears only
/// after a step that writes - a consent accepted, a form sent - is one it cannot reach. The page's
/// own code still says where a button sits, when it shows, what it opens and what the dialog says.
/// So the board fetches it: the <c>home</c> HTML, every script it names, every chunk those import,
/// with plain GETs - no cookies, no credentials - and only on the project's <c>hosts</c>, the same
/// list that holds the screen run. Not <c>requestOrigins</c>: those are what the pages call, and
/// the board reads only what the prototype itself serves.
/// </para>
/// <para>
/// No agent leaves the machine for this. The board fetches, keeps the files under its data root,
/// and hands a phase search results - text, never a path or the bundle. What it finds is
/// structure and copy, not looks: it is a fallback for a screen nobody could photograph.
/// </para>
/// </summary>
public sealed class PrototypeSourceService
{
    public const string Folder = "prototype-source";
    public const int MaxFiles = 250;
    public const long MaxTotalBytes = 40_000_000;
    public const int MaxFileBytes = 10_000_000;
    public const int MaxHtmlBytes = 2_000_000;
    public static readonly TimeSpan FetchBudget = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    /// <summary>How long a fetched bundle is taken as current without asking the home page again.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);
    /// <summary>The longest a bundle is kept under the same entry scripts: an entry without a hash in its name can change in place.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    public const int MaxStrings = 8;
    public const int MaxHitsPerString = 10;
    public const int DefaultHitsPerString = 4;
    public const int DefaultContext = 2400;
    public const int MaxReplyChars = 60_000;

    /// <summary>What every reply that lists a screen the board could not take adds.</summary>
    public const string FailedScreenHint =
        "A screen the board could not take can still be read as code: read_prototype_source searches the prototype's own " +
        "front-end code for the words the acceptance criteria use (a button label, a dialog title) and answers with the " +
        "code around each - where it sits, when it shows, what it opens, the exact copy. Search it before you block for screenshots.";

    public sealed record SourceFile(string Url, string Name, long Bytes);

    /// <summary>A fetched bundle, as kept on disk beside its files.</summary>
    public sealed record Bundle(string Key, string Home, string[] Entries, DateTime FetchedAt, List<SourceFile> Files,
        int SkippedOffHost, string[] OffHostExamples, string? Partial);

    public sealed record Hit(string File, int Offset, string Code);
    public sealed record Find(string Text, string? MatchedAs, IReadOnlyList<Hit> Hits, int MoreHits);
    public sealed record Summary(string Home, int Files, long Bytes, DateTime FetchedAt, int SkippedOffHost, string? Partial);

    /// <summary>
    /// The answer: a refusal (the board will not read it here), or a reason the code is not readable,
    /// or what each string found.
    /// </summary>
    public sealed record SearchReply(string? Refusal, string? NotReadable, Summary? Source, IReadOnlyList<Find> Finds);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly DashboardPaths _paths;
    private readonly ProjectRegistry _registry;
    private readonly QaIsolation _isolation;
    private readonly PrototypeSourceTransport _transport;
    private readonly ILogger<PrototypeSourceService> _log;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTime At, string? Key, string? NotReadable)> _checked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set by a test to move the clock.</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    public PrototypeSourceService(DashboardPaths paths, ProjectRegistry registry, QaIsolation isolation,
        PrototypeSourceTransport transport, ILogger<PrototypeSourceService> log)
        => (_paths, _registry, _isolation, _transport, _log) = (paths, registry, isolation, transport, log);

    public static string DirFor(DashboardPaths paths, string projectKey) => Path.Combine(paths.DataRoot, Folder, projectKey);

    /// <summary>Why this project's prototype code cannot be read on this machine, or null when it can - said the way <see cref="PrototypeScreenService.Unavailable"/> says it.</summary>
    public string? Unavailable(string projectKey)
    {
        var cfg = _registry.GetProjectConfig(projectKey).PrototypeCapture;
        if (!cfg.IsOn) return "this project lists no prototype hosts (prototypeCapture.hosts in its project.json), so the board opens nothing off this machine for it";
        if (!cfg.ScreensOn) return "this project has no prototype home page set (prototypeCapture.home in its project.json, on one of its hosts), so the board has nowhere to start reading its code";
        return _transport.For().Refused;
    }

    // ---- Searching ---------------------------------------------------------

    /// <summary>Search the prototype's code for each string, fetching it first when the board has no current copy.</summary>
    public async Task<SearchReply> SearchAsync(string projectKey, IReadOnlyList<string> strings, int context = DefaultContext,
        int hitsPerString = DefaultHitsPerString, bool pretty = true, CancellationToken ct = default)
    {
        if (Unavailable(projectKey) is { } why) return new SearchReply(why, null, null, Array.Empty<Find>());
        var wanted = (strings ?? Array.Empty<string>())
            .Select(s => (s ?? "").Trim()).Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0) return new SearchReply("name at least one string to find - words the screen shows, as the acceptance criteria spell them", null, null, Array.Empty<Find>());
        if (wanted.Count > MaxStrings) return new SearchReply($"search for at most {MaxStrings} strings at a time", null, null, Array.Empty<Find>());
        if (wanted.Any(s => s.Length < 3 || s.Length > 200)) return new SearchReply("each string has to be 3 to 200 characters - a label or a title, not a word or a paragraph", null, null, Array.Empty<Find>());

        var (bundle, notReadable) = await EnsureAsync(projectKey, ct);
        if (bundle is null) return new SearchReply(null, notReadable ?? "the prototype's code could not be read", null, Array.Empty<Find>());

        context = Math.Clamp(context, 400, 4000);
        hitsPerString = Math.Clamp(hitsPerString, 1, MaxHitsPerString);
        var dir = Path.Combine(DirFor(_paths, projectKey), bundle.Key);
        var texts = bundle.Files.Select(f => (f, text: ReadText(Path.Combine(dir, f.Name)))).Where(x => x.text is not null).ToList();

        var finds = new List<Find>();
        var budget = MaxReplyChars;
        foreach (var s in wanted)
        {
            var (matchedAs, all) = Locate(texts.Select(x => x.text!).ToList(), s);
            var hits = new List<Hit>();
            foreach (var (fileIx, at, len) in all.Take(hitsPerString))
            {
                if (budget <= 0) break;
                var (file, text) = texts[fileIx];
                var code = Snippet(text!, at, len, context, pretty);
                if (code.Length > budget) code = code[..budget];
                budget -= code.Length;
                hits.Add(new Hit(file.Url, at, code));
            }
            finds.Add(new Find(s, all.Count == 0 ? null : matchedAs, hits, all.Count - hits.Count));
        }
        var summary = new Summary(bundle.Home, bundle.Files.Count, bundle.Files.Sum(f => f.Bytes), bundle.FetchedAt, bundle.SkippedOffHost, bundle.Partial);
        return new SearchReply(null, null, summary, finds);
    }

    private static string? ReadText(string file)
    {
        try { return File.Exists(file) ? File.ReadAllText(file) : null; } catch { return null; }
    }

    /// <summary>
    /// Every place a string occurs: as written; failing that, ignoring case; failing that, as a
    /// bundler writes it inside a string literal (an escaped quote, a curly apostrophe, an entity).
    /// </summary>
    public static (string How, List<(int File, int At, int Len)> Hits) Locate(IReadOnlyList<string> texts, string s)
    {
        List<(int, int, int)> Scan(string needle, StringComparison cmp)
        {
            var found = new List<(int, int, int)>();
            for (var f = 0; f < texts.Count; f++)
            {
                var t = texts[f];
                var i = 0;
                while ((i = t.IndexOf(needle, i, cmp)) >= 0)
                {
                    // Hits closer together than a snippet are one place in the code.
                    if (found.Count == 0 || found[^1].Item1 != f || i - found[^1].Item2 > 200) found.Add((f, i, needle.Length));
                    i += needle.Length;
                }
            }
            return found;
        }

        var exact = Scan(s, StringComparison.Ordinal);
        if (exact.Count > 0) return ("as written", exact);
        var loose = Scan(s, StringComparison.OrdinalIgnoreCase);
        if (loose.Count > 0) return ("ignoring case", loose);
        foreach (var v in Variants(s))
        {
            var hits = Scan(v, StringComparison.OrdinalIgnoreCase);
            if (hits.Count > 0) return ($"as {v}", hits);
        }
        return ("", new List<(int, int, int)>());
    }

    private static IEnumerable<string> Variants(string s)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { s };
        foreach (var v in new[]
                 {
                     s.Replace("'", "\\'"), s.Replace("'", "’"), s.Replace("’", "'"), s.Replace("'", "\\u2019"),
                     s.Replace("\"", "\\\""), s.Replace("&", "&amp;"), s.Replace("'", "&#39;"), s.Replace("'", "&apos;"),
                 })
            if (seen.Add(v)) yield return v;
    }

    /// <summary>The code around one hit: about <paramref name="context"/> characters, the hit marked <c>/*&gt;&gt;*/ ... /*&lt;&lt;*/</c>, loosely reformatted when asked.</summary>
    public static string Snippet(string text, int at, int len, int context, bool pretty)
    {
        var start = Math.Max(0, at - context / 2);
        var end = Math.Min(text.Length, at + len + context / 2);
        if (!pretty)
            return text[start..at] + "/*>>*/" + text.Substring(at, len) + "/*<<*/" + text[(at + len)..end];
        var state = StateAt(text, start);
        var before = Loosen(text[start..at], ref state);
        var hit = Loosen(text.Substring(at, len), ref state);
        var after = Loosen(text[(at + len)..end], ref state);
        return (before + "/*>>*/" + hit + "/*<<*/" + after).Trim();
    }

    // ---- A minified file, made readable ---------------------------------------------------------

    private enum Mode { Code, Single, Double, Template, LineComment, BlockComment }

    /// <summary>Where the reformatter stands: inside a string, a comment or code, and how deep.</summary>
    private struct LoosenState
    {
        public Mode Mode;
        public int Indent;
        public int Parens;
        public bool Escape;
        public Stack<int>? TemplateBraces;
    }

    private static LoosenState StateAt(string text, int upTo)
    {
        var st = new LoosenState { TemplateBraces = new Stack<int>() };
        for (var i = 0; i < upTo; i++) Step(text, i, ref st, null);
        st.Indent = 0; st.Parens = 0;
        return st;
    }

    private static string Loosen(string text, ref LoosenState st)
    {
        st.TemplateBraces ??= new Stack<int>();
        var sb = new StringBuilder(text.Length + text.Length / 8);
        for (var i = 0; i < text.Length; i++) Step(text, i, ref st, sb);
        return sb.ToString();
    }

    /// <summary>
    /// One character. In code a statement ends a line and a brace opens or closes an indented
    /// block; inside a string or comment nothing moves. Regex literals are not told apart from
    /// division, so a quote in one can throw the rest of a snippet out - it is a reading aid, and
    /// the raw text is one <c>pretty: false</c> away.
    /// </summary>
    private static void Step(string t, int i, ref LoosenState st, StringBuilder? sb)
    {
        var c = t[i];
        var next = i + 1 < t.Length ? t[i + 1] : '\0';
        void Nl(int indent) { if (sb is null) return; while (sb.Length > 0 && sb[^1] == ' ') sb.Length--; sb.Append('\n').Append(' ', Math.Min(indent, 12) * 2); }

        switch (st.Mode)
        {
            case Mode.Single or Mode.Double or Mode.Template:
                sb?.Append(c);
                if (st.Escape) { st.Escape = false; return; }
                if (c == '\\') { st.Escape = true; return; }
                if (st.Mode == Mode.Single && (c == '\'' || c == '\n')) st.Mode = Mode.Code;
                else if (st.Mode == Mode.Double && (c == '"' || c == '\n')) st.Mode = Mode.Code;
                else if (st.Mode == Mode.Template && c == '`') st.Mode = Mode.Code;
                else if (st.Mode == Mode.Template && c == '$' && next == '{') { st.TemplateBraces!.Push(-1); st.Mode = Mode.Code; }
                return;
            case Mode.LineComment:
                sb?.Append(c);
                if (c == '\n') st.Mode = Mode.Code;
                return;
            case Mode.BlockComment:
                sb?.Append(c);
                if (c == '/' && i > 0 && t[i - 1] == '*') st.Mode = Mode.Code;
                return;
        }

        switch (c)
        {
            case '\'': st.Mode = Mode.Single; sb?.Append(c); return;
            case '"': st.Mode = Mode.Double; sb?.Append(c); return;
            case '`': st.Mode = Mode.Template; sb?.Append(c); return;
            case '/' when next == '/': st.Mode = Mode.LineComment; sb?.Append(c); return;
            case '/' when next == '*': st.Mode = Mode.BlockComment; sb?.Append(c); return;
            case '(': st.Parens++; sb?.Append(c); return;
            case ')': st.Parens = Math.Max(0, st.Parens - 1); sb?.Append(c); return;
            case '{':
                if (st.TemplateBraces!.Count > 0) { var d = st.TemplateBraces.Pop(); st.TemplateBraces.Push(d + 1); if (d == -1) { sb?.Append(c); return; } }
                sb?.Append(c); st.Indent++;
                if (next != '}') Nl(st.Indent);
                return;
            case '}':
                if (st.TemplateBraces!.Count > 0)
                {
                    var d = st.TemplateBraces.Pop();
                    if (d == 0) { sb?.Append(c); st.Mode = Mode.Template; return; }
                    st.TemplateBraces.Push(d - 1);
                }
                st.Indent = Math.Max(0, st.Indent - 1);
                if (i == 0 || t[i - 1] != '{') Nl(st.Indent);
                sb?.Append(c);
                if (next is not (')' or ',' or ';' or '.' or '}' or ']')) Nl(st.Indent);
                return;
            case ';':
                sb?.Append(c);
                if (st.Parens == 0) Nl(st.Indent);
                return;
            case '\n':
                if (sb is not null && sb.Length > 0 && sb[^1] != '\n' && sb[^1] != ' ') sb.Append('\n');
                return;
            default:
                sb?.Append(c);
                return;
        }
    }

    // ---- Fetching ----------------------------------------------------------

    /// <summary>The bundle to search: the one kept, while the home page still names the same entry scripts; else a fresh fetch.</summary>
    public async Task<(Bundle? Bundle, string? NotReadable)> EnsureAsync(string projectKey, CancellationToken ct = default)
    {
        var cfg = _registry.GetProjectConfig(projectKey).PrototypeCapture;
        var gate = _locks.GetOrAdd(projectKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var dir = DirFor(_paths, projectKey);
            var kept = Current(dir);
            var now = Now();
            if (_checked.TryGetValue(projectKey, out var c) && now - c.At < Fresh)
            {
                if (c.NotReadable is not null) return (null, c.NotReadable);
                if (kept is not null && kept.Key == c.Key && kept.Home == cfg.Home) return (kept, null);
            }

            var (handler, refused) = _transport.For();
            if (handler is null) return (null, refused);
            using var http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(FetchBudget);

            var home = new Uri(cfg.Home!);
            var page = await GetAsync(http, home, cfg.Hosts, MaxHtmlBytes, expectHtml: true, budget.Token);
            if (page.Error is not null)
            {
                var why = $"the prototype's home page ({cfg.Home}) could not be read: {page.Error}";
                _checked[projectKey] = (now, null, why);
                return (null, why);
            }
            var html = page.Text!;
            var baseUri = BaseOf(html, page.Url!);
            var entries = Scripts(html, baseUri).Where(u => PrototypeLinks.HostAllowed(u, cfg.Hosts)).Select(u => u.AbsoluteUri).Distinct().ToArray();
            if (entries.Length == 0 && !HasInlineImports(html))
            {
                var why = $"the prototype's code is not readable: its home page ({cfg.Home}) names no scripts on its listed hosts - a sign-in page, or a site drawn on the server - so the board found nothing to search";
                _checked[projectKey] = (now, null, why);
                return (null, why);
            }

            var key = Key(cfg.Home!, entries);
            if (kept is not null && kept.Key == key && now - kept.FetchedAt < MaxAge)
            {
                _checked[projectKey] = (now, key, null);
                return (kept, null);
            }

            var bundle = await FetchAsync(http, cfg, page.Url!, html, baseUri, entries, key, dir, budget.Token, ct);
            if (bundle.Files.Count <= 1)
            {
                var why = $"the prototype's code is not readable: none of the scripts its home page ({cfg.Home}) names could be fetched from its listed hosts"
                          + (bundle.Partial is null ? "" : $" ({bundle.Partial})");
                _checked[projectKey] = (now, null, why);
                return (null, why);
            }
            _checked[projectKey] = (now, key, null);
            return (bundle, null);
        }
        finally { gate.Release(); }
    }

    private static Bundle? Current(string dir)
    {
        var file = Path.Combine(dir, "current.json");
        if (!File.Exists(file)) return null;
        try
        {
            var b = JsonSerializer.Deserialize<Bundle>(File.ReadAllText(file), Json);
            return b is not null && Directory.Exists(Path.Combine(dir, b.Key)) ? b : null;
        }
        catch { return null; }
    }

    private static string Key(string home, IEnumerable<string> entries) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(home + "\n" + string.Join("\n", entries.OrderBy(e => e, StringComparer.Ordinal)))))
            .ToLowerInvariant()[..16];

    private async Task<Bundle> FetchAsync(HttpClient http, PrototypeCaptureConfig cfg, Uri homeUrl, string html, Uri baseUri,
        string[] entries, string key, string dir, CancellationToken budget, CancellationToken caller)
    {
        var into = Path.Combine(dir, key + ".partial");
        if (Directory.Exists(into)) Directory.Delete(into, recursive: true);
        Directory.CreateDirectory(into);

        var files = new List<SourceFile>();
        long total = 0;
        var offHost = new List<string>();
        string? partial = null;

        void Keep(Uri url, string text)
        {
            var name = $"f{files.Count:D3}{(files.Count == 0 ? ".html" : ".js")}";
            File.WriteAllText(Path.Combine(into, name), text);
            var bytes = Encoding.UTF8.GetByteCount(text);
            files.Add(new SourceFile(url.AbsoluteUri, name, bytes));
            total += bytes;
        }

        Keep(homeUrl, html);
        var seen = new HashSet<string>(StringComparer.Ordinal) { homeUrl.AbsoluteUri };
        var queue = new Queue<Uri>();
        void Offer(Uri u)
        {
            var clean = new UriBuilder(u) { Fragment = "" }.Uri;
            if (!seen.Add(clean.AbsoluteUri)) return;
            if (!PrototypeLinks.HostAllowed(clean, cfg.Hosts) || clean.Scheme is not ("http" or "https"))
            {
                offHost.Add(clean.GetLeftPart(UriPartial.Authority));
                return;
            }
            queue.Enqueue(clean);
        }
        foreach (var e in entries) Offer(new Uri(e));
        foreach (var u in Imports(InlineScripts(html), baseUri, baseUri)) Offer(u);

        try
        {
            while (queue.Count > 0)
            {
                if (files.Count >= MaxFiles) { partial = $"stopped at {MaxFiles} files"; break; }
                var url = queue.Dequeue();
                var got = await GetAsync(http, url, cfg.Hosts, MaxFileBytes, expectHtml: false, budget);
                if (got.Error is not null) { _log.LogDebug("Prototype source {Url} not read: {Why}", url, got.Error); continue; }
                if (total + got.Text!.Length > MaxTotalBytes) { partial = $"stopped at {MaxTotalBytes / 1_000_000}MB"; break; }
                Keep(got.Url!, got.Text);
                foreach (var u in Imports(got.Text, got.Url!, baseUri)) Offer(u);
            }
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            partial = $"stopped after {FetchBudget.TotalSeconds:0}s";
        }

        var bundle = new Bundle(key, cfg.Home!, entries, Now(), files, offHost.Count,
            offHost.Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray(), partial);
        File.WriteAllText(Path.Combine(into, "manifest.json"), JsonSerializer.Serialize(bundle, Json));

        var final = Path.Combine(dir, key);
        if (Directory.Exists(final)) Directory.Delete(final, recursive: true);
        Directory.Move(into, final);
        File.WriteAllText(Path.Combine(dir, "current.json"), JsonSerializer.Serialize(bundle, Json));
        // Only the bundle in use is kept: a redeploy replaces it.
        foreach (var old in Directory.EnumerateDirectories(dir))
            if (!Path.GetFileName(old).Equals(key, StringComparison.OrdinalIgnoreCase))
                try { Directory.Delete(old, recursive: true); } catch { /* the next fetch tries again */ }

        _log.LogInformation("Read {Files} prototype source file(s), {Bytes} bytes, from {Home}{Partial}",
            files.Count, total, cfg.Home, partial is null ? "" : $" ({partial})");
        return bundle;
    }

    private sealed record Got(Uri? Url, string? Text, string? Error);

    /// <summary>
    /// One plain GET, on a listed host. A redirect is followed only to a listed host, at most three
    /// times. No cookies and no credentials go with it: the handler keeps none, and none are added.
    /// </summary>
    private static async Task<Got> GetAsync(HttpClient http, Uri url, IReadOnlyCollection<string> hosts, int maxBytes, bool expectHtml,
        CancellationToken ct)
    {
        for (var hop = 0; hop < 4; hop++)
        {
            if (!PrototypeLinks.HostAllowed(url, hosts) || url.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(url.UserInfo))
                return new Got(null, null, $"{url.GetLeftPart(UriPartial.Authority)} is not one of the project's prototype hosts");

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("Whetstone-prototype-source/1.0");
            req.Headers.Accept.ParseAdd(expectHtml ? "text/html" : "*/*");
            using var one = CancellationTokenSource.CreateLinkedTokenSource(ct);
            one.CancelAfter(RequestTimeout);
            HttpResponseMessage res;
            try { res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, one.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new Got(null, null, "it did not answer in time"); }
            catch (HttpRequestException ex) { return new Got(null, null, ex.Message); }

            using (res)
            {
                if ((int)res.StatusCode is >= 300 and < 400 && res.Headers.Location is { } loc)
                {
                    url = loc.IsAbsoluteUri ? loc : new Uri(url, loc);
                    continue;
                }
                if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return new Got(null, null, $"it asks for a sign-in ({(int)res.StatusCode})");
                if (!res.IsSuccessStatusCode) return new Got(null, null, $"it answered {(int)res.StatusCode}");
                if (res.Content.Headers.ContentLength > maxBytes) return new Got(null, null, "it is larger than the board reads");

                var type = res.Content.Headers.ContentType?.MediaType ?? "";
                // A single-page app answers a missing file with its own index page: that is not a script.
                if (!expectHtml && type.Contains("html", StringComparison.OrdinalIgnoreCase))
                    return new Got(null, null, "it answered with a page, not a script");

                await using var stream = await res.Content.ReadAsStreamAsync(one.Token);
                var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int n;
                while ((n = await stream.ReadAsync(chunk, one.Token)) > 0)
                {
                    buffer.Write(chunk, 0, n);
                    if (buffer.Length > maxBytes) return new Got(null, null, "it is larger than the board reads");
                }
                return new Got(url, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), null);
            }
        }
        return new Got(null, null, "it redirects too many times");
    }

    // ---- Reading what to fetch next ----------------------------------------------------------------

    private static readonly Regex ScriptTag = new(@"<script\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase);
    private static readonly Regex LinkTag = new(@"<link\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase);
    private static readonly Regex BaseTag = new(@"<base\b[^>]*\bhref\s*=\s*[""'](?<href>[^""']+)[""']", RegexOptions.IgnoreCase);
    private static readonly Regex InlineScript = new(@"<script\b(?![^>]*\bsrc\s*=)[^>]*>(?<body>.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static string? Attr(string attrs, string name)
    {
        var m = Regex.Match(attrs, $@"\b{name}\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))", RegexOptions.IgnoreCase);
        return m.Success ? WebUtility.HtmlDecode(m.Groups["v"].Value) : null;
    }

    private static Uri BaseOf(string html, Uri page) =>
        BaseTag.Match(html) is { Success: true } m && Uri.TryCreate(page, WebUtility.HtmlDecode(m.Groups["href"].Value), out var b) ? b : page;

    /// <summary>The scripts a page names: script src, and module preloads.</summary>
    public static IReadOnlyList<Uri> Scripts(string html, Uri baseUri)
    {
        var found = new List<Uri>();
        foreach (Match m in ScriptTag.Matches(html))
            if (Attr(m.Groups["attrs"].Value, "src") is { Length: > 0 } src && Uri.TryCreate(baseUri, src, out var u)) found.Add(u);
        foreach (Match m in LinkTag.Matches(html))
        {
            var attrs = m.Groups["attrs"].Value;
            var rel = Attr(attrs, "rel") ?? "";
            var asAttr = Attr(attrs, "as") ?? "";
            if (!(rel.Contains("modulepreload", StringComparison.OrdinalIgnoreCase)
                  || (rel.Contains("preload", StringComparison.OrdinalIgnoreCase) && asAttr.Equals("script", StringComparison.OrdinalIgnoreCase)))) continue;
            if (Attr(attrs, "href") is { Length: > 0 } href && Uri.TryCreate(baseUri, href, out var u)) found.Add(u);
        }
        return found;
    }

    private static string InlineScripts(string html) =>
        string.Join("\n", InlineScript.Matches(html).Select(m => m.Groups["body"].Value));

    private static bool HasInlineImports(string html) => Regex.IsMatch(InlineScripts(html), @"\bimport\b");

    private static readonly Regex ImportCall = new(@"\bimport\s*\(\s*[""'`](?<s>[^""'`\s]+)[""'`]\s*\)");
    private static readonly Regex FromClause = new(@"\bfrom\s*[""'](?<s>[^""'\s]+)[""']");
    private static readonly Regex BareImport = new(@"\bimport\s*[""'](?<s>[^""'\s]+)[""']");
    // A path to a script inside any string: how bundlers list the chunks a lazy import preloads.
    private static readonly Regex ScriptString = new(@"[""'`](?<s>(?:https?://|\.{1,2}/|/)?[A-Za-z0-9_\-./@~%]*?\.m?js)(?:\?[^""'`\s]*)?[""'`]");

    /// <summary>
    /// The scripts a script imports, statically or lazily, and the chunk paths it lists: a path
    /// starting <c>./</c> or <c>../</c> is the importer's neighbour, one starting <c>/</c> is the
    /// site's, and a bare <c>assets/x.js</c> - how Vite lists a lazy import's chunks - is the page's.
    /// Bare package names are not followed: a bundle has already inlined them.
    /// </summary>
    public static IReadOnlyList<Uri> Imports(string js, Uri importer, Uri pageBase)
    {
        var found = new List<Uri>();
        void Add(string spec, bool loose)
        {
            spec = spec.Trim();
            if (spec.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || spec.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) return;
            Uri? u = null;
            if (spec.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || spec.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                Uri.TryCreate(spec, UriKind.Absolute, out u);
            else if (spec.StartsWith("./") || spec.StartsWith("../") || spec.StartsWith("/"))
                Uri.TryCreate(importer, spec, out u);
            else if (loose && spec.Contains('/') && !spec.StartsWith("@") && !spec.StartsWith("node_modules"))
                Uri.TryCreate(pageBase, spec, out u);
            if (u is null) return;
            var path = u.AbsolutePath;
            if (!Regex.IsMatch(path, @"\.(m?js|cjs|jsx|tsx?)$", RegexOptions.IgnoreCase)) return;
            found.Add(u);
        }
        foreach (Match m in ImportCall.Matches(js)) Add(m.Groups["s"].Value, loose: false);
        foreach (Match m in FromClause.Matches(js)) Add(m.Groups["s"].Value, loose: false);
        foreach (Match m in BareImport.Matches(js)) Add(m.Groups["s"].Value, loose: false);
        foreach (Match m in ScriptString.Matches(js)) Add(m.Groups["s"].Value, loose: true);
        return found.DistinctBy(u => u.AbsoluteUri).ToList();
    }
}

using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Whetstone.Services;

namespace Whetstone.Mcp;

/// <summary>One screen a phase wants to see: what to call it, and how to tell it when it is found.</summary>
public record ScreenAskInput(
    [Description("A short name for the screen, unique on this ticket - e.g. 'Plan details - Agreements tab'.")] string Name,
    [Description("What the screen shows and how a person reaches it, in the prototype's own words where you know them: which area, which record or state, which kind of user. The run that takes it is told nothing about the ticket but this.")] string What);

/// <summary>
/// The worker door's way to see a prototype it may not open (<see cref="PrototypeScreenService"/>):
/// ask the board for screens by what they show, and read back what it took.
/// </summary>
[McpServerToolType]
public class PrototypeScreenTools
{
    [McpServerTool(Name = "request_prototype_screens"), Description(
        "Ask the board to photograph screens of this project's prototype for the ticket. You may not open the prototype yourself - it is off this machine - so the board sends a browser-only agent of its own, which logs in with the prototype's demo logins and finds each screen from your description. " +
        "Ask for every screen this ticket changes, and any you need to compare against, as early as you know you need them - planning, not after the build. " +
        "The run only looks: it opens menus and dialogs but never confirms, saves or deletes anything on the prototype, so ask for a dialog open, or a record already in the state you want - not for what appears only after an action is carried out. " +
        "It answers at once; a run takes a few minutes. Carry on with work that does not depend on the pictures, then call prototype_screens (with waitSeconds) to collect them. Screens already taken under the same name are not taken again unless again is true. " +
        "A refusal, or a screen the run could not reach (one that appears only after a step that saves), is not yet a block: search the prototype's code for the screen's own words with read_prototype_source first. " +
        "Only when neither answers what you need does the prompt's rule stand: block and ask the owner for screenshots.")]
    public static async Task<object> RequestPrototypeScreens(TicketService svc, PrototypeScreenService screens,
        [Description("The local ticket id.")] int ticketId,
        [Description("The screens to take: at most 6 at a time.")] ScreenAskInput[] screensWanted,
        [Description("True to take a screen again even though one by that name is already on the ticket - the prototype has changed since.")] bool again = false)
    {
        var t = await svc.GetAsync(ticketId);
        if (t is null) return new { error = $"Ticket {ticketId} not found" };
        var reply = await screens.RequestAsync(t, (screensWanted ?? Array.Empty<ScreenAskInput>()).Select(s => new ScreenAsk(s.Name, s.What)).ToList(),
            requestedBy: $"{t.Phase}", again: again);
        return new
        {
            refused = reply.Refusal,
            screens = reply.Screens.Select(Dto).ToList(),
            note = reply.Refusal is null
                ? "Queued. Call prototype_screens with waitSeconds to collect them; each one taken is also listed by get_ticket as an attachment (capturedFrom set)."
                : null,
            whenNotTaken = reply.Refusal is not null || reply.Screens.Any(s => s.Status == PrototypeScreenService.Failed)
                ? PrototypeSourceService.FailedScreenHint : null,
        };
    }

    [McpServerTool(Name = "prototype_screens"), Description(
        "The prototype screens the board has taken, or is taking, for this ticket: each with its status (queued, capturing, done, failed), the localPath of its screenshot to open with Read, the run's caption saying what is on screen and how it was reached, or why it could not be taken. " +
        "waitSeconds (up to 300) waits for any still being taken. On a worker host a screenshot taken after your run started is not on this machine yet: pass images true to have them sent back in this answer instead.")]
    public static async Task<object> PrototypeScreens(TicketService svc, PrototypeScreenService screens, DashboardPaths paths,
        [Description("The local ticket id.")] int ticketId,
        [Description("Seconds to wait for screens still being taken, 0 to 300. 0 answers at once.")] int waitSeconds = 0,
        [Description("True to receive the finished screenshots as images in this answer - for a run whose machine does not have the files.")] bool images = false)
    {
        var t = await svc.GetAsync(ticketId);
        if (t is null) return new { error = $"Ticket {ticketId} not found" };
        var list = await screens.WaitAsync(ticketId, TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, 300)));
        var dir = PrototypeCaptureService.DirFor(paths, ticketId);
        var body = new
        {
            screens = list.Select(s => new
            {
                s.Name, s.Status, s.Url, s.Caption, s.Error, s.RequestedBy,
                localPath = s.Ok ? Path.Combine(dir, s.File!) : null,
            }).ToList(),
            stillTaking = list.Count(s => !s.Settled),
            note = list.Count == 0 ? "No screens have been asked for on this ticket - request_prototype_screens asks." : null,
            whenNotTaken = list.Any(s => s.Status == PrototypeScreenService.Failed) ? PrototypeSourceService.FailedScreenHint : null,
        };
        if (!images) return body;

        var content = new List<ContentBlock> { new TextContentBlock { Text = JsonSerializer.Serialize(body) } };
        foreach (var s in list.Where(s => s.Ok))
        {
            var f = new FileInfo(Path.Combine(dir, s.File!));
            // A picture past this is more than one answer should carry; its localPath is still in the list.
            if (!f.Exists || f.Length > 3_500_000) continue;
            content.Add(new TextContentBlock { Text = $"{s.Name}: {s.Caption}" });
            content.Add(ImageContentBlock.FromBytes(await File.ReadAllBytesAsync(f.FullName),
                f.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg"));
        }
        return new CallToolResult { Content = content };
    }

    [McpServerTool(Name = "read_prototype_source"), Description(
        "Search this project's prototype's own front-end code for words a screen shows, and read the code around each. " +
        "Use it when a prototype screen you need could not be photographed (request_prototype_screens refused it, or it appears only after a step that saves): " +
        "the code still says where a control sits, when it shows, what clicking it opens and the exact copy of a dialog. " +
        "The board fetches the code itself - the prototype's home page, its scripts and the chunks they import, with plain GETs from the project's listed prototype hosts only - and answers with search results; you open nothing off this machine. " +
        "Search for the acceptance criteria's own copy, as the screen would spell it: a button label, a dialog title, a heading. Each hit comes back as about contextChars characters of code with the match marked /*>>*/ and /*<<*/, loosely broken into lines unless pretty is false. " +
        "Code gives structure and copy, not looks: layout, spacing and colour still come from screenshots. Say in your hand-off what you read from source and for which screen. " +
        "A public bundle may carry the prototype's public client keys (an analytics id, a backend's anon key): they are not yours to use - nothing in this pipeline calls the prototype's backend. " +
        "A refusal or notReadable says why the board cannot read it for this project - then the prompt's rule stands: block and ask the owner for screenshots.")]
    public static async Task<object> ReadPrototypeSource(TicketService svc, PrototypeSourceService source,
        [Description("The local ticket id.")] int ticketId,
        [Description("The strings to find, as the screen spells them - e.g. 'Sign agreement', 'Review and sign'. 1 to 8, each 3 to 200 characters. One not found as written is tried ignoring case, then as a bundle escapes it (an escaped or curly apostrophe, &amp;).")] string[] find,
        [Description("Characters of code around each hit, 400 to 4000. Default 2400.")] int contextChars = PrototypeSourceService.DefaultContext,
        [Description("Hits returned per string, 1 to 10. Default 4; the rest are counted in moreHits.")] int maxHitsPerString = PrototypeSourceService.DefaultHitsPerString,
        [Description("False for the code exactly as served, rather than loosely broken into lines.")] bool pretty = true)
    {
        var t = await svc.GetAsync(ticketId);
        if (t is null) return new { error = $"Ticket {ticketId} not found" };
        var reply = await source.SearchAsync(t.ProjectKey, find ?? Array.Empty<string>(), contextChars, maxHitsPerString, pretty);
        return new
        {
            refused = reply.Refusal,
            notReadable = reply.NotReadable,
            source = reply.Source,
            finds = reply.Finds,
            note = reply.Source is null ? null
                : reply.Finds.All(f => f.Hits.Count == 0)
                    ? "Nothing found. Try a shorter piece of the copy (a distinctive pair of words), or the text of a control beside it; JSX often splits a sentence around a value."
                    : "Code, not a picture: read it for placement, conditions, what a click opens and the exact copy. Say in your hand-off what you read here.",
        };
    }

    private static object Dto(PrototypeScreenService.Screen s) => new { s.Name, s.What, s.Status, s.Caption, s.Error };
}

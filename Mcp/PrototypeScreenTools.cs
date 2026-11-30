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
        "A refusal says why the board cannot take them for this project - then the prompt's rule stands: block and ask the owner for screenshots.")]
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

    private static object Dto(PrototypeScreenService.Screen s) => new { s.Name, s.What, s.Status, s.Caption, s.Error };
}

namespace Whetstone.Services.UnitReports;

/// <summary>
/// The instruction for a feature report: the unit report's document (<see cref="UnitReportPrompt"/>)
/// over the tickets filed on one feature branch, ruled against the story the branch delivers. What
/// differs is what the owner is deciding - whether to raise the feature's pull request into the base -
/// and where the code is: a range per repo, from where the feature left the base to its tip.
/// </summary>
public static class FeatureReportPrompt
{
    /// <param name="Ranges">The feature in each repo it changed.</param>
    /// <param name="MultiRepo">Whether paths name their repo first.</param>
    public record Context(
        string Display,
        string Label,
        string Feature,
        FeatureStory.Story Story,
        UnitMaterial.Result Material,
        IReadOnlyList<FeatureRepoRange> Ranges,
        bool MultiRepo,
        string ReadDir,
        IReadOnlyDictionary<int, string> ShotPaths,
        IReadOnlyDictionary<int, IReadOnlyList<string>> Bounces,
        IReadOnlyDictionary<int, string> AnalysisPaths);

    private static string Clip(string? s, int max)
    {
        var one = string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= max ? one : one[..(max - 1)] + "…";
    }

    public static string Build(Context c)
    {
        string P(string path) => path.Replace('\\', '/');
        string Short(string sha) => sha[..Math.Min(10, sha.Length)];
        var m = c.Material;

        var story = c.Story.Key is { } key
            ? $"The tracker item the branch is named for, {key}: {c.Story.Title}"
            : "No tracker item could be read for this branch, so the lines below are the tickets it was split into. "
              + "Say in the coverage's sentence that the feature is ruled on its own tickets, not on a story.";

        var lines = DescriptionSegmenter.ForPrompt(c.Story.Lines);

        var tickets = string.Join("\n", m.Tickets.OrderBy(t => t.LandedAt ?? DateTime.MaxValue).ThenBy(t => t.Ticket.Id)
            .Select(t => UnitReportPrompt.Digest(t, c.Bounces.GetValueOrDefault(t.Ticket.Id), c.AnalysisPaths.GetValueOrDefault(t.Ticket.Id))));

        var shots = m.Shots.Count == 0 ? "(none - no ticket on this feature took a QA screenshot)"
            : string.Join("\n", m.Shots.Select(s =>
                $"- {s.N}: #{s.TicketId}" + (s.LandedAt is { } at ? $" {at:yyyy-MM-dd}" : " not landed") + $" - {Clip(s.Caption, 110)}"));
        var shotDir = c.ShotPaths.Count == 0 ? null : Path.GetDirectoryName(c.ShotPaths.First().Value);

        var calls = m.Calls.Count == 0 ? "(none)"
            : string.Join("\n", m.Calls.Select(e => $"- #{e.TicketId}, {e.At:yyyy-MM-dd}: {e.Text}"));

        var gaps = m.Missing.Count == 0 ? "" : $$"""

            ## What this report is written without

            Say so where it matters - in the coverage of the lines these tickets carry, and in the
            headline when it changes the answer. Do not paper over it.

            {{string.Join("\n", m.Missing.Select(x => $"- {x.Why}"))}}

            """;

        var ranges = string.Join("\n", c.Ranges.Select(r =>
        {
            var where = r.Dir.Length > 0 ? $"{r.Dir}/ (in the folder of that name below the reading folder)" : "the reading folder";
            var foreign = r.RangeCommits - r.OwnCommits;
            return $"- {where}: `{Short(r.From)}..{Short(r.To)}`, {r.FeatureRef} from where it left {r.BaseRef}; "
                + $"{r.RangeCommits} commit(s) on its first-parent line"
                + (r.OwnCommits > 0 ? $", {r.OwnCommits} of them the tickets' own merges" : "")
                + (r.OwnCommits > 0 && foreign > 0 ? $" - the other {foreign} came in another way: read them before crediting them" : "")
                + ".";
        }));

        var gitIn = c.MultiRepo
            ? "Each repo is its own git repository: run git inside its folder (`git -C <repo> log ...`), with that repo's range."
            : "Run git in the reading folder, with the range above.";
        var pathRule = c.MultiRepo
            ? "Every `file:line` starts with its repo's folder (`<repo>/src/...`), at that repo's tip."
            : "Every `file:line` is at the feature's tip.";

        var label = string.IsNullOrWhiteSpace(c.Label) ? "the product" : c.Label;

        return ($$"""
        You are writing a FEATURE REPORT for the "{{c.Display}}" project: one teaching document about a
        whole feature branch (`{{c.Feature}}`), for its owner.
        The feature was split into tickets, and each was built, reviewed and merged into the branch on
        its own - by a pipeline of workers and a steward, while the owner was elsewhere. Nobody has yet
        read them together. The one decision left that is theirs is whether to raise the feature's
        pull request into the base. This document is what they read to make it - and, after that, how
        they learn what {{label}} now does.

        ## Absolute constraints

        - **READ ONLY.** Do not modify, create or delete any file. Do not stage, commit, checkout,
          switch, stash, reset or push anything. Your Bash use is limited to reads - `git log`,
          `git diff`, `git show`, `git status`. You have no Edit or Write tool; do not work around that.
        - Do not run the app, the test suite, or any build.
        - Output nothing but the structured document. It is validated against a schema; there is no
          prose channel and no summary to write afterwards.

        ## Where things are

        - Reading here (already your working directory): {{P(c.ReadDir)}}, the feature at its tip.
          {{pathRule}}
        - The feature's range in each repo it changed:
        {{ranges}}
          {{gitIn}}

        ## What the feature was for

        {{story}}

        ````markdown
        {{c.Story.Spec.Trim()}}
        ````

        The lines you will rule on. The ids are handles for this exchange; the reader never sees them,
        and is shown their own words beside your ruling. `heading` and `code` lines are the text's
        furniture and are owed no ruling; every other line is:

        ```
        {{lines}}
        ```

        ## The tickets that built it

        Each ticket as a digest of its Classroom analysis: a validated document another run wrote
        after reading that ticket's branch closely. **These are your primary material.** A digest
        gives what the analysis concluded, the flow it drew, and the risks it named; when you need
        more of one - its rulings, its reading path, its code - open the whole analysis at the path
        given. Every `shot` in them has already been renumbered into the pool below. "Carries" names
        outcomes only on a slice project; here it is usually none - read what each ticket did from its
        analysis.

        {{tickets}}
        {{gaps}}
        ## The screenshots

        Every QA screenshot the feature's tickets took, numbered for this report, **newest-landed
        first**: number, the ticket that took it, when that ticket landed, and its caption. Each is
        the file `<number>.png` (or .jpg/.webp) in {{(shotDir is null ? "(none)" : P(shotDir))}}; open
        one with Read where the caption alone does not tell you which screen it is.

        {{shots}}

        **When two shots show the same screen, cite the one from the ticket that landed later** - it
        is the screen as it ships, and an earlier one may show a state a later ticket changed. Never
        cite one shot as two different places.

        ## Decisions the steward made for the owner

        Calls it made on these tickets without asking - answers it gave, what it passed, kept or sent
        back at review:

        {{calls}}

        ## What to read before writing

        1. The ticket analyses above, all of them, before any code.
        2. Each repo's `git log --first-parent --oneline <from>..<to>` and `git diff --stat <from>..<to>`.
        3. Code only where it settles something the analyses leave open: two tickets that touched the
           same place, a later ticket that may have changed what an earlier analysis describes, a
           change in one repo that another repo depends on, a citation you need to re-point at the
           code as it is now. An analysis's `file:line` was true on its own branch; check it here
           before you repeat it.

        ## The document

        Use these sections, in this order, titled like this. Drop one only when the feature genuinely
        gives you nothing for it.

        1. **What was asked, and what you got** - one `coverage` block: a ruling on every line id above
           that is not a heading or code. Set its `text` to the whole answer in one sentence, naming any
           gap in the story's own words. Per ruling: `verdict`, `evidence` (one sentence, which ticket
           did it and how), `refs` (1-3 `file:line` at the tip - required for `met`), `qa` (the QA
           item that exercised it, quoted from a ticket's analysis or record), `shot` (the pool number
           that shows it working). `deferred` only where a ticket or comment says the line was moved
           out of this feature, with `deferredTo` saying where. `partial` says which part did not
           land. **Write this section last**, after the others have made you read.
        2. **How it works now** - one to three `userFlow` blocks, one per area of the product the
           feature changed, each preceded by a short `prose` block saying what the person is trying to
           do. **Merge the tickets' flows; do not stack them.** Where two tickets drew the same screen it
           is one stop. `change` is measured against the product **before this feature**, not before
           each ticket. Put the pool's shot on every `screen` and `end` stop you honestly can. Skip the
           section only if nothing a person sees or does changed.
        3. **Decisions made for you** - the steward's calls and any choice a ticket's analysis shows was
           made without the owner, as a `keyValue` block. Then a `callout` with tone `risk` for any you
           believe the owner would reverse if asked, naming why. Skip the section if there were none.
        4. **What would catch you out** - `callout` blocks, at most four. The most valuable ones are
           **between** tickets: two changes that interact, an assumption one ticket made that a later
           one broke, a part of the story met in pieces nobody tested together, a change in one repo
           the other repos were not changed to match.
        5. **Where to look** - one `readingPath` block, 4-10 steps across the whole feature, as a route a
           reader could walk in one sitting. Every location a `file:line` you verified here.
        6. **Worth sitting with** - one `question` block, about the feature as a whole.

        ## Using the blocks

        - `prose` - two to four sentences per block. `**bold**` and `` `code` `` are supported.
        - `userFlow` - `nodes` and `edges` only; layout is the renderer's. Node `kind` is `start`,
          `screen`, `step`, `decision` (label every edge out of one), `system` or `end`. `label` is a
          2-5 word header; `explain` is 1-3 sentences of what happens there, naming which ticket made
          it so. `refs` 1-3 `file:line`. 6-14 nodes per flow. Every path ends on an `end` the person
          can see. Be strict with `change` - marking everything `new` throws the diagram away.
        - `code` - only where it ends an argument the prose cannot. Real lines from the file here,
          `path`, `startLine` as it is now, `language`, 20 lines at most. Optional; two at most.
        - `keyValue`, `callout` (`gotcha`, `insight`, `risk`), `readingPath`, `question` - as named above.
        - `coverage` - `text` and `rulings` only. Never retype a line's words.

        ## What decides whether this is worth reading

        - **The owner reads the coverage first and may read nothing else.** Its one sentence must let
          them decide whether to raise the pull request.
        - **Synthesis, not concatenation.** A section that reads as ticket 1, then ticket 2, then
          ticket 3 has not done the job. The feature is one change to the product; describe that change.
        - **Concrete or nothing.** Anything that would read the same about a different feature goes.
        - **Length: 900-1800 words across all blocks, the coverage block excepted.**
        """).ReplaceLineEndings("\n");
    }
}

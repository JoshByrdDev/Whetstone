namespace Whetstone.Models;

/// <summary>
/// How much a project's steward may do. Set by a person, per project, on this machine - never by
/// the steward, and no tool it holds can change it.
/// <para>
/// The steps are the ones a person would take in trusting it: first only watch what it would do,
/// then let it run the board while every merge stays theirs, then let it merge too.
/// </para>
/// </summary>
public enum StewardMode
{
    /// <summary>No steward. Nothing is scheduled and every steward tool refuses.</summary>
    Off,
    /// <summary>It runs, reads and decides as normal, and every change it would make is only reported.</summary>
    Propose,
    /// <summary>It files, answers, amends and sends back. It never merges.</summary>
    Manage,
    /// <summary>It also merges a finished ticket into the base branch and closes it.</summary>
    Full,
}

/// <summary>
/// One question a steward has put to the project's owner, and the answer once there is one.
/// <para>
/// A steward acts for the owner only where the owner has already decided; everything else it has
/// to ask, and this is the asking. It is a row rather than a section of a file because three
/// things read it and none of them should be parsing prose: the board shows what is waiting, the
/// notifier nudges about what is still waiting tomorrow, and the steward's next run reads the
/// answer as a decision made.
/// </para>
/// <para>
/// Asked once. <see cref="Key"/> is the steward's own short name for the question and is unique
/// within the project for good - answered questions keep theirs - so a run that has forgotten it
/// already asked is refused rather than believed.
/// </para>
/// </summary>
public class StewardQuestion
{
    public int Id { get; set; }
    public string ProjectKey { get; set; } = "";

    /// <summary>Lowercase with hyphens, like <c>sms-provider</c>. The steward's handle on it.</summary>
    public string Key { get; set; } = "";

    public string Question { get; set; } = "";

    /// <summary>Why it matters now, for someone reading it on a phone with no context.</summary>
    public string Why { get; set; } = "";

    /// <summary>
    /// The choices, as a JSON array of <see cref="BlockOption"/> - the shape a blocked ticket's
    /// questions already use, so the board answers both with the same control. The steward's own
    /// pick is the one marked recommended.
    /// </summary>
    public string OptionsJson { get; set; } = "[]";

    /// <summary>What is held up until this is answered.</summary>
    public string HeldUp { get; set; } = "";

    /// <summary>The ticket that raised it, when one did.</summary>
    public int? TicketId { get; set; }

    /// <summary>
    /// The slice whose open decisions this asks about, when it asks about some - so the board can
    /// put those decisions in front of the owner instead of a summary of them. It is also the slice a
    /// question about no ticket says its answer applies to (docs/slice-branches.md, section 4), with
    /// no decisions named.
    /// </summary>
    public int? PlanUnit { get; set; }

    /// <summary>
    /// What its answer decides is a convention - a rule every slice keeps - rather than one slice's
    /// (docs/slice-branches.md, section 4). Said when it is asked; never with a unit.
    /// </summary>
    public bool Convention { get; set; }

    /// <summary>
    /// On a feature-branch project (<c>ProjectConfig.StewardOnFeatures</c>), the feature branch its
    /// answer decides for: its ticket's (<c>ProjectConfig.FeatureOf</c>), read when it is asked. Such
    /// a project has no slices, so this stands where <see cref="PlanUnit"/> would. Never with a unit.
    /// </summary>
    public string? Feature { get; set; }

    /// <summary>Those decisions' numbers, comma separated, in the order asked.</summary>
    public string? Decisions { get; set; }

    /// <summary>
    /// The register's decisions this question bears on, comma separated: the steward's claim, made
    /// when it asks, of what an answer could change. Empty is a claim too - that nothing does. Null
    /// on a question asked before questions said.
    /// </summary>
    public string? Touches { get; set; }

    /// <summary>
    /// Which of <see cref="Touches"/> each option would change, as a JSON object from an option's
    /// label to numbers. The card starts from it when that option is picked; the owner's ticks are
    /// what the answer replaces.
    /// </summary>
    public string? OptionChangesJson { get; set; }

    /// <summary>
    /// An idea the steward proposes - new, split, or rewritten - as the file and the whole text the
    /// board commits on a yes. Only the owner changes ideas; this is how the steward asks.
    /// </summary>
    public string? ProposedFile { get; set; }
    public string? ProposedText { get; set; }

    /// <summary>
    /// For a question about a slice being built: the sentence of its story an answer would change,
    /// and its rewording under each option (a JSON object from an option's label to the new
    /// sentence). The board commits the rewording with the decision, in the slice's file.
    /// </summary>
    public string? StorySentence { get; set; }
    public string? StoryRewordingsJson { get; set; }

    public DateTime AskedAt { get; set; } = DateTime.UtcNow;

    /// <summary>The owner's answer, in their words or their click. Null while it waits.</summary>
    public string? Answer { get; set; }
    public DateTime? AnsweredAt { get; set; }

    /// <summary>
    /// Set once a steward run has been handed the answer. An answer is a reason to run; one already
    /// delivered is not, which is what stops an answered question waking the steward for ever.
    /// </summary>
    public DateTime? AnswerDeliveredAt { get; set; }

    /// <summary>The local day (yyyy-MM-dd) a reminder last went out, so there is one a day at most.</summary>
    public string? RemindedOn { get; set; }

    /// <summary>
    /// When the steward took the question back because nothing hangs on it any more - what held it
    /// up was settled some other way. Null while it stands. A withdrawn question is not waiting: it
    /// leaves the owner's list and the daily nudge, and decides nothing. The owner can ask for it
    /// back (<c>StewardService.OwnerReopensQuestionAsync</c>), or answer it anyway.
    /// </summary>
    public DateTime? WithdrawnAt { get; set; }

    /// <summary>Why it was withdrawn, in the steward's words, for the owner to read beside it.</summary>
    public string? WithdrawnBecause { get; set; }
}

/// <summary>What kind of line a <see cref="StewardEntry"/> is.</summary>
public enum StewardEntryKind
{
    /// <summary>
    /// A call the steward made for the owner about one ticket: an answer it gave, a choice it made
    /// in filing it, what it kept or sent back at review - with the place that decided it. Written
    /// for the owner to read back and reverse; the steward does not read these again.
    /// </summary>
    Call,
    /// <summary>
    /// Something the owner should read before the base branch is released: a migration, a line a
    /// worker wrote for the owner's own docs, a step to do by hand. Also never read back.
    /// </summary>
    BeforeRelease,
    /// <summary>
    /// A standing instruction from the owner that is not the answer to a question. A decision made,
    /// and handed to every run along with the answers.
    /// </summary>
    OwnerSaid,
    /// <summary>
    /// Something the steward means to do about one ticket, for its own later runs: "when this
    /// merges, set C4 done and note its words". Unlike a <see cref="Call"/> it is read back, by
    /// every run, until the steward closes it (<see cref="StewardEntry.HandledAt"/>). Written by
    /// the call that decides it, so a run that dies part-way does not lose it.
    /// </summary>
    TicketNote,
    /// <summary>
    /// A standing call the steward made and will apply again - "a 'by inspection' pass is fine for
    /// infra/ changes" - with what it rests on (<see cref="StewardEntry.Basis"/>). Every run is
    /// handed every live ruling, so it is applied by being read, not remembered. It applies at
    /// once; the owner keeps it (<see cref="StewardEntry.HandledAt"/>, "seen") or reverses it
    /// (<see cref="StewardEntry.ReversedAt"/>), and a reversal reaches the next run like an answer.
    /// A ruling is still only a reading of decisions already made: it decides nothing the owner has not.
    /// </summary>
    Ruling,
    /// <summary>
    /// A fact about the repo the steward learned: where a screen lives, how a check behaves, what a
    /// seed holds. Queued the moment it is said, so a run that dies keeps it, and placed in the
    /// project's notes store after the run by the launcher (<see cref="StewardEntry.HandledAt"/>,
    /// with where it went in <see cref="StewardEntry.Placed"/>). From there every reader of the
    /// store has it - the steward, the workers and the owner's own sessions.
    /// </summary>
    Learned,
    /// <summary>
    /// One run, as it ended: its own one-line summary from steward_end, or why it stopped without
    /// one. The last few are handed to every run (recentRuns), which is all the continuity a run
    /// needs now that everything else lives on the thing it is about.
    /// </summary>
    Run,
}

/// <summary>
/// What a <see cref="StewardEntryKind.BeforeRelease"/> note asks of the owner. A release is read
/// by what it will do, not by the order tickets happened to merge in: the migrations together, what
/// has to be set up, what is theirs to do, and last what is only worth knowing.
/// </summary>
public enum StewardReleaseKind
{
    /// <summary>The merge carries a migration, or any change to the schema or data that runs on release.</summary>
    Migration,
    /// <summary>Releasing needs something set up outside the code: a variable, a secret, infrastructure, an account.</summary>
    Config,
    /// <summary>Something for the owner to do, check or approve: wording to read, a line for their own documents, a step by hand.</summary>
    Action,
    /// <summary>Only to know: how a thing behaves, a limit, a narrow reading somebody took.</summary>
    Note,
    /// <summary>
    /// Words a customer will read that no decision gave and the ticket proposed. Read with the release,
    /// never a to-do, and holds nothing: the owner changes one by filing a ticket. Words only an admin
    /// sees are not noted at all.
    /// </summary>
    Words,
    /// <summary>
    /// Words about money, consent or legal terms a customer agrees to or is charged by. The one kind
    /// of wording that holds its release until the owner has read it.
    /// </summary>
    Terms,
    /// <summary>
    /// A line for a document no ticket's branch may edit - the conventions file, CLAUDE.md - as a
    /// worker wrote it. Read with the release and pasted or not; holds nothing. A line for a document a
    /// worker may edit is written by the worker, on its branch, and is never a note.
    /// </summary>
    Docs,
}

/// <summary>One line in a steward's record: a call it made, a note for release, or a word from the owner.</summary>
public class StewardEntry
{
    public int Id { get; set; }
    public string ProjectKey { get; set; } = "";
    public StewardEntryKind Kind { get; set; }
    public int? TicketId { get; set; }
    public string Text { get; set; } = "";
    public DateTime At { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// For <see cref="StewardEntryKind.OwnerSaid"/>: when a run was first handed this instruction.
    /// Until then it is news, and is put at the front of the next run rather than left to be found
    /// among everything the owner has ever decided.
    /// </summary>
    public DateTime? DeliveredAt { get; set; }

    /// <summary>
    /// For <see cref="StewardEntryKind.BeforeRelease"/>: what kind of thing it is. Null on a note
    /// written before notes had kinds, which reads as <see cref="StewardReleaseKind.Note"/>.
    /// </summary>
    public StewardReleaseKind? Release { get; set; }

    /// <summary>
    /// When the owner ticked this off as read or dealt with. The owner's alone: no tool sets it, so
    /// a steward cannot clear its own notes out of the way of a release. For a
    /// <see cref="StewardEntryKind.Ruling"/>, when the owner saw it (kept or reversed it).
    /// For a <see cref="StewardEntryKind.TicketNote"/>, when the steward closed it.
    /// </summary>
    public DateTime? HandledAt { get; set; }

    /// <summary>For a <see cref="StewardEntryKind.Ruling"/>: the decision or document it rests on.</summary>
    public string? Basis { get; set; }

    /// <summary>
    /// For a <see cref="StewardEntryKind.Ruling"/>: when the owner reversed it, and in their words
    /// what should hold instead. A reversed ruling is no longer handed to runs; the reversal is,
    /// once, through <see cref="DeliveredAt"/>.
    /// </summary>
    public DateTime? ReversedAt { get; set; }
    public string? ReversedBecause { get; set; }

    /// <summary>
    /// For a <see cref="StewardEntryKind.Ruling"/>: the register's decisions it reads, comma
    /// separated. When one of them is replaced or withdrawn the ruling is flagged, rather than
    /// standing quietly on a decision that no longer holds. Null on a ruling made before rulings said.
    /// </summary>
    public string? Reads { get; set; }

    /// <summary>
    /// For a <see cref="StewardEntryKind.Learned"/> fact: its suggested note key while queued, and
    /// once placed, where it went ("new note x", "folded into x", "filed for review").
    /// </summary>
    public string? Placed { get; set; }
}

/// <summary>
/// What a project's steward carries from one run to the next, and what decides whether it runs.
/// <para>
/// A run starts from nothing but its slices, the board and the record. This row is not a note to
/// the next run - only when runs happened, why one is owed, and the day's count of tickets filed.
/// </para>
/// <para>
/// There used to be such a note: a free-text memo each run rewrote whole for the next. It grew to
/// most of its limit with repo facts, copies of the owner's answers and the steward's own unseen
/// precedents; a killed run lost everything since its last save; and free text never learned that
/// what it was about had finished. It was replaced by one rule: every piece of steward state
/// belongs to an object, is written by the call that creates it, and ends with that object - a
/// ticket note, an outcome's note, a ruling the owner can reverse, a learned fact folded into the
/// notes store, or the run summary. The briefing is built from that live state, so a run killed at
/// any point leaves the board as true as its last finished call. Do not bring the memo back.
/// </para>
/// </summary>
public class StewardState
{
    /// <summary>One row per project; the project's key is the row's.</summary>
    public string ProjectKey { get; set; } = "";

    /// <summary>
    /// Why a run is owed, or null when none is. Set by whatever changed (a ticket came for review,
    /// one blocked, the owner answered) and cleared when a run begins.
    /// </summary>
    public string? DueReason { get; set; }
    public DateTime? DueSince { get; set; }

    /// <summary>
    /// The due reasons the open run was handed at its start. They stay in <see cref="DueReason"/>
    /// until the run ends properly, and only then are they taken out, so a run that dies part-way
    /// leaves the project as due as it found it. Null while no run is open.
    /// </summary>
    public string? RunDueReason { get; set; }

    /// <summary>
    /// What a run that left nothing to file saw: the base branch's head, or with open slices a hash
    /// of it and their heads (StewardService.RestMarkAsync). While that is unchanged and nothing is
    /// due, there is nothing for a run to find, and none is started - a slice it left behind included.
    /// </summary>
    public string? RestingAtSha { get; set; }

    public DateTime? LastRunStartedAt { get; set; }
    public DateTime? LastRunEndedAt { get; set; }
    public string? LastRunSummary { get; set; }

    /// <summary>The local day the count below belongs to; a new day starts it again.</summary>
    public string? CreatedDay { get; set; }
    public int CreatedCount { get; set; }
}

/// <summary>Where one outcome of a slice stands, as its steward last judged it.</summary>
public enum StewardOutcomeState
{
    NotStarted,
    InProgress,
    Done,
}

/// <summary>
/// The steward's standing judgment on one outcome of one slice.
/// <para>
/// Which tickets deliver an outcome is on the tickets themselves (<see cref="Ticket.PlanOutcomes"/>),
/// and the board can count those. What it cannot count is whether they are ALL of it: an outcome
/// with two merged tickets may be finished or may be waiting on a third nobody has written yet.
/// That is a judgment, so it is recorded as one, here, and it is the only thing that calls an
/// outcome done.
/// </para>
/// </summary>
public class StewardOutcome
{
    public int Id { get; set; }
    public string ProjectKey { get; set; } = "";

    public int Unit { get; set; }

    /// <summary>The outcome's id in its spec, like <c>A2</c>.</summary>
    public string Outcome { get; set; } = "";

    public StewardOutcomeState State { get; set; }

    /// <summary>True while a ticket for this outcome is still to be written.</summary>
    public bool MoreToFile { get; set; }

    /// <summary>A line for the next run: what is left to file, and what it waits on.</summary>
    public string? Note { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// The owner's word that one flag on one ticket's change is not a reason for its steward's merge to
/// wait.
/// <para>
/// A flag marked owner stops a steward's merge every time it is raised, and a merge raises every
/// flag afresh - so without this an owner who said yes to the question could still only merge by
/// hand. An answer to a question is prose and cannot be made to mean this; a clearance is a row
/// with nothing to interpret. It is set by a REST route with no tool behind it, like everything
/// else that is the owner's.
/// </para>
/// <para>
/// It holds for the change the owner looked at, not for the ticket. <see cref="ChangeId"/> is the
/// branch's diff against its base with line numbers and blob ids left out, so a rebase that changes
/// nothing of the ticket's own keeps it, and any rework of the change lets it lapse.
/// </para>
/// <para>
/// A flag that says what it is about - its own <see cref="Services.StewardFlag.About"/>, or the
/// diff of the files it names - is cleared for that, not for the whole branch: the clearance also
/// records it (<see cref="About"/>) and keeps holding while the flag is raised with the same one,
/// whatever else the branch reworked. A rebase whose conflicts were resolved by hand in other files
/// lapsed it otherwise, and the owner was asked to clear what they had already read, unchanged.
/// </para>
/// </summary>
public class StewardClearance
{
    public int Id { get; set; }
    public string ProjectKey { get; set; } = "";
    public int TicketId { get; set; }

    /// <summary>The flag's name, as <see cref="Services.StewardFlag.Flag"/> raises it.</summary>
    public string Flag { get; set; } = "";

    /// <summary>See <see cref="Services.BranchChange.ChangeId"/>.</summary>
    public string ChangeId { get; set; } = "";

    /// <summary>What the flag was about when it was cleared (<see cref="Services.StewardService.FingerprintAsync"/>), or null for a flag about the whole change.</summary>
    public string? About { get; set; }

    /// <summary>The branch's tip when it was cleared, so the record can say which commit was seen.</summary>
    public string? Sha { get; set; }

    public DateTime At { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// What the owner has done about one slice: agreed it, and released it.
/// <para>
/// Whether a slice is agreed is never read from here - that is the spec's own status line, as
/// committed, and this row only remembers when the owner pressed the button that committed it.
/// Released is the owner's press that merges the slice's branch into the local base (or, for a
/// slice from before slice branches, their word that its work went out). It is what closes a
/// slice: its notes for a release are behind it, its decisions retire, and the page stops asking.
/// </para>
/// </summary>
public class StewardUnit
{
    public int Id { get; set; }
    public string ProjectKey { get; set; } = "";

    public int Unit { get; set; }

    /// <summary>When the owner agreed it from the board. Null when they agreed it by hand, in the file.</summary>
    public DateTime? AgreedAt { get; set; }

    /// <summary>
    /// The file it was agreed as. A slice's number is fixed once it is agreed, because tickets and
    /// outcomes carry it; a renamed or renumbered agreed slice is flagged rather than silently
    /// treated as a new one.
    /// </summary>
    public string? AgreedFile { get; set; }

    /// <summary>When the board filed its walk-through as a ticket, and which (piece 8).</summary>
    public int? WalkthroughTicketId { get; set; }

    /// <summary>When the owner said its work had been released. Null until then.</summary>
    public DateTime? ReleasedAt { get; set; }

    /// <summary>The base branch's head when it was released: what "released" meant that day.</summary>
    public string? ReleasedSha { get; set; }

    /// <summary>
    /// Its own branch (<c>slice/13-cards</c>), on a project with slice branches: cut from the base
    /// when the owner agreed it, and the base of every ticket of it until it is released
    /// (docs/slice-branches.md, section 2). Null on a project without them, and for a slice agreed
    /// before its project switched.
    /// </summary>
    public string? Branch { get; set; }

    /// <summary>
    /// The open slice this one is built on (docs/slice-branches.md, section 3): named in its spec's
    /// header, recorded when it was agreed, its branch cut from that parent's tip and kept up with
    /// it rather than with the base. Cleared when the parent is released, or when the owner re-cuts
    /// it from the base because the parent was abandoned.
    /// </summary>
    public int? ParentUnit { get; set; }

    /// <summary>
    /// When the owner abandoned it unreleased. Its spec says so, nothing more is filed against it,
    /// and its branch is kept until the owner deletes it.
    /// </summary>
    public DateTime? AbandonedAt { get; set; }
}

/// <summary>Where a <see cref="StewardDecision"/> came from.</summary>
public enum StewardDecisionSource
{
    /// <summary>The owner's answer to a question the steward asked.</summary>
    Question,
    /// <summary>One of a unit's decisions, settled by the owner and written into its spec under "Decided".</summary>
    Slice,
    /// <summary>A row of a plan document's own decisions section, from the day the plan was written.</summary>
    Plan,
    /// <summary>Recorded by the owner directly, from the register page.</summary>
    Owner,
    /// <summary>A standing word from the owner that answered no question.</summary>
    OwnerSaid,
}

/// <summary>
/// One decision in a project's register: what is true, what it applies to, and whether it still is.
/// <para>
/// The register is the one home of a decision's status (docs/slice-branches.md, section 6). Its
/// text is written once, when it is made, and is never edited: a decision that changes is a newer
/// one that replaces it, and the replacing is stored only on the newer one
/// (<see cref="StewardDecisionReplace"/>), so "replaced" is never written twice and cannot
/// disagree with itself. A spec's "Decided" section and the decisions file are copies written out
/// from here.
/// </para>
/// </summary>
public class StewardDecision
{
    public int Id { get; set; }
    public string ProjectKey { get; set; } = "";

    /// <summary>
    /// <c>#n</c>: one sequence per project, never reused. A unit's decision keeps the number its
    /// spec gave it; everything else takes the next one after the highest in use.
    /// </summary>
    public int Number { get; set; }

    /// <summary>What is true, in a sentence or two. Written once.</summary>
    public string Rule { get; set; } = "";

    /// <summary>A unit decision's short title, as its spec gives it.</summary>
    public string? Title { get; set; }

    /// <summary>
    /// What it applies to. A slice: that slice, and with outcomes too, comma separated, only those
    /// outcomes of it. No slice: a convention, or - for a decision made before slice branches - the
    /// project as a whole, which retired with the move.
    /// </summary>
    public int? PlanUnit { get; set; }
    public string? Outcomes { get; set; }

    /// <summary>
    /// A convention: a rule every slice keeps, never retired with one (docs/slice-branches.md,
    /// section 4). Never with a unit. Every new decision is either this or a slice's.
    /// </summary>
    public bool Convention { get; set; }

    /// <summary>
    /// On a feature-branch project, the feature branch it decides for: an answer to a question about
    /// one of that feature's tickets holds for every ticket of the feature. Never with a unit, never
    /// a convention. It retires, as a slice's does when the slice is released, once no ticket of the
    /// feature is open - derived, never written.
    /// </summary>
    public string? Feature { get; set; }

    /// <summary>
    /// Provisional: in force only until a named point. With <see cref="ProvisionalUnit"/>, until that
    /// unit of the same plan is built; without, until the owner says.
    /// </summary>
    public bool Provisional { get; set; }
    public int? ProvisionalUnit { get; set; }

    /// <summary>Withdrawn by the owner, with nothing in its place.</summary>
    public DateTime? WithdrawnAt { get; set; }
    public string? WithdrawnBecause { get; set; }

    public StewardDecisionSource Source { get; set; }

    /// <summary>The question it answered, by key, with the question and its options as they were asked.</summary>
    public string? QuestionKey { get; set; }
    public string? Question { get; set; }
    public string? OptionsJson { get; set; }

    /// <summary>Where it was read from or written to: a spec file, a plan document, a record line.</summary>
    public string? SourceRef { get; set; }

    /// <summary>The day it was made, which for an imported decision is the day its source says.</summary>
    public DateTime MadeAt { get; set; } = DateTime.UtcNow;
    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When its status last changed: recorded, withdrawn, or given something to replace. With
    /// <see cref="DeliveredAt"/> null, a change the next run is handed as news - for what reaches
    /// the register by no other road a run already watches (an answer, an instruction).
    /// </summary>
    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
    public DateTime? DeliveredAt { get; set; }

    /// <summary>
    /// The steward thinks this outlives its slice - a rule about money, data, or how every page
    /// behaves - and says why (docs/slice-branches.md, section 4, "Promoting at release"). Only a
    /// suggestion: the owner ticks what is kept when releasing the slice.
    /// </summary>
    public DateTime? PromoteSuggestedAt { get; set; }
    public string? PromoteWhy { get; set; }

    /// <summary>When the owner promoted it into the project's conventions file.</summary>
    public DateTime? PromotedAt { get; set; }

    /// <summary>
    /// Retired by the switch to slice branches (docs/slice-branches.md, piece 8): a decision for the
    /// whole project the owner did not keep as a convention, or one of an earlier plan's slices with
    /// nothing to derive it from. A slice's decisions retire with their slice and are never written here.
    /// </summary>
    public DateTime? RetiredAt { get; set; }

    public List<StewardDecisionReplace> Replaces { get; set; } = new();
}

/// <summary>One decision a newer one overrides, and in a line why. Kept only on the newer decision.</summary>
public class StewardDecisionReplace
{
    public int Id { get; set; }
    public int DecisionId { get; set; }

    /// <summary>The number of the decision replaced.</summary>
    public int Number { get; set; }
    public string Why { get; set; } = "";
}

/// <summary>
/// Something the owner told the steward to do for a while: "hold merges until that test is fixed".
/// Not a decision - it has an end, and it is never in the register. The steward closes it when its
/// end has come, and says how; the owner can close it at any time.
/// </summary>
public class StewardInstruction
{
    public int Id { get; set; }
    public string ProjectKey { get; set; } = "";
    public string Text { get; set; } = "";

    /// <summary>The condition that ends it, in the owner's words: "until the test is fixed".</summary>
    public string Until { get; set; } = "";
    public DateTime At { get; set; } = DateTime.UtcNow;

    /// <summary>When a run was first handed it. Until then it is news.</summary>
    public DateTime? DeliveredAt { get; set; }

    public DateTime? ClosedAt { get; set; }
    /// <summary>"steward" or "owner".</summary>
    public string? ClosedBy { get; set; }
    /// <summary>How its end came, or why the owner closed it.</summary>
    public string? ClosedNote { get; set; }
}

/// <summary>
/// An open item the owner left in an answer - "let's talk about a dynamic role" - recorded by the
/// steward against the decision it came with. It waits on the register page until a question or
/// an idea takes it up, or the owner drops it.
/// </summary>
public class StewardFollowUp
{
    public int Id { get; set; }
    public string ProjectKey { get; set; } = "";

    /// <summary>The decision whose answer left it.</summary>
    public int Decision { get; set; }
    public string Text { get; set; } = "";
    public DateTime At { get; set; } = DateTime.UtcNow;

    /// <summary>What took it up: "question:&lt;key&gt;" or "idea:&lt;file&gt;". Null while it waits.</summary>
    public string? CitedBy { get; set; }
    public DateTime? CitedAt { get; set; }

    /// <summary>When the owner dropped it, as nothing to take up.</summary>
    public DateTime? DroppedAt { get; set; }
}

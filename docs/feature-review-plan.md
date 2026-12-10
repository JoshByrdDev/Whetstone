# A whole-feature review before the feature's pull request

## The gap

A project that delivers by pull request can let a feature's tickets skip theirs
(`mergeIntoFeatureBranches`, `TicketGitService.MergeIntoFeatureBaseAsync`): each ticket on
`feature/<name>` is planned, built, QA'd, refined and signed off alone, then merged straight into
the feature branch and pushed. Every phase reads one ticket's diff. Nobody reads the combined
change until the feature's own pull request into the base - and there a person found what lives
*between* tickets: a rule one ticket added that another's path did not keep, a key one ticket
wrote that another matched by half, a default one computed on read that another read from storage.

## What was built

The review track already reads a branch against a target without owning it (`ReviewTarget`,
`review-pr`), and a review needs no pull request to exist (`PrId` is null until there is one). So
the whole-feature review is a peer-review ticket pointed at the board's own feature branch, and
nothing about the review track changes:

| Piece | Where |
|---|---|
| Filing: one open review per feature, queued at NeedsPeerReview, titled `Whole-feature review: <branch>`, its description listing the feature's tickets | `Services/FeatureReview.cs` (`FileAsync`) |
| Filed by itself when the feature's last open delivery ticket merges into it | `POST /api/tickets/{id}/git/merge-feature` -> `FeatureReview.AfterMergeAsync`; the result carries `featureReviewTicketId` and the merged ticket gets a system comment |
| Filed by hand (finished sooner, or another pass after a closed one) | `POST /api/projects/{key}/feature-review` `{ "branch": "feature/<name>" }`; the new-ticket form's peer review does the same without the ticket list |
| What the run does differently | `review-pr` skill, "A whole-feature review": read every listed ticket and its story, judge the combined diff against the stories, look where two tickets meet, run the five cross-path checks, and in Part B drive the crossings and the unchanged path |

`ReviewTarget.TargetBranch` is left null, so the review reads against the project's base - the
target of the pull request it runs ahead of - and on a project of several repos each repo's own.

## The feature's report, beside the review

The review finds what is wrong between the tickets. What it does not do is say what the feature now
does, which the owner otherwise learns by opening every ticket's Classroom analysis in turn. So the
same drain also queues a **feature report**: a slice's unit report (`Services/UnitReports`) pointed
at the feature branch - one Classroom document, with its walkthrough, written over the feature's
tickets' own analyses rather than by re-reading the code.

| Piece | Where |
|---|---|
| The subject: a feature in place of a slice number | `UnitSubject.OfFeature`; a stored report's `UnitReport.Feature` |
| Its tickets: the delivery tickets filed on the branch | `ProjectConfig.FeatureOf`, the steward's own rule |
| What it is ruled on: the tracker item the branch is named for (`feature/PROJ-123-name`), else one line per ticket | `FeatureStory`; what was read is kept in `UnitReport.Spec` |
| Its code: per repo, from where the feature left the base to origin's tip | `TicketGitService.FeatureRangesAsync`, kept in `UnitReport.RangesJson`; every diff, file and checkout of the report reads those |
| An analysis still describes a merged ticket only if written after it last left Implementing | `UnitMaterial.Pick` with `noTipMeansMoved`: a ticket merged into its feature has no tip of its own |
| Queued by itself with the review | `FeatureReview.AfterTicketMergedAsync` |
| Read and asked for from any ticket on the feature, and from its whole-feature review | `GET/POST/DELETE /api/features/report?project=&feature=`; "Read the feature's report" in the ticket drawer (`FeatureReportModal`) |

As for a slice, a report the board queued waits until every ticket is Done, and one a person asked
for runs over what is there and says what is not; any ticket whose analysis is missing or out of
date is studied first.

## Why these choices

- **The queue, not the Backlog.** It was first filed into the Backlog, on the reasoning that a
  feature drains and refills and only the owner knows when it is finished. In practice a parked
  review waited on the owner to notice it, and that wait was the slow part of every feature. So it
  is queued at NeedsPeerReview: one open review per feature means a second drain while it runs
  finds it rather than filing another, a drain after it is done files a fresh pass over what has
  landed since, and the review reads origin's feature branch at its own claim, so one filed early
  is not stale.
- **A review ticket, not the Classroom analysis.** The analysis is of one ticket's branch, gates
  that ticket's refinement, and feeds findings to a phase that can send the ticket back. A feature
  branch has no ticket of its own to send back; its findings become new fix tickets on the feature,
  which is what a peer review's staged comments already are to the owner.
- **No new column.** The review is recognised by its title, and the tickets it covers are in its
  description, written once at filing. A review filed by hand from the form is still a valid peer
  review of the branch, only without the ticket list.
- **Never on a project that merges locally** (`mergeInsteadOfPr`, TFVC): there is no pull request
  into the base to get ahead of. On a slice project, the slice's release is the equivalent gate.

```bash
dotnet test Whetstone.Tests -c Release --filter "FullyQualifiedName~FeatureBranchMerge"
```

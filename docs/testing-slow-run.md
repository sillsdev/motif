# The scheduled slow run

`.github/workflows/slow.yml` runs every day at 04:47 UTC and on manual dispatch (Actions, "Slow scale run", Run
workflow). It sets `MOTIF_SLOW_SCALE=1` and runs the tests below on `ubuntu-22.04`. `./test.ps1 -All`, which is the
merge gate and what `ci.yml` runs, does not set that variable, so those tests report as skipped there. Only this
run proves them.

## What only the scheduled run proves

Nine tests in `SIL.Motif.Tests.App`, selected by the trait `Category=SlowScale` plus the one layout test named below.
Eight carry `[SlowScaleFact]`, which skips unless `MOTIF_SLOW_SCALE=1`, and the trait.

| Test | What it pins |
|---|---|
| `ProgressiveDisplayTests.ExpandedDerivationTreeNavigatesSixtyChildrenInEachDirection` | derivation tree realizes only nearby children over 60 steps |
| `ProgressiveDisplayTests.RecentProjectMenuReachesTheLastOfTwoThousandProjects` | the recent-project menu pages through 2,000 projects |
| `Walkthrough.BaselineTextWordsDeserializeScaleTests.TwentyOneThousandSixHundredFourRowSelectionReportsFullDeserializeCost` | deserialize cost of a 21,604-row selection |
| `Walkthrough.LargeProjectScaleTests.LargeProjectCompletesTheFakeParserWorkflowWithinTimeAndMemoryBudgets` | time and memory budgets at representative project size |
| `Walkthrough.SelectionViewportScaleTests.RepresentativeSequentialRangesKeepActualDisplayModelsAndReaderReadsBounded` | display models and reader reads stay bounded at 21,604 rows |
| `Walkthrough.UnparsedLargeProjectScaleTests.LargeSelectionOpensScrollsAndReopensWithinMemoryBudgetsWithoutParsing` | memory budgets for a large unparsed selection |
| `TextsProposalChangesMemoryTests.ASixHundredEightyEightThousandWordProposalFindsItsMovesAsPositionsAndLetsAllOfThemGo` | 688,000 words: What Changed holds positions and counts and lets go |
| `TextsProposalMemoryTests.AStoredTrialIndexLooksUpASixHundredEightyEightThousandWordSelection` | 688,000 words: a stored Trial index looks up the selection within its budget |
| `LayoutInvariantSystemTests.EveryPageAndApplicableStateSatisfiesTheFullLightGrid` | the full layout grid |

The layout test also runs in the gate, but there it inspects only the tightest cell (640x600 at 150%). With
`MOTIF_SLOW_SCALE=1` it inspects all three cells (640x600 at 100%, 960x780 at 100%, 640x600 at 150%); the other two
run nowhere else. The 688,000-word What Changed and stored-index tests are in the table because it was moved out of the gate;
landing no longer proves their memory limits, and a regression in them shows within a day instead of at landing. The
Texts Proposal flip and Moved chip memory tests were deleted with the old shell (9b07cba34) and are no longer run.

The run also selects two named Commands tests, not the whole `Category=SlowScale` trait, so the Difference
measurement below stays out:

| Test | What it pins |
|---|---|
| `SourcePassageQueryTests.CebSizedIndexReportsWarmPageAndPendingPublicationCosts` | page and publication costs of a CEB-sized Source index |
| `SourceApprovalTests.TenThousandApprovalsInOneApplyTakeSeconds` | staging 10,000 approvals takes under 60 seconds, and so does their Dry Run and Apply together |

The approvals test carries `[SlowScaleFact]` because its wall-clock limits flaked on loaded machines in the gate.
The gate keeps `SourceApprovalTests.EachChapterIsReadAndWrittenOnceAnApplyAlsoWhenItEditsChaptersThatHaveApprovals`,
which counts chapter reads and writes and so holds without a clock.

`TextsProposalMemoryTests.ASixHundredEightyEightThousandWordTrialIsHeldAsValuesAWordWithoutAnyOfItsRows` also builds
688,000 words but takes about 5 seconds, so it stays in the gate.

## Runner memory

The moved tests built their Trials as arrays of 688,000 `AssessmentWordResult` rows, which is most of what
they held. Measured when three of them existed (Debug build, one test host running all three, a loaded
20-processor machine): peak resident set 1.2 GB. All ten tests then together in one host peaked at 2.0 GB.
The tests assert at most 40 MiB held above
the Trial and print far less (the `MEASURE` lines in the log). GitHub's published standard runners for a public
repository, `ubuntu-22.04` and `windows-latest`, have 4 vCPUs and 16 GB; for a private repository they have 2 vCPUs
and 8 GB. Either holds 2.0 GB with room to spare, so the remaining ones run on the hosted runner.

## Not in the run: the record import scale test

`RecordImportScaleTests.FiveThousandNewEntriesAndFiveHundredVariantsAreDryRunAndStagedAsOneProposal` (Commands) skips
without `MOTIF_RECORD_SCALE=1` and is in no run. It generates 5,000 new entries plus 500 variants as 5,500 `.fw.md`
files in sub-folders of 1,000, then times `import --dir` as a dry run and as a stage into one Draft, and logs
`RECORD_SCALE` lines to `record-import-scale.log` beside the test assembly. By hand:

```
MOTIF_RECORD_SCALE=1 pwsh ./test.ps1 -Project SIL.Motif.Tests.Commands -Filter "FullyQualifiedName~RecordImportScaleTests" -Configuration Release
```

Measured 2026-11-28 (Release, WSL2, 20 processors, load average about 30 from other lanes, one run, `nice -n 10 ionice -c 3`):

| Measure | Dry run | Stage |
|---|---|---|
| Wall time | 90 s | 117 s |
| Operations | 58,000 | 58,000 |
| Files created / refused | 5,500 / 0 | 5,500 / 0 |
| Allocated by the import call alone | 19.3 GB | 39.4 GB |
| Test host peak working set (includes generating the folder; not the import's own peak) | 421 MB | 990 MB |

After the #653 fix (Debug build, load average 15 to 21, one run) the same fixture allocated 3.2 GB in the dry run and
4.9 GB in the stage, taking 19.7 s and 30.0 s. The cost had been the lexicon-entry create, which read every entry of the
project several times per operation and so grew with the square of the folder. `MOTIF_RECORD_ENTRIES` runs a smaller
fixture, with a tenth as many variants.

A second change, the stage no longer tries the operations on a scratch copy a second time when the project is
unchanged since the preview, and each record file is read once, not twice. Release build, WSL2, one run each, load
average above 30, same machine:

| Measure | Before | After |
|---|---|---|
| Dry run allocated / wall time | 3.22 GB / 18.6 s | 2.38 GB / 19.1 s |
| Stage allocated / wall time | 4.85 GB / 29.1 s | 3.50 GB / 21.9 s |

The Draft is byte-for-byte the same size (34,252,213 bytes) before and after.

Generating the folder took 1.6 s. The Draft is 34.3 MB and the Proposal JSON 29.2 MB. That is 10.6 operations per
entry and about 500 bytes per operation, inside the design's estimates (40,000 to 75,000 operations, 15 to 40 MB), and
well under the caps of 10,000 files and 250,000 operations. Allocation is cumulative, not resident: the working set
is the figure that bounds a runner.

## Not in the run: the Commands Difference measurement

`ProposalDifferenceCommandsTests.ProducingADifferenceOverALargeWordListReportsMemoryAndRows` also skips without
`MOTIF_SLOW_SCALE=1` and builds a 688,000-word project store. It asserts only that producing the Difference
succeeds and prints its memory. It is hand-only: the workflow does not run it and nothing proves it.

The one local attempt did not finish. The test host went silent for the 10-minute hang timeout, on a machine at
load 90, and the largest process in that unfinished run reached 5.4 GB resident. That figure is not settled: it
comes from one run under heavy load that never completed, and the hang dump may have inflated it. It does show the
test could come close to the 8 GB of a private-repository runner, and its run time is unknown. Run it by hand with
the last command below. Add it to `slow.yml` and to `tools/Assert-SlowScaleRan.ps1` once a run on a quiet machine
finishes with a known peak.

## Running it on demand

```
$env:MOTIF_SLOW_SCALE = '1'
./test.ps1 -All -Project SIL.Motif.Tests.App -Filter 'Category=SlowScale|FullyQualifiedName~LayoutInvariantSystemTests.EveryPageAndApplicableStateSatisfiesTheFullLightGrid'
./tools/Assert-SlowScaleRan.ps1 -ResultsDirectory bin/Debug/test-results   # every test above passed
./test.ps1 -All -Project SIL.Motif.Tests.Commands -Filter 'FullyQualifiedName~SourcePassageQueryTests.CebSizedIndexReportsWarmPageAndPendingPublicationCosts|FullyQualifiedName~SourceApprovalTests.TenThousandApprovalsInOneApplyTakeSeconds'
./test.ps1 -All -Project SIL.Motif.Tests.Commands -Filter 'FullyQualifiedName~ProposalDifferenceCommandsTests.ProducingADifferenceOverALargeWordListReportsMemoryAndRows'   # the Difference measurement, by hand only
```

`tools/Assert-SlowScaleRan.ps1` names the tests the run must prove and fails unless each passed, because a skipped test reports
success. Add a new slow test to that list as well as marking it with `[SlowScaleFact]` and
`[Trait("Category", "SlowScale")]`. The list is curated by hand, because the trait also covers tests that skip on
other switches (`MOTIF_PROGRESS_BENCHMARK_FWDATA`) and the Difference measurement above. The script first checks the
list against the test sources and names any entry whose test no longer exists or no longer carries the trait, so
deleting or renaming a listed test fails the run with that name rather than a missing result. `./test.ps1` (a full
run) runs the same check as `tools/Assert-SlowScaleRan.Tests.ps1`, so the deletion fails at landing, not a day later;
`./tools/Assert-SlowScaleRan.ps1 -ListOnly` runs it alone. Delete or rename a listed test and its list entry in the
same change.

Some `Category=SlowScale` tests are deliberately not required. `slow.yml` selects the whole trait in the Worker and
Contract projects, so they run, but a skip or a missing result does not fail the run: `QuerySourceStoreTests`,
`AlloRepeatedFormTests`, `EntryDuplicateTests`, `FieldWorksTextsIndexScaleTests`, the `ProgressCapacityTests`
measurement and `ProgressSourceIdentityTests` in Worker, and `HypothesisQueryScaleTests` in Contract. They are
cost measurements or need an external data switch (`MOTIF_PROGRESS_BENCHMARK_FWDATA`) that the hosted runner does
not set, so requiring them would fail every run. A test whose pass the run must prove belongs in the list.

## Corpus text authoring measurement

`AuthorTextScaleTests.DraftDryRunAndApplyATwoHundredFiftyTwoThousandWordText` is a separate, hand-only
measurement. It skips unless `MOTIF_TEXT_SCALE=1`; neither `MOTIF_SLOW_SCALE` nor the scheduled slow run enables it.
It generates 252,000 words in 36,000 sentences and 2,000 paragraphs at runtime, with Free Translation and Notes,
stages a real Draft, then runs Dry Run on a file copy and Apply. Its `TEXT_SCALE` output records stage times,
allocated bytes, retained managed heap, working set before and after, cumulative process peak working set,
and serialized input, Draft and Proposal sizes. It asserts counts and effects, not machine-dependent timing.

```powershell
$env:MOTIF_TEXT_SCALE = '1'
./test.ps1 -All -Project SIL.Motif.Tests.Commands -Filter 'FullyQualifiedName~AuthorTextScaleTests'
```

## Landing

The workflow has not yet run on GitHub: it was validated by parsing only, and the same filtered commands were run
locally. The first dispatch comes after this lands; check that run before relying on the schedule.

Landing runs whole projects, with no filter. The slow run is the one deliberate exception: the tests above that
skip without `MOTIF_SLOW_SCALE=1`, which include the 688,000-word App tests, are not proven when a batch
lands, and neither are the two layout cells the gate leaves out. They are proven by the next scheduled run. Do not
run the slow set to land a batch, and do not treat its skips in `-All` as a gap to fill by hand. A slow-run failure
is a defect to file against the commit range since the last green run.

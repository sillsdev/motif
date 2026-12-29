# The scheduled slow run

`.github/workflows/slow.yml` runs every day at 04:47 UTC and on manual dispatch (Actions, "Slow scale run", Run
workflow). It sets `MOTIF_SLOW_SCALE=1` and runs the tests below on `ubuntu-22.04`. `./test.ps1 -All`, which is the
merge gate and what `ci.yml` runs, does not set that variable, so those tests report as skipped there. Only this
run proves them.

## What only the scheduled run proves

The run selects the whole `Category=SlowScale` trait in the Worker and Contract projects, and two named Commands
tests, so the Difference measurement below stays out. `./test.ps1 -All` does not set `MOTIF_SLOW_SCALE`, so these
report as skipped there.

Slow tests run one at a time (`test.ps1` turns xUnit's collection parallelism off under `MOTIF_SLOW_SCALE=1`):
tests in one process share the heap limit that loading a project sets, so neighbours would change each other's
figures and failures. The Trial of 10,000 approvals also has a selection of its own, so its peak memory is its own.

The two named Commands tests:

| Test | What it pins |
|---|---|
| `SourcePassageQueryTests.CebSizedIndexReportsWarmPageAndPendingPublicationCosts` | page and publication costs of a CEB-sized Source index |
| `ProposalListScaleTests.ListingAProjectWithManyLargeProposalsFinishes` | `motif proposals` over 64 large Proposals and their Trials, each list in its own process: it prints peak memory and time and warns over a limit |
| `SourceApprovalTests.TenThousandApprovalsInOneApplyDoLinearWork` | staging, Dry Run and Apply of 10,000 approvals grow linearly in allocated bytes against a quarter-size run |
| `SourceApprovalTests.ATrialOfTenThousandApprovalsIsQueuedAndRunWithoutCopyingTheProposal` | queueing and running a Trial of 10,000 approvals: the job input stays small; running out of memory fails it |
| `LargeLaneScaleTests.ADryRunTrialAndApplyOfALargeLanesDraft` | a Dry Run, Trial and Apply of a large lane's Draft (7,000 new stems, 6,000 of them with a derived word, 1,000 retargeted analyses) complete; it prints time and peak memory per step |

The approvals test carries `[SlowScaleFact]` because it runs the work at two sizes and takes minutes.
The gate keeps `SourceApprovalTests.EachChapterIsReadAndWrittenOnceAnApplyAlsoWhenItEditsChaptersThatHaveApprovals`,
which counts chapter reads and writes and so holds without a clock.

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
./test.ps1 -All -Project SIL.Motif.Tests.Commands -Filter 'FullyQualifiedName~SourcePassageQueryTests.CebSizedIndexReportsWarmPageAndPendingPublicationCosts|FullyQualifiedName~SourceApprovalTests.TenThousandApprovalsInOneApplyDoLinearWork|FullyQualifiedName~LargeLaneScaleTests.ADryRunTrialAndApplyOfALargeLanesDraft'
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
skip without `MOTIF_SLOW_SCALE=1`, are not proven when a batch
lands. They are proven by the next scheduled run. Do not
run the slow set to land a batch, and do not treat its skips in `-All` as a gap to fill by hand. A slow-run failure
is a defect to file against the commit range since the last green run.

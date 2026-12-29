# Apply one Proposal

`motif apply --proposal <id>` applies one Proposal to the FieldWorks project in one unit of work, then records a Receipt. A Proposal that is still a Draft is finalized first. It takes the same path as `apply --all-pending`: every change is checked once against the project, and a refused Apply reopens the Draft under the same id. FieldWorks is checked first: while it holds the project, Apply is refused before anything else is done.

## When to use it

Use it after reviewing a Proposal and trying it. The Proposal's latest Trial must be current: neither the Proposal nor the project may have changed since. Close the project in FieldWorks first, and reload it afterwards. A project saved by an older FieldWorks is refused with `project.unloadable` and left untouched: open it once in FieldWorks, then apply again.

Apply removes only what was reviewed. When it would remove an object that the Dry Run did not list and that no delete operation names, FieldWorks' library's own cleanup included, it stops with `apply.precondition-failed` (`unlisted-removal`), changes nothing, and says how many objects there are and what up to ten of them are, with their ids; the refusal's `ids` fact holds every id. `--force` does not override this. Run a new Dry Run, which lists them under `motif/removedObjects`, then apply again: the Trial stays current, and Apply takes the newest Dry Run of the same Proposal revision and Baseline. If it still stops, capture a new Baseline and try the Proposal again. A Dry Run does not run Answers, so it cannot list what an Answer removes: take that Answer out of the Proposal with [`remove-operations`](cmd:remove-operations).

## Example

```text
motif apply --proposal <id> --project <project> [--force | --no-trial] [--autonomous] [--receipt <file>] [--message <text>] [--note] [--lock-wait-timeout-ms <ms>] [--effects] [--json]
```

## An agent does not apply a person's approvals

An agent (MCP, `--autonomous` or `MOTIF_AUTONOMOUS`) never stages an approval, so an approval in a Proposal is one a person staged and has not applied: a word's approval or disapproval, a Source occurrence approve or clear, a `MotifApprovals` write or a person's Answer. When the Proposal holds any, Apply run by an agent is refused with `apply.person-approvals-need-person` before the Trial or gate is read, and nothing is changed. The message names the Proposal and the operation kinds; ask the person to run `motif apply --proposal <id> --project <project>` without `--autonomous`. A Proposal with none, such as one the agent made, applies to an agent as above. A person at the CLI is never refused.

An agent's Apply is also refused, with `apply.agent-changes-uncited`, when the Proposal holds a grammar change an agent staged without citing a Grammar Guide section; nothing is applied. Restage it with `--guide <section-id>`, or ask the person to apply it.

## Mode, message and note

Autonomous Apply requires a gate declared in `<project>.motif.toml`. Without one it refuses with `apply.gate-undeclared` and prints the exact TOML to add. Declare your gold word list as a named review set and list its id in `[gate] word-sets`; [project settings](cmd:config%20show) shows the format. The gate reuses the existing `[gain-gate]` policy and `[parsimony] block-on` list.

The newest Trial must have measured the required sets under the current declaration and have a saved `green` gate. When the parser cannot be located or launched, `apply.trial-gate` names `parser-unavailable`, the paths probed and why each failed; set `MOTIF_PANGLOSS_EXE` or put `pangloss` beside `motif`. Motif checks the loaded live project's semantic state and writing-system files under the Apply lease before writing. A changed project, word-set source or policy, missing or historical evidence, a failed or pending newest Trial, incomplete evidence, an unexpected loss, or a new second reading held for review is refused with `apply.trial-gate`. Motif does not fall back to an older green Trial. Capture a fresh Baseline after an external save, then start a fresh Trial. Inspect its named losses, stopped words and held words. If every loss is intended, run `motif proposal trial --refresh-report --expect-loss <file>` on that Trial (or give `--expect-loss <file>` when starting it): the gate is rebuilt from the retained evidence with no new parse, and only the named words are excused (a bare word only if it lost every Reading; see [Read a Trial report](cmd:proposal%20trial)). Apply takes no `--expect-loss`, `--expect-gold-doubled` or other declared-set flag (it refuses them and names this step): it uses exactly the sets recorded on the gate Trial's saved report, whether declared when the Trial started or afterwards, so there is one list to keep. The Apply result lists the losses as `waivedLosses` and echoes everything it used as `declaredSets` (`reportId`, `reportDigest`, `expectedLosses`, `goldDoubled` and a `digest` over them); the saved Receipt records the same digest, the judged report id and digest, whether each loss came at start time or after the Trial, and when. Compare that digest with the one you expect to verify the sets. It does not excuse an unnamed loss, incomplete measurement or a second-reading hold.

Every Receipt records how the Proposal was applied, `person` or `autonomous`, and a message. With no marker the mode is `person`, and the message defaults to the Proposal's label; `--message <text>` replaces it (one line, at most 128 characters). An agent declares Autonomous mode with `--autonomous` or by setting `MOTIF_AUTONOMOUS=1` in its environment, and an autonomous Apply is refused with `apply.message-required` unless it gives a `--message`; combining Autonomous mode with `--force` is refused with `apply.autonomous-force`.

`--lock-wait-timeout-ms <ms>` waits up to that long for another Apply on the same project to finish, then takes the project lock. Without it, or when the wait runs out, Apply refuses with `apply.in-progress` and exit code 3, naming the process that holds the project; repeat the command later. Exit code 0 means the changes were applied, so a script needs no check of the output text.

`--note` also writes one Notebook record of the "Motif change" type in the same unit of work as the changes: its title is the Proposal's label, and its text is the Rationale, the Receipt reference and the message. It is off by default. A later Proposal applied with `--note` writes its own note, and the earlier note remains.

## Guide-only and Notes-only Proposals

### Proposals that need no Trial

Autonomous Apply needs no green Trial gate for a Proposal that only registers or edits Sources, only adds writing systems after an existing vernacular one, or sets the active parser to `HC` and changes nothing else (a Trial parses with HermitCrab whatever that setting says). Nor does it need one for a Proposal whose every operation edits a Grammar Guide section (`guide add`, `guide edit`, `guide decide`, `guide move`, `guide refresh-tables`), adds a Guide source (`guide source add`) or edits the Note of a Text segment (`compose-edit-text-notes`): none reaches the grammar, the lexicon or a parse, so no word can be lost. Apply then needs no Trial (`apply --proposal` takes the Dry Run already bound by `dry-run`, as `--no-trial` does), no declared `[gate]` and no receipt, and still needs `--message`. One other operation, even a Guide section's abbreviation, puts the whole Proposal under the gate. The saved Proposal's operations decide this; no flag does.

## What it prints

Text output summarizes operation counts by kind, observed effects and warnings, then gives the path to the complete effects list under the project's worker-root `artifacts/effects` folder. Add `--effects` to print the list in the terminal. The JSON response has `ok`, `applied`, a one-line `summary` and the full `effects` array inside its `receipt`, with an `effectsSummary` alongside it. A Proposal that has not been tried is refused with `apply.trial-missing`; one that changed since its Trial is refused with `apply.trial-stale`, and one whose Trial content is missing, damaged or from another build is refused with `trial.content-unreadable`. A Trial holds only for the build that made it: one whose Motif source or PanGloss version differs from the running build, or that records none, is refused with `apply.trial-build-differs`, so run the Trial again. If the response contains `apply.reconciliation-needed`, reload and inspect the project because a write may have happened. When its message says the change was saved but not recorded, run `motif apply --proposal <id> --project <p>` again: Motif records the Receipt only if the project's applied log holds the Proposal with a matching intent digest, then reports it as already applied. While a reconciliation warning stands, a Proposal the log does not hold is refused; inspect the project, then capture a new Baseline. The refusal's `detail.cause` and `detail.causeSqliteCode` name the underlying failure.

## Readiness

Apply can be refused with `apply.not-ready` when the current Trial has no Correctness Assessment for this revision. A Correctness result with zero approved expectations supplies no comparison of approved readings. In a project with no stems, inspect the recorded parse results and comparisons. `--force` skips the Readiness reasons (see below); Autonomous mode refuses it, so collect the required evidence before applying. Apply reads the newest Correctness Assessment of the revision that leaves the Proposal ready, checking the newest ten at most and stopping at the first ready one; an older Assessment past those ten is not read. A Trial names any grammar the parser dropped with only a warning, such as an environment it could not read. When that dropped grammar is in what the Proposal adds or edits, the Trial is not clean, and Apply is refused with `apply.dropped-grammar` until it is fixed, in the Proposal or in FieldWorks, and the Proposal is tried again. When the parser could not check for dropped grammar, or the Trial was made before the check existed, the Trial says so and is not clean; Apply is then refused with `apply.not-ready` until the Proposal is tried again.

When the reason is "per-word correctness evidence is incomplete" because an approved analysis has a morph bundle with no Morph or no MSA (or no bundle at all), the refusal names each word, the analysis id and which bundle lacks what, and its `next` gives the retiring route: `compose-edit-analysis-decision {"decision":"unknown","analysis":"<analysis id>"}`, then apply again. Retiring an approval is person-only today, so an agent is refused with `compose.approve-person-only`; `--force` last is the person-only override. [`grammar check`](cmd:grammar%20check) lists the same analyses ahead of time. Readiness still blocks on them.

## `--force`

`--force` applies the Dry Run already bound by `dryrun` instead of the latest Trial's, and skips the Readiness reasons and the Trial build check (`apply.trial-build-differs`). It does not create or change an Assessment, and it does not bypass checks that the proposed changes still fit the current project: changes that no longer fit, or whose fit is uncertain, remain refused. Without a bound Dry Run the Apply is refused with `apply.dry-run-missing`. Autonomous mode refuses `--force` with `apply.autonomous-force`. `--receipt <file>` is still checked with `--force`.

## Related commands

See [Review a Proposal's changes](cmd:proposal%20review) and [Apply pending changes](cmd:apply%20--all-pending).

Each effect row names the verb that made it (`composer`, such as `compose-author-phoneme` or `import`) and the pending change it came from (`changeId`) beside the operations it links (`operationIds`), and `effectsSummary.byComposer` counts the effects per composer, with `unknown` for effects no composer recorded; the counts sum to `effectCount`. The Receipt keeps the composers and the objects each changed, so `motif proposals --applied --composer <verb>` lists them later. Composer, change id and operation ids are provenance: they are in no digest, so the effect digest is the same with or without them and a Receipt recorded before they were kept still verifies.

Apply does not report before/after project hashes. Its save check verifies the applied-log entry; the effect digest identifies the effects list.

The summary shows at most ten warnings, each limited to 240 characters, with total and omitted counts. Complete warnings remain in the effects list. Effects files expire after seven days; a per-project 64 MiB budget may remove files older than one day sooner.

## Require a Trial receipt

`--receipt <file>` makes Apply stop unless the file is a green Trial receipt for this Proposal's current revision, the current Baseline and this build of the gate rules: `apply.receipt-invalid` for a missing, edited or non-green file, `apply.receipt-stale` for a changed revision, Baseline, Trial, gate build or declared gate (a gate manifest, Selection or `[gate]` setting edited after the receipt). It is checked before the project is loaded, again against the loaded FieldWorks data (a save made after the Baseline is `apply.receipt-stale`), and also with `--force`.

## `--no-trial`

`--no-trial` only chooses which Dry Run is applied: the one already bound by `dry-run` rather than a Trial's, with the Readiness reasons checked from its Correctness Assessment. It folds in the deleted bare `apply <id>`, with the same Receipt and refusals, and it is accepted with `--autonomous`, where the green Trial gate still holds (`apply.trial-gate`) except for the Proposals listed under "Proposals that need no Trial" above. It does not go with `--force`, which skips Readiness as well.

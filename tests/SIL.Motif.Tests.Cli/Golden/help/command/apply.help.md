# Apply with Readiness override

This CLI command applies a Proposal using its already bound Dry Run. The optional `--force` switch lets a person proceed (Autonomous mode refuses it) when a Readiness reason remains.

A Proposal's Regression Selection word lists ([proposal regression](cmd:proposal%20regression)) are carried out with it, after the project is written. When the added words would take the Selection past its word limit, Apply stops before the project changes with `selection.regression-over-limit`; run it again with `--raise-limit <n>` (recorded with its reason and who, like `selection regression limit --set`) or `--set-aside <word>,<word>` (sets those Active words aside in this Apply). If the words could not be carried after the project was written, the note says which; run the same apply again to carry them.

## Usage

```text
motif apply <proposalId> --project <fwdata> [--force] [--autonomous] [--message <text>] [--note] [--effects] [--json]
```

Text output summarizes operation counts by kind, observed effects and warnings, then gives the path to the complete effects list under the project's worker-root `artifacts/effects` folder. Add `--effects` to print the list in the terminal. `--json` keeps the full `effects` array and adds an `effectsSummary` object.

After Apply has saved the project, the next Dry Run or Trial of another Proposal captures a new Baseline by itself. A save made outside Motif is different: a Dry Run is refused with `change.refresh-required` until you capture a new Baseline with `motif baseline capture` (in the window, Refresh).

## Readiness and `--force`

Without `--force`, Apply can be refused with `apply.not-ready` when its current evidence does not satisfy Readiness. A timing-only Trial supplies no Correctness Assessment. A Trial that requests Correctness can record a result with zero approved expectations; that result supplies no comparison of approved readings. In a project with no stems, inspect the recorded parse results and approved comparisons before deciding whether to proceed. Apply and the Review window read the newest Correctness Assessment of the revision that leaves the Proposal ready, checking the newest ten at most and stopping at the first ready one; an older Assessment past those ten is not read. A Trial names any grammar the parser dropped with only a warning, such as an environment it could not read. When that dropped grammar is in what the Proposal adds or edits, the Trial is not clean, and Apply is refused with `apply.dropped-grammar` until it is fixed, in the Proposal or in FieldWorks, and the Proposal is tried again. When the parser could not check for dropped grammar, or the Trial was made before the check existed, the Trial says so and is not clean; Apply is then refused with `apply.not-ready` until the Proposal is tried again.

`--force` skips the Readiness reasons for this command. It does not create or change an Assessment, and it does not bypass checks that the proposed changes still fit the current project. Changes that no longer fit, or whose fit is uncertain, remain refused.

## Mode, message and note

Autonomous Apply requires a gate declared in `<project>.motif.toml`. Without one it refuses with `apply.gate-undeclared` and prints the exact TOML to add. Declare your gold word list as a named review set and list its id in `[gate] word-sets`; [project settings](cmd:config%20show) shows the format. The gate reuses the existing `[gain-gate]` policy and `[parsimony] block-on` list.

The newest Trial must have measured the required sets under the current declaration and have a saved `green` gate. When the parser cannot be located or launched, `apply.trial-gate` names `parser-unavailable`, the paths probed and why each failed; set `MOTIF_PANGLOSS_EXE` or put `pangloss` beside `motif`. Motif checks the loaded live project's semantic state and writing-system files under the Apply lease before writing. A changed project, word-set source or policy, missing or historical evidence, a failed or pending newest Trial, incomplete evidence, an unexpected loss, or a new second reading held for review is refused with `apply.trial-gate`. Motif does not fall back to an older green Trial. Capture a fresh Baseline after an external save, then start a fresh Trial with `--wait`. Inspect its named losses, stopped words and held words. If every loss is intended, run `motif proposal trial --refresh-report --expect-loss <file>` on that Trial (or give `--expect-loss <file>` when starting it): the gate is rebuilt from the retained evidence with no new parse, and only the named words are excused (a bare word only if it lost every Reading; see [Read a Trial report](cmd:proposal%20trial)). Apply takes no `--expect-loss`, `--expect-gold-doubled` or other declared-set flag (it refuses them and names this step): it uses exactly the sets recorded on the gate Trial's saved report, whether declared when the Trial started or afterwards, so there is one list to keep. The Apply result lists the losses as `waivedLosses` and echoes everything it used as `declaredSets` (`reportId`, `reportDigest`, `expectedLosses`, `goldDoubled` and a `digest` over them); the saved Receipt records the same digest, the judged report id and digest, whether each loss came at start time or after the Trial, and when. Compare that digest with the one you expect to verify the sets. It does not excuse an unnamed loss, incomplete measurement or a second-reading hold.

Every Receipt records how the Proposal was applied, `person` or `autonomous`, and a message. With no marker the mode is `person`, and the message defaults to the Proposal's label; `--message <text>` replaces it (one line, at most 128 characters). An agent declares Autonomous mode with `--autonomous` or by setting `MOTIF_AUTONOMOUS=1` in its environment, and an autonomous Apply is refused with `apply.message-required` unless it gives a `--message`; combining Autonomous mode with `--force` is refused with `apply.autonomous-force`. The window always records `person`.

`--note` also writes one Notebook record of the "Motif change" type in the same unit of work as the changes: its title is the Proposal's label, and its text is the Rationale, the Receipt reference and the message. It is off by default. A later Proposal applied with `--note` writes its own note, and the earlier note remains.

Apply is not available to MCP clients. The other Released paths are [Apply one Proposal](cmd:apply%20--proposal) and [Apply pending changes](cmd:apply%20--all-pending).

After a Trialled Proposal is applied, Apply compares the applied project's grammar semantic digest, the one Baseline capture uses, with the digest of the grammar the Trial parsed. It reports `parity: { trialGrammarDigest, appliedGrammarDigest, equal }` in the JSON and text output. When `equal` is true, the Trial's after-evidence is the applied project's evidence by construction, so no `assess` is needed to prove it. When it is false, `differingObjects` lists up to 20 canonical ids that differ, or `reason` says why the Trial's grammar could not be read. `parity.excluded` names what equality does not prove: the parser binary and version, the parse time and work limits, writing-system LDML other than the default vernacular's main and punctuation character sets and the order of the current vernacular and analysis lists, and files outside the project model. The digest does cover the whole ParserParameters XML and every lexical, morphological and phonological object the parser reads, including wordform spelling status. `parity` is absent when the Apply had no Trial after-evidence.

Each effect row names the verb that made it (`composer`, such as `compose-author-phoneme` or `import`) and the pending change it came from (`changeId`) beside the operations it links (`operationIds`), and `effectsSummary.byComposer` counts the effects per composer, with `unknown` for effects no composer recorded; the counts sum to `effectCount`. The Receipt keeps the composers and the objects each changed, so `motif proposals --applied --composer <verb>` lists them later. Composer, change id and operation ids are provenance: they are in no digest, so the effect digest is the same with or without them and a Receipt recorded before they were kept still verifies.

Apply does not report before/after project hashes. Its save check verifies the applied-log entry; the effect digest identifies the effects list.

The summary shows at most ten warnings, each limited to 240 characters, with total and omitted counts. Complete warnings remain in the effects list. Effects files expire after seven days; a per-project 64 MiB budget may remove files older than one day sooner.

## Guide-only and Notes-only Proposals

Autonomous Apply needs no green Trial gate for a Proposal whose every operation edits a Grammar Guide section (`guide add`, `guide edit`, `guide decide`, `guide move`, `guide refresh-tables`) or the Note of a Text segment (`compose-edit-text-notes`): none reaches the grammar, the lexicon or a parse, so no word can be lost. Apply then needs no Trial, no declared `[gate]` and no receipt, and still needs `--message`. One other operation, even a Guide section's abbreviation, puts the whole Proposal under the gate. The saved Proposal's operations decide this; no flag does.

## Foreground-only

`--no-background` applies without queuing the Source index refresh and without waking the job runner. The Source index reads as pending until a later `baseline capture` or Apply without the switch refreshes it. A runner start does not.


## Require a Trial receipt

`--receipt <file>` makes Apply stop unless the file is a green receipt written by `proposal trial delta --write-receipt` for this Proposal's current revision, the current Baseline and this build of the gate rules: `apply.receipt-invalid` for a missing, edited or non-green file, `apply.receipt-stale` for a changed revision, Baseline, Trial, gate build or declared gate (a gate manifest, Selection or `[gate]` setting edited after the receipt). It is checked before the project is loaded, again against the loaded FieldWorks data (a save made after the Baseline is `apply.receipt-stale`), and also with `--force`.

# Read a Trial report

`proposal trial` reads the saved report of a Proposal's Trial, with the gate's answer. It reads stored evidence, does not rerun the parser, and needs no developer setting. As text it prints one short page; with `--json` it answers at most 8 KB of JSON. A longer list is written to a file, never cut.

```powershell
motif proposal trial --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" <proposalId> --json
```

With no selector the command reads the gate Trial for this Proposal: the newest gating Trial. `--job <id>` or `--report <id>` picks another, and `--latest` alone reads the newest job's id, status and `reportId` without the report. A Trial that measured only a chosen word list never replaces the gate Trial; when a newer one exists the answer names it in `latestWorkingSetTrial`.

## The page

Without `--json`, the command prints what needs your decision, then what the change does, on at most 25 lines. The JSON carries the same page as `page` (`heading`, `decisions`, `changes`, `notes`, `fullReport`), and so does `motif_proposal_trial`.

The page asks the checks `apply --proposal` itself makes, for the one reading it: a person or an agent. Its heading is one of three.

- `Nothing needs you.` those checks pass now, the report is current and no [Alert](cmd:trial) marks an approved reading lost, a misspelled word now read or a disapproved reading gained.
- `n decisions for you.` the first is Apply's refusal, in Apply's own words, with the command that settles it; Apply may have more behind it. Where the gate refuses the Trial the page reports, its holds are asked one by one instead. An out-of-date report, the Alerts and the gate's holds follow.
- `Not known whether Apply would go through:` and why, when the project, the store or the Alerts could not be read, or FieldWorks has the project open.

Where the Grammar Guide holds an ambiguity pattern, or the Proposal changes one, the page tries the change on a private copy and refuses a stale or dangling pattern link as Apply would; nothing is saved. A project with no Research Notebook gets a note, because `apply --note` is refused there. The answer holds for now: Apply checks the project again when it runs, and what only a running Apply can find (another writer, a failed save) is not checked by the page. Without an ambiguity pattern the change is not run, so a removal or effect the Dry Run did not list, or an operation that fails while it runs (`apply.drift`), is found only by Apply. A declined, withdrawn or superseded Proposal gets one line and no questions about its words (an agent on the CLI is offered `reopen`); an applied one gets a note saying so. Coverage that an Apply would not record is a note.

There is one question for each thing to decide, with the words it covers (the most used first) and one command per answer. A later file of one kind replaces the earlier one, so there is one question per kind of file and that file must hold every word of it, and any line you gave before. `--expect-gold-doubled` and `--expect-open` take `word<TAB>why` lines; `--expect-lost-reading` takes `word<TAB>why`, or one `cause<TAB>why` line per cause, which the question prints. A rise in parser work is accepted with `--expect-work "<reason>"`. Second readings that only split a listed word are grouped apart after the other second readings and accepted together with `--expect-split-listed "<reason>"` (the mark does not say each split is right, and every word stays visible). With more than three questions the page names the command (`--limit 200`) that prints as many as fit. `Not sure` records a comment on the Proposal; the Trial stays held. The whole word lists are in the file that `--out <file.jsonl> --select report,rows` writes.

What the change does is counted once per word, by its most serious change: can no longer be read; can no longer be split into the grammar's sounds; loses a reading; keeps the same parts with other grammatical information or another meaning; was not finished or not tested, so what changed is not known; gains another reading; gains a second reading that splits a listed word (always shown after other new second readings); loses a duplicate reading only; can now be read. A word that loses a duplicate and gains a reading is counted as gaining.

Uses are running words in the project's Texts. A figure Motif does not have is named as unknown, never shown as 0; a word of a writing system other than the default one has unknown uses. Meanings are read from the Baseline the Trial was measured on. When that is no longer the current one, or a sense is not in it or not known, the page says so and prints no other sense in its place.

When the Proposal removes an entry or sense, or drops a comma-, semicolon-, or slash-separated part of a sense gloss in any writing system, the page adds an informational line under `changes` (never `decisions`) and the full report carries `meaningLosses`: the words across every counted Text and dictionary example sentences (`dictionary examples`) that read through the changed sense, most used first with `nowhereElse` words (where no surviving reading supplies the dropped gloss part in the same writing system) prioritized ahead of words that keep that meaning elsewhere. It never gates Trial or Apply and is omitted when nothing was removed or shortened.

The page is shortened to fit the answer: fewer words named, then clipped words and meanings, and it says how many are not named. Counts, questions and commands are never cut; if even that does not fit, the answer keeps its figures and gives only the page's heading and where to read the rest.

A report saved without the counts still opens and says so; `--refresh-report` counts them. In the rows, a word that keeps a reading but lost one has the cause `lost-reading/same-parts-another-meaning`, `lost-reading/same-parts-other-grammar`, `lost-reading/duplicate-gone` or `lost-reading/reading-gone`. A duplicate has the same entries, senses and grammatical information as a reading that remains. These compare ids, so two separate entries that read alike count as a reading gone.

## Read

The answer is `motif.trial.summary.v1`: the identity and pins, `freshness.relation`, `gate` (`state`, `reason`), `affected` (counts and `fallbackCount`, `fallbacksByCode` and `fallbacksOmitted` for refused screen queries, with the full `fallbacks` list only in `--out --select report`), `declaredGate` (compact digests, `declaredSets.digest` whole, and at most 5 named sets), `retirementAttestation` (at most 5 `waivedWords` and `unresolvedWords`; full arrays stay in `--out --select report`), `lossDeclarations` (counts per list and `declaredUtc`; full arrays stay in `--out --select report`) and the counts. `counts.partialLosses` and `counts.undeclaredPartialLosses` count words that lost at least one reading (excluding pure sense-only widenings, feature-only changes, affix allomorph swaps, and narrowed unresolved stem senses) and still have others; this is advisory and never a hold (`proposal trial --out <file.jsonl>` lists the rows and what each word still reads). `counts.featureOnlyChanges` (`words`, `changes`) counts apart the words whose readings changed only their feature values. `counts.allomorphOnlyChanges` (`words`, `changes`) counts apart words whose readings swapped only an affix allomorph. `counts.senseReducedChanges` (`words`, `changes`) counts apart words whose readings narrowed unresolved stem senses. `counts.stopped` is the exact stopped count, and `top.stopped` names at most 25 of them whatever `--limit` is. Each `top.*` list (`unexpectedLosses`, `stopped`, `lost`, `held`, `open`, `noLongerOpen`) shows its first `--limit` words (1 to 200, default 5) and `omitted`, the count left out. A header that alone passes 8 KB is refused as `trial.summary-over-budget`; write the whole report instead.

The whole report's `gate.holds` (`row.report.gate.holds` in the `--out` file) lists why the gate is not green, each with its `kind`, `count`, up to 20 `words`, `remedy` and the `waiver` option that would cover it (or null); it is empty for a green gate. A report saved by an earlier build has no `holds` field, which says nothing about its holds: read its `reason`, or add `--refresh-report` to get a report that has them.

`coverageNotice` appears only when an Apply of this Trial would record no token or type coverage: it says why and names the one command that fixes it ([grammar progress](cmd:grammar%20progress)). It is a notice and never holds an Apply.

## Write the whole report

`--out <file.jsonl>` writes one JSON object per line and answers with a receipt: `path`, `rows`, `bytes`, `sha256`, `written`, `reportId`, `reportDigest`, `trialJobId`, the attestation counts, `stoppedRows` (for `rows` or `stopped`), `gainedRows` (for `gained`), `lostRows` (for `lost`) and, for `rows`, `retirementRows`, `signatureRows`, `witnessRows` and `lossLists`.

- Line 1 is `{"kind":"report","row":{"state":…,"report":{…},"gate":{…}}}`. The stored report is `row.report`, with every list in full (`row.report.heldWords`, `row.report.doubledWords`, `row.report.splitListedWords`, `row.report.openWords`, `row.report.gate.*`, `row.report.losses.*`, `row.report.regressions`). To print one list from a file written with `--select report`: `jq '.row.report.openWords' trial.jsonl`.
- `row.report.stoppedWords` is capped at the first 25 stopped cases (case key, then side); `stoppedWordsTotal` is the exact count. Every stopped case is a `{"kind":"stopped","row":...}` line, streamed from the retained cases (so it needs the report detail; `--select report` writes none, while `--select stopped` or `--select report,stopped` streams every `stopped` row without writing `retirement`, `loss` or `witness` rows).
- `{"kind":"gained","row":...}` lines list only newly parsed wordforms (no reading before, at least one after) with their added readings; `{"kind":"lost","row":...}` lines list only newly unparsed wordforms (at least one reading before, none after) with their retired readings. Both read the Trial's retained evidence via the unchanged-row fast path so inspecting gained or lost words avoids a full `--select report,rows` dump. For per-reading filters (entries, slots, mechanisms, alerts, Guide links), run `motif query readings --project <fwdata> --in trial:<jobId> --at trial:<jobId> --vs baseline --where "change has gained"` (or `change has lost`).
- `{"kind":"retirement"|"signature"|"loss"|"witness","row":...}` lines follow. A `witness` row is one measured word with its forms and Readings on both sides. In saved rows, a morpheme's `senseCandidates` are listed in the dictionary entry's sense order (including sub-senses), while reading identity stays independent of sense order.
- `--select` takes any comma-separated combination of `report` (line 1), `rows` (every row line), `stopped` (`{"kind":"stopped","row":...}` lines only), `gained` (newly parsed wordforms) and `lost` (newly unparsed wordforms); the default is `report,rows`, `report` with `--refresh-report`. Standalone values write TSV declaration files: `open` (`--expect-open`), `doubled` (`--expect-gold-doubled`) and `lost-readings` (`--expect-lost-reading`). `written` names what the file holds, such as `report,rows` or `gained`. `--select report` writes line 1 only; `--select report,stopped` writes line 1 and every `stopped` line.

The file is written to a temporary name and renamed into place, so a failure leaves no partial file. `--limit` is refused with `--out`.

## Write declaration templates

The declaration writers export TSV files directly from a finished Trial so you do not have to hand-author them from JSONL:

- `--out doubled.tsv --select doubled` writes every unwaived word in `heldWords` and `doubledWords` as `word<TAB>` (empty reason), preserving any already-waived `word<TAB>reason` lines from `heldWaivedWords`.
- `--out lost-readings.tsv --select lost-readings` writes every undeclared cause in `losses.lostGoldReadings` as `cause<TAB>` (empty reason), preserving any already-declared `cause<TAB>reason` lines.

An empty reason keeps holding the gate: passing an unedited template to `--refresh-report --expect-gold-doubled` or `--refresh-report --expect-lost-reading` (or `motif trial`) is refused until every line has its real reason after the TAB.

## Keep a list of words that stay open

The gate holds while an approved or gold word has no reading before or after the change. For words that are meant to stay that way, keep one `--expect-open` file and give it to every Trial:

1. Once, write the file from a finished Trial: `motif proposal trial --project <fwdata> <proposalId> --out open.txt --select open`.
2. Review it. Delete each word that ought to parse, and give each other line its reason after the TAB.
3. Clear that Trial without a parse: `motif proposal trial --project <fwdata> <proposalId> --refresh-report --expect-open open.txt`.
4. Give the same file to each later Trial: `motif trial --project <fwdata> <proposalId> --expect-open open.txt`.

A listed word that now has a reading does not hold. The report names it under `noLongerOpen` (`declaredOpenButRead` in the whole report); delete its line, so the file only shrinks. A new open word holds until you add its line.

## The changed Readings

The summary's `top.lost` and `counts` come from the Readings the Trial retained. The command judges nothing beyond the report's `gate` and exits 0 whenever it could read the report: a script reads `gate.state` for the answer. To see each changed Reading, use `--out` or [Read grammar and Trial rows](cmd:query%20subject).

The gate holds a doubled word unless an approved Ambiguity Pattern accepts it: its readings map one to one onto the forms of one approved pattern of the Trial's Baseline, no person has disapproved an analysis of it and the assistant has not recorded an Agent Disapproval on one that no person approved. A third reading, even one that differs only in allomorph, leaves it held. A pattern never excuses a lost Reading.

## Refresh the report

`--refresh-report` rebuilds the report from the retained evidence with no new parse, so what you intended can be declared after the Trial has finished:

- `--expect-loss <file>` declares intended losses, one per line: `word`, `word\treason`, `word\tanalysisId` or `word\tanalysisId\treason`, or headered TSV. Column 2 of two is read as an id, and never as a reason, when it starts `sha256`, is a run of 16 or more hex digits, is a GUID, or is a marked Motif id (`@allomorph:<id>`, `msa:<id>`); otherwise it is a reason. On a line of three columns, or under a header naming `analysisId`, it is the id, and an empty one means none. An id that is not lowercase `sha256:` and 64 hex digits, or one outside the id column (a GUID too), is refused with its line number. Reasons are kept with later declarations. A line with an id excuses only the lost Readings named: an id the word did not lose excuses nothing, never the whole word, and `report.lossDeclarations.refused` says `analysis-id-not-lost`.
- `--expect-open <file>` declares approved or gold words meant to stay without a reading: word, TAB, reason lines (optional `word\treason` header). `--out <file> --select open` writes every word the report holds or already excuses, so the file replaces an earlier list whole, except for a listed word this Trial did not judge: compare before you replace yours. A report that does not record which words have no reading is refused as `trial.open-words-not-recorded`: run the Trial again. There `counts.open` is `null`, so `0` always means none.
- `--expect-gold-doubled <file>` declares intended second readings or new double readings outside the approved words: word, TAB, reason lines (optional `word\treason` header), as `motif trial` reads them. `--out doubled.tsv --select doubled` exports the template with empty reasons for undeclared words (preserving existing reasons).
- `--expect-capped <file>` declares words expected to stop on a parser budget: `word`, `word\treason`, or headered TSV (`word\treason`).
- `--expect-lost-reading <file>` declares lost readings: `cause\treason` or `word\treason` lines (optional `cause\treason` or `word\treason` header). `--out lost-readings.tsv --select lost-readings` exports the template with empty reasons for undeclared causes (preserving existing reasons).
- `--expect-work "<reason>"` declares that a rise in parser work above the limit is meant ([Trial a Proposal](cmd:trial)). It takes a reason, not a file; a later reason replaces the earlier one.
- `--expect-split-listed "<reason>"` declares that the new second readings that split a listed word (`row.report.splitListedWords`) are accepted together on this Trial. It takes a reason, not a file; a later reason replaces the earlier one. Every word stays visible in `splitListedWords`, and other new second readings stay held unless declared individually with `--expect-gold-doubled`.

| Flag | Accepted TSV columns (optional header row) |
| --- | --- |
| `--expect-loss` | `word`, `word\treason`, `word\tanalysisId` (id starts `sha256:`), `word\tanalysisId\treason`, or headered `word\treason` / `word\tanalysisId\treason` |
| `--expect-capped` | `word`, `word\treason`, or headered `word\treason` |
| `--expect-open` | `word\treason` (reason required) |
| `--expect-gold-doubled` | `word\treason` (reason required) |
| `--expect-lost-reading` | `cause\treason` or `word\treason` (reason required) |

Each excuses only the words it names, as the same flag of `motif trial` does, and the report still counts and lists every such word. A declared word that neither doubled nor stopped excuses nothing; a declared capped word that parsed is listed in `declaredCappedButParsed`. No declaration here excuses a lowercase form that stopped parsing or was not measured, or a negative-set word that newly parses; those need a new Trial ([declared gate](cmd:config%20show)). An empty file declares nothing. Anyone who may read the Trial this way, a person or an agent, on the CLI or through MCP, may declare.

A refresh replaces the after-Trial list of each kind it names and keeps the other kinds, so a refresh with only `--expect-capped` keeps earlier losses and second readings; give an empty file to withdraw a kind of word list. What the Trial was queued with always stands. The report's `laterDeclarations` records each kind's lines, who declared them, when, and any declared word the Trial did not measure; the summary counts them, and Apply's result and Receipt carry them.

A declaration is refused for a Trial that measured only a chosen word list, one made by another Motif or PanGloss build, one whose retained evidence is gone, or, with `--expect-declared-sets <digest>`, one that gated other sets. With `--out` and no `--select`, a refresh writes line 1 only; `--select rows` or `--select report,rows` writes the rows too. Line 1 carries `lossDeclarations` and `laterDeclarations` whole. The answer of a refresh states `totalSeconds` and `phases`: `load`, `classify`, `digest`, `store`, `alerts` and `write-out`.

## Refusals

`trial.check-invalid` for a flag combination that cannot work (it lists the allowed flags), `trial.none`, `trial.summary-over-budget` and `trial.export-unavailable`. Nothing is written when one of these is returned.

A report is current when it belongs to the newest completed Trial, its Proposal and Baseline identities match, and the active parser executable matches both checkpoint digests. A missing parser gives the freshness reason `parser-unavailable`; set `MOTIF_PANGLOSS_EXE` or put `pangloss` beside `motif`. No red flags means only "not bad", never "good". Autonomous Apply judges the same gate Trial and needs a [declared gate](cmd:config%20show).

An MCP caller may write `--out` only inside the worker root (`MOTIF_WORKER_ROOT`) or the `motif-out` folder of the system temp folder, after symlinks are followed; any other path is refused with `read.out-outside-allowed-roots`, which names those folders. A command-line agent (`--autonomous`) or person may write wherever the operating system permits; a refused write returns `read.out-unwritable`. For every agent (MCP or `--autonomous`), an existing file is kept unless `--force` is given, and `--force` replaces only a file Motif wrote that is unchanged since (`read.out-not-motif-file` otherwise); `.motif-out-receipts.json` is Motif's own ledger and no `--out` may name it (`read.out-reserved-name`), and no call replaces a directory (`read.out-is-directory`).

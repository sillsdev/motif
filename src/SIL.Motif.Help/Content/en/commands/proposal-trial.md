# Read a Trial report

`proposal trial` reads the saved report of a Proposal's Trial and judges it. It reads stored evidence, does not rerun the parser, and needs no developer setting. Every answer is JSON of at most 8 KB; a longer list is written to a file, never cut.

```powershell
motif proposal trial --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" <proposalId> --json
```

With no selector the command reads the gate Trial for this Proposal: the newest gating Trial. `--job <id>` or `--report <id>` picks another, and `--latest` alone reads the newest job's id, status and `reportId` without the report. A Trial that measured only a chosen word list never replaces the gate Trial; when a newer one exists the answer names it in `latestWorkingSetTrial`.

## Read

The answer is `motif.trial.summary.v1`: the identity and pins, `freshness.relation`, `gate` (`state`, `reason`), `declaredGate`, `retirementAttestation`, `lossDeclarations` and the counts. `counts.partialLosses` and `counts.undeclaredPartialLosses` count words that lost at least one reading (excluding pure sense-only widenings) and still have others; this is advisory and never a hold (`proposal trial --out <file.jsonl>` lists the rows and what each word still reads). `counts.stopped` is the exact stopped count, and `top.stopped` names at most 25 of them whatever `--limit` is. Each `top.*` list (`unexpectedLosses`, `stopped`, `lost`, `held`, `open`, `noLongerOpen`) shows its first `--limit` words (1 to 200, default 5) and `omitted`, the count left out. A header that alone passes 8 KB is refused as `trial.summary-over-budget`; write the whole report instead.

The whole report's `gate.holds` (`row.report.gate.holds` in the `--out` file) lists why the gate is not green, each with its `kind`, `count`, up to 20 `words`, `remedy` and the `waiver` option that would cover it (or null); it is empty for a green gate. A report saved by an earlier build has no `holds` field, which says nothing about its holds: read its `reason`, or add `--refresh-report` to get a report that has them.

## Write the whole report

`--out <file.jsonl>` writes one JSON object per line and answers with a receipt: `path`, `rows`, `bytes`, `sha256`, `written`, `reportId`, `reportDigest`, `trialJobId`, the attestation counts, `stoppedRows` (for `rows` or `stopped`) and, for `rows`, `retirementRows`, `signatureRows`, `witnessRows` and `lossLists`.

- Line 1 is `{"kind":"report","row":{"state":…,"report":{…},"gate":{…}}}`. The stored report is `row.report`, with every list in full (`row.report.heldWords`, `row.report.doubledWords`, `row.report.openWords`, `row.report.gate.*`, `row.report.losses.*`, `row.report.regressions`). To print one list from a file written with `--select report`: `jq '.row.report.openWords' trial.jsonl`.
- `row.report.stoppedWords` is capped at the first 25 stopped cases (case key, then side); `stoppedWordsTotal` is the exact count. Every stopped case is a `{"kind":"stopped","row":...}` line, streamed from the retained cases (so it needs the report detail; `--select report` writes none, while `--select stopped` or `--select report,stopped` streams every `stopped` row without writing `retirement`, `loss` or `witness` rows).
- `{"kind":"retirement"|"signature"|"loss"|"witness","row":...}` lines follow. A `witness` row is one measured word with its forms and Readings on both sides.
- `--select` takes any comma-separated combination of `report` (line 1), `rows` (every row line) and `stopped` (`{"kind":"stopped","row":...}` lines only); the default is `report,rows`, `report` with `--refresh-report`, or nothing but the check line when a check is asked for. `written` names what the file holds, such as `report,rows` or `check`. `--select report` writes line 1 only; `--select report,stopped` writes line 1 and every `stopped` line.

The file is written to a temporary name and renamed into place, so a failure leaves no partial file. `--limit` is refused with `--out`.

## Keep a list of words that stay open

The gate holds while an approved or gold word has no reading before or after the change. For words that are meant to stay that way, keep one `--expect-open` file and give it to every Trial:

1. Once, write the file from a finished Trial: `motif proposal trial --project <fwdata> <proposalId> --out open.txt --select open`.
2. Review it. Delete each word that ought to parse, and give each other line its reason after the TAB.
3. Clear that Trial without a parse: `motif proposal trial --project <fwdata> <proposalId> --refresh-report --expect-open open.txt`.
4. Give the same file to each later Trial: `motif trial --project <fwdata> <proposalId> --expect-open open.txt`.

A listed word that now has a reading does not hold. The report names it under `noLongerOpen` (`declaredOpenButRead` in the whole report); delete its line, so the file only shrinks. A new open word holds until you add its line.

## Check against what you expected

Any of `--expect-retired <file>`, `--expect-added <file>`, `--max-doubled <n>`, `--max-doubled-frac <0 to 1>` or `--expect-gold-doubled <file>` judges the Trial's Reading changes against them, from the evidence the Trial retained. `--keep-case` keeps words as measured, and `--write-receipt <file>` writes the Apply receipt when the state is `green`. The manifests are the `expect-retired.jsonl` and `expect-added.jsonl` that [Read grammar and Trial rows](cmd:query%20subject) writes with `--format manifests`.

- With `--out` and no `--select` the file holds only the check line, `{"kind":"check","row":...}`, whose `gate` gives the report's own gate `state` and `reason`; with `--select` that line follows the chosen parts. The receipt carries a `check` object, and `written` includes `check`. Without it the answer is the check object, whole lists included, and a result over 8 KB is refused as `trial.summary-over-budget`.
- `--max-doubled-frac` counts only doubled words nobody declared and no approved ambiguity pattern accepts; `--max-doubled` counts every doubled word no approved pattern accepts. The answer gives `doubledDeclared`, `doubledUndeclared` and `doubledPatterned`.
- A doubled word is accepted by a pattern only when its readings map one to one onto the forms of one approved pattern of the current Baseline (a third reading, even one that differs only in allomorph, leaves it flagged) and no person has disapproved an analysis of it and the assistant has not objected to one that no person approved. `patterns` has one row per pattern with the words accepted, how many are new to it, how many it covered in the Baseline. When the Baseline's patterns cannot be read the limitation `patterns-unavailable` is named and every double stays flagged.
- The state is `green`, `mismatch`, `gate-failed`, `doubled-over-cap` or `unmeasured`. The command prints the whole answer and exits 0 only for `green`; any other state exits 6. A check also exits 6 and writes no receipt, with `gateHold` beside the state, while the Trial's gate holds on nothing measured, on a canary word, or on words with no reading; for those words `gateHold` names them and the two commands that clear the hold. A check also exits 6, with `droppedGrammar` beside the state, when the Trial's grammar check found grammar that Apply will refuse or did not run.

```powershell
motif proposal trial --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" <proposalId> --max-doubled 0 --out check.jsonl --json
```

## Refresh the report

`--refresh-report` rebuilds the report from the retained evidence with no new parse, so what you intended can be declared after the Trial has finished:

- `--expect-loss <file>` declares intended losses: one word per line, or a word, a TAB and an analysis id.
- `--expect-open <file>` declares approved or gold words meant to stay without a reading: word, TAB, reason lines. `--out <file> --select open` writes every word the report holds or already excuses, so the file replaces an earlier list whole, except for a listed word this Trial did not judge: compare before you replace yours. A report that does not record which words have no reading is refused as `trial.open-words-not-recorded`: run the Trial again. There `counts.open` is `null`, so `0` always means none.
- `--expect-gold-doubled <file>` declares intended second readings or new double readings outside the approved words: word, TAB, reason lines, as `motif trial` reads them. Here it is a declaration, not a check.
- `--expect-capped <file>` declares words expected to stop on a parser budget: one word per line.
- `--expect-work "<reason>"` declares that a rise in parser work above the limit is meant ([Trial a Proposal](cmd:trial)). It takes a reason, not a file; a later reason replaces the earlier one.

Each excuses only the words it names, as the same flag of `motif trial` does, and the report still counts and lists every such word. A declared word that neither doubled nor stopped excuses nothing; a declared capped word that parsed is listed in `declaredCappedButParsed`. No declaration here excuses a lowercase form that stopped parsing or was not measured, or a negative-set word that newly parses; those need a new Trial ([declared gate](cmd:config%20show)). An empty file declares nothing. Anyone who may read the Trial this way, a person or an agent, on the CLI or through MCP, may declare.

A refresh replaces the after-Trial list of each kind it names and keeps the other kinds, so a refresh with only `--expect-capped` keeps earlier losses and second readings; give an empty file to withdraw a kind of word list. What the Trial was queued with always stands. The report's `laterDeclarations` records each kind's lines, who declared them, when, and any declared word the Trial did not measure; the summary counts them, and Apply's result and Receipt carry them.

A declaration is refused for a Trial that measured only a chosen word list, one made by another Motif or PanGloss build, one whose retained evidence is gone, or, with `--expect-declared-sets <digest>`, one that gated other sets. `--refresh-report` takes no other check flag. With `--out` and no `--select`, a refresh writes line 1 only; `--select rows` or `--select report,rows` writes the rows too. Line 1 carries `lossDeclarations` and `laterDeclarations` whole. The answer of a refresh states `totalSeconds` and `phases`: `load`, `classify`, `digest`, `store`, `alerts` and `write-out`.

## Refusals

`trial.check-invalid` for a flag combination that cannot work (it lists the allowed flags), `trial.none`, `trial.check-incomplete`, `trial.summary-over-budget` and `trial.export-unavailable`. Nothing is written when one of these is returned.

A report is current when it belongs to the newest completed Trial, its Proposal and Baseline identities match, and the active parser executable matches both checkpoint digests. A missing parser gives the freshness reason `parser-unavailable`; set `MOTIF_PANGLOSS_EXE` or put `pangloss` beside `motif`. No red flags means only "not bad", never "good". Autonomous Apply judges the same gate Trial and needs a [declared gate](cmd:config%20show).

An agent (MCP, or the CLI with `--autonomous`) may write `--out` only inside the worker root (`MOTIF_WORKER_ROOT`) or the `motif-out` folder of the system temp folder, after symlinks are followed; any other path is refused with `read.out-outside-allowed-roots`, which names those folders. An existing file is kept unless `--force` is given, and `--force` replaces only a file Motif wrote that is unchanged since (`read.out-not-motif-file` otherwise); `.motif-out-receipts.json` is Motif's own ledger and no `--out` may name it (`read.out-reserved-name`), and no call replaces a directory (`read.out-is-directory`). A person at the CLI may write anywhere.

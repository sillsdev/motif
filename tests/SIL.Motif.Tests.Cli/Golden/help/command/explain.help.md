# Explain a word or a morpheme

`explain` answers why the parser did what it did, for one word or one morpheme, in one grammar state. Every question about a word or a morpheme goes through this verb; `--at` picks the grammar state (`baseline`, the default, or a Proposal id: its Trial copy when current, otherwise a scratch build of the Proposal on a copy of the Baseline; the output says which). Nothing is changed.

```powershell
motif explain --word mirusi --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
motif explain --word mirusi --project <fwdata> --max-paths 16 --json
motif explain --word kibakek --expect kib,-ak:PL,-ek --expect "kib,-ak:PL|-ik,-ek" --project <fwdata> --json
motif explain --word kibakek --expect "<entry-id>:<msa-id>,<entry-id>:<msa-id>" --project <fwdata> --json
motif explain --word mirusi --at <proposal-id> --vs baseline --project <fwdata>
motif explain --morpheme kaon --with -an --with mag- --project <fwdata> --json
motif explain --batch rows.jsonl --out rows-out.jsonl --project <fwdata> --json
motif explain --load "C:\Temp\mirusi.trace.json"
```

## Which question

| Give | Answer |
|---|---|
| `--word W` | the parse: `search`, `outputs[]`; with `--max-paths N` also `paths[]`, where each candidate path stopped |
| `--word W --show steps` | the full trace of attempts, as Try a Word reads it |
| `--word W --show forms` | the forms generated from each analysis of the word |
| `--word W --show work` | which grammar objects spent the word's parser work, most first, with the work limit the parse ran under |
| `--word W --expect MORPHS` (repeat) | why the word did not parse as those morphs |
| `--word W --at P --vs baseline` | which Readings Proposal P lost, and what stopped them |
| `--morpheme R [--with M ...]` | every form of a root, alone or with the morphemes, and the rules that fired |
| `--batch FILE --out OUT` | the same for many rows, one row each into OUT |
| `--load FILE` | a saved trace, read without a project or a parser |

Exactly one of `--word`, `--morpheme`, `--batch` and `--load` is given. A flag that does not belong to the question asked is refused with `explain.request-invalid`, which names the flags the question takes and one working call.

## A word's parse

Without `--max-paths`, `--word W --json` returns the parse: `search.status`, `search.outputCount`, `search.workLimitUsedPercent` and `outputs[]`, `morphLine[]` and no path trace. With `--max-paths N` (1 to 64) it adds the trace content: each retained terminal path is `accepted`, `rejected`, `merged`, `observed` or `cut`, and every path but an accepted one names the event that stopped or observed it (stage, PanGloss's reason code, a sentence and the grammar object whose gate stopped it). A `cut` path was abandoned by a ceiling, not rejected by the grammar: its reason is `budget` (the work allowance or deadline was spent) or `path_cap` (a count or size cap was reached). A path may carry `route`, the part of speech it was trying, such as `Noun`. An `environment_unmet` stop names the allomorph, each environment it declares that did not match, and the failing side (`left`, `right` or both), as `allomorph X: environment E unmet on the left`. `morphLine[]` has one entry per output, read from the lexicon of the grammar traced (a Proposal's after grammar included): `text` such as `tabu-ki: book-PL`, and per morph `form` (the allomorph the parse used, else the entry's headword), `gloss`, `entry` and `msa` (canonical ids; two homograph stems differ by `entry`), `kind`, `category` and `inflectionClass` (`From>To` for a derivational analysis); a field the lexicon lacks is absent, shown `?` or `unknown`. The text output leads with these as `Parse N:` lines, one row per morph, and says that the paths listed after them are the ones that stopped, so a word that parses never reads as only rejections. A `cut_unattributed` stop is a PanGloss bug indicator, shown as such: report it with the word. Motif reads only `pangloss.diagnostic` 3 and refuses any other version, naming it. An object PanGloss bound to authored data carries the canonical id of each source; one it could not bind is marked `unknown`. A path with no recorded stop says `unknown` and why; an unfinished search never shows a dead end it did not prove.

## Where a word's work went

`--word W --show work [--at P]` parses the word afresh, without a trace, with PanGloss's per-object work counters on, and lists the grammar objects that reserved the most work: `kind`, `id` (the object's canonical Motif id, as `--show paths` names objects; null with the parser's `parserKey` shown and the row marked unmapped when the object is compiled or synthetic and has no authored id), `parserKey`, `name`, `stratum`, `direction`, `parserWork`, `shareOfWork`, `attempts` and `outputs`, plus the word's `parserWork` total, the work `attributedWork` inside objects and the `unattributedWork` outside any (segmentation and search orchestration). Up to 25 rows are listed; `objectCount` is how many objects reserved any work. It runs under the limit a Trial of that scope runs under, the Proposal's latest Trial when `--at` names a Proposal that has one, otherwise the project's current limit, and says which in `workLimit`; a word that stopped at the limit has `stopped: true` and the figures cover only the part of the search it reached. For a capitalised word it also reads the lowercase form FieldWorks parses, as `--show steps` does, in a `lowercase` block with its own figures on top of the first. The counters repeat exactly unless the parse timed out (`reproducible: false`). Use it for the one word a whole-run `query timing --by rule` cannot attribute (that read refuses a subset of words with `not-whole-run`).

## Queueing

One parse runs per project at a time on the machine. When another holds the project, `explain` waits its turn. If the wait runs out, it refuses with `parse.already-running` (a non-zero exit, never an empty answer) and its `next` fact names the same call to repeat; nothing was asked of PanGloss.

## Size and `--out`

A JSON answer stops at 8 KB. Counts and totals are always whole; rows are trimmed (an output is one row and takes its `morphs` with it, so a long `outputs` list shows fewer outputs, never fewer morphs of one) and `truncated.rows` and `truncated.note` name each list that was cut, with how many rows show of how many; `truncated.nextCursor` names the rest, which `--cursor` reads from the same call. `--limit N` shows at most N rows of each list per page. `--out FILE` writes the whole answer there and replies with the file's path, size and sha256 (`--force` overwrites). A batch writes its own rows file with `--out` and answers with its bounded summary. `--format md` prints Markdown instead of text.

## Writing an expected candidate

- `,` separates positions, in surface order. `|` offers several choices at one position, and the answer says which one worked.
- A morph is named the way every other Motif read names it, never by a `grammar.xml` id. Give a Motif canonical id (22 characters) of the entry, the sense, the analysis (MSA) or the allomorph, as `query entries --select id,...` prints them; `entry-id:msa-id` names one analysis exactly; or give the morph's name as the project shows it, its form (`-ak`, written with or without the affix marker) or `form:gloss` (`-ak:PL`). A guid works wherever a Motif id does. Motif maps each to the parser's own identity.
- A name or an id that matches more than one analysis (two homograph entries, an entry with two analyses) is refused with `explain.morpheme-ambiguous`, listing each candidate as `form:gloss = entry-id:msa-id`; name one by `entry-id:msa-id` or add the gloss. One that matches nothing is refused with `explain.morpheme-unresolved`, and its `next` says how to find ids: `motif query entries --project <fwdata> --select id,headword,+forms`.
- `@` to pin an allomorph is refused with `explain.allomorph-pin-unsupported` for now; omit it and PanGloss chooses the allomorph.
- A morph is looked up in the lexicon of the grammar the question is asked at (`--at`), so a Proposal's after grammar names its own added entries.
- Up to 16 candidates, 32 positions each and 16 choices per position. `--expect` repeats. Naming a morph needs a PanGloss that declares `interfaces.whyNot.expectGuidChoices`; Motif refuses the call otherwise and names the release.

## What a why-not answer holds

- **Accepted, rejected or unknown, per candidate.** An accepted candidate lists the morphs of the derivation. A rejected one gives the failure `kind`, a sentence, the 0-based `position`, the morphs involved, and whether HermitCrab reported it or PanGloss inferred it. An unknown one gives the stop reason, such as `work_cap`, and what was reached. When the parser could only say `no_morph_match`, or could not answer, Motif also reads the word's rejection trace and names its recorded stop in the same answer: a rejection whose expected allomorph has an unmet environment becomes `environment_unmet` with provenance `trace_recorded`, a sentence `Expected <morphs>: on a path for this word, allomorph X: environment E unmet on the right` (the trace is for the whole word, so the sentence says only that the environment was unmet on a path; it is tied to a candidate by the most specific shared id, form then MSA then entry, and when two candidates tie equally the environment is listed as "not tied"), and the `side` on the environment; `budget`, `path_cap`, `validity_rejected` and `cut_unattributed` (a PanGloss bug indicator) are added to that answer's sentence or note with the number of paths. The trace runs under the same work limit and timeout as the why-not, not the project's, so `--expect` may run one extra parse, up to 30 seconds. If it cannot run, the response gains a `notes` entry, "The rejection trace could not run: <reason> The parser's why-not answer is shown unchanged.", and the parser's answer stands.
- **The kinds that can be answered.** The output lists the failure kinds the installed PanGloss answers, read from its `--describe`. Any other failure comes back unknown, never guessed.
- **The grammar object and its FieldWorks target.** A rejection names the object a fix would touch: its type, the parser\'s id for it and, when PanGloss supplies one, its FieldWorks guid. An environment failure also gives the allomorph, the environment's place in its list, its authored text such as `/[V]_` and the text around the allomorph. An allomorph's environments are any-of, so when every one failed the output names the allomorph and lists each environment with its text and guid. A co-occurrence prohibition lists every morph it names, with the entry, analysis and form guids. Guids appear when the grammar came from a FieldWorks project snapshot; the output says `no FieldWorks target yet` where PanGloss gave none, as for a hand-written grammar or a prohibition the parser cannot tell from an equal one.
- **Best.** The first accepted candidate, otherwise the rejected one that got furthest.

## What a lost-Reading answer holds

- **Lost, gained and kept.** Both traces run under one parse lease, so they describe one project state. Readings are compared by the canonical ids of their morphs: entry, analysis and form.
- **A recorded stop.** When PanGloss recorded an `allomorph_blocked` stop on some Trial path that names a form the lost Reading uses, the answer names the blocked form and the earlier form that blocked it, with the form's written text where the Trial copy holds it.
- **Overlap, not cause.** The earlier form's id is joined to the Proposal's operations. An operation is listed when it creates the form, edits it, places a form beside it, adds a member to it, or names an object the form belongs to. That is an overlap of ids, not a recorded cause. If none does, the answer says so. The Baseline's describe is reported but only the Trial's decides whether a stop could be read.
- **Not recorded stays not recorded.** Where PanGloss recorded no stop for a lost Reading, the answer says `not-recorded` and names no operation. Motif never infers a cause. A PanGloss whose `--describe` does not list an `allomorph_blocked` stop gets the same answer, with that reason.
- **Which copy.** The answer names the Trial job whose copy it read, or says it built the grammar afresh and why no Trial copy was used.

## Naming a morpheme

- An entry guid or Motif id names the entry; if it has one analysis of the right kind (a stem for the root, an affix for `--with`) that is the one used.
- `entryGuid:msaGuid` names one analysis exactly.
- A form in the lexicon, such as `kaon` or `-an`, names the entry whose headword or any allomorph is that form, ignoring the affix hyphen. When it matches more than one, Motif refuses and lists them; name one as `entry:msa`.
- `--with` repeats and keeps its order. The root and its `--with` morphemes are one context.

## A word

``--word <form> --show forms`` parses the word with the same parser as `--word` alone, then generates each analysis from its own morphemes: the stem is the root and the other morphemes are added outermost-applied first, the order generation takes them (it applies the last listed first). Prefixes keep their surface order; suffixes are reversed (a word `stem -der -infl` is generated as `-infl -der`). The parse does not record how prefixes and suffixes interleave, so a word with both lists prefixes first. A listing in the wrong order generates nothing rather than failing, so when an analysis yields no surface the answer carries a warning that names the order used and, for prefix-plus-suffix words, the forms the other interleaving generates; that other order is never used as the answer. Analyses that name the same morphemes are explained once; an analysis with a guessed morph, or none with a stem, is listed under "Not explained" with the reason.

## Limits

Every request to PanGloss carries a deadline of 30000 ms, set with `--timeout-ms` (or `timeoutMs`), and no work cap of Motif's own, so PanGloss's generation cap applies unless `--max-work` (or `maxWork`) lowers it. Hitting either is not a refusal: the answer is `complete: false` with `stopReason` `deadline` or `work_limit`, holding whatever PanGloss had found.

## What a forms answer holds

- **JSON `motif.forms-explain.v1`.** `morpheme` or `word`, then `contexts`, each with its `morphemes`, its `surfaces` and its own `complete` and `stopReason`; then `complete`, `stopReason`, `grammarHash`, `panglossVersion` and `tracedAgainst`. A surface is `surface`, `seed`, `allomorphs`, `derivations`, `steps` and `traceTruncated`; a step is `stratum`, `rule`, optional `subrule`, `input` and `output`, with `+` marking a morpheme boundary. When several derivations reach one surface, `steps` is empty and `alternatives` lists each derivation; when PanGloss cannot prove the rules, `stepsUnresolved` is true and no steps are given, never a guess. Order is fixed: contexts as asked (a word's by their morpheme ids), surfaces by text then seed, steps in the order PanGloss applied them.
- **Labels.** An affix has no shape, so its allomorph carries `label` and `labelSource`. `labelSource` is `ruleName` when PanGloss named the rule; otherwise Motif made the label up: `morpheme` (the form of the morpheme whose MSA or entry guid the allomorph carries, never a position guess), `id` (the first 8 characters of its guid) or `none` (`unnamed affix`). A step's `rule` gets the same `label` and `labelSource` when its `name` is null. An unnamed affix is valid FieldWorks data and never refuses the command.
- **Markdown.** One section per context with a table of surface, allomorphs and rules fired, then a collapsed block per surface with every step's before and after.
- **A refused context.** If PanGloss rejects one context of a word, the answer is `complete: false` with `stopReason` `context_rejected`, and the context is listed under `skipped` with PanGloss's reason.
- **Incomplete means incomplete.** When PanGloss hits a cap, a deadline or a limit it returns what it had found. The answer then has `complete: false`, the `stopReason`, and in Markdown an `incomplete: <reason>` banner. A form missing from an incomplete answer is not shown to be impossible.

## Input rows

One JSON object per line. A blank line is skipped and still counts, so row numbers match your file.

```json
{"id":"r1","entry":"LATZ3P_3QsKF7LmA9uF1Ag","cell":["-s"]}
{"id":"r2","sense":"7a1f0c52-0000-4000-8000-000000000043","cell":[["-s"],["-ing","-s"]]}
{"id":"r3","entry":"LATZ3P_3QsKF7LmA9uF1Ag:LATZ3P_3QsKF7LmA9uF1Ah"}
```

- `entry` is an entry guid or Motif id, or `entry:msa` for one stem analysis. `sense` is a sense guid or Motif id. A row names at least one; a sense gives its entry and its analysis.
- Without an analysis, every stem analysis of the entry is generated, one output row each.
- `cell` names affix analyses the way `forms explain --with` does (`entry:msa`, an id, or a form in the lexicon), in generation order: list the outermost-applied morpheme first, which for suffixes is the reverse of surface order (a derivation before the inflection it feeds is `["-infl","-deriv"]`), and list every morpheme, null affixes included, because explain fills no slots. A combination of two or more morphemes that generates nothing is retried once with the pure reverse (a mix of prefixes and suffixes is not otherwise reordered), and a row so probed may come out of input order (rows carry `line`); the retry is skipped when the run stopped early; when the reverse generates, the `none` row has cause `generated_empty_order` and says which order to list. The reversed forms are never used as the answer. An array of names is one combination; an array of arrays is one combination each, at most 10,000. Without a `cell` the root is generated alone.
- A row Motif cannot send, such as an unknown sense or an unresolvable affix, becomes an `error` row with its cause and never stops the batch.

## Output rows

Each line of the `--out` file is one row with `line` and `id`, `status` (`ok`, `none` or `error`), `cause` (null when `ok`), `target` (entry, sense and stem analysis ids), `cell`, `comboKey` and `cellIndex` when the row had a cell, `complete` and `stopReason`, and `surfaces`. Every surface lists its `allomorphs` (the root, then each affix, with entry, analysis and form ids) and its rule `steps` in application order. A surface two choices of allomorph both produce appears under each. `none` causes are `generated_empty` (every choice ran and made no surface), `generated_empty_order` (as that, but the combination reversed generates; the cause names it), `cap` (a work cap or deadline stopped it first) and `no_stem_msa`.

## Batch summary

The summary lists the artifact path, the row and surface counts, rows per status and cause, the first five `none` rows and the first five `error` rows. `complete` is true only when no row stopped on a cap and none is an error, so a missing surface in an incomplete run is not read as impossible. `--timeout-ms` and `--max-work` apply to each input row, shared by its combinations; `--at` selects the grammar after a Proposal as in `forms explain`. Rows are streamed to the file as PanGloss writes them, so memory does not grow with the batch; the order is PanGloss's, so sort by `line` to read in input order. Every sent line gets a row: one PanGloss wrote nothing for is an `error` row with cause `no-result`, and the run is not complete. The run's wall clock is ten minutes plus `--timeout-ms` (ten seconds when omitted) for each sent line, at most 24 hours. If PanGloss is killed, times out or fails part way, the rows already written are kept, the summary carries `stopReason` (`timed_out`, `memory_limit`, `parser_killed`, `parser_failed` or `incomplete`) and `complete` is false; the run is refused only when no row was written. A batch file, project or artifact that cannot be read or written is refused as `generate-batch.io`. It needs PanGloss v0.35.6 or later.

## When it refuses

Each refusal has its own code and a sentence: a request it cannot send, a PanGloss that lacks the capability the question needs, a Proposal with no Trial or whose Trial details were cleared, a project with no Baseline, input PanGloss rejects, and a run that did not finish. It uses the machine parser queue, time limits and cancellation shared with the other parse questions.

## Related commands

- [Measure a Selection](cmd:assess) records parse results for chosen words.
- [Read a Trial report](cmd:proposal%20trial) lists the lost words this command explains.

An agent (MCP, or the CLI with `--autonomous`) may write `--out` only inside the worker root (`MOTIF_WORKER_ROOT`), the `motif-out` folder of the system temp folder or the project's trial-exports folder, after symlinks are followed; any other path is refused with `read.out-outside-allowed-roots`, which names those folders. An existing file is kept unless `--force` is given, and `--force` replaces only a file Motif wrote that is unchanged since (`read.out-not-motif-file` otherwise); `.motif-out-receipts.json` is Motif's own ledger and no `--out` may name it (`read.out-reserved-name`), and no call replaces a directory (`read.out-is-directory`). A person at the CLI may write anywhere.

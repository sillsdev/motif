# Show where a grammar stands

`grammar progress` reads one row per progress measure of the project's grammar. It reads the stored corpus parse, the declared gold and negative word sets, the Receipts of applied Proposals, the Trial records and the lexicon. It runs no parser and writes nothing, so it is the same on every run until the evidence changes. It is also the MCP tool `motif_grammar_progress`.

```powershell
motif grammar progress --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

## What happened to the Proposals

`--since <date|proposalId>` reads the Proposal events instead of the measures, oldest first: one for each Apply, draft discard, withdraw, reject, supersede and undo. A date or UTC time starts at that moment; a Proposal id starts at that Proposal's first event. `measures` is empty, `events` holds the rows and `eventsTotal` counts them; a long answer pages with `--cursor`. A value Motif did not have is absent and named under `unavailable` with its reason, never 0. Trial counts and times are lower bounds.

```powershell
motif grammar progress --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --since 2026-01-01 --json
```

An Apply row carries `inventory`, the object counts after it, and `delta`, their net change: `entries`, `phonRules`, `morphRules` (compound rules and affix grammatical analyses; ad hoc rules are not in it), `allomorphs`, `adHocRules` (ad hoc co-prohibitions, disabled ones included, as measure 10 counts them), `templates`, `slots`, `naturalClasses`, `environments`, `phonemes`, `inflectionClasses`, `stemNames`, `inflectionFeatures` and `phonologicalFeatures`. A row recorded before Motif counted the newer ones lacks them and says so under `unavailable`.

An Apply row also carries `tokenCoverage`, `typeCoverage`, `doubledStock` and `structureDebt`, measured as measures 1, 2, 9 and 10 are, of the grammar after that Apply, plus `wordsGained` and `wordsLost` from the report of the Trial of that revision (`summary.gains.attestedGained + summary.gains.generatedGained` and `summary.wordforms.newNoParseWords`). `coverage.basis` says how the shares were reached: `whole-corpus`, when the Trial parsed every word of the list, or `baseline+affected-trial`, when it parsed only the words the change can affect and the rest were carried from an earlier measurement; `measured` and `carried` count the two, and `appliesSinceWholeList` counts the Applies since every word was last measured together. `listHash`, `wordSplitting` (only with a folder Source), `parser`, `workLimit` and `timeLimitMs` say what the shares were measured over and with. The second basis relies on the parser's guarantee that a word it calls unaffected has the same analyses. The parser work limit has to match the earlier measurement; the time limit does not, so no share is carried when a word stopped at a time or memory limit. A share is left out, never 0, when it cannot describe exactly the grammar after the Apply, and `unavailable` says why.

The record needs one measurement of the whole list to start from. A project that has none, or whose chain was broken by a FieldWorks edit, a parser change or a store upgrade, says so in the `proposal trial` answer (`coverageNotice`) before the Apply and in the Apply's answer afterwards, with the command: `motif assess <fwdata> --words <file with every corpus word, one per line> --no-background`. Every later Trial and Apply then continues the record by itself. A Trial that measures every word starts it too, so a new grammar needs nothing special.

Adding `--delta` answers how each recorded number moved instead of listing the events: `first` is the value on the first Apply row that holds it, `last` the value on the newest Apply row, `change` their difference, `applies` how many rows hold it and `missing` how many lack it, by reason. `first` is the value after that Apply, so its own effect is not in `change`, and with one row there is no `change`. When the newest Apply lacks the number, `last` and `change` are left out: an older row is never put in its place. Coverage and doubled shares have a `change` only when the two rows compare: they are `not-comparable` when the rows differ in word list, in how folder Sources were split into words, parser build or work limit, or in time limit with words stopped, and `unverified` when a row does not record those. An undone Apply is left out, and a number has no `change`, and is `not-comparable`, when either row was measured while an Apply undone since was in the grammar. An absent value is never 0. `undos` counts the undos in the span.

```powershell
motif grammar progress --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --since 2026-01-01 --delta
```

`apply` and `discard-draft` take `--input-tokens <n>` and `--output-tokens <n>`, which the event keeps.

## Where the corpus comes from

Use it only when you want where the grammar stands as measures; otherwise read one thing with `query words`, `trial` or `overview`.

A project with a corpus or word-list Source is measured on those Sources. Register one with `motif source add <id> --kind corpus --path <words.tsv or folder>` and apply it. The Source's path is a word list that `query words --in corpus:` reads: a TSV of forms and counts, a folder of `.txt` files, or several of those; a relative path resolves beside the project's `corpora` folder. The progress command never parses the corpus. It reads what is already saved about each word of the Sources under the grammar saved now, this PanGloss build and the project's parser work limit, chosen as an Apply's coverage chooses: the newest result for each word, even when a later search of it stopped at a time or memory limit, and for a word with no saved row, the figure an Apply recorded. A rerun under another work limit does not count. A word whose only searches stopped at a time or memory limit is not measured. So one `motif assess` of every Source word is enough, even when it measured more words than the Sources hold. When any word has none of these, the measures are `unavailable`, and `reason` says how many words lack one and gives that command. Coverage that carries a word over from an Apply has no approvals or parser work for it, so 7b and 11a are `unavailable` then. The gold and negative sets are the review word sets that `[gate] word-sets` names (see [config show](cmd:config%20show)).

To list the Source words as Motif splits them, and then measure them:

```
motif query words --project <fwdata> --in corpus --select form --where "not form ~ \s" --out words.txt --format words --force
motif assess <fwdata> --words words.txt --no-background
```

`assess` refuses a word that holds a space, so the first command leaves those out; split or remove such entries in the Source's file, or the measures stay unavailable. Measures 7b and 9 read approvals as they stood when each word was parsed, and are `stale` once the project has been saved since.

A project with no such Source uses its default Selection and the stored parse of `assess`. A project with neither says in each measure's `reason` which key to set.

## What each row says

Every row has an `id`, a `name`, a structured `value`, a one-line `definition`, a `source` (the store or query it reads) and an `asOf` (what was read, the grammar identity of the parse, the Baseline id and the parse-input digest (the Baseline's semantic digest, which covers every parser input), when it was recorded and how many seconds old it is). The JSON carries the schema `motif.grammar-progress.v1`.

`status` is one of three words:

- `current`: the value describes the project as it stands.
- `stale`: the project was saved after the Baseline the stored parse read, so the value is true of an older grammar. `reason` says how old. Capture a new Baseline and assess to refresh it.
- `unavailable`: the source is missing or unreadable. There is no `value`, only a `reason` saying what to run or declare. A measure is never estimated.

## The measures

| id | measure | read from |
|---|---|---|
| 1 | Token coverage | the stored parse and the Selection's place counts |
| 2 | Type coverage | the stored parse |
| 3 | Coverage per band of 1, 2-4, 5-19, 20-99 and 100+ places | the stored parse and place counts |
| 7a | Gold acceptance | the declared reference and regression sets, against the stored parse |
| 7b | Approved readings matched, top 500 words | the stored parse and the project's approvals |
| 8 | Negatives accepted | the declared negative sets, against the stored parse |
| 9 | Doubled share, split into homographs and junk where approvals tell them apart | the stored parse and reading grades |
| 10 | Structure debt: ad hoc prohibitions, duplicate analyses, alternates per entry, classless stems | the lexicon, through LibLCM |
| 11a | Parser work, 95th percentile | the stored parse |
| 11b | Words at the work cap | the stored parse |
| 12 | Words gained per applied Proposal, median of the last 10 | the standing Apply progress events (`wordsGained`, `wordsLost`), from the Trial report |
| 13 | Launch to applied, median of the last 10 | the Receipts of applied Proposals and Trial jobs |

Coverage follows ADR 0019 section 8. The denominator is the words whose search completed; words that stopped at the work or time limit, were skipped, or were not measured are counted beside it and are in no share. A figure with words that stopped at a limit says `lowerBound`. Doubled words are those with two or more readings. A homograph is a doubled word with no rejected reading and two or more approved readings; junk has a rejected reading. When no approval separates them the value says so and gives one number. Measure 9 also carries a `doubledWords` block: `total` doubled words, `accountedFor`, `unaccounted` and `patternOnly`. A doubled word is accounted for when every reading is approved, or when an applied ambiguity pattern of the current Baseline's Guide covers its variation; a reading a person disapproved stops a pattern excusing the word. A pattern-only word has one of a pattern's forms but parses one way; it is information, never a warning. `note` says why no pattern could be read, if so. [grammar duplication](cmd:grammar%20duplication) gives the same counts per pattern. [grammar structure-debt](cmd:grammar%20structure-debt) lists the entries and classes behind shared glosses, one-member inflection classes and classless entries in class-restricted categories.

Measures 12 and 13 read only Proposals that were applied; 12 reads `wordsGained` and `wordsLost` from standing Apply progress events when recorded (and is `unavailable` otherwise, never 0), and an applied Proposal's Trial jobs are kept for the most recent few, so 13 counts those that still have one.

## Related commands

- [Assess words](cmd:assess) records the stored parse these measures read.
- [Read the grammar overview](cmd:overview) shows the same parse by Text.
- [Read progress](cmd:progress) counts approved places in Texts, which is a different thing.

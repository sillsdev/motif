# Measure a Selection

`assess` sends a Selection of words through PanGloss and stores the resulting Assessments. It uses the project's stored Baseline when one exists and captures one only when the project has none.

## When to use it

Use this to measure how a grammar parses the project's usual words, named Texts, every wordform, or a supplied word list. After FieldWorks saves grammar changes, capture a new Baseline before measuring them.

To parse some words again and update their main results, pass `--replaces <assessment-id>` with the id of the complete Coverage Assessment they belong to. The replacement must use that same Baseline and contain only words in that Assessment. Each replaced word keeps the new run's id and measurement time; untouched words keep theirs. A run without `--replaces` records a separate measurement without replacing words in an existing run.

To select words whose recorded parser work exceeds a threshold, use `--retry-work-over <parser-work> --retry-source-assessment <id>`. Words without a recorded work count cannot match this selector.

## Example

```powershell
motif assess "C:\FieldWorks\Projects\Koro\Koro.fwdata" --all-wordforms --json
```

For an explicit reparse, save the chosen words in a file and name their original run:

```powershell
motif assess "C:\FieldWorks\Projects\Koro\Koro.fwdata" --words words.txt --replaces <assessment-id> --json
```

To choose the collectors for one run, pass `--collect <name>[,<name>...]`, for example `--collect Coverage,Correctness`. The option wins over the `collect` list in the project's `.motif.toml`, which wins over the built-in default. Coverage is always collected. An unknown name is refused with `assess.unsupported-kind`, and an empty list with `assess.collect-empty`.

```powershell
motif assess "C:\FieldWorks\Projects\Koro\Koro.fwdata" --all-wordforms --collect Coverage,Correctness --json
```

## What it prints

Human output reports the Selection and stored Assessment ids, followed by each word's comparison headline and any qualification on a second line. For example, when a completed search builds a Disapproved analysis but misses the word's undecided analysis, it prints “Rebuilt an analysis you Disapproved” and “Your undecided analysis wasn't built”.

When the run scored only a word list (`--words`, with no Texts or `--all-wordforms`), human output prints `Scope: scored N listed words` and JSON carries the same text as `scope`. Nothing else is added to the Selection, so a 500-word list parses 500 words (plus any lowercase forms noted below).

Both human output and JSON begin with `counts`: how many words were measured, how many came out `analysed`, `noAnalysis`, `capped` (stopped at the work limit or the compound depth), `timedOut` (stopped at the time safety net) or `skipped`, and among the analysed words how many are `accepted` (some reading identifies every morph in the lexicon) and how many are `guessOnly` (every reading contains a morph the parser had to guess because it could not identify it, such as `a+?baga`). An analysed word is not necessarily an accepted one.

JSON returns the Baseline, Selection, and Assessment results. Each word's `comparison` carries its standing, outcome, stable `meaningCode`, headline, detail, completion flag and tone, plus matched analysis identities and their individual opinions, missing Approved analyses, rebuilt Disapproved analyses and extra readings. Display wording is not a grouping identity. Each word also carries `workSharePercent`, the percentage (0-100, two decimal places) of the run's total parser work that word used, whether it finished or stopped at the limit; it is never a count. If any word in the run has no count, no word has `workSharePercent`.

In a word's `readings`, a reading the parser repeats is listed once. `sourceIndex` is the reading's place among the word's distinct readings in the order the parser gave them, not its row in the parser's output, and `readingGrades` run in that order.

The comparison's `availability` distinguishes `Available` (analysis identities were compared), `RecordedGradesOnly` (recorded reading grades are known, but matched analysis identities are unknown), and `Unavailable` (no morphology comparison was recorded or reconstructed). Unavailable evidence is not a known empty set. An incomplete search makes no claim that an Approved or undecided analysis was not built. No grammar verdict is inferred from the measurements.

## Lowercase forms

Every word is parsed as written. If a word's lowercase form differs from it and is not already in your list, that lowercase form is parsed too, as an extra row marked `lowercaseOf` with the word it came from. The reported word count can therefore exceed the number of words you gave. Words are normalised to NFD and de-duplicated first, so a repeated word is one input word.

Human output says “N words given, M lowercase forms added”. JSON and `--summary` report `inputWords` (the words you gave) and `lowercaseWords` (the added rows) beside `counts` and `total`, which count every row, lowercase forms included.

## Limits

Assess and Trial use the Default Selection's per-word parser work limit and time policy, including for a supplied word list. A Selection limit equal to the default of 20,000,000 counts as unset, so the project's `[parser] work-limit` applies; a different Selection limit wins over it. A Trial's automatic before Assessment uses the exact limits frozen for the Trial. A stop at the work limit is the same on every computer. A stop at the time safety net varies with machine load, so compare `capped` and `timedOut` separately, and inspect the recorded limits before comparing independent runs. In JSON each stopped word's `stoppedBy` is `work-limit`, `time-safety-net`, or `both` when the work limit and the time safety net both fired inside that word's search; it is read from the word's outcome and the parser's evidence together, so a word that returned readings before a limit fired still names it. A word that was not stopped has no `stoppedBy`. A stopped word is not evidence that no analysis exists.

The words a limit stopped are then parsed a second time, as in a Trial, under the project's `[parser] second-pass-work-limit`, or ten times the work limit when it sets none. A word that completes there counts as measured; a word the second pass also stops stays `capped` or `timedOut`. The second pass can make a run take longer.

A time limit you set, with `--time-limit-ms` or in the Selection, holds in both passes: the second pass only raises the work limit, so a word that limit stopped is not parsed again, and with no work limit there is no second pass. Otherwise the second pass has an estimated time limit, also under `second-pass-work-limit = "unbounded"`. A `second-pass-work-limit` that is not higher than the first pass's work limit runs no second pass, and the summary says so.

The result names the second pass as `secondPass`: its limits, and how many words it took, completed and stopped. A second pass that is stopped keeps the words it finished, and the next run goes on from there.

The JSON (full and `--summary`) names the words that stopped at a limit in `stoppedWords`: `total`, and `words` with the first 25, each with its `stoppedBy`. The text output prints the same as one line, `Stopped at a limit (N): w1, w2 ... and M more`, with the query that lists them all: `motif query words --at <state> --where 'parse.state = capped or parse.state = timed-out' --out stopped.txt`. A read under `--at` parses under the limits a Trial would, in the same two passes as `assess`, so under one set of limits they stop the same words (see `motif help query-subject`).

If Motif runs out of memory, or memory evidence shows PanGloss ran out of memory or exceeded its ceiling, Assess is refused with `assess.out-of-memory` (exit 2) and saves nothing; the store is not damaged. Assess fewer words.

If PanGloss is killed or terminated without memory evidence, Assess refuses with `assess.parser-killed` (exit 2) and saves no Assessment. A signal exit cannot become success because the parser left output behind. With `--json`, a refusal is a FailureEnvelope on stderr; stdout stays empty. Warnings and diagnostics also go to stderr.

Each Assessment has a whole-run time limit, including retries; it is a time on this computer, not a measure of parser work. The project Parsing setting defaults to 3,600 seconds; `--max-seconds <seconds>` overrides it for this run, with a minimum of 60 seconds. If the limit is reached, Motif stops the parser, reports the number of words done and not done, records a `stopped-by-budget` job, and saves no Assessment. The command exits with code 5.

`--max-words <n|all>` caps how many words this run parses (overriding `[parser] max-words`, which defaults to `1000`). Explicitly named words (`--words`, declared gate word sets) are always parsed even when there are more of them than the limit; any remaining budget takes words with two or more readings now and then a deterministic sample (half by frequency, half random by seed). Words left out are reported as `not-parsed` in rows and counts, and a limited run never replaces or overwrites a full Coverage Assessment.

## A large list

`--words <file>` reads a UTF-8 file with one word per line, so a list of thousands of words needs no other preparation. The full JSON result grows with the list. Add `--summary` to print only the counts and one page of words, each with its outcome, whether its reading was accepted or guess-only, its `parserWork` when the parser counted them (a skipped word has none) and its `stoppedBy` when a limit stopped it; `--limit <n>` sets how many (by default as many words from the start as fit the 8 KB read budget; `--limit` is exact), and the output says which words it shows, such as “showing 1-25 of 7206”. The Assessment is stored whole either way.

## Read a stored Assessment again

`--assessment <id>` reads the words of an Assessment Motif already stored, by the id an `assess` run or `overview` returned. It parses nothing, and takes no other option than the ones below, `--json` and `--summary`.

```powershell
motif assess "C:\FieldWorks\Projects\Koro\Koro.fwdata" --assessment <id> --cursor <nextCursor>
motif assess "C:\FieldWorks\Projects\Koro\Koro.fwdata" --assessment <id> --out words.json
```

To read the next page, pass `--assessment <id>` with `--cursor <nextCursor>` from the page before; `--limit <n>` sets the page size of a read with `--assessment` as it does for `--summary`. `--out <file>` with `--assessment <id>` writes the words to a JSON file instead, all of them unless `--limit` is given, and answers with the file's path, size and sha256; `--force` with `--out` replaces a file that exists. Without `--assessment`, `--cursor`, `--out` and `--force` are refused.

An agent reads the same summary through the `motif_assess` tool. It returns the counts, one page of words and the stored Assessment id, and pages through that Assessment with `assessment`, `cursor` and `limit` rather than measuring again. With `assessment`, `out` writes its words to a file and `force` replaces a file that exists, as `--out` and `--force` do with `--assessment`. `wordsFile` names the word file as `--words` does, and giving both `words` and `wordsFile` is refused with `assess.words-ambiguous`. A file that is missing or unreadable is refused with `assess.words-file-unreadable`, and one with no words with `assess.words-file-empty`.

Word files must be at most 8 MiB of valid UTF-8 text without NUL bytes; an initial UTF-8 signature is accepted. A larger file is refused with `assess.words-file-too-large`; invalid UTF-8 or NUL bytes with `assess.words-file-not-text`. Split a large list into smaller files, or save a non-text file as UTF-8 with one word per line, then repeat the call.

## Words in another writing system

Words are parsed in the default vernacular writing system. A word you name in another vernacular writing system is moved to its wordform's default spelling. It is refused with `selection.words-unresolved`, naming the word, when its wordform has no default spelling yet (run `forms transduce` first) or when two wordforms spell it (the answer lists both). A word that matches no wordform is refused only when every letter is in the script that a non-default vernacular's script subtag declares (such as `ta-Taml`) and that script differs from the default's; with no script subtag, or the same script, it is never refused. A project with one vernacular writing system is untouched. Selections and `explain` follow the same rule.

## Foreground-only

`--no-background` (MCP `no_background`) makes any Baseline recapture Assess needs run inline and queues no Source index or Parsimony job, so nothing commits after the command returns. The Source index then reads as pending until a later `baseline capture` or Apply without the switch refreshes it. A runner start does not. The switch takes no value; `--no-background=false` is refused.

## Read-only without a store

`--no-store` (MCP `no_store`) measures the saved `.fwdata` directly without opening or creating its Motif `.motif.db` store, taking no store write lock, and writing no Baseline bundle or run files under `MOTIF_WORKER_ROOT`. Because it reads no store, it avoids `store.other-project` on copied projects and leaves the lane's store and worker root untouched. It parses in an ephemeral scratch folder that is deleted on exit.

`--no-store` requires an explicit Selection (`--all-wordforms`, `--texts <guid,...>` or `--words <file>`) and cannot be combined with `--replaces`, `--assessment`, `--retry-failed`, `--retry-work-over` or `--retry-source-assessment`. Both text and `--json` output (including `--summary`) report the project revision read (`projectRevision` / `baseline.token.bundleDigest` and `baseline.token.semanticSnapshotDigest`) alongside `noStore: true` and the assessment results.

```powershell
motif assess "C:\FieldWorks\Projects\Koro\Koro.fwdata" --words words.txt --no-store --json
```

## Related commands

- [Show the Default Selection](cmd:selection%20show) reads the usual word list.
- [Read the project Overview](cmd:overview) displays evidence already stored.

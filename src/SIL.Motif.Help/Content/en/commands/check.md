# Try a Draft on words

`check` tells the writer of a Draft what it changes for named words: words that stopped parsing or lost an approved reading, other readings gained and lost, never-forms that parse with the Draft in, words with a further reading a Trial would hold, words with no reading either way, and parser work before and after. Motif applies the Draft to a private copy of the project, parses the words, and deletes the copy. On Linux the copy is held in memory where there is room; otherwise, and on Windows and macOS, it is in the temporary folder.

It stores nothing and authorizes nothing. Use it while you write; use `dry-run` and `trial` for the evidence a person approves from.

## Example

```powershell
motif check my-draft --project Sena.fwdata --words-file words.txt --never-file wrong-forms.txt
motif check my-draft --project Sena.fwdata --words word1,word2
```

Give words as a comma list with `--words`, or as a file of one word per line with `--words-file`; `--never` and `--never-file` name forms that must not parse, the same way. Together they name at most 1,000 words. A Draft holds no example words, so words are required.

## What it compares with

The current Baseline, or the saved project when it has no Baseline. As `dry-run` does, `check` refuses a project saved after its Baseline was captured: run `baseline capture` first. Against the Baseline, a word's "before" readings come from stored evidence when a run by the same parser under the same limits holds them; otherwise the word is parsed. Prerequisites of the Draft are applied with it, so their effects show as the Draft's.

## Reading the answer

Readings are compared by entry, sense and category: one replaced by another with all three the same is listed as "same reading, other form", whatever the morphemes are spelled like. Exit 6 follows the rule of a Trial's gate, so a word that stopped parsing or lost an approved reading is listed by itself, and every other change is reported only. A held word, such as an approved word with a new competing reading, is not a loss but is not green either.

A word is unknown, and counted in neither the gained nor the lost list, when the parser did not finish it, could not segment it, or skipped a rule it could not load; the skipped rule's warning is printed. A never-form counts as rejected only when it is judged. The text answer shows at most 100 rows of each list and gives its whole count; `--json` carries every row.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Every named word and never-form was measured, no word stopped parsing or lost an approved reading, none holds, and no never-form parses. |
| 6 | A word stopped parsing or lost an approved reading, as for a Trial whose gate is `loss`, or a never-form parses. Other lost readings are reported and do not fail. |
| 2 | No such loss and no never-form parses, but a word holds as in a Trial (the reason is printed) or not everything was measured, as for a Trial whose gate is `unmeasured`. A refusal prints an error instead of an answer, with its own exit code. |

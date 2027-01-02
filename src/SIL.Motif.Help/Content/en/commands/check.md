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

The current Baseline, or the saved project when it has no Baseline. As `dry-run` does, `check` refuses a project saved after its Baseline was captured: run `baseline capture` first. Against the Baseline, a word's "before" readings come from stored evidence when a run by the same parser under the same limits holds them; otherwise the word is parsed. Prerequisites of the Draft are applied with it, so their effects show as the Draft's. Without a Baseline, a gate set named by a Selection cannot be resolved: the answer names it, and its words are judged only by their approvals.

## Reading the answer

Readings are compared by entry, sense and category: one replaced by another with all three the same is listed as "same reading, other form", whatever the morphemes are spelled like. Exit 6 follows the rule of a Trial's gate, so a word that stopped parsing or lost an approved reading is listed by itself (for a word the phoneme inventory rejects as written, its lowercase form stopping counts), and every other change is reported only. A held word, such as an approved word with a new competing reading, is not a loss but is not green either.

When the project's active parser is not `HC`, the first parser warning says so and gives the [repair commands](cmd:compose-set-active-parser). It changes neither the answer nor the exit code.

`check` answers what the Draft changes, so its exit code can differ from a Trial's gate. A Trial can hold, or lose, where `check` gives 0:

- A gold or approved word with no reading before or after is listed by `check` under "no reading before or after" and does not change the exit code; a Trial holds on it unless `--expect-open` declares it.
- A Trial also applies what the project declares: its `[gate]` word sets, its gain gate and the Parsimony measures it blocks on. `check` judges only the words you name and runs none of those measures.

`check` can give 2 or 6 where a Trial is green:

- A named word the parser did not finish gives 2, gold or not, though a Trial's gate may not hold on it; Apply still refuses a word stopped on both sides.
- A never-form that parses with the Draft in gives 6 even when it already parsed before, which a Trial only reports. A gained word in a declared negative review word set also gives 6 and is named with the set's id. To settle it, change the Draft, or correct the list if the word is good.
- `check` takes no `--expect-*` flags, so what a Trial's declaration files excuse still counts: a lost reading, a stopped word, or a rise in parser work above 1.5 times (`--expect-work`).

A word that loses its last reading still gives 6, and a gold word that gains a further reading still gives 2.

A word is unknown, and counted in neither the gained nor the lost list, when the parser did not finish it, could not segment it, or skipped a rule it could not load; the skipped rule's warning is printed. When the old grammar alone could not segment a word and the Draft finishes it cleanly, `check` judges the new side on its own: a word that now parses appears in gained with `before: could not be read`, and a word with no reading appears in `noReading`. A never-form counts as rejected only when it is judged. Parser work is summed over the words both sides searched to an answer that no limit stopped; a word the sound screen rejected on a side was not searched there and is left out as `screened`. A word the parser answered with a rule left unloaded is still summed, and the line says the grammar loaded in part. The line counts every word left out and why; `--json` gives the same as `parserWork.leftOut` and `parserWork.grammarLoadedInPart`. A word that finished before and was stopped after means the change costs more than the two sums show.

A Draft that adds a complex form without `abstract` also has that entry's form parsed with the Draft in, whether or not you named it. The grammar already builds the word when a reading holds every component, as often as it is named, has only inflectional affixes besides, and gives the word the new entry's category, each of them when it has several. Then the parser would read the word twice: `alreadyBuilt` (in text, "Warnings, not abstract but already built") names the word, its components and that reading. Compose it again with `abstract` true, or change the rules if the reading is wrong. `alreadyBuiltNotTold` lists a form that could not be judged: `phrase`, `no-default-vernacular-form`, `abstract-component`, `category-unknown`, `related-category` (the reading's category is a parent or a subcategory of the entry's), `over-limit` (named words, never-forms and these forms together pass 1,000), or why its search did not finish. Both lists are advice: they change neither the verdict nor the exit code.

`check` also compares each stem the Draft adds, without parsing it, with the other live stems of the same part of speech and inflection class. A stem that names no class counts in its part of speech's default class, and with the stems that have none where there is no default. When there are at least 20 such stems, at least 95% of them have a value for a feature and the new stem has none, `missingValues` (in text, "Notices, a new stem without a value its like stems have") gives one row for that class and feature: the two counts, how many new entries lack the value, and up to 10 of their headwords. A new stem with no value for a feature agrees with every value, so this is worth reading even when every word is clean. It is advice: it changes neither the verdict nor the exit code.

When the Draft removes an entry or sense, or drops a comma-, semicolon-, or slash-separated part of a sense gloss in any writing system, `meaningLosses` lists the affected senses/entries and the words across every counted Text and dictionary example sentences (`dictionary examples`) whose saved readings relied on them, most used first with `nowhereElse` words ahead of words that keep another reading supplying the dropped gloss part in the same writing system. It is strictly informational: it changes neither the verdict nor the exit code, and it is omitted when the Draft removes no entry/sense and drops no gloss part.

When the project has gold or approved words that you did not list in `--words` and the Draft changes something the parser reads, `check` also checks the ones the Affected Set names (reusing stored evidence and the check-before cache where available). Words you listed are not duplicated there. If the Affected Set cannot narrow them, `check` checks them all when at most 100 remain within the 1,000-word limit, and otherwise skips them with a note naming why and how many were skipped. Any unlisted gold or approved word that stops parsing, loses an approved reading, or loses a reading while keeping another appears in `unlistedGold` (in text, "Unlisted gold/approved words") with the Trial gate's `@...` cause lines for `--expect-lost-reading`. It is an early warning: it changes neither the verdict nor the exit code, and it is omitted when there are no unlisted gold or approved words or when the Draft is parse-neutral.

The text answer shows at most 100 rows of each list and gives its whole count; `--json` carries every row (except `meaningLosses`, which is capped at 25 changes, 100 words per change, and 3 Texts per word).

## Grammar the parser drops

`check` also lists the grammar PanGloss leaves out because of the Draft, such as a form it cannot segment, with the codes and objects a Trial uses. What the Baseline already dropped is only counted. Dropped grammar makes the exit code 2, and Apply would refuse the Trial's Proposal with `apply.dropped-grammar`. When the comparison could not be made, `check` says why; against a Baseline that also gives 2, and without one it changes nothing.

A Draft that changes nothing the parser reads, by the test a Trial uses, runs no grammar check: the answer says the check was not needed, `checked` is false with `checkNotNeeded` true, and the exit code is not changed. Otherwise `check` runs PanGloss's grammar check on the copy with the Draft in. Only when that drops something does it also need the Baseline's: it reads the one a Trial kept, and else runs it, which it does not keep. So the second run happens on a grammar that already drops something and has had no Trial since the Baseline was captured, every time `check` runs. One run takes under a second on a small grammar and about half a minute on a large one.

Where the project's parser is HermitCrab and does not accept unspecified graphemes, `check` also names, in `hermitCrabDrops`, the stems and affixes the Draft adds or leaves spelled with a letter that no phoneme spells, and counts those the project already had. FieldWorks's HermitCrab leaves such a form out and PanGloss reads it. It does not change the verdict or the exit code. To fix it in FieldWorks, add the letter to the spellings of a phoneme, or respell the entry. A Trial report lists the same.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Every named word and never-form was measured, no word stopped parsing or lost an approved reading, none holds, and no never-form parses. A gold or approved word with no reading before or after does not count, though a Trial holds on it. |
| 6 | A word stopped parsing or lost an approved reading, as for a Trial whose gate is `loss`, a never-form parses, or a gained word is in a declared negative review word set. Other lost readings are reported and do not fail. |
| 2 | No such loss and no never-form parses, but the parser drops grammar the Draft adds or edits, that could not be told, a word holds as in a Trial (the reason is printed) or not everything was measured. A refusal prints an error instead of an answer, with its own exit code. |

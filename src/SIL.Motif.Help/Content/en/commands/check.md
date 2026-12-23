# Try a Draft on words

`check` tells the writer of a Draft what it changes for named words: readings gained and lost, forms that must not parse but now do, new double readings, and parser work before and after. Motif applies the Draft to a copy of the project held in memory, parses the words, and deletes the copy.

It stores nothing and authorizes nothing. Use it while you write; use `dry-run` and `trial` for the evidence a person approves from.

## Example

```powershell
motif check my-draft --project Sena.fwdata --words words.txt --never wrong-forms.txt
```

`--words` and `--never` take a file with one word per line, or a list such as `word1,word2`. Together they name at most 1,000 words. A Draft holds no example words, so `--words` is required.

## What it compares with

The current Baseline, or the project as saved when it was saved after that Baseline, as after an Apply. Against the Baseline, a word's "before" readings come from stored evidence when a run by the same parser under the same limits holds them; otherwise the word is parsed.

## Reading the answer

A word the parser did not finish, on either side, is listed as unknown and counted in neither the gained nor the lost list. A never-form counts as rejected only when it is judged. Each list shows at most 100 rows and gives its whole count.

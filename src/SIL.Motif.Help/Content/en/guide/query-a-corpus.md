# Query a corpus

A corpus query asks what your texts show about your grammar. It can tell you which words carry an affix, how many words parse, and which words a change would lose. The query only reads. It does not change your project.

This page uses made-up forms. The commands are `motif query` lines. Run `motif help query corpus forms --full` for every option.

## Choose the words to search

`--corpus` names the words to search. It can be:

- a `.tsv` word list, with one form per line and an optional count;
- a `.json` weights file, with one object of form to count;
- a folder of `.txt` files.

Give more than one source by repeating `--corpus` or separating the paths with commas. Motif adds the counts of each form.

```powershell
motif query --corpus words.tsv forms where 'form ~ ".*ing$"' --at file:Testlang.fwdata
```

`--at` names the grammar state that PanGloss loads: `file:<path>` for a grammar file, `baseline` or a Proposal id with `--project`. You need it for any query that looks at sounds or at how a word parses. Without it, a query that needs it is refused. Motif does not guess.

## Build the parse index

A query about readings needs every word parsed. This covers `morph`, `seq`, `readings`, `--group-by cause` and `--at retire:<ids>`. The first such query parses every word type with PanGloss and keeps the result in Motif's cache folder. It writes "building parse index" to standard error. The time grows with the number of word types (a 150,000-type corpus took about 12 minutes per grammar on one machine); the notice gives an estimate once a build has been measured on your machine. Later queries on the same grammar and corpus load the index in seconds. A grammar change builds a new index.

## Find words by their morphs

`morph(<item>)` keeps the words that have a reading with that morph. `seq(<item>, <item>)` keeps the words whose reading has those morphs in that order. An item can be `root:<form>`, `pfx:<form>`, `sfx:<form>`, `text:<surface>`, `root.class:<category>` (the part of speech of a root, subcategories included), an id such as `entry:<guid>`, or a class label such as `CAUS`. Forms, root classes and class labels need `--project`.

```powershell
motif query --corpus words.tsv forms where 'seq(root:kib, CAUS, RECP)' --at file:Testlang.fwdata --project Testlang.fwdata
```

If an item matches no morph in any reading, Motif refuses the query. A misspelt label does not read as zero.

## Count and group

`--group-by` counts types and tokens for each value of a column, such as `parse.state`, `readings` or `shape`. `--group-by cause` groups the words that have more than one reading by the reason. `--group-by suffix:<pattern>` groups by the end of the form a regular expression matches, so `--group-by suffix:aan|an|in,parse.state --at baseline` gives an inventory of types and tokens per suffix and Baseline parse state in one call. `--count-by morph-seq` lists the distinct morph chains.

```powershell
motif query --corpus words.tsv forms where 'form ~ ".*ing$"' --group-by parse.state --sum tokens --at file:Testlang.fwdata
```

## Take a sample or a word list

`--sample <n> --seed <s>` keeps n of the matching words. The same seed gives the same words. `--write-words <file>` writes the matches to a file. Add `--with-counts` to include counts. Motif does not overwrite an existing file unless you pass `--force`. You can use the file as the `--words` list of a Trial.

## Ask what a change would lose

`--at retire:<id>` reports how many matching words would lose every reading if you retired a morph. It is an estimate. Confirm it with a Trial. `--at draft:<draft> --project <fwdata>` does the same for a Draft: exact for retiring an entry, analysis or allomorph, `may-lose` (never `lost`) for a class reparent, an analysis retarget or a slot removal, and a refusal for any other operation. `--baseline-grammar <path>` parses the corpus with a second grammar and compares the two word by word.

## Related pages

- [Query forms of a word list](cmd:query%20corpus%20forms) lists every option.
- [Query blocks in the Grammar Guide](guide:guide-query-blocks) puts a query in a Guide section.
- [Check a Proposal against corpus siblings](guide:trial-siblings) uses the same words in a Trial.

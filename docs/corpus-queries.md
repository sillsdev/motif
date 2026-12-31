# Corpus queries

A corpus query asks what your texts show about your grammar. It answers questions such as which words carry an affix, how many parse, and what a change would lose. This page is a worked guide. The full option list is in `motif help query subject --full`. `motif query corpus forms` is gone; [Corpus forms to words](corpus-forms-to-words.md) maps each old flag to its `query words` spelling.

All forms in the examples are made up. The output is illustrative, not captured from a project.

## What a corpus is

A corpus is a body of text Motif searches for evidence. It is not the same as Texts. Texts are the FieldWorks texts in your project, where you read passages and approve analyses. A corpus is a source of word forms with counts, and Motif never writes to it. It can hold text that is not in your project at all.

A corpus can be:

- a word list (`.tsv`, one form per line, with an optional count);
- a weights file (`.json`, one object of form to count);
- a folder of `.txt` files;
- several of these together. Separate the paths with commas in `--in corpus:<a>,<b>`, and Motif sums the counts of each form.

To keep a corpus with its licence and provenance in the project's record store, use `source add --kind corpus` (with `--bundle` for a fetching tool's bundle), and list them with `source list` and `source show`. [Getting text into Motif](corpus-ingestion.md) explains where text comes from, the bundle a fetching tool writes and the licence rules.

## Build the parse index

Queries about readings (`morph`, `seq`, `readings`, `--at retire:<ids>`, `--twin` parse columns and `--vs`) need each word parsed. Pass `--at file:<path>`. The first such query parses every word type of the corpus with PanGloss and keeps the result as a parse index in Motif's cache folder. It writes "building parse index" to standard error and can take minutes on a large grammar. Later queries on the same grammar and corpus load the index in seconds. A query over another word list takes the words an earlier index already answers and parses only the rest.

The index is keyed by what the parser reads of the grammar (not the project's texts, nor the file's name or place), the corpus's word types and the PanGloss build, so a grammar change builds a new one and a remade copy of the same grammar reuses the old one. Motif keeps the most recently used within 384 MiB and 48 files. `guide check --build` builds the indexes your Guide's query blocks need (see below).

## Find words: `morph()` and `seq()`

`morph(<item>)` keeps the words that have a reading with that morph. `seq(<item>, <item>, ...)` keeps the words whose reading has those morphs in that order, with gaps allowed. `seq(a, b, adjacent=true)` needs them side by side. An item can be `root:<form>`, `pfx:<form>` or `sfx:<form>` for a lexicon form, `text:<surface>`, `root.class:<category>` (a stem whose part of speech is that category or a subcategory of it; a reading matches when any stem of it has the category; a stem with no category matches none; a value that names one category and abbreviates another is refused as `query.root-class-ambiguous`; a name with a space goes in quotes, `morph("root.class:Transitive Verb")`), an id such as `entry:<guid>`, or a class token such as `CAUS`. Forms, root classes and class tokens need `--project`; a category the project lacks is refused as `query.root-class-unknown`.

```text
motif query words --in corpus:words.tsv --where 'seq(root:kib, CAUS, RECP)' --at file:Testlang.fwdata --project Testlang.fwdata
  seq(root:kib, CAUS, RECP): 2 word types, 17 tokens
  kibakeshana   12
  kibakeshanie   5
```

An item that matches no morph of any reading is refused (`query.seq-item-unknown`), so a misspelt `CUAS` never reads as zero.

## Group with token totals

`--group` counts types and tokens per value of one or two columns: `parse.state`, `readings`, `shape`, `syllables`, `initial:n`, `final:n` and others. Every group row carries both counts, so there is no `--sum`.

```text
motif query words --in corpus:words.tsv --where 'form ~ ".*ing$"' --group parse.state --at file:Testlang.fwdata
  parse.state   types   tokens
  parsed          212     4,310
  none             38       402
```

For suffixes of one fixed length, `--group final:3,parse.state` needs no pattern. A suffix pattern of variable length is not available on `words`.

## Seeded samples and word files

`--sample <n>:<s>` keeps n matching words, chosen by a hash of the seed and the form, so the same seed gives the same words. `--out <file> --format words --select form` writes every match (or the sample), one per line, and `--select form,tokens` adds the count. An existing file is not overwritten unless you pass `--force`. Use a word file as the `--words` list of a Trial.

```text
motif query words --in corpus:words.tsv --where 'parse.state = none and form ~ ".*ing$"' --at file:Testlang.fwdata --sample 50:7 --out work.tsv --format words --select form,tokens
```

## What would retiring a morph lose: `--at retire:`

`--at retire:<id>[,<id>...]` takes ids as `entry:`, `msa:` or `form:`. For the matching words it reports how many lose every reading and how many keep some, with type and token totals. It is an estimate read from the cached parse and is labelled as one. Confirm it with a Trial. An unknown id is refused, never answered with zero.

## What a Draft's structural change would lose: `--at draft:`

`--at draft:<draftName|proposalId> --project <fwdata>` reads a Draft's operations from the project's store and maps each to the objects it changes, then reads the cached corpus parse of every word. Retiring an entry, analysis or allomorph is exact: a word is lost when every reading uses a changed object and reduced when some do not. A class reparent (`moveToOwner`), an analysis retarget (part of speech, stem class) and a slot removal are costed from the project's categories, class tree, default classes and slots against the whole Draft: they list every word whose reading touches what moves, as `may-lose` or candidates, never `lost`, because only a parse decides; the list is a superset and over-reports. Derivational affix category and class retargets and compound rule edits are costed the same way: they list the words whose readings use the affix (or have two or more stems), as `may-lose` or candidates, and never a word that would gain a reading, which only a Trial shows. A new compound rule is refused in its row. Every other operation kind is refused in its own row as `query.what-if-draft-operation-needs-trial`, never answered with zero. The answer has one row per operation, totals and a capped word list; `--out <file>` writes every affected word. The full description is in the `query-subject` Help page.

## Compare two grammars: `--vs`

`--vs <state>` parses the corpus with a second grammar, usually the original of a scratch copy, and compares it word by word with `--at`. The `change.kind` column takes the values `gained`, `lost`, `doubled`, `more-readings`, `fewer-readings`, `msa-retarget`, `features-changed`, `readings-changed`, `same`, `unpaired` and `unknown`, one per word by the precedence in `motif help query-subject`. When a Proposal changes wordform spellings or the default vernacular writing system, `--vs` pairs the sides by wordform object, and a word with no wordform on both sides is `unpaired`, counted in the header and never gained or lost.

```text
motif query words --in corpus:words.tsv --at file:variant/Testlang.fwdata --vs file:base/Testlang.fwdata --group change.kind
  change.kind  types   tokens
  same        190     3,900
  gained       12       260
  lost          3        41
```

### Judge the change: `--expect-loss`, `--expect-changed`, `--expect-gold-doubled`

With `--vs`, `words` can hold the whole comparison to the declarations a Trial takes. `--expect-loss <file>` and `--expect-changed <file>` name word lists (one word per line, NFD-matched as `motif trial --expect-loss` matches), and `--expect-gold-doubled <file>` is `word`, a tab and the reason. A `lost` word is declared by the loss file, a `doubled` word by the gold-doubled file, and any other change to the readings of a word that parsed before (`readings-changed`, `more-readings`, `fewer-readings`, `msa-retarget`, `features-changed`) by the changed file. Only a `gained` word, one that did not parse and now does, needs no declaration: it is counted as `gained` and never exits 6. `unknown` and `unpaired` words are counted as `unjudged`, never as a change. The JSON gains an `expectations` block holding, per class (`lost`, `changed`, `doubled`), `words`, `declared`, `undeclared` and the declared words that did not change (`declaredUnchanged`, with the first 20), then `undeclaredWords` (the first 20 by tokens, with `changeKind`), `undeclared`, `unjudged`, `gained` and `met`. The expectations need the whole word list, so they are refused with `--where`, `--sample` or `--fold-case`, and a blank file value is refused. The block counts every word of the read, whatever `--limit`, `--sort` or `--select` shows. The command exits 0 when every change is declared and 6, the code of a Trial with an undeclared loss, when one is not. It works with `--vs baseline` and `--vs export:<file>`; the MCP tool `motif_query` takes `expect_loss`, `expect_changed` and `expect_gold_doubled`, returns the same block, and has no exit code, so read `met`.

```text
motif query words --in corpus:words.tsv --at <proposalId> --project Testlang.fwdata --vs baseline --expect-loss losses.txt --expect-changed changes.txt
```

## Find affix pairs: `--pair`

`query words --in file:words.tsv --pair suffix` reads no grammar. It lists the pairs of source words where one is the other plus an affix X (`--pair prefix` for X before the base), per X with the bases that take it, or per base with `--group base`. `--x '<regex>'` keeps the Xs the whole X matches, `--with an,in` keeps the bases that take every listed X, and `--examples 5` lists example pairs. The old `query pairs --differ suffix` is this read; `--max-x`, `--segments` and `--split-hyphens` keep their meaning, but `--split-hyphens` is refused with `--project`, whose Valid Characters decide whether a hyphen joins.

With `--project`, a folder's words are split by the default vernacular writing system, and `corpus.writingSystemSource` names where it came from: `project` (its own file), `shared store` (this computer's) or `standard definition`. The last also adds a line to `corpus.splitting`, because another computer may hold that definition differently.

## Find gaps in a paradigm: `--twin`

`--twin <template>` rewrites each word that a `form ~ "regex"` predicate matches, from the regex's capture groups, and describes the rewritten form, its twin. The columns are `twin.form`, `twin.tokens`, `twin.in-corpus`, `twin.parse.state` and `twin.readings`. Use it to ask which words have a counterpart in the corpus and which counterparts parse.

```text
motif query words --in corpus:words.tsv --where 'form ~ "(.*)ake$"' --twin '$1ike' --group parse.state,twin.in-corpus --at file:Testlang.fwdata
```

## Query blocks in the Grammar Guide

A Guide section can carry a live corpus query. The block is a fenced `motif-query` block whose `run:` line is a `motif query words --in corpus:<paths>` command. The window shows the result as a table, and the query only reads. A block takes `--in corpus:`, `--where`, `--group`, `--at`, `--vs`, `--sample`, `--limit`, `--twin`, `--fold-case` and `--project`; a flag that writes a file is refused.

````text
```motif-query
id: ing-forms
title: Words in -ing
run: motif query words --in corpus:words.tsv --at file:Testlang.fwdata --group parse.state
columns: parse.state, types, tokens
expect: >=1
```
````

A `run:` line that still says `motif query corpus forms` is refused by `guide check`: the message names the retired verb and the `query words` spelling, and [Corpus forms to words](corpus-forms-to-words.md) maps each flag.

`expect:` declares the row count the block should give: `none`, a number (`127` or `exactly 127`), a range such as `100..150`, or a bound such as `at least 100`, `at most 5` or `>=1`. Add `where` and a query predicate to count only the rows it keeps (`expect: none where morph(PST)`); a block may have several `expect:` lines, each its own assertion. `motif guide check --project <fwdata>` (the `motif_guide_check` tool) runs every block read-only and reports `guide.query-count-mismatch` for a count outside the bound. `--build` first builds the parse indexes the blocks need, and `--no-run` only checks the block text. `guide check` is an Autonomous command, so set `MOTIF_AUTONOMOUS=1` or pass `--autonomous`.


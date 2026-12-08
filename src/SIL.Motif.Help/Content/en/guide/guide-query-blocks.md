# Query blocks in the Grammar Guide

A Grammar Guide section can carry a live query over a corpus. The window shows the answer as a table beside the text that explains it. The query only reads.

## Write a block

A block is a fenced `motif-query` block. Its `run:` line is one `motif query` line.

````text
```motif-query
id: ing-forms
title: Words in -ing
run: motif query words --in corpus:words.tsv --at file:Testlang.fwdata --group parse.state
columns: parse.state, types, tokens
expect: >=1
```
````

`expect:` is optional. It says how many rows the block should give. Use a number, a range such as `100..150`, or a bound such as `>=1`. A block is refused if its `run:` line would change something or names a file outside the project folder. A corpus block takes `--in corpus:<paths>`, `--where`, `--group`, `--at`, `--vs`, `--sample`, `--limit`, `--twin`, `--fold-case` and `--project`. A `run:` line that still uses the retired `corpus forms` query is refused, naming `motif query words --in corpus:<paths> ...` as its replacement; `docs/corpus-forms-to-words.md` maps each flag.

## Claim blocks

A fenced `motif-claim` block states a rule the corpus can answer: `id`, `says`, `words` (the id of a `motif-query` block of the same section), `expect` (a query predicate over a word's readings), optional `never` (forms that must not fit) and `support` (default 20). `motif guide check --claims` sorts the words into fits, fits unverified, does not fit, unknown predicted and unknown; see `motif help guide check`. `guide add` and `guide edit` accept `motif-query`, `motif-claim` and `motif-show` blocks and refuse any other fence.

## Use a block in the window

On **Grammar Guide**, a block shows **Run**, **Edit Query** and **Save Table**. Choose **Run** to run the query. **Edit Query** lets you change the text of the block, then **Save Query** keeps it with your pending changes. **Save Table** stages a small copy of the result as ordinary FieldWorks paragraphs after the block, so a linguist who opens the project in FieldWorks sees the table. Nothing reaches FieldWorks until you apply it.

Motif always shows a fresh result. The saved table is only a copy for people who read the Guide without Motif.

## Check the blocks

`motif guide check --project <fwdata>` runs every block read-only. It reports a block that was refused, failed, or has no parse index yet. A block that has none is reported with the command that builds it. A block whose count is outside one of its `expect:` lines (`none`, `at least N`, `at most N`, `exactly N`, a range or a symbol bound, each optionally `where <query predicate>`, and a block may have several) is reported as `guide.query-count-mismatch`; an upper bound (including `0`, `<5`, `<=5`) that an incomplete parse cannot prove is reported the same way as `unverifiable`, which the older forms did not do. These findings are advice. They do not block a Proposal, a Trial or Apply.

`motif guide refresh-tables --project <fwdata>` stages fresh saved tables. It is available on the command line and to connected assistants.

## Related pages

- [Query a corpus](guide:query-a-corpus) explains the queries.
- [Grammar Guide](guide:grammar-guide) describes the page.

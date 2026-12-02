# Check the Grammar Guide against the grammar

`guide check --project <fwdata> [--no-run | --build] [--claims [--approved <file.jsonl>]] [--timeout <seconds>] [--json]` reads the Grammar Guide of the current Baseline and reports what is out of step with the grammar: rules without a section, links to deleted objects, example words that no longer parse as their section says, and problems in the Guide's query blocks. Every finding is advisory; none blocks a Proposal, Apply or Trial.

Each fenced `motif-query` block in the Guide is run read-only, through the same evaluator the window uses, for both `motif query` lines and `motif query corpus forms` lines. A block that is refused, failed or cold is a finding, never a zero. The report lists one line per block: its id, its section (GDR-n and heading), its status, its row count and its time.

- `ok`: the query answered. The count is word types; it reads "at least N" when the parse behind it is incomplete. For a `group-by` block the rows are groups, so the line also gives the words and tokens beneath them.
- `refused`: the line was refused, and the finding carries the code (for example `guide-query.run-not-read-only` or `query.twin-needs-regex`).
- `not-built`: the query needs a parse index that is not built. The finding names the command that builds it (`motif guide check --build`); without `--build` the check builds nothing.
- `failed`: the query threw or ran past the per-block timeout.
- `skipped`: `--no-run` was given.

A `motif-query` block may declare what it should answer with `expect:` lines. A line is a bound, then optionally `where` and a query predicate. The bound is `none`, a number (`expect: 127` or `expect: exactly 127`), an inclusive range (`expect: 100..150`), or `at least N` or `at most N`; the symbol forms `>=1`, `>1`, `<=5` and `<5` are the same bounds. The count is the block's row count, the one the report lists (groups for a `group-by` block). With `where`, only the rows the predicate keeps are counted: `expect: none where morph(PST)` says no word of the block has a past-tense morph. The predicate is a query expression like the run line's `where`, and the check runs the run line again with it added, so it can use every column and predicate that line can. A `where` needs a `motif query corpus forms` line that does not use `--group-by`. A block may carry several `expect:` lines; each is checked on its own and each failure is its own finding. When an `ok` block's count is outside a bound, the check gives a `guide.query-count-mismatch` finding that says `expected <bound> [where <predicate>], found <count>` ("found at least N" when the parse is incomplete), and for a `where` it lists up to five of the words it counted. A value that is none of these forms, a predicate that is not a query expression, or a predicate the run line refuses (an unknown column) is a `guide.query-block-invalid` finding. A block with no `expect:` line is checked as before. A parse that is incomplete gives only "at least N", so a bound is a mismatch only when N is already above the most it allows; a bound that only limits the count from above (`none`, `at most`, `<`, `<=`) that an incomplete parse has not yet broken is also a `guide.query-count-mismatch` finding, saying `unverifiable`, because a word the parse did not finish could break it. Build or finish the parse and check again. This also applies to the older symbol forms: `expect: 0`, `0..5`, `<5` and `<=5` over an incomplete parse now report `unverifiable` (exit 7) when the lower bound has not already broken them, where they used to pass, because a word the parse did not finish could add rows. The report still prints in full, and the command exits 7 when any block has a count mismatch; every other finding leaves the exit code 0, as before. Not run under `--no-run`, and a refused, failed or not-built block gives its own finding, not a mismatch.

`--build` builds each corpus parse index a block needs and that is missing or stale (a grammar apply makes it stale), then checks the blocks. It runs the same build as the block's own `motif query corpus forms` line, under the same parser work limit and machine capacity rules, once per distinct index: blocks that share one reuse it. A cold build can take many minutes; `--timeout` bounds a query, not the build, and a build that fails is reported as `failed` for that block. `--build` cannot be combined with `--no-run`.

`--no-run` lists the blocks and checks the block text without running anything, which is the fast check. `--timeout <seconds>` is the longest one block may run before it is reported as failed (default 60). A block whose run line is not in NFC gets a `guide.query-not-normalized` finding (also under `--no-run`): Query composes patterns and corpus forms to NFC before matching, and refuses with `query.pattern-not-normalizable` a pattern it cannot compose safely, such as a character class holding a letter and its combining mark. A `motif group` line is not run by the check. Nothing is stored: the results are computed for the report and dropped.

The check also compares the Guide's Frame with the grammar. The Frame is the top-level Guide part titled `Frame`, with one bullet per name written `- <name> (<kind>)`, where the kind is `word class`, `slot`, `class`, `phoneme` or `gloss`; a paragraph that ends in no such kind is prose and names nothing. The check reads the same grammar objects `motif inventory` counts: parts of speech, affix slots, inflection classes, phonemes, and the abbreviations of closed inflection-feature values (the gloss tags FieldWorks shows). For each kind it reports `guide.frame-object-unnamed` for grammar objects the Frame does not name and `guide.frame-entry-no-object` for Frame bullets that name no object, each with the count and at most ten names; a Guide with no Frame over a grammar that has such objects gets one `guide.frame-missing` finding, which is shown but does not make the check out of sync or change the exit code. Names match exactly, after NFC, in the project's best analysis writing system (a phoneme may also be named by any of its codes). A name written in another writing system is not matched. Slot order is compared: for each affix template whose slots the Frame names two or more of, the Frame's slot bullets must follow the template's word order (prefix slots outermost first, then suffix slots, stem-adjacent first), and a template that differs gives one `guide.frame-slot-order` finding naming the template, both orders and the first bullet out of place (at most ten templates, then one summary). Slots the Frame does not name, and optionality, do not change the comparison. `coverage` has a `Frame <kind>` line per kind.

With `--json` the answer carries a `queryBlocks` array with `id`, `gdr`, `section`, `status`, `code`, `message`, `rows`, `complete`, `milliseconds` and, for a cold index, `buildCommand`; a group-by block also has `words`, and a block with a token total has `tokens`; `indexBuilt` is true when `--build` built its index; `expected` is the block's `expect` text when it has one.

## Claims: `--claims`

`--claims` also tests each fenced `motif-claim` block. A claim is a linguist's sentence the corpus can answer:

````text
```motif-claim
id: pl-s
says: Plural nouns take -s after a vowel-final stem.
words: pl-s-words
expect: seq(root, PL)
never: bookss, boxs
support: 20
```
````

`words` is the id of a `motif-query` block in the same section whose run line is a `motif query corpus forms` line with a `where` and no `--group-by`; those are the words the claim speaks of. `expect` is a query predicate over a word's readings (`morph(...)`, `seq(...)`, class tokens), the same language as a `where`. `support` is the fewest approved fitting words before the claim may back a rule (default 20). `never` lists forms that must not fit. The check runs the words block once as written and once with `expect` added to its `where`, and sorts each word type into one class:

- `fits`: an approved reading exists, the grammar produces every approved reading and no other, and a parsed reading meets `expect`.
- `fits unverified`: a parsed reading meets `expect`, but nothing approved settles which reading that is: the word has no approved reading, or the grammar also produces a reading no one approved. It is a candidate, not evidence. It does not count toward `support`, it never turns a claim clean, and a corpus word that is outside the approvals can only ever be this.
- `does not fit`: an approved reading is produced and no parsed reading meets `expect`. Each such word must be listed under the record's Exceptions, or the check gives `guide.claim-does-not-fit`.
- `unknown predicted`: no approved reading and no parsed reading meets `expect`, and the stem the words pattern captures with `(?<stem>...)` in its `form ~` regex is itself a word of the corpus.
- `unknown`: any other word with no reading that meets `expect`. When the parse is incomplete (a capped, timed-out or unanswered word, or more words than the check reads) the counts are lower bounds and the line says so.

Approved readings come only from `--approved <file.jsonl>`, the file `query corpus forms --approved` reads; without it no word is approved, so every word that meets `expect` is `fits unverified` and `support` is not met. The words under the record's Examples must fit and those under Exceptions must not (`guide.claim-example-mismatch`); every `never` form that fits is `guide.claim-never-accepted`. These small lists are run as one extra corpus, so with `--build` a claim that has them builds one more small parse index. A malformed claim is `guide.claim-invalid`; one that was refused, failed, timed out or needs a parse index is `guide.claim-not-run`. The report prints one line per claim (id, section, counts) and `--json` carries a `claims` array with the five counts, `support`, `supported`, `neverChecked` and `neverAccepted`. The command exits 7 for the example, never and does-not-fit findings as for a count mismatch. `--approved` needs `--claims`.

```text
motif guide check --project Koro.fwdata --no-run
motif guide check --project Koro.fwdata --build
```

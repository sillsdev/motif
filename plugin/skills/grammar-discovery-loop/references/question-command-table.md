# Question to MCP call table

Look here before writing a script. No Python in lanes: Motif and PanGloss answer these questions. Every row was run on a
Swahili sample project (800 corpus types, PanGloss parse) against Motif at main `de0f02c89`, except rows marked
"(not run)". Rows are MCP tool calls; the `where` and `select` strings are the query language and are the same whatever
the surface. `corpus` takes a `form<TAB>count` list, a weights.json or a folder, and `<p>` is the project name; copy
them as written. A guid or a canonical id works wherever an id is asked (`motif_id_convert` prints both).
The answer is the tool's JSON. How and whether an agent may use the command line is written once in Help page
`agents/start-here`; this table shows MCP only.

| Tool | Profile |
|---|---|
| `motif_query_corpus_forms`, `motif_query`, `motif_explain`, `motif_hand_analysis_check` | default |
| `motif_query_pairs`, `motif_hypothesis_neighbours`, `motif_hypothesis_report`, `motif_list_hypotheses` | full |
| `motif_forms_transduce`, `motif_activity` (`log`), `motif_id_convert` | full |
| `motif_transduce_forms`, `motif_set_default_vernacular`: the route to a phonemic default writing system for a script project (add the writing system, transduce, merge and retire phonemes, set the default, rewrite environments) | default, full |

`motif_query` takes `from` for the subject (`entries`, `msas`, `senses`, `objects`, `uses`) and `batch` as an array of
query objects. A relative path in `write_words`, `out` or a file argument resolves against the server's working
directory, so give absolute paths.

Each tool's description carries its Help page, and `motif_guide` reads the encoding guides. The first call to
`motif_query_corpus_forms` on a grammar and corpus builds a cached parse index (minutes on a large grammar); later
calls load it in seconds. `readings`, `only-via`, `at: "retire:<ids>"`, `group_by: "cause"`, `seq` and `morph` all read that
index.


## Readings, causes and retirement

| Question | MCP call | Help entry |
|---|---|---|
| Which words have more than one reading, and how many? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: "readings > 1", at: "file:<p>.fwdata", project: "<p>.fwdata", limit: 20)` | `query corpus forms` |
| What are one word's readings, and the entries behind them? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: 'form = "katika"', group_by: "cause", at: "file:<p>.fwdata", project: "<p>.fwdata")` (each reading's morphs carry `entry`, `msa`, `form`, `kind`, `gloss`) | `query corpus forms` |
| What morph chains does every word that uses entry X have, with glosses? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: "morph(entry:<guid>)", count_by: "morph-seq", at: "file:<p>.fwdata", project: "<p>.fwdata")` | `query corpus forms` |
| Which chains read stem + APPL + STAT, in what order, and how many tokens? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: "seq(APPL, STAT)", count_by: "morph-seq", at: "file:<p>.fwdata", project: "<p>.fwdata")` (add `adjacent: true` for neighbours) | `query corpus forms` |
| Why are words ambiguous: homophone, lexicalised vs derived, boundary shift? | `motif_query_corpus_forms(corpus: "<words.tsv>", group_by: "cause", at: "file:<p>.fwdata", project: "<p>.fwdata")` (types, tokens and one example per cause) | `query corpus forms` |
| Which words parse only through entry X? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: "only-via(entry:<guid>)", at: "file:<p>.fwdata", project: "<p>.fwdata")` | `query corpus forms` |
| Which words parse only through one analysis (MSA) or form? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: "only-via(msa:<guid>)", at: "file:<p>.fwdata", project: "<p>.fwdata")` (`form:<guid>` for a form) | `query corpus forms` |
| If I retire entry X, which words lose every reading, and which keep some? | `motif_query_corpus_forms(corpus: "<words.tsv>", at: "retire:entry:<guid>", project: "<p>.fwdata", limit: 20)` (comma-separate several ids; the answer has `whatIf.words`; it is an estimate, so Trial before Apply) | `query corpus forms` |
| How many words have 1, 2, 3 readings, in types and tokens? | `motif_query_corpus_forms(corpus: "<words.tsv>", group_by: "parse.state,readings", sum: "tokens", at: "file:<p>.fwdata", project: "<p>.fwdata")` | `query corpus forms` |
| Which words does a list of stems carry, per stem? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: "realizes(@stems.txt, attested)", by_morph: true, at: "file:<p>.fwdata", project: "<p>.fwdata")` (one `entry:<guid>` or `root:<form>` per line, `#` comments) | `query corpus forms` |
| Which words carry one affix or stem in any surface form? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: "realizes(entry:msa, attested)", at: "file:<p>.fwdata", project: "<p>.fwdata")` | `query corpus forms` |

## Counts, samples and working sets

| Question | MCP call | Help entry |
|---|---|---|
| How many types and tokens parse, fail, or are unsegmentable? | `motif_query_corpus_forms(corpus: "<words.tsv>", group_by: "parse.state", sum: "tokens", at: "file:<p>.fwdata", project: "<p>.fwdata")` | `query corpus forms` |
| Tokens of a pattern, parsed against unparsed? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: 'form ~ ".*ni$"', group_by: "parse.state", sum: "tokens", at: "file:<p>.fwdata", project: "<p>.fwdata")` | `query corpus forms` |
| A reproducible random sample of the unparsed words, saved as a working set with counts? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: "parse.state = none", at: "file:<p>.fwdata", project: "<p>.fwdata", sample: 50, seed: 7, write_words: "work.tsv", with_counts: true)` (`force: true` overwrites) | `query corpus forms` |
| Which words from my list parse now? One call for the whole list. | `motif_query_corpus_forms(corpus: "work.tsv", group_by: "parse.state", sum: "tokens", at: "file:<p>.fwdata", project: "<p>.fwdata")`, then `motif_query_corpus_forms(corpus: "work.tsv", where: "parse.state = parsed", at: "file:<p>.fwdata", project: "<p>.fwdata", write_words: "now-parse.tsv", with_counts: true)` | `query corpus forms` |
| Several books or weight files as one corpus? | `corpus: "a.weights.json,b.tsv"`; counts are summed | `query corpus forms` |
| What did a variant grammar gain and lose against the original? | `motif_query_corpus_forms(corpus: "<words.tsv>", at: "file:variant/p.fwdata", vs: "file:base/p.fwdata", group_by: "change.kind", sum: "tokens")` (then `where: "change.kind = lost"`) | `query corpus forms` |
| Does the word without the suffix exist, and does it parse? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: 'form ~ "(.*)ni$"', twin: "${1}", group_by: "parse.state,twin.parse.state", at: "file:<p>.fwdata", project: "<p>.fwdata")` | `query corpus forms` |
| How does the grammar compare with a linguist's approved readings? | `motif_query_corpus_forms(corpus: "<words.tsv>", approved: "approved.jsonl", at: "file:<p>.fwdata", project: "<p>.fwdata")` | `query corpus forms` |
| Which affix candidates are there, ranked by distinct stems? | `motif_query_pairs(corpus: "<words.tsv>", differ: "suffix")` (or `"prefix"`; needs no project) | `query pairs` |
| Which words match a sound pattern? | `motif_query_corpus_forms(corpus: "<words.tsv>", where: "phon(Cvl V C V)", at: "file:<p>.fwdata")` (class names from `motif_query(from: "objects", project: "<p>.fwdata", where: "class is natural_class")`) | `query corpus forms` |

## Stacked affixes and rule changes

| Question | MCP call | Help entry |
|---|---|---|
| Can an affix apply twice? Find the doubled words first. | `motif_query_corpus_forms(corpus: "<words.tsv>", where: 'parse.state = none and form ~ ".*(ik)(ik).*"', at: "file:<p>.fwdata", project: "<p>.fwdata")` (the engine has no back-references, so write the doubled string out). A parsed repeat shows as `seq(APPL, APPL)` with `count_by: "morph-seq"` | `query corpus forms` |
| Then let the affix apply twice (1 to 3). | `motif_set_affix_max_apps(draft: "<d>", project: "<p>.fwdata", msa: "<msa id>", expected_max_apps: 1, max_apps: 2)` (full); Trial with the repeated forms | `compose-set-affix-max-apps` |
| Is a neighbouring rule already on record for this change? | `motif_hypothesis_neighbours(project: "<p>.fwdata", change: "d>r", environment: "_ an")` | `hypothesis neighbours` |
| Retire many entries in one Draft. | `motif_compose_batch(draft: "<d>", project: "<p>.fwdata", intents: [...])`, each intent `{"verb":"compose-delete-lexical-entry","intent":{"entry":"<canonical id>"}}` | `compose-batch` |
| Tag the stems a query selects with an exception feature. | `motif_compose_batch(draft: "<d>", project: "<p>.fwdata", intents: [{"verb":"compose-tag-stems-by-query","intent":{"query":{...},"exceptionFeature":"<id>","gate":"rule"}}])` (not run) | `compose-tag-stems-by-query` |
| Confirm a retire estimate or a rule. | `motif_trial(project: "<p>.fwdata", proposal: "<proposalId>", words_file: "work.tsv")` (not run; it waits up to `wait_seconds`, default 40) | `trial` |
| Did the Trial lose, gain or double any word beyond what I expected? | `motif_proposal_trial(project: "<p>.fwdata", proposal_id: "<proposalId>", out: "trial.jsonl", expect_retired: "r.jsonl", max_doubled: 5)` (not run; the answer says whether the gate is green) | `proposal trial` |

## Reading the grammar itself (no XML scripts)

| Question | MCP call | Help entry |
|---|---|---|
| Which templates, slots and affixes, with ids? | `motif_query(from: "objects", project: "<p>.fwdata", where: "class is affix_template", select: "+detail", limit: 5)` (raise `limit` for all) | `query subject` |
| One inflection class with its stems, their analyses and forms, and the affix forms restricted to it? | `motif_query(from: "entries", project: "<p>.fwdata", where: "class has '<name>'", select: "+forms,+msas")` (the class itself: `motif_query(from: "objects", where: "class is inflection_class and label is '<name>'", select: "+detail")`) | `query subject` |
| Which entries match a form, class, category or gloss, with allomorphs and slots? | `motif_query(from: "entries", project: "<p>.fwdata", where: "form is serikali", select: "+senses,+forms,+msas,+guid")` | `query subject` |
| What does FieldWorks store for one word: every analysis, its opinion (approved, disapproved, candidate), morphs, and where Texts use it? | `motif_query(from: "words", in: "texts", project: "<p>.fwdata", where: "form is <word>", select: "form,+analyses,+positions")` (`opinion` `approved` is the approved analysis; `inFieldWorks` says whether the word is a wordform; `isStale` says the save moved on since the Baseline) | `query subject` |
| Many such questions at once. | `motif_query(from: "entries", project: "<p>.fwdata", batch: [{"where":"form is serikali"}, ...])` (an array of query objects keyed by argument name) | `query subject` |
| Phonemes, classes, environments, POS, rules? | `motif_query(from: "objects", project: "<p>.fwdata", where: "class is <kind> and label ~ '<text>'")` | `query subject` |
| Guid to canonical id, or back? | `motif_id_convert(ids: ["<id>", ...])` | `id convert` |
| Why does this word not parse? | `motif_explain(word: "<word>", project: "<p>.fwdata", max_paths: 16)` | `explain` |

## Not answered yet (gaps)

Do not write a script; file or add to a `motif-query` issue.

- One table of every word's readings with entry ids and glosses. `count_by: "morph-seq"` prints glosses only when the query has a
  `morph` or `seq` predicate, and `group_by: "cause"` shows one example per cause.
- Which words fall in a cause, and a per-entry roll-up of "stems a derivation also produces" (`group_by: "cause"` gives counts and one example).
- A stratified sample (a `stratify` argument), and a tally of the matches by an external label column.
- A one-line parse summary: `motif_explain` with `max_paths: 16` prints 16 paths per word, and lists no output readings.
- A POS default inflection class and allomorph class restrictions, and MSA feature structures, from `motif_query` on `objects` with `select: "+detail"`.
- Retire entries or prohibitions from a query result or an id file (a `from_query` option on `motif_compose_batch`); the retire list is built by hand.
- Paradigm tables from parse analyses.

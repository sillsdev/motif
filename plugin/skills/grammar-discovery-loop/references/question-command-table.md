# Question to command table

Look here before writing a script. No Python in lanes: Motif and PanGloss answer these questions. Every row was run on a
Swahili sample project (800 corpus types, PanGloss parse) against Motif at main `de0f02c89`, except rows marked
"(help only; not run)". In the commands, `--corpus` takes a `form<TAB>count` list, a weights.json or a folder, and `<p>` is the project name; copy them as written. A guid or a canonical id works wherever an id is asked (`motif id convert <id>` prints both).
MCP tools, for a worker that has no shell (arguments are the CLI flags in snake_case, the answer is the CLI's `--json`):

| CLI verb | MCP tool | Profile |
|---|---|---|
| `motif query --corpus <c> forms ...` | `motif_query_corpus_forms` (`corpus`, `where`, `at`, `write_words`, `out`, ...) | default |
| `motif query <entries\|msas\|senses\|objects\|uses> ...` (and `--batch`) | `motif_query` (`from` names the subject; `batch` is an array of query objects) | default |
| `motif explain --batch <f> --out <o>` (also `--word`, `--morpheme`, `--load`) | `motif_explain` | default |
| `motif hand-analysis check --input <f>` | `motif_hand_analysis_check` (`input` is the document itself) | default |
| `motif query --corpus <c> pairs ...` | `motif_query_pairs` | full |
| `motif hypothesis neighbours` / `report`, `motif list hypotheses` | `motif_hypothesis_neighbours` / `motif_hypothesis_report` / `motif_list_hypotheses` | full |
| `motif forms transduce`, `motif activity --log <f>` | `motif_forms_transduce`, `motif_activity` (`log`) | full |
| Switch a script project to a phonemic default writing system: `motif help writing-systems` has the whole route (add the writing system, `forms transduce`, `compose-merge-phoneme`, `compose-set-default-vernacular`, `compose-rewrite-environments`, `compose-retire-phoneme`) | `motif_set_default_vernacular`, `motif_transduce_forms` | default, full |

A relative path in `write_words`, `out` or `batch` resolves against the working directory of the process that runs the command; over MCP that is the server's, so give absolute paths.

Read the Help page with `motif help <page>`; add `--full` for the examples.

The first query on a grammar and corpus builds a cached parse index (minutes on a large grammar); later queries load it
in seconds. `readings`, `only-via`, `--at retire:<ids>`, `--group-by cause`, `seq` and `morph` all read that index.

## Readings, causes and retirement

| Question | Command | Help page |
|---|---|---|
| Which words have more than one reading, and how many? | `motif query --corpus <words.tsv> forms where 'readings > 1' --at file:<p>.fwdata --project <p>.fwdata --limit 20` | `query corpus forms` |
| What are one word's readings, and the entries behind them? | `motif query --corpus <words.tsv> forms where 'form = "katika"' --group-by cause --at file:<p>.fwdata --project <p>.fwdata --json` (each reading's morphs carry `entry`, `msa`, `form`, `kind`, `gloss`) | `query corpus forms` |
| What morph chains does every word that uses entry X have, with glosses? | `motif query --corpus <words.tsv> forms where 'morph(entry:<guid>)' --count-by morph-seq --at file:<p>.fwdata --project <p>.fwdata` | `query corpus forms` |
| Which chains read stem + APPL + STAT, in what order, and how many tokens? | `motif query --corpus <words.tsv> forms where 'seq(APPL, STAT)' --count-by morph-seq --at file:<p>.fwdata --project <p>.fwdata` (add `adjacent=true` for neighbours) | `query corpus forms` |
| Why are words ambiguous: homophone, lexicalised vs derived, boundary shift? | `motif query --corpus <words.tsv> forms --group-by cause --at file:<p>.fwdata --project <p>.fwdata` (types, tokens and one example per cause) | `query corpus forms` |
| Which words parse only through entry X? | `motif query --corpus <words.tsv> forms where 'only-via(entry:<guid>)' --at file:<p>.fwdata --project <p>.fwdata` | `query corpus forms` |
| Which words parse only through one analysis (MSA) or form? | `motif query --corpus <words.tsv> forms where 'only-via(msa:<guid>)' --at file:<p>.fwdata --project <p>.fwdata` (`form:<guid>` for a form) | `query corpus forms` |
| If I retire entry X, which words lose every reading, and which keep some? | `motif query --corpus <words.tsv> forms --at retire:entry:<guid> --at file:<p>.fwdata --project <p>.fwdata --limit 20` (comma-separate several ids; `--json` has `whatIf.words`; it is an estimate, so Trial before Apply) | `query corpus forms` |
| How many words have 1, 2, 3 readings, in types and tokens? | `motif query --corpus <words.tsv> forms --group-by parse.state,readings --sum tokens --at file:<p>.fwdata --project <p>.fwdata` | `query corpus forms` |
| Which words does a list of stems carry, per stem? | `motif query --corpus <words.tsv> forms where 'realizes(@stems.txt, attested)' --by-morph --at file:<p>.fwdata --project <p>.fwdata --json` (one `entry:<guid>` or `root:<form>` per line, `#` comments) | `query corpus forms` |
| Which words carry one affix or stem in any surface form? | `motif query --corpus <words.tsv> forms where 'realizes(entry:msa, attested)' --at file:<p>.fwdata --project <p>.fwdata` | `query corpus forms` |

## Counts, samples and working sets

| Question | Command | Help page |
|---|---|---|
| How many types and tokens parse, fail, or are unsegmentable? | `motif query --corpus <words.tsv> forms --group-by parse.state --sum tokens --at file:<p>.fwdata --project <p>.fwdata` | `query corpus forms` |
| Tokens of a pattern, parsed against unparsed? | `motif query --corpus <words.tsv> forms where 'form ~ ".*ni$"' --group-by parse.state --sum tokens --at file:<p>.fwdata --project <p>.fwdata` | `query corpus forms` |
| A reproducible random sample of the unparsed words, saved as a working set with counts? | `motif query --corpus <words.tsv> forms where 'parse.state = none' --at file:<p>.fwdata --project <p>.fwdata --sample 50 --seed 7 --write-words work.tsv --with-counts` (`--force` overwrites) | `query corpus forms` |
| Which words from my list parse now? One call for the whole list. | `motif query --corpus work.tsv forms --group-by parse.state --sum tokens --at file:<p>.fwdata --project <p>.fwdata`, then `motif query --corpus work.tsv forms where 'parse.state = parsed' --at file:<p>.fwdata --project <p>.fwdata --write-words now-parse.tsv --with-counts` | `query corpus forms` |
| Several books or weight files as one corpus? | `--corpus a.weights.json,b.tsv` (or repeat the flag); counts are summed | `query corpus forms` |
| What did a variant grammar gain and lose against the original? | `motif query --corpus <words.tsv> forms --at file:variant/p.fwdata --vs file:base/p.fwdata --group-by change.kind --sum tokens` (then `where 'change.kind = lost'`) | `query corpus forms` |
| Does the word without the suffix exist, and does it parse? | `motif query --corpus <words.tsv> forms where 'form ~ "(.*)ni$"' --twin '${1}' --group-by parse.state,twin.parse.state --at file:<p>.fwdata --project <p>.fwdata` | `query corpus forms` |
| How does the grammar compare with a linguist's approved readings? | `motif query --corpus <words.tsv> forms --approved approved.jsonl --at file:<p>.fwdata --project <p>.fwdata` | `query corpus forms` |
| Which affix candidates are there, ranked by distinct stems? | `motif query --corpus <words.tsv> pairs --differ suffix` (or `prefix`; needs no project) | `query pairs` |
| Which words match a sound pattern? | `motif query --corpus <words.tsv> forms where 'phon(Cvl V C V)' --at file:<p>.fwdata` (class names from `motif query objects --project <p>.fwdata --where "class is natural_class"`) | `query corpus forms` |

## Stacked affixes and rule changes

| Question | Command | Help page |
|---|---|---|
| Can an affix apply twice? Find the doubled words first. | `motif query --corpus <words.tsv> forms where 'parse.state = none and form ~ ".*(ik)(ik).*"' --at file:<p>.fwdata --project <p>.fwdata` (the engine has no back-references, so write the doubled string out). A parsed repeat shows as `seq(APPL, APPL)` with `--count-by morph-seq` | `query corpus forms` |
| Then let the affix apply twice (1 to 3). | `motif compose-set-affix-max-apps --draft <d> --project <p>.fwdata --intent '{"msa":"<msa id>","expectedMaxApps":1,"maxApps":2}'`; Trial with the repeated forms | `compose-set-affix-max-apps` |
| Is a neighbouring rule already on record for this change? | `motif hypothesis neighbours --project <p>.fwdata --change d>r --environment "_ an"` | `hypothesis neighbours` |
| Retire many entries in one Draft. | `motif compose-batch --draft <d> --project <p>.fwdata --intents retire.json`, each intent `{"verb":"compose-delete-lexical-entry","intent":{"entry":"<canonical id>"}}` | `compose-batch` |
| Tag the stems a query selects with an exception feature. | `motif compose-tag-stems-by-query --draft <d> --project <p>.fwdata --intent '{"query":{...},"exceptionFeature":"<id>","gate":"rule"}'` (help only; not run) | `compose-tag-stems-by-query` |
| Confirm a retire estimate or a rule. | `motif trial --project <p>.fwdata <proposalId> --words work.tsv --wait` (help only; not run) | `trial` |
| Did the Trial lose, gain or double any word beyond what I expected? | `motif proposal trial --project <p>.fwdata <proposalId> --out trial.jsonl --expect-retired r.jsonl --max-doubled 5` (help only; not run; exit 6 unless green) | `proposal trial` |

## Reading the grammar itself (no XML scripts)

| Question | Command | Help page |
|---|---|---|
| Which templates, slots and affixes, with ids? | `motif query objects --project <p>.fwdata --where "class is affix_template" --select +detail --limit 5` (`--json` for all) | `query subject` |
| One inflection class with its stems, their analyses and forms, and the affix forms restricted to it? | `motif query entries --project <p>.fwdata --where "class has '<name>'" --select +forms,+msas --json` (the class itself: `motif query objects --where "class is inflection_class and label is '<name>'" --select +detail`) | `query subject` |
| Which entries match a form, class, category or gloss, with allomorphs and slots? | `motif query entries --project <p>.fwdata --where "form is serikali" --select +senses,+forms,+msas,+guid --json` | `query subject` |
| Many such questions at once. | `motif query entries --project <p>.fwdata --batch q.jsonl` (one JSON object per line keyed by flag name, such as `{"where":"form is serikali"}`) | `query subject` |
| Phonemes, classes, environments, POS, rules? | `motif query objects --project <p>.fwdata --where "class is <kind> and label ~ '<text>'"` | `query subject` |
| Guid to canonical id, or back? | `motif id convert <id>...` | `id convert` |
| Why does this word not parse? | `motif explain --word <word> --project <p>.fwdata --max-paths 16` | `explain` |

## Not answered yet (gaps)

Do not write a script; file or add to a `motif-query` issue.

- One table of every word's readings with entry ids and glosses. `--count-by morph-seq` prints glosses only when the query has a
  `morph` or `seq` predicate, and `--group-by cause` shows one example per cause.
- Which words fall in a cause, and a per-entry roll-up of "stems a derivation also produces" (`--group-by cause` gives counts and one example).
- A stratified sample (`--stratify tokens`), and a tally of the matches by an external label column.
- A one-line parse summary: `explain --word <word> --max-paths 16` prints 16 paths per word, and text mode lists no output readings.
- A POS default inflection class and allomorph class restrictions, and MSA feature structures, from `query objects --select +detail`.
- Retire entries or prohibitions from a query result or an id file (`compose-batch --from-query`); the retire list is built by hand.
- Paradigm tables from parse analyses.

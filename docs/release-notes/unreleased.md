# Unreleased

- Breaking: `query corpus forms --json` and `--out` rows now report schema `motif.query.corpus-forms.v2`. The `--vs` cell of each row is `vs.changeKind` (it was `vs.change`, renamed by the `change.kind` classifier); a reader that checks the schema id sees v2 and no longer meets a renamed field under v1. v1 is not accepted anywhere.
- Breaking: `query corpus forms --json` and `--out` rows now report schema `motif.query.corpus-forms.v3`: a row may carry `disposition`, the category of the word type's standing disposition, which `query words` reads as a column, a `--where` field and a group key. v2 is not accepted anywhere.
- `query forms`, `grammar progress` and `overview` answer within 8 KB at default flags. `query forms` and `grammar progress` page with `--cursor` (and `--limit`, exact when given) and write every row or measure with `--out <file>` (`--force` replaces it); the page names `truncated.nextCursor` and `nextStep`. `overview` lists each writing system's id, name, abbreviation, kind, position and default flag; the fonts and style sizes are in the writing-systems read.
- A Source with an absolute path is machine-local: `source add` says so in the diagnostic `source.machine-local-path`, and a read that finds any Source file missing is refused with `source.file-missing` (facts `sourceId`, `path`, `machineLocal`) instead of the generic `query.corpus-invalid`.
- `query corpus forms --group-by suffix:<pattern>[,parse.state]` counts types and tokens per matched suffix (an alternation such as `suffix:aan|an|in`, longest match, `(none)` for the rest), so a suffix inventory with Baseline parse states is one call; `final:n` already covers suffixes of one fixed length.
- Every corpus is a Source. The project's Sources list holds corpus, word-list and non-word Sources beside Paratext ones, each with a path, origin and licence (a filter is refused with `source.filter-not-applied` until reads apply it), and `source add` stages any kind. The corpus Sources are the default of every verb that takes `--corpus` (`query corpus forms`, `query pairs`, `grammar progress` and the `trial --siblings` corpus); `--corpus source:<id>` reads one, and a refusal with none names `source add` (`corpus.no-source`). Removed: the `[corpus] source` key (a `[corpus]` table is refused), and the verbs `add-corpus`, `show-corpus` and `corpora`, which are `source add --kind corpus`, `source show` and `source list`. A corpus made with the old `add-corpus` has no Source, so reads refuse with `corpus.no-source`: register it with `source add <id> --kind corpus --path <folder|file>`, which adopts the stored corpus of the same id.
- `morph(root.class:<category>)` and `seq(...)` match a reading whose stem has that part of speech or a subcategory of it, so a Guide block can say `expect: none where morph(root.class:Verb)`; a stem with no category matches no value, and a category the project lacks is refused as `query.root-class-unknown` with the near names (#856, part of #394).
- `guide check --claims [--approved <file>] [--at baseline|<proposal-id>]` tests `motif-claim` blocks and sorts each claim's words into fits, fits unverified, does not fit, unknown predicted and unknown; `guide add` and `guide edit` accept `motif-claim` blocks beside `motif-query` and `motif-show` and still refuse other fences (Part of #394, S4).
- `guide check --claims` now counts the approved analyses the Baseline already holds when no `--approved` file is given, reports an Outside check per claim (approved words outside its words block that fit, bounded and advisory), and takes `--at baseline|<proposal-id>` to read the stored Baseline copy or the grammar after a Proposal (its Trial copy when current, else a scratch build, as `trace --proposal`); a Trial prints one bounded `Guide claim (advisory)` line per claim its changed words touch (Part of #394, S4; #928).
- `hypothesis test <H-n> --non-words letter-swap[:N]` swaps the gained letters of the hypothesis's predicted forms into N non-words, counts how many predicted forms and how many non-words are attested words of the project, records the counts as the test, and reports both rates, so a high non-word rate flags overgeneration without a hand-filled control.json.
- The Affected Set marks an environment edit, and an add or remove of an environment on an allomorph that stays conditioned, by the environment's id instead of the owning entry, and sends all of a Proposal's environment-only marks as one query named `<operation>/environments` when two or more environment-only operations merge (with one, the query keeps the name `<operation>/<guid>`); the screen must judge that query's environments jointly.

## Removed: the read verbs fold into `query <subject>`

`motif query` reads one model: `entries`, `msas`, `senses`, `objects` and `uses`, each with `--where`, `--select`, `--group`, `--having`, `--sort`, `--limit`, `--out` and `--batch`, at `--at baseline|<proposal-id>|file:<fwdata>`. The old verbs are removed with no aliases. Update scripts, agent prompts and MCP profiles.

- `lexicon find` and `lexical-entry` are `query entries` (`+senses`, `+forms`, `+msas`) and `query senses`; `motif_lexicon`, `motif_lexicon_find` and `motif_entry` are `motif_query` with `from`.
- `grammar read` and `motif_grammar_read` are `query objects` (`--select +detail` for the old item); `inventory`, `uses`, `inspect` and `query stems|values|uses|objects` are `query objects`, `query entries`, `query senses` and `query uses`; `motif_inventory` and `motif_query_schema` are gone.
- `motif_query` takes the subject as `from`. A custom profile that names a removed tool fails to load.
- Filters that moved: `--exact X` is `--where "headword is X"` (NFD, with the marker rule; add `--fold-case` to ignore case), or `--where "form is X"` when alternate forms matter (the old `--exact` matched them), `--query abc` is `--where 'search ~ "abc"'` (the headword, glosses and alternate forms, folded the same way), and `--all` or a `--limit` above 200 is `--out rows.tsv`. A lane that paged with `--limit` now has `--cursor` for the next page and `--out` for every row.
- `--select +guid` adds the guid to nested senses, forms and analyses too, and `--where "id = <guid>"` takes a guid or a canonical id.
- `word-context`, `motif_word` and `analyses` are `query words --in texts --where "form is <word>" --select form,+analyses,+positions` (CLI) and `motif_query` with `from: "words"` (MCP). `+analyses` gives each word's stored analyses with the individual opinion (`approved`, `disapproved`, `candidate`), occurrence counts, morph links, `inFieldWorks`, the word's link and script spelling, and the Baseline token and `isStale` in the answer header; `+positions` lists the segments that use each analysis. A `candidate` is an analysis no person has decided. `analyses --assessment` (an Assessment's parser results with a stale check) is removed with no replacement. A custom profile that names `motif_word` fails to load.
- Lost until the corpus `--in` arrives: the measured `attested`, `applied` and `carriers` columns (S4b adds them) and the `class_restricted` filter.
- Breaking: `query corpus screen` and `motif_query_corpus_screen` are removed with no alias. `motif query words --in texts --at <state> --group parse.state` (or `--in corpus`, or `--in file:<words>`) gives the same answer: parsed is may parse, none is cannot parse, and capped, timed-out, failed and unsegmentable are undecided, each with types and tokens. `--out words.tsv --select form,tokens,parse.state` replaces `--words-out`. The stored screen summaries are no longer written.

## Breaking for MCP and CLI clients

The Grammar Design Records list is now the Grammar Guide, and its commands are renamed with no aliases. Update scripts, agent prompts and MCP profiles.

- CLI verbs: `motif gdr list`, `gdr show` and `gdr check` are now `motif guide list`, `guide show` and `guide check`. `motif gdr ...` is an unknown command.
- MCP tool: `motif_gdr_show` is now `motif_guide_show`. A custom profile that names the old tool fails to load.
- `hypothesis link` options `--gdr`, `--gdr-section` and `--gdr-none` are now `--guide`, `--guide-section` and `--guide-none`. In MCP and JSON the fields `GdrId`, `GdrSection` and `GdrNone` are now `GuideId`, `GuideSection` and `GuideNone`.
- Refusal and finding codes `gdr.*` are now `guide.*` (for example `gdr.not-found` is `guide.not-found`, `gdr.no-records` is `guide.no-records`).
- Motif reads the possibility list named "Grammar Guide". A list still named "Grammar Design Records" is read too, with a `guide.list-old-name` warning from `guide check` asking you to rename it in FieldWorks. Both names present is refused as ambiguous.
- Record ids stay `GDR-n`, and the Motif store keeps its existing hypothesis columns; nothing is migrated.
- `MOTIF_DEVELOPER_COMMANDS=1` no longer opens the Autonomous commands, which now refuse with `command.autonomous-required`. Set `MOTIF_AUTONOMOUS=1` or pass the global `--autonomous` flag instead; there is no alias. Moved commands: `discard-draft`, `discard-empty-drafts`, `reopen`, `duplicate`, `split`, `defer`, `reject`, `supersede`, `promote-gloss`, `preflight`, `add-delete-lexeme-form`, `project create`, `guide list` and `guide check`. They are never MCP tools. The same switch also makes `apply` an Autonomous-mode Apply, which needs a green Gate and `--message`; `motif help autonomous` explains it.

Grammar states have one name. Update scripts, agent prompts and MCP profiles; the old flags are refused with `query.invalid` or `query.state-invalid`, naming the new form.

- `query forms --as-of X` is `--at X`, `--sides both` is `--vs baseline`, and `--trial X` is `--at trial:X`. A morph position (`--at 2`, `--at final`) is refused with `query.state-invalid`. A Proposal with no current Trial copy is read from a scratch build, and the answer says `scratch`. The `pending` side and its reasons are gone; the `sides` version is 2. The refusal `query.as-of-unavailable` is `query.state-unavailable`.
- `query corpus forms` takes `--at` and `--vs` in place of `--grammar` (`--at file:<fwdata>`), `--baseline-grammar` (`--vs`), `--what-if-draft` (`--at draft:<name>`) and `--what-if-retire` (`--at retire:<ids>`). Its answer carries `states`.
- `trace` and `proposal why-lost` take `--at` in place of `--proposal`.
- The scorer flags of `query stems` (`--change`, `--score`, `--wordset` and the rest), `query evidence` and `query saved` are members (`query`, `saved`) of the `hypothesis test --file` document.
- MCP `motif_query` drops `saved`, `trial_id`, `change`, `score`, `exceptions`, `unit`, `members`, `context` and `evidence`, and renames `as_of` and `sides` to `at` and `vs`; `motif_trace` and `motif_why_lost` take `at` in place of `proposal`; `motif_query_corpus_forms` takes `at` and `vs` in place of `grammar`, `baseline_grammar`, `what_if_draft` and `what_if_retire`.

## Removed: Advanced AI mode and the AI Handoff

There is no Advanced AI mode and no AI Handoff. They are removed with no aliases ([ADR 0038](../adr/0038-advanced-ai-mode-and-the-ai-handoff-are-retired.md)). Update scripts, agent prompts and notes.

- CLI verbs: `motif settings advanced-ai [on|off]` and `motif handoff` are unknown commands. `MOTIF_ADVANCED_AI_MODE_PATH` and the `advanced-ai-mode.json` preference file are no longer read.
- MCP: the `motif_advanced_ai_setup` prompt is gone. An assistant-eligible command is a tool whenever the launch profile selects it; no setting hides it.
- Settings: the **Assistant Access** group and **Let Assistants Use Motif's Tools**, and the **Show Hand Off by Copying Files** choice, are gone. A saved value for either is ignored.
- Window: the AI Handoff panel and its Copy path, starter prompt and question copy buttons, and dragging its files, are gone. Copy for a chat model on a Try a Word diagnostic is gone too; Copy Trace and Copy diagnostic JSON stay.
- Refusal codes `command.advanced-ai-mode-required`, `advanced-ai.disabled`, and `handoff.cancelled`, `handoff.destination-exists`, `handoff.invocation-mismatch`, `handoff.invocation-not-found`, `handoff.invocation-required`, `handoff.parser-unavailable`, `handoff.source-unavailable`, `handoff.statistics-unavailable`, `handoff.text-not-found`, `handoff.trace-baseline-unavailable` and `handoff.trace-unavailable` no longer occur.
- Docs: `docs/handoff/assessment-format.md` and `flextext-json-format.md` are deleted. `docs/handoff/trace-diagnostic-format.md` and `grammar-health-format.md` stay at their URLs.
- Unchanged: Apply stays a person's act and is never an MCP tool. The Autonomous surface still needs `MOTIF_AUTONOMOUS=1` or `--autonomous`, and an autonomous Apply still needs a green Gate and `--message`, never `--force`. View > Diagnostics is still the only window mode.
- To connect an assistant, add `motif mcp` to its MCP configuration and restart it. See Connect an assistant in Help.

## Corpus queries

- `motif query corpus forms` searches a word list, weights file or folder of text, with no Trial or parse. With `--at` it parses the corpus once into a cached parse index and answers questions about readings. It finds morphs and morph sequences (`morph()`, `seq()`), groups and counts forms (`--group-by cause|parse.state|readings|shape`, `--sum tokens`, `--count-by morph-seq`), draws seeded samples and writes word files (`--sample`, `--seed`, `--write-words`), estimates what retiring a morph would lose (`--at retire:<ids>`), finds paradigm gaps (`--twin`), compares two grammars word by word (`--vs`) and compares approved readings with the grammar's (`--approved`). See [corpus queries](../corpus-queries.md).

- `motif query corpus forms --at draft:<draftName|proposalId> --project <fwdata>` reports, over the whole stored corpus parse and with no Trial, the words whose only route runs through the objects a Draft changes: exact for retiring an entry, analysis or allomorph, `may-lose` (never `lost`) for a class reparent, an analysis retarget (category, stem class), a derivational affix retarget, a compound rule edit and slot removal (no gains are listed; a Trial shows those), and a new compound rule and every other operation kind refused as `query.what-if-draft-operation-needs-trial`. `--out <file>` writes every affected word.

## Grammar Guide

- A Guide section can hold a `motif-query` block whose run line is a read-only `motif query corpus forms` line, shown as a table. A block can declare `expect:` with a number, a range or a bound, and `guide check` reports a count outside it as `guide.query-count-mismatch` (exit code 7). `guide check --build` builds the parse indexes the blocks need.
- A `motif-query` block's `expect:` takes `none`, `exactly N`, `at least N` and `at most N` beside the symbol bounds, may end in `where <query predicate>` to count only the rows it keeps, and may repeat; each line is its own assertion, and a failing `where` lists up to five of the words it counted. An upper bound (`none`, `at most N`, `0`, `0..N`, `<N`, `<=N`) over an incomplete parse is now reported as unverifiable (exit 7), where the older forms used to pass.

## Trials

- `trial --siblings --corpus-types <file>` adds corpus words that share a form the Proposal touches, so a short word list cannot pass a Proposal that breaks other forms of the same root. The Trial report carries a `siblings` block with the lost and doubled words, and `--no-siblings` turns it off.

## Stores

- An older project store is upgraded when the project opens. Authored work is carried and derived data (Trials, Assessments, Baselines, Jobs, indexes) is dropped. Before it upgrades, Motif takes a verified `motif store backup` (under `<project>.motif-backups`) and tells you where it is and which derived results were dropped, in the CLI, MCP and the app; if the backup fails, nothing changes. The original is also kept beside the store as `.schemaN.bak`, and `motif store restore` brings the backup back.
- A store made by a newer Motif is refused with the `storeNewer` fact. Motif never resets or deletes it: install the newer Motif, or run `motif store restore <backup-folder> --project <project>` to bring back the backup made before the upgrade.

## Window

- The window and its Help call the list the Grammar Guide, and its entries Guide sections, instead of Grammar Design Records. A project whose list is still named "Grammar Design Records" opens the Guide read-only with a sentence saying to rename it in FieldWorks (Lists). Both names present shows a sentence saying to remove one in FieldWorks.
- The word panel has a Why This Analysis? fold, shown with Diagnostics on, that traces the selected word on demand. It replaces the Try a Word page.

## Agent plugin

- The Motif plugin now ships the `grammar` router skill and the `grammar-discovery-loop` and `rule-hypothesis-test` skills, so agents building a grammar are pointed at writing and testing a rule before listing word forms. The `motif hypothesis` verbs the skills use (`add`, `test`, `decide`, `link`, `grade`, `answer`, `neighbours`, `report`) and `motif list hypotheses` are released CLI commands: they need no switch and are never MCP tools.

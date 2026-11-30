# Draft

1. `motif new --project <p>.fwdata --draft <name> --label "<reviewer-facing label>"`. Read
   `motif help guide:encoding/workflow` first: one small Proposal per grammar question. MCP
   `motif_start_proposal` (default). It prints the `proposalId`; later verbs need that full id, not the draft name.
2. Write the Rationale (what the change does and why, in Markdown):
   `motif proposal rationale <proposalId> --project <p>.fwdata --file rationale.md`. MCP `motif_set_rationale`
   (default). Rewrite it whenever the Proposal changes, until the person applies or closes it.
3. Compose with the semantic verb whose Help matches the operation. Each verb takes
   `--draft <name> --project <p>.fwdata --intent '<json>'`; keep every operation grounded in ids and current
   values Motif returned.
   - `add-set-gloss` changes a gloss; MCP `motif_set_gloss` (default).
   - `compose-author-lexical-entry` makes one entry, one sense and its structured MSA; choose the morph type
     and MSA kind together. MCP `motif_add_lexical_entry` (default).
   - `compose-author-lexeme-form` adds a lexeme form; MCP `motif_add_lexeme_form` (default).
   - `compose-author-alternate-form` adds an allomorph; MCP `motif_add_alternate_form` (default).
   - `compose-author-phonological-rule`; MCP `motif_add_phonological_rule` (default).
   - Full profile only: `compose-author-part-of-speech`, `-inflection-feature`, `-inflection-class`,
     `-stem-name`, `-affix-slot`, `-affix-template`, `-phoneme`, `-natural-class`, `-environment` map to
     `motif_add_part_of_speech`, `motif_add_inflection_feature`, `motif_add_inflection_class`,
     `motif_add_stem_name`, `motif_add_affix_slot`, `motif_add_affix_template`, `motif_add_phoneme`,
     `motif_add_natural_class`, `motif_add_environment`: all full. On the default profile, call
     `motif_find_composer` (default) first.
4. No verb fits: `motif find-composer --goal "<the linguist's words>"` lists the composers with their intent
   schemas. MCP `motif_find_composer` (default). If it answers `noMatch`, tell the linguist what Motif lacks.
5. Related changes: `motif compose-batch --draft <name> --project <p>.fwdata --intents batch.json`, each item
   `{"verb","intent","citation?"}`. Ids must come from earlier completed calls; declare ordering in the intent
   data. Never put low-level operations in a batch. MCP `motif_compose_batch` (default).
6. A person may answer in a Comment: `motif show <proposalId> --project <p>.fwdata` lists them. Reply with
   `motif proposal comment add <proposalId> --project <p>.fwdata --text "..." --author "Claude (Opus 5.5)"`;
   MCP `motif_add_comment` (full). Comments can be added, never edited or deleted.

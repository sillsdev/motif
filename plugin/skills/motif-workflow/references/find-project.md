# Find the project

1. Take the exact existing `.fwdata` path from the person. Never guess it from a workspace folder, a recent
   conversation or an unlisted project name. Ask when the choice is unclear.
2. `motif open <p>.fwdata` confirms the path and prints the project's identity and counts. Refused with
   `project.not-found`: ask for the path again; do not search the disk.
3. MCP: `motif_list_projects` (default) shows the Known project names and paths; `motif_open` (default) adds
   a project by its exact path.
4. `motif overview --project <p>.fwdata` reads the grammar and saved state. MCP: `motif_overview` (default).
5. Read only the objects the change needs:
   - `motif grammar read --project <p>.fwdata --kind <kind> --query <text>`; MCP `motif_grammar_read` (default).
   - `motif lexicon find --project <p>.fwdata --exact <form> --detail`; MCP `motif_lexicon_find` (default), same
     filters as snake_case arguments and a `batch` array for many questions; `motif_lexicon_find` (default) is the
     short lexicon view.
   - `motif lexical-entry --project <p>.fwdata <entryOrSenseId>`: one entry with every sense and gloss.
     MCP `motif_entry` (default).
   - `motif word-context --project <p>.fwdata --word <word>`: one word's stored analyses.
     MCP `motif_word` (default).
   - `motif guide show --project <p>.fwdata GDR-<n>`: a Grammar Guide section. MCP `motif_guide` (default).
   - `motif query forms --project <p>.fwdata --where <selector>`: the corpus's words by pattern.
     MCP `motif_query` (default) takes a query document; `motif_query_corpus_forms` (default) takes the CLI's
     `--corpus`, `--where` and the other flags as snake_case arguments. For questions about a corpus, use the table in
     `grammar-discovery-loop/references/question-command-table.md`.
6. `motif list requests --project <p>.fwdata` lists what the linguist asked an assistant to do (open ones
   first). Start a Draft for one with `motif new --project <p>.fwdata --draft <name> --request <requestId>`. MCP `motif_list_requests` (default).
7. `motif proposals --project <p>.fwdata` shows Proposals already open. MCP `motif_proposals` (default).

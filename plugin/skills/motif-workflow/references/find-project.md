# Find the project

1. Take the exact existing `.fwdata` path from the person. Never guess it from a workspace folder, a recent
   conversation or an unlisted project name. Ask when the choice is unclear.
2. `motif open <p>.fwdata` confirms the path, prints the project's identity and counts, and upgrades an older
   Motif store beside it after a backup. When that would delete saved results it refuses with `store.upgrade-deletes-results`; ask the person, and only then pass `--delete-saved-results` (it says `upgraded from N to M`, `already current` or `none yet`; it
   captures no Baseline). Refused with `store.other-version` naming a newer store: do not retry; ask the person.
   Refused with `project.not-found`: ask for the path again; do not search the disk.
3. MCP: `motif_list_projects` (default) shows the Known project names and paths; `motif_open` (default) adds
   a project by its exact path and upgrades an older store (`delete_saved_results` only with the person's agreement).
4. `motif overview --project <p>.fwdata` reads the grammar and saved state. MCP: `motif_overview` (default).
5. Read only the objects the change needs:
   - `motif query objects --project <p>.fwdata --where "class is <kind> and label ~ '<text>'"`; MCP `motif_query` (default).
   - `motif query entries --project <p>.fwdata --where "form is <form>" --select +senses,+forms,+msas`; MCP `motif_query`
     (default), same names in snake_case and a `batch` array for many questions. `--where "id is <entryOrSenseId>"` reads
     one entry, and `query senses` reads its senses and glosses.
   - `motif query words --project <p>.fwdata --in texts --where "form is <word>" --select form,+analyses,+positions`: one
     word's stored analyses, with where each is used. MCP `motif_query` (default), `from: "words"`, `in: "texts"`.
   - `motif guide show --project <p>.fwdata <section-id>`: a Grammar Guide section. MCP `motif_guide` (default).
   - `motif query forms --project <p>.fwdata --where <selector>`: the corpus's words by pattern.
     MCP `motif_query` (default) takes a query document; with `from: "words"` and `in: "corpus:<words.tsv>"` it reads a corpus, taking the CLI's
     `--where` and the other flags as snake_case arguments. For questions about a corpus, use the table in
     `grammar-discovery-loop/references/question-command-table.md`.
6. `motif list requests --project <p>.fwdata` lists what the linguist asked an assistant to do (open ones
   first). Start a Draft for one with `motif new --project <p>.fwdata --draft <name> --request <requestId>`. MCP `motif_list_requests` (default).
7. `motif proposals --project <p>.fwdata` shows Proposals already open. MCP `motif_proposals` (default).

## Live state and troubleshooting

- `motif status --project <p>.fwdata` checks live state without changing the `.fwdata` file (whether FieldWorks holds the project open, external changes, cache health, active job, and pending undo count). MCP `motif_status` (default).
- `motif report-problem --preview --project <p>.fwdata` (or without `--project`) builds a local, redacted diagnostic bundle for inspection; nothing is sent automatically. MCP `motif_report_problem` (default).

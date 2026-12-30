# Edit a Grammar Guide section

`guide edit --project <fwdata> <section-id> --from-file <file.md | -> [--draft <name>]` stages an edit of one existing Grammar Guide section as FieldWorks Markdown. `guide edit --project <fwdata> --batch <file.jsonl | -> [--draft <name>]` stages many section edits in one project load and one atomic Draft save (all-or-nothing), reading JSONL lines of `{"section":"<id>","text":"<markdown>"}` or `{"section":"<id>","file":"<path>"}` and reporting one row per section (`changed`, `unchanged`, or `refused` with its reason). A person's edit and an agent's edit are applied, checked for Drift and reviewed alike. Nothing reaches the FieldWorks project until a person applies the Draft.

Take the starting text from `guide show <section-id> --format fw-md`, or, when the Draft already holds an edit of the section, from `guide show <section-id> --as-of <draft> --format fw-md`. A file that would put a staged field back to the Baseline text is refused (`guide.markdown-invalid`) so no staged work is lost silently. The file is either that whole record with its front matter and one fenced div per field (title, abstract, Discussion), or, with no front matter, the Discussion body alone. The record identity, parent and position are read-only. To change a section's title, edit the text inside the `::: {field=title}` block of the whole record (a body-only file cannot change it); the heading in `guide show` and in the index follows once the Draft is applied. Only fields that differ from the section are staged; a file identical to the section stages nothing and says so.

```text
motif guide show --project Koro.fwdata GDR-4 --format fw-md > gdr-4.md
motif guide edit --project Koro.fwdata GDR-4 --from-file gdr-4.md --draft plural-rule
motif guide show --project Koro.fwdata GDR-4 --as-of plural-rule
```

Without `--draft` the edit joins the pending changes. A named Draft must already exist (`motif new`); stage the Guide edit in the same Draft as the rule it explains, and the section ships with the rule. `--from-file -` reads standard input.

An unchanged paragraph keeps its identity; a changed one is replaced in place, and a section edited in FieldWorks in the meantime is refused at Apply (`text.field-stale`), as for any text edit. An inline code span in backticks is accepted as the `Code` character style, staged in the same Draft when the project lacks it (see `guide add`). A pipe table likewise stages `styles/style/create` for `Table Header` and `Table Row` when the project lacks them; the result names every such style in `stylesCreated`, so a gate that allows only Guide operations can allow exactly those names, and `operationCount` includes them. Markdown the reader cannot parse is refused as `guide.markdown-invalid` with every finding, and nothing is staged.

A Proposal whose operations are all Guide-section edits or text-segment Notes has no word to lose: Autonomous Apply does not ask for a green Trial gate for it (see `motif help autonomous`). Dry Run still shows every field changed.

A fenced block tagged `motif-query`, `motif-claim` or `motif-show` can be added or changed with this command (ADR 0005 D2); it is kept as the lines of the block. Any other fenced code block is refused (`guide.markdown-invalid`) with nothing staged.

An interlinear example is a fenced div, not a code block, so this command stages it: `::: {.interlinear}`, then the lines `word:`, `morphemes:`, `gloss:` and optionally `translation:`, then `:::`. Write the word and morphemes lines as `[text]{.v}` so they are in the vernacular writing system; the gloss and translation are analysis text. The project keeps the lines as plain paragraphs, and `guide show` folds them back into the block. `guide check` reports morphemes the lexicon lacks and lines whose tokens do not pair up.

A query block's saved table (the caption and table right after the block) is not authored text: this command keeps each block's stored table whatever the Markdown holds, warns when you changed it, and removes it only with its block; `guide refresh-tables` writes it.

This command edits a section that is in the Baseline or that `guide add` staged earlier in the same Draft (the pending changes, or the `--draft` named); a section added in another Draft is refused as `guide.not-found` until that Draft is applied and a Baseline captured. A new section or part is added with `guide add`, and an unknown section is refused as `guide.not-found`.

Availability: `guide edit`, `guide show` and `guide decide` need no flag.

The generated `motif_guide_edit` MCP tool takes `id`, `project`, `markdown` and an optional `draft`.


Text that breaks a `refuse` wording rule is refused as `guide.wording`, with every hit (the matched text, the rule, the reason and the wording to use instead) in the facts and nothing staged; a `warn` rule only adds a warning to the answer. `guide check --wording` runs the same check over an existing Guide.

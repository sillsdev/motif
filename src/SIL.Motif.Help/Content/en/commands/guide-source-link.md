# Cite a source from a section

`guide source link --project <fwdata> <section-id> <source-id-or-title> [--at <locator>] [--draft <name>]` stages one new last paragraph in the section's Discussion, `Source: <link to the source>, at: <locator>`. The link is the `silfw://` link FieldWorks stores, so FieldWorks follows it. Once applied the section lists the source as cited by it. No other paragraph changes, and nothing is approved.

When the Draft already edits the section's text, by `guide edit` or an earlier link, the line is added to that text and one new operation replaces the earlier one, so a section takes as many sources as it needs. `--json` and the MCP tool give its `operationId`.

- The section is a section number or canonical id (`guide.not-found`). The source is a canonical id from `guide source list`, or its title when only one source has it (`guide-source.not-found`, `guide-source.ambiguous`).
- Both are read as the Draft will leave the project, so a source staged with `guide source add` just before counts, without an Apply between them.
- A section that already cites that source at that place is reported `unchanged` and nothing is staged. Citing it at another place adds a second line.
- `--at` is one line of at most 500 characters: `p. 214`, a chapter, a corpus range. It is written after `at:` and read back by `guide source list`.

```text
motif guide source link GDR-12 "A Grammar of Koro" --at "p. 214" --project Koro.fwdata
```

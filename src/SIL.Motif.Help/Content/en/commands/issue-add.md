# Add an issue

Adds an issue to the FieldWorks project: a change to make or, with --question, a question to answer. It returns the next BI-n number, the highest in the project plus one. The issue is a Notebook record, so FieldWorks shows it and one undo takes it back.

## Example

```text
motif issue add --project <fwdata> --title "Plural -ti after vowel stems" --parent BI-3 --label area:noun --blocked-by pangloss#891
```

An issue is separate from a Proposal, as an issue is from a pull request: it never carries operations and is never applied. Give --parent to make it part of another issue, --label for free labels, and --blocked-by for an issue or an engine issue that must be done first. A value never holds a line break; one that does is refused with `issue.value-has-line-break`. The command needs the project closed in FieldWorks and is refused with `project.in-use` otherwise.

The intent and every note are FieldWorks Markdown: paragraphs, bold, `[text]{ws=es}` and links such as `[a phoneme](/objects/<guid>)` are kept as styled runs and links in the record. Links between issues also appear in FieldWorks as See Also references.

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none. An MCP caller's identity includes its session, so an agent in a new session is refused `issue.not-yours` on issues it filed in an earlier one.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

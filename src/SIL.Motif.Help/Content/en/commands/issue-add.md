# Add an issue

Adds an issue to the FieldWorks project: a change to make or, with --question, a question to answer. It returns the next BI-n number, the highest in the project plus one. The issue is a Notebook record, so FieldWorks shows it and one undo takes it back.

## Example

```text
motif issue add --project <fwdata> --title "Plural -ti after vowel stems" --parent BI-3 --label area:noun --blocked-by pangloss#891
```

An issue is separate from a Proposal, as an issue is from a pull request: it never carries operations and is never applied. Give --parent to make it part of another issue, --label for free labels, and --blocked-by for an issue or an engine issue that must be done first. A value never holds a line break; one that does is refused with `issue.value-has-line-break`. The command needs the project closed in FieldWorks and is refused with `project.in-use` otherwise.

The intent, comments, interpretations, questions, answers and closing notes are all FieldWorks Markdown: several paragraphs, bold, `[text]{ws=es}` and links such as `[a phoneme](/objects/<guid>)` are kept as styled runs and links in the record. Motif's own words in front (the date and author, a role, a Proposal name) are plain text and never read as Markdown. A raw `<`, as in `<ti>`, is kept as typed. Text that is not valid FieldWorks Markdown is refused with `issue.invalid` before anything is written; to write a character such as `*`, `_`, `[`, a backtick or a backslash as itself, put a backslash before it. Links between issues also appear in FieldWorks as See Also references. Two writers on one project take turns: a write waits up to 5 s for the other, then is refused with `project.in-use`.

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none. An MCP caller's identity includes its session, so an agent in a new session is refused `issue.not-yours` on issues it filed in an earlier one.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

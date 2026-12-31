# Add an issue

Adds an issue to the FieldWorks project: a change to make or, with --question, a question to answer. It returns the next BI-n number, one more than the highest in the project, closed issues included. The issue is a Notebook record, so FieldWorks shows it. The command saves the project, so FieldWorks' Undo does not take it back.

## Example

```text
motif issue add --project <fwdata> --title "Plural -ti after vowel stems" --parent BI-3 --label area:noun --blocked-by pangloss#891
```

An issue is separate from a Proposal, as an issue is from a pull request: it never carries operations and is never applied. Give --parent to make it part of another issue, --label for free labels, and --blocked-by for an issue or an engine issue that must be done first. A value never holds a line break; one that does is refused with `issue.value-has-line-break`. The command needs the project closed in FieldWorks and is refused with `project.in-use` otherwise.

The intent, comments, interpretations, questions, answers and closing notes are all FieldWorks Markdown: several paragraphs, bold, `[text]{ws=es}` and links such as `[a phoneme](/objects/<guid>)` are kept as styled runs and links in the record. Motif's own words in front (the date and author, a role, a Proposal name) are plain text and never read as Markdown. A raw `<`, as in `<ti>`, is kept as typed. Text that is not valid FieldWorks Markdown is refused with `issue.invalid` before anything is written; to write a character such as `*`, `_`, `[`, a backtick or a backslash as itself, put a backslash before it. Links between issues also appear in FieldWorks as See Also references. Two writers on one project take turns: a write waits up to 5 s for the other, then is refused with `project.in-use`.

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none. A named MCP agent keeps its own issues in a later session: the same lane and `MOTIF_AGENT` name count as the same agent. With no agent name, only the session that filed an issue may change it; another is refused `issue.not-yours`.

## Size

An issue's size is the running words the change affects, which `issue list --open` sorts by. Give it with `--size <n>`, from 1. Left out, an issue that names a `--word-set` (a review word set of the project, else a saved Selection) or, without one, `--words` is counted: the occurrences of those words in the saved counts of the project's word-list and corpus Sources, or of the default Selection when the project declares no Source. Nothing is parsed. The issue says whether its size was given by hand or counted, and in which corpus. When it cannot be counted, the issue is added with no size, which is not zero, and the answer says why. A size refuses nothing and asks for no reason.

## Keeping a number

`--number <n>` adds the issue as BI-n, for an item that had that number before. It is refused with `issue.number-taken` when any issue, open or closed, holds it, and with `issue.invalid` outside 1 to 999999. Proposals that linked the old BI-n from the backlog of an earlier build then link to this issue, and the answer says how many; without `--number` nothing is taken over. If the project is saved but the links cannot be moved, the answer says why. Run the same add again with the same number and title: it adds nothing and moves the links.

## What the project file says about you

Everything an issue holds is public if the project file is published. A write records who made it as `--person <name>` when a person gives one, else the `MOTIF_AGENT` or lane name, else only that a person (`cli`) or an agent (`cli-agent`) wrote it at the command line; over MCP it records the lane, agent and session. It never records the account or git identity. An agent cannot give `--person`.

A write is refused with `apply.reconciliation-needed` while an earlier Apply could not be confirmed as saved; open Motif to check the project.

Writing an issue saves the project file. After an Apply, [`store restore-point`](cmd:store%20restore-point) then refuses until the person accepts losing the issue changes.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

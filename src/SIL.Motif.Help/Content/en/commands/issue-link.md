# Link an issue

Links an issue to what blocks it, what it was found during, what it follows up, the Proposal that resolves it, a Guide section, or a role that has to decide.

## Example

```text
motif issue link BI-12 --project <fwdata> --blocked-by BI-9
motif issue link BI-12 --project <fwdata> --found-during BI-7
motif issue link BI-12 --project <fwdata> --resolved-by my-draft
motif issue link BI-12 --project <fwdata> --needs-decision owner --ask "Keep the long vowel in plurals?"
```

Only blocked-by blocks: it sets the blocked flag until an issue blocker is closed, and it may not make a loop. Outside blockers (such as `pangloss#891`) are never checked or cleared automatically; clear one with `motif issue unlink <id> --blocked-by <ref>`. The question after `--ask` is FieldWorks Markdown, kept with its paragraphs, formatting and links; see `issue add` for what is refused. A needs-decision link never blocks the issue, its parent or the roll-up. Closing by Apply is not written yet, so close a resolved issue by hand.

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none. An MCP caller's identity includes its session, so an agent in a new session is refused `issue.not-yours` on issues it filed in an earlier one.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

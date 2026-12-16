# Remove an issue link

Removes a link from an issue. For a needs-decision link it records the decision.

## Example

```text
motif issue unlink BI-12 --project <fwdata> --blocked-by pangloss#891
motif issue unlink BI-12 --project <fwdata> --needs-decision owner --answer "Yes, keep it."
```

The cleared needs-decision link stays on the issue with its answer. The answer, like the question, is FieldWorks Markdown with several paragraphs, formatting and links kept; see `issue add` for what is refused.

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none. An MCP caller's identity includes its session, so an agent in a new session is refused `issue.not-yours` on issues it filed in an earlier one.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

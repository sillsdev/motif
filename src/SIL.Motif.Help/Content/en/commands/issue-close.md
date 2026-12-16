# Close an issue

Closes an issue with one outcome: Done by hand, Answered with the answer text, or Dropped with a reason. The outcome is written into the record as a closure that starts with its own heading, such as `Closure (answered): `; the answer or reason after it is FieldWorks Markdown, so several paragraphs, formatting and links are kept, and a later `issue edit --intent` never removes it. See `issue add` for how text is written and what is refused.

## Example

```text
motif issue close BI-12 --project <fwdata> --answer "No: the suffix is -ti only after vowels." --guide GDR-48
motif issue close BI-13 --project <fwdata> --drop "Covered by BI-12" --merged-into BI-12
motif issue close BI-14 --project <fwdata> --done
```

A parent cannot be closed by hand while a part is still open; --cascade with --drop drops the open parts with it, as one undo. A closed issue is not reopened: add a new issue that is a follow-up of it.

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none. An MCP caller's identity includes its session, so an agent in a new session is refused `issue.not-yours` on issues it filed in an earlier one.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

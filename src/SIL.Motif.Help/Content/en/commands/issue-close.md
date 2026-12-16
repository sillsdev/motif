# Close an issue

Closes an issue with one outcome: Done by hand, Answered with the answer text, or Dropped with a reason. The outcome is written into the record as a closure paragraph.

## Example

```text
motif issue close BI-12 --project <fwdata> --answer "No: the suffix is -ti only after vowels." --guide GDR-48
motif issue close BI-13 --project <fwdata> --drop "Covered by BI-12" --merged-into BI-12
motif issue close BI-14 --project <fwdata> --done
```

A parent cannot be closed by hand while a part is still open; --cascade with --drop drops the open parts with it, as one undo. A closed issue is not reopened: add a new issue that is a follow-up of it.

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

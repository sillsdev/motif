# List Backlog items

Lists Backlog items, newest ids last, with each item's state: Open (and Draft or Proposed while a linked Proposal says so), Done, Answered or Dropped.

## Example

```text
motif backlog list --project <fwdata> --open --label area:noun
motif backlog list --project <fwdata> --found-during BI-7 --open --json
motif backlog list --project <fwdata> --needs-decision owner
```

Filters combine: --open or --closed, --outcome done|answered|dropped, --question, --needs-decision [ROLE], --stage draft|proposed, --label, --parent, --blocked, --blocked-by and --found-during. A parent shows how many of its items are done, such as `3 of 20 done`.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

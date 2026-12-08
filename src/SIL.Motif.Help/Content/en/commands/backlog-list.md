# List Backlog items

Lists Backlog items, newest ids last, with each item's state: Open (and Draft or Proposed while a linked Proposal says so), Done, Answered or Dropped, and under each item the Proposals that resolve it with their state, latest Trial and, once applied, who applied it and when.

## Example

```text
motif backlog list --project <fwdata> --open --label area:noun
motif backlog list --project <fwdata> --found-during BI-7 --open --json
motif backlog list --project <fwdata> --needs-decision owner
```

Filters combine: --open or --closed, --outcome done|answered|dropped, --question, --needs-decision [ROLE], --stage draft|proposed, --label, --parent, --blocked, --blocked-by and --found-during. A parent shows how many of its items are done, such as `3 of 20 done`.

The page holds as many items as fit the 8 KB read budget, at least one. `total` says how many items match and, when more remain, `nextCursor` says where to read on; follow it until it is absent. `--limit <1-200>` sets the page size exactly and `--cursor <nextCursor>` picks the page (MCP `limit` and `cursor`). A cursor this command did not return, or a limit outside that range, is refused with `paging.invalid`.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

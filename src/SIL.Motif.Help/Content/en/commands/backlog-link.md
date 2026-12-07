# Link a Backlog item

Links an item to what blocks it, what it was found during, what it follows up, the Proposal that resolves it, a Guide section, or a role that has to decide.

## Example

```text
motif backlog link BI-12 --project <fwdata> --blocked-by BI-9
motif backlog link BI-12 --project <fwdata> --found-during BI-7
motif backlog link BI-12 --project <fwdata> --resolved-by my-draft
motif backlog link BI-12 --project <fwdata> --needs-decision owner --ask "Keep the long vowel in plurals?"
```

Only blocked-by blocks: it sets the blocked flag until the blocker is closed, and it may not make a loop. A needs-decision link never blocks the item, its parent or the roll-up. A Draft name or Proposal id in --resolved-by makes the item Done when that Proposal is applied; nothing is written when it is applied.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

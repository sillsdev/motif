# Remove a Backlog link

Removes a link from an item. For a needs-decision link it records the decision.

## Example

```text
motif backlog unlink BI-12 --project <fwdata> --blocked-by pangloss#891
motif backlog unlink BI-12 --project <fwdata> --needs-decision owner --answer "Yes, keep it."
```

The cleared needs-decision link stays on the item with its answer.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

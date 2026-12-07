# Close a Backlog item

Closes an item with one outcome: Done by hand, Answered with the answer text, or Dropped with a reason.

## Example

```text
motif backlog close BI-12 --project <fwdata> --answer "No: the suffix is -ti only after vowels." --guide GDR-48
motif backlog close BI-13 --project <fwdata> --drop "Covered by BI-12" --merged-into BI-12
motif backlog close BI-14 --project <fwdata> --done
```

An item whose Proposal is applied is Done without any call here, even when a child is still open: Apply writes nothing to the Backlog, so it cannot refuse, and the open child stays counted in the roll-up. A parent cannot be closed by hand while a part is still open; --cascade with --drop drops the open parts with it. A closed item is not reopened: add a new item that is a follow-up of it.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

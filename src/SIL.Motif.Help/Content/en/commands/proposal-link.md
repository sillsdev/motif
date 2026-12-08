# Link a Proposal

Links a Draft or Proposal to the item it resolves, what blocks it, what it was found during, what it follows up, a Guide section, or a role that has to decide.

## Example

```text
motif proposal link my-draft --project <fwdata> --resolves BI-12
motif proposal link my-draft --project <fwdata> --blocked-by pangloss#891
motif proposal link my-draft --project <fwdata> --found-during BI-7
motif proposal link my-draft --project <fwdata> --needs-decision owner --ask "Keep the long vowel in plurals?"
```

`--resolves BI-n` is the link `backlog link BI-n --resolved-by my-draft` makes from the item's side: the item reads Done when this Proposal is applied, and nothing is written when it is. It is refused for a closed item. A Proposal's blocked-by link sets a blocked flag and refuses nothing, and needs-decision never blocks. Over MCP a caller links only a Proposal it created, and a resolves link also needs an item it created.

## Related commands

- [List Proposals](cmd:proposals) and [show one](cmd:show).

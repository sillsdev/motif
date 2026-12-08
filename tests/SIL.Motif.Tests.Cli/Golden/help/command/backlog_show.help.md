# Show one Backlog item

Shows one item with its state, parent, labels, links, the roll-up of its parts and each Proposal that resolves it.

## Example

```text
motif backlog show BI-12 --project <fwdata>
```

Each Proposal that resolves the item shows its state (draft, proposal, applied or discarded), its latest Trial as `proposals` words it (Not tried yet, In progress, Current, Needs another try ...) and, once applied, who applied it and when. In JSON these are `proposals`, with `state`, `status`, `trial`, `trialJobId`, `trialCompletedUtc`, `appliedBy`, `appliedUtc` and `appliedMode`. The item's own state stays derived: it reads Done when a resolving Proposal is applied, and Apply writes nothing to the item. A discarded Draft is gone with its link; a rejected, withdrawn or superseded Proposal stays listed as discarded.

A needs-decision link shows the role and the question; once answered it shows the answer. A blocked item names what blocks it, and the block clears when the blocker is closed.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

# Show one issue

Shows one issue with its state, parent, labels, links, notes, the roll-up of its parts and each Proposal that resolves it.

## Example

```text
motif issue show BI-12 --project <fwdata>
```

Each Proposal that resolves the issue shows its state (draft, proposal, applied or discarded) and its latest Trial. A needs-decision link shows the role and the question; once answered it shows the answer. It shows the issue's size, whether it was given by hand, counted or read from a `size:<n>` label, and a counted one's corpus, or that it has none. A blocked issue names what blocks it; an issue blocker clears when that issue is closed, while an outside blocker is never checked or cleared automatically and must be cleared with `motif issue unlink <id> --blocked-by <ref>`. A number held by two records is refused with `issue.ambiguous`.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

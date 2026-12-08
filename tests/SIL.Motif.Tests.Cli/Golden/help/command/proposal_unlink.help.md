# Remove a Proposal link

Removes a link from a Draft or Proposal. For a needs-decision link it records the decision.

## Example

```text
motif proposal unlink my-draft --project <fwdata> --resolves BI-12
motif proposal unlink my-draft --project <fwdata> --needs-decision owner --answer "Yes, keep it."
```

The cleared needs-decision link stays on the Proposal with its answer.

## Related commands

- [List Proposals](cmd:proposals) and [show one](cmd:show).

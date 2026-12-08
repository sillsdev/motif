# Label a Proposal

Puts one or more labels on a Draft or Proposal, named by its Draft name or id. The labels are the project's Backlog labels, the same ones items carry.

## Example

```text
motif proposal label add my-draft area:noun,tier:small --project <fwdata>
```

Each label must be defined first with `backlog label define`, or the call is refused with `backlog.label-unknown`. Over MCP a caller labels only a Proposal it created; anything else is refused with `proposal.not-yours`. List by label with `proposals --label <label>`.

## Related commands

- [List Proposals](cmd:proposals) and [show one](cmd:show).

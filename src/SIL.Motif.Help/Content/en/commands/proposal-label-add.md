# Label a Proposal

Puts one or more labels on a Draft or Proposal, named by its Draft name or id. The labels are free tokens, the same kind issues carry.

## Example

```text
motif proposal label add my-draft area:noun,tier:small --project <fwdata>
```

A label is a free token without spaces or commas. Over MCP a caller labels only a Proposal it created; anything else is refused with `proposal.not-yours`. List by label with `proposals --label <label>`.

## Related commands

- [List Proposals](cmd:proposals) and [show one](cmd:show).

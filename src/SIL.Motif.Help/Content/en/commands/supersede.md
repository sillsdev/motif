# Supersede a Proposal

`supersede` closes one of your own Proposals as replaced by another Proposal you name.

Over MCP a caller may supersede only a Proposal it created; another caller's Proposal is refused with `proposal.not-yours`, naming its creator. The CLI has no such limit.

## Example

```text
motif supersede --project <fwdata> <proposalId> <supersededByProposalId>
```

## Related commands

- [Defer a Proposal](cmd:defer) sets it aside without replacing it.

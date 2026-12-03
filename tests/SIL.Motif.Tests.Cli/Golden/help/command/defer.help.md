# Defer a Proposal

`defer` marks one of your own Waiting Proposals as Deferred, so it leaves the review queue without being rejected.

Over MCP a caller may defer only a Proposal it created; another caller's Proposal is refused with `proposal.not-yours`, naming its creator. A Proposal made before creators were recorded reads as unknown and counts as someone else's over MCP. The CLI has no such limit.

## Example

```text
motif defer --project <fwdata> <proposalId>
```

## Related commands

- [Undefer a Proposal](cmd:undefer) brings it back to Waiting.
- [Supersede a Proposal](cmd:supersede) closes it as replaced by another.

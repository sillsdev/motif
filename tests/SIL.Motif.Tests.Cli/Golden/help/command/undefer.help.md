# Undefer a Proposal

`undefer` returns one of your own Deferred Proposals to Waiting, so it is back in the review queue.

Over MCP a caller may undefer only a Proposal it created; another caller's Proposal is refused with `proposal.not-yours`, naming its creator. The CLI has no such limit.

## Example

```text
motif undefer --project <fwdata> <proposalId>
```

## Related commands

- [Defer a Proposal](cmd:defer) sets it aside.

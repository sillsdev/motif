# Discard a Draft

`discard-draft` deletes a Draft that was never finalized, with its Trial jobs and the evidence they recorded, and frees its name. The Draft's Rationale, Comments and pictures are deleted with it, without asking, and it leaves no history row or ledger entry. A Draft produced by `reopen` is reverted instead, and its Proposal stays at its committed revision.

Over MCP a caller may discard only a Draft it created; another caller's Draft is refused with `proposal.not-yours`, naming its creator.

## Example

```text
motif discard-draft --project <fwdata> --draft probe-1 --revision <r>
```

The pending-changes Draft is a person's own and is refused with `draft.discard-pending-changes`; apply it, or take its changes out with `remove-pending-change`. A running Trial, pinned or cited evidence, and a `--revision` that no longer matches also keep the Draft.

A probe loop that leaves no Draft behind is `new`, a compose verb, read the result, then `discard-draft`.

`--input-tokens <n>` and `--output-tokens <n>` record the model tokens spent on the Proposal in its progress event, which [grammar progress](cmd:grammar%20progress) reads with `--since`. A number below 0 or above a million million is left out of the event and never refuses the command.

## Related commands

- [Start a Proposal](cmd:new) makes the Draft.

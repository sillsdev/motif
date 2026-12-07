# Remove a pending change

`remove-pending-change` takes one change out of the pending changes, provided the pending Draft still has the `--expected-revision` you read. A stale revision is refused with `change.revision-conflict`.

A person may remove any change. An agent (MCP, `--autonomous` or `MOTIF_AUTONOMOUS`) may remove only a change an agent staged. If any change it would remove was staged by a person, or its stager is not recorded, the call is refused with `agent.human-only`; the message and the `personChangeIds` and `unknownAuthorChangeIds` facts name those changes, and the person runs the command without `--autonomous`.

## Example

```text
motif remove-pending-change --project <fwdata> --expected-revision <revision> --change-id <id>
```

The change ids and the revision come from `pending-changes`. A `source add --apply` that is refused leaves its staged change in place when other changes were pending; this command takes it out.

Pending-change writers (`pending put`, remove-analysis, accept-new-set and this command) need no Grammar Guide citation, for an agent or a person: they record opinions on wordform analyses and change no grammar.

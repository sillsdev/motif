# Remove a pending change

`remove-pending-change` takes changes out of the pending changes, provided the pending Draft still has the `--expected-revision` you read. A stale revision is refused with `change.revision-conflict`.

A pending change with no change id, such as a Guide edit or an added Source, is taken out with [`remove-operations`](cmd:remove-operations) `--draft pending-changes` and its operation ids. An Apply refused with `apply.pending-changes` names the command and the ids for each pending change.

Name the changes with exactly one of `--change-id <id>`, `--change-ids <id,id,...>` (several in one call) or `--all-agent-staged` (every change an agent staged). A call with several changes is all or nothing: if any one is refused or missing, nothing is removed. A person's `--all-agent-staged` removes the agent-staged changes and leaves the ones a person staged and the ones with no recorded author; an agent's is refused with `agent.human-only`, removing nothing, when the pending changes include any change a person staged.

A person may remove any change. An agent (MCP, `--autonomous` or `MOTIF_AUTONOMOUS`) may remove only a change an agent staged. If any change it would remove was staged by a person, or its stager is not recorded, the call is refused with `agent.human-only`; the message and the `personChangeIds` and `unknownAuthorChangeIds` facts name those changes, and the person runs the command without `--autonomous`.

A person may let an agent remove an unknown-author change (a pending change whose author Motif cannot tell) by setting `may-remove-unknown-author = true` under `[agents]` in `<project>.motif.toml` (see [config show](cmd:config%20show)). It is off by default. With it on, an agent removes a change with no known author, the success names the removed ids in `removedUnknownAuthorChangeIds`, and the agent is never recorded as a person. [remove-operations](cmd:remove-operations) honours the same setting. It covers only changes with no recorded author: a change a person staged is still refused with `agent.human-only`. While it is off, the refusal's message and a `setting` fact name `[agents] may-remove-unknown-author`. An agent never edits the `[agents]` section; only a person does, by editing `<project>.motif.toml`. Each time an agent uses the setting, the Proposal's Conversation gets a Motif-written note naming the setting, its value and the removed change ids. Changes staged before authorship was recorded count as having no recorded author.

## Example

```text
motif remove-pending-change --project <fwdata> --expected-revision <revision> --change-id <id>
motif remove-pending-change --project <fwdata> --expected-revision <revision> --all-agent-staged
```

The change ids and the revision come from `pending-changes`. A `source add --apply` that is refused leaves its staged change in place when other changes were pending; this command takes it out.

Pending-change writers (remove-analysis and this command) need no Grammar Guide citation, for an agent or a person: they record opinions on wordform analyses and change no grammar.

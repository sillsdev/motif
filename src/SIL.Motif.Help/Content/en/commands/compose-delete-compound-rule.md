# Delete a compound rule

Use this command to delete one compound rule together with the member and result analyses it owns. FieldWorks does the same from Grammar, Compound Rules, Delete.

```sh
motif compose-delete-compound-rule --project language.fwdata --draft drop-compound \
  --intent '{"target":"<compound-rule-id>","expectedName":"<current rule name>"}'
```

`expectedName` must match the rule's name in any writing system, so a wrong or stale target is refused and nothing is staged. A compound rule often has no name; then give what it joins, as the Dry Run words it, for example `Noun + Noun makes a Noun`. The target must be an endocentric or exocentric compound rule.

The command does not refuse because something refers to the rule. FieldWorks lets the rule go, and the Dry Run shows what that costs in a warning: the rule's member categories, and each object that refers to the rule or to its member and result analyses and so loses that reference. The warning reads the references before the deletion runs. It lists the first five and keeps every one in its preview objects.

Deleting a rule removes every word it builds, real compounds included. To keep the rule but stop it applying, turn it off with `compose-edit-compound-rule`; to change which categories it joins, retarget its members there. Run a Trial on known compounds before and after.

Use this editor through the CLI, or over MCP as a step of `motif_compose_batch`; it has no tool of its own. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite the operation. Finalize the Draft and review the Dry Run; only a person can Apply the Proposal.

## When not to use this

- A rule that builds some non-words but also real compounds: limit its members with exception features or turn it off instead.
- A rule whose members are the wrong categories: retarget them with `compose-edit-compound-rule`.

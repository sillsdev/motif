# Show a Proposal

Reads one saved Proposal by its canonical id, or a Draft by name or canonical id, with its status, label, Rationale, Comments and operations. The Rationale shows whether it is out of date and whether you have looked at it; the Comments show whether a person's is newer than the Rationale. It does not change the FieldWorks project.

In the JSON Comment objects returned by `show` and the MCP `motif_proposals` tool, a missing `findings` field means the Comment was not checked. An empty array (`[]`) means it was checked and clean; a non-empty array lists the findings.

`--current` (MCP `current: true`) also reads, from the saved project, the value each change's field holds now, so you can read "old to new" before any Dry Run or Trial. Each operation then carries `current`, a list of `{ target, field, value }` where `value` maps a writing-system tag to its text (empty when the field holds nothing). An operation whose target the Proposal itself creates, or whose field cannot be read, has no `current`. When the saved project cannot be read at all, the Proposal still comes back with `currentUnavailable` saying why. Without `--current` the read opens no project and needs no Trial.

A merge operation (`lexical/lexEntry/merge`) also carries `entries`, a list of `{ id, headword, morphType }`: the merged entry first, then the survivor, as the saved project holds them now, so a merge's morph types can be checked without a query. `entries` is read with no flag (with `--current` from the same read of the project); a Proposal with no merge opens no project for it. An entry the project lacks is listed with `missing: true`, and when the saved project cannot be read the operation carries `entriesUnavailable` saying why. A `--records` grouping lists files, not operations, so it carries no `entries`. In text each entry is an `entry:` line under the operation.

An Applied Proposal also carries `appliedRecord`, read from what Apply saved and not recomputed, so it stays true after the project moves on: `appliedUtc`, `mode`, `message`, `user`, `intentDigest`, `effects` (each `{ target, field, before, after }` as the Apply read it back, in the order it made them) and `evidence` (the counts of each Difference saved for the Proposal before the Apply, newest first, at most 50: `words`, `occurrences`, `improvedWords`, `couldBeBadWords`). The words behind those counts were dropped when the Proposal was decided. A Proposal marked Applied without a saved Receipt has no `appliedRecord`.

Each operation that belongs to an Answer carries `answer: true` (text: an `answer:    true` line), and the member is absent from every other operation. That is the `analysis/answer/record` operation and every FieldWorks write the Answer makes: an evaluation by the default user or by the Motif assistant agent (and the assistant agent itself, on first use), a stored analysis created for a reading the word lacked, and a spelling status. None of them is in the intent digest or reaches the parser, so a reader that hashes the Proposal's grammar operations leaves the `answer` ones out. See [`compose-edit-analysis-decision`](cmd:compose-edit-analysis-decision).

## Replaying a Proposal: `--select intents`

`--select intents` (MCP `select: "intents"`) replaces the report with the Proposal's header and its intents, in the file format [`compose-batch`](cmd:compose-batch) reads: `{"intents": [{"verb", "as"?, "intent", "citation"?}, ...]}`, one entry per composing intent, in the order they ran. Each `intent` is the one its author wrote, with its `@label` references and `lookup:` forms unresolved, because those seed the ids a step creates. To replay a historic Proposal on a backup of the project, write the file from a store that holds the Proposal and compose it on the backup:

```
motif show --project <backup.fwdata> <proposalId> --select intents --out intents.json
motif new --project <backup.fwdata> --draft replay
motif compose-batch --project <backup.fwdata> --draft replay --intents intents.json
```

The Draft then goes through Dry Run and Trial as any other. Composed from the project state the Proposal started from, the batch makes the same operations and Applies to the same effect digest. The ids a step creates come from its verb, intent and position in the batch, so the match holds for a Proposal composed in one batch. When the export cannot promise that (several compose calls, a later intent that replaced an earlier one, or a Proposal composed before positions were recorded) it still exports and says `replay: ids-may-differ` with a `replayReason`; an exact one says `replay: exact`.

`--out <file>` writes the file and answers the Proposal's header (no operations, Rationale or Comments) plus `out: {path, format, rows, sha256}`: `format` is `json`, `rows` counts the intents, and `sha256` is `sha256:` and the hex of the file's UTF-8 bytes. An existing file is kept unless `--force` (MCP `force`) replaces it. Over MCP, `out` must lie under the project's folder or the working directory. With no `--out` the intents come back in the reply, which `motif show ... --select intents > intents.json` writes as the same file; a document over 8192 bytes is refused with `proposal.intents-over-budget`, which names `--out`.

`--select` takes only `intents`, and cannot be combined with `--current`, `--records`, `--limit` or `--cursor`, and `--out` needs a path. A Proposal with changes no composing intent made (a record import, a pending-change edit, a Draft with no intents) is refused with `proposal.intents-unreplayable`, naming how many operations have no intent.

## Output size

`show` returns one page of operations that fits the 8 KB read budget (at least one operation), in text and in JSON (`--json`, and every MCP `motif_proposals` read). `operationTotal` is the number of operations the Proposal holds, `operationsTruncated: true` says the page cuts, and `nextCursor` and `nextStep` name the page that follows, so a script that reads every operation must follow `nextCursor` until it is absent. `--limit <1-200>` sets the page size exactly and `--cursor <nextCursor>` picks the page (MCP `cursor` and `limit`); text ends with the `--cursor` line that reads the next page. A cursor past the last operation gives an empty page that still names the total. A cursor this command did not return, or a limit outside that range, is refused with `paging.invalid`. `show --select intents --out` is the file route for the composing intents. A page whose `extensionsJson` (the composers' recorded inputs) is over 1 KB leaves it out and says `extensionsOmittedBytes`; `--select intents --out` writes what they recorded.

`compose-batch --json` and the MCP `motif_compose_batch` and compose-steps tools likewise list every operation of every intent; the text report lists the first 25 and says how to read the rest.

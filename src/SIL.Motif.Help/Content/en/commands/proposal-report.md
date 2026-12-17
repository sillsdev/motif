# Report on a Proposal

`motif proposal report <proposalId>` prints the one report on a Proposal: the grammar change it makes, the words its latest Trial gained, lost and changed, the parser work, and the open warnings.

## When to use it

Use it to decide whether a Proposal is ready to apply or needs another look. It reads what is stored: it starts no Trial and no parser. A Proposal with no Trial prints "no Trial yet" and the command that runs one.

## Example

```text
motif proposal report <id> --project <project> --format md --words 10
```

## Options

- `--format json|md` picks the document or the text; the default is md. `--json` is the same as `--format json`.
- `--words <n>` (1 to 50, default 10) is how many items each list shows. Counts are never cut.
- `--parsimony` adds the latest Parsimony Report's summary, or says it was not measured.

## What it prints

The words are judged the way `motif query words --at trial:<job> --vs baseline` judges them: gained, lost, and changed (a second reading, fewer readings, another reading or a retargeted MSA).

## Related commands

See [Read or check a Trial](cmd:proposal%20trial) for the gate and the rows, and [Review a Proposal's changes](cmd:proposal%20review) for the changes one by one.

# Export the Backlog

Writes the labels and items as JSON lines, parents before their parts, with each item's outcome, links and the Proposals that resolve it.

## Example

```text
motif backlog export --project <fwdata> --out backlog.jsonl
```

Without --out the lines are printed. Importing the file into another store keeps every id.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

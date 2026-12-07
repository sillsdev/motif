# Import a Backlog

Reads a file written by `backlog export` and adds the items and labels, keeping their ids.

## Example

```text
motif backlog import --project <fwdata> --file backlog.jsonl
```

Importing the same file again changes nothing. An id already held with different content is refused, since ids are never reused.

The whole file is checked before anything is stored: outcomes, parents, link references, numbers, label names and definitions, and parent or blocked-by loops. One bad line refuses the file, naming the line and field, and nothing is written; a good file is stored in one transaction.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

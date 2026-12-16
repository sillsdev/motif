# Add a note to an issue

Adds a dated note to any issue, whoever filed it.

## Example

```text
motif issue comment BI-12 --project <fwdata> --text "Seen again in the Swahili plural."
```

The note is one line of plain text, kept as typed, in a paragraph of the record's own text, headed with the date and the author. An agent's note is an interpretation of its own and needs no separate `--interpretation`.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

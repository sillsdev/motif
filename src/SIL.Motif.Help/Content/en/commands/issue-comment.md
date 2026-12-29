# Add a note to an issue

Adds a dated note to any issue, whoever filed it.

## Example

```text
motif issue comment BI-12 --project <fwdata> --text "Seen again in the Swahili plural."
```

The note is FieldWorks Markdown, so several paragraphs, formatting and links are kept; it is written into the record's own text, headed with the date and the author as plain text. See `issue add` for what is refused. An agent's note is an interpretation of its own and needs no separate `--interpretation`.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

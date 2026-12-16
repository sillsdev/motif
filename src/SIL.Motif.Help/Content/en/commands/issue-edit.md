# Change an issue

Changes an issue's title, intent, scope, rung, parent or place among its siblings.

## Example

```text
motif issue edit BI-12 --project <fwdata> --title "Plural -ti after vowel stems" --parent BI-3 --at 2
```

An issue cannot become part of itself or of anything below it. Positions are whole numbers; --at renumbers only the siblings that must move. An agent may change only the issues it created, and is refused with `issue.not-yours` for others; it may still add a note with `issue comment`.

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).

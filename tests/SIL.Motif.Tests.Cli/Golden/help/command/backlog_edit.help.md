# Change a Backlog item

Changes an item's title, intent, scope, rung, parent or place among its siblings.

## Example

```text
motif backlog edit BI-12 --project <fwdata> --title "Plural -ti after vowel stems" --parent BI-3 --at 2
```

An item cannot become part of itself or of anything below it. An agent may change only the items it created.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

# Add a Backlog item

Adds an item to the project's Backlog: a change to make or, with --question, a question to answer. It returns the permanent BI-n id. The Backlog is kept in Motif's store and never writes the FieldWorks project.

## Example

```text
motif backlog add --project <fwdata> --title "Plural -ti after vowel stems" --parent BI-3 --label area:noun --blocked-by pangloss#891
```

An item is separate from a Proposal, as an issue is from a pull request: it never carries operations and is never applied. It is Done when a Proposal that resolves it is applied, or when you close it by hand. Give --parent to make it part of another item, --label for labels already defined with `backlog label define`, and --blocked-by for an item or an engine issue that must be done first. Expect-file reasons may cite an item by its BI-n id; ids are permanent and are never reused, even after an item is closed or exported into another store.

`--rung-tried 1,2` records the lower rungs of Andy Black's mechanism ladder already tried. It takes numbers only; why each one failed goes on the Proposal that resolves the item, with `proposal black <id> --rung <n> --section <section> --tried <rung>:<why it failed>`.

## Related commands

- [List items](cmd:backlog%20list) and [show one](cmd:backlog%20show).

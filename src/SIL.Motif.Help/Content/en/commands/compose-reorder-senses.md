# Reorder an entry's senses

Use this command to change the order of an entry's top-level senses, for example to put the usual sense first. Every sense keeps its id, gloss, definition, analysis, examples and sub-senses, so approved word analyses continue pointing at the exact same sense.

```sh
motif compose-reorder-senses --project language.fwdata --draft reorder-senses \
  --intent '{"entry":"<entryId>","senses":["<sense2Id>","<sense1Id>"]}'
```

The intent takes `entry` and `senses` (the full list of the entry's current top-level sense ids in the desired order), and may also take `expectedSenses` to guard against concurrent reordering.

- `senses` must contain no duplicates and must match the entry's exact set of top-level senses.
- If `expectedSenses` is given, it must match the entry's current order.
- If `senses` already matches the current order, no operation is emitted.

To add a missing usual sense directly before an existing sense, pass `before` (or `after`) to `compose-add-sense`.

The command stages operations in a Draft and does not change the saved FieldWorks project. Review the Dry Run effects before Finalize; nothing touches the live project until Apply.

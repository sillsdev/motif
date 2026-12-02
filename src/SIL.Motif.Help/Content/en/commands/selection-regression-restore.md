# Restore Regression words

Run `motif selection regression restore <word>... --project <fwdata>` to return Dormant words to Active. The MCP tool `motif_selection_regression_restore` takes the same arguments (`words`, `by`) and returns the same document.

```text
motif selection regression restore kitabu --project <fwdata>
```

- The word keeps the record it had; the set-aside date and reason are cleared.
- A word that is already Active, or that is not in the Selection, refuses the whole call and is named. Nothing is changed.
- The answer states the Active count against the word limit, which is reported and not enforced yet.
- The edit records who made it, when and why in the store's edit history (`selection regression show --history`); `--by` and the lane rules are as for [add](cmd:selection%20regression%20add).

## Related commands

- [Set aside Regression words](cmd:selection%20regression%20set-aside) is the reverse.
- [Show the Regression Selection](cmd:selection%20regression%20show) lists each word's state.

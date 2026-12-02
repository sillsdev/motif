# Set aside Regression words

Run `motif selection regression set-aside <word>... --project <fwdata> --reason <why>` to move Active words to Dormant. The MCP tool `motif_selection_regression_set_aside` takes the same arguments (`words`, `reason`, `by`) and returns the same document.

```text
motif selection regression set-aside kitabu --project <fwdata> --reason "no longer reaches the -ni slot"
```

- A Dormant word keeps why it was added, when and why it was set aside, and its grammar objects. A Trial does not measure it until it is restored with [selection regression restore](cmd:selection%20regression%20restore).
- A word that is already Dormant, or that is not in the Selection, refuses the whole call and is named. Nothing is changed.
- The answer states the Active count against the word limit.
- Use [selection regression remove](cmd:selection%20regression%20remove) instead when a word should not be kept at all.
- The edit records who made it, when and why in the store's edit history (`selection regression show --history`); `--by` and the lane rules are as for [add](cmd:selection%20regression%20add).

## Related commands

- [Show the Regression Selection](cmd:selection%20regression%20show) lists each word's state.

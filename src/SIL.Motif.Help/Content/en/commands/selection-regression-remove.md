# Remove Regression words

Run `motif selection regression remove <word>... --project <fwdata> --reason <why>` to delete words from the Regression Selection for good, whether they are Active or Dormant. The MCP tool `motif_selection_regression_remove` takes the same arguments (`words`, `reason`, `by`) and returns the same document.

```text
motif selection regression remove kitbau --project <fwdata> --reason "a typo for kitabu"
```

- Use it for words that never belonged, such as non-words and typos. A word that only stopped mattering is set aside instead, with [selection regression set-aside](cmd:selection%20regression%20set-aside), so its record stays.
- The reason is required. The answer returns it, and the store's edit history keeps who removed which words and why; read it with `selection regression show --history <word>` (see [selection regression show](cmd:selection%20regression%20show)). A removed word is no longer in the Selection's word list.
- A word not in the Selection refuses the whole call and is named. Nothing is changed.

## Related commands

- [Add Regression words](cmd:selection%20regression%20add) puts a word back.

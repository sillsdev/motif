# Show or set the Regression word limit

Run `motif selection regression limit --project <fwdata>` to see the Regression Selection's word limit, its Active count, the headroom and the measured parse cost at that size. Add `--set <n> --reason <why>` to change the limit. The MCP tool `motif_selection_regression_limit` takes the same arguments (`set`, `reason`, `by`) and returns the same document.

```text
motif selection regression limit --project <fwdata>
motif selection regression limit --project <fwdata> --set 8000 --reason "the swh Trial still finishes in time"
```

- The limit is 5,000 until a project sets another. It counts Active words; Dormant words do not count.
- Every add and restore is checked against it. A change over the limit is refused unless it raises the limit (`--raise-limit`) or names Active words to set aside (`--set-aside`); see [add](cmd:selection%20regression%20add).
- The parse cost comes from the last recorded parse time of each Active word in any stored Assessment, scaled to the Active count. A word never timed is counted at the mean of those that were. With no timed word the answer says so and states no cost.
- A limit below the Active count is allowed. Headroom is then negative, and every add or restore is refused until words are set aside; setting aside and removing are never refused.
- Setting the limit on a project with no Regression Selection creates it, empty. Each change records who, when, the old and new limit and the reason; the answer lists them.

## Related commands

- [Show the Regression Selection](cmd:selection%20regression%20show) lists the words.
- [Add Regression words](cmd:selection%20regression%20add) and [Restore Regression words](cmd:selection%20regression%20restore) check the limit.

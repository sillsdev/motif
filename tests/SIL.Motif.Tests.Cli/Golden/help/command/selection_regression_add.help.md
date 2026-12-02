# Add Regression words

Run `motif selection regression add <word>... --project <fwdata> --reason <why>` to put words into the project's Regression Selection as Active words, so every Trial measures them. The MCP tool `motif_selection_regression_add` takes the same arguments (`words`, `reason`, `by`, `raise_limit`, `set_aside`) and returns the same document.

```text
motif selection regression add kitabu café --project <fwdata> --reason "readings the -ni change must keep"
```

- The first add creates the Regression Selection. Until then [selection regression show](cmd:selection%20regression%20show) says there is none.
- Words are stored in NFD, so two spellings that differ only in Unicode composition are one word.
- A word already in the Selection, Active or Dormant, is left exactly as it was and listed under `unchanged`; it does not need a second reason. A Dormant word comes back with [selection regression restore](cmd:selection%20regression%20restore).
- Each new word records who added it, when, and your reason. `--by` names the person or lane; it defaults to `MOTIF_AGENT`, then `MOTIF_LANE`, then the signed-in user. On the command line the edit is recorded as a lane when `--autonomous` is set or `MOTIF_LANE` or `MOTIF_AGENT` is; otherwise as a person. A caller that does not show it is a person is recorded as a lane. Every edit, with its reason, is also kept in the store's edit history, which [selection regression show](cmd:selection%20regression%20show) reads with `--history`.
- A reason or name with a newline or other control character is refused, and so is a word with one.
- The project's word limit (default 5,000; [selection regression limit](cmd:selection%20regression%20limit) sets it) applies to every add. An add that would leave more Active words than the limit is refused with code `selection.regression-over-limit`, the count, the limit and a ranked list of Active words to consider setting aside. Nothing is changed.
- To go ahead, add `--raise-limit <n>` (a new limit above the current one) or `--set-aside <word>,<word>` (Active words to set aside in the same edit), or both. Each is recorded: the raise in the limit's history, each set-aside word in the edit history with the add's reason.
- The ranking puts redundant words first (every grammar object their analyses used is also used by another Active word), then the words whose result has gone longest without changing, then word order. It only lists words; none is set aside unless you name it. Redundancy is judged one word at a time, so setting several aside together can leave an object unused.
- The answer states the Active count against the limit and the measured parse cost at that size.
- If any word is invalid, nothing is added and the Selection is not created.

The set changes only through this command, its siblings, a person's edit or a Proposal; a Trial, an Assessment or an Apply never adds a word by itself.

## Related commands

- [Show the Regression Selection](cmd:selection%20regression%20show) lists the words and their state.
- [Set aside Regression words](cmd:selection%20regression%20set-aside) stops measuring a word and keeps its record.

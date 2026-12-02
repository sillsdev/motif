# List Regression words

Run `motif proposal regression <proposalId> --project <fwdata> --add <word>,<word> --reason <why>` to say which words a Proposal puts in the project's Regression Selection when it is applied. The MCP tool `motif_proposal_regression` takes the same arguments (`proposal_id`, `add`, `set_aside`, `remove`, `measure`, `drop`, `reason`, `by`) and returns the same document.

```text
motif proposal regression <proposalId> --project <fwdata> --add kitabu,café --reason "readings the -ni change must keep"
motif proposal regression <proposalId> --project <fwdata> --set-aside rare --remove typo --reason "retired by this change"
motif proposal regression <proposalId> --project <fwdata> --measure paka
```

- Four lists: `--add` (Apply adds the words as Active), `--set-aside` (Apply sets the Active words aside), `--remove` (Apply deletes the words) and `--measure` (a Trial of the Proposal also measures the words; Apply does not add them). `--drop` takes words off the lists again.
- Nothing reaches the Regression Selection until the Proposal is applied. A Proposal that is rejected, withdrawn or superseded without being applied changes nothing, and a closed Proposal takes no more edits. An open or deferred one does.
- The Proposal's working set is its added and measured words that Apply has not yet carried out. A Trial of the Proposal measures them with the Selection; it never puts them in the Selection. [show](cmd:show) lists the words and the working set.
- Apply carries the lists out in one edit through the same rules as [selection regression add](cmd:selection%20regression%20add): removes, then set-asides, then adds. Over the word limit, Apply stops before the project changes with code `selection.regression-over-limit`, the count, the limit and ranked suggestions. Run apply again with `--raise-limit <n>` or `--set-aside <word>,<word>`, or both.
- Each added word is recorded with the Proposal's id as why it is there, and the reason you gave. `--add`, `--set-aside` and `--remove` need `--reason`; `--measure` and `--drop` take none. A word is on one list at a time.
- Here `--set-aside` lists words the Proposal sets aside when it is applied. On `apply` it names Active words to set aside in that Apply to make room; both take effect when the change does.
- `--by` names the person or lane; it defaults to `MOTIF_AGENT`, then `MOTIF_LANE`, then the signed-in user.

## Related commands

- [Apply a Proposal](cmd:apply%20--proposal) carries the lists out.
- [Add Regression words](cmd:selection%20regression%20add) adds words to the Selection directly.

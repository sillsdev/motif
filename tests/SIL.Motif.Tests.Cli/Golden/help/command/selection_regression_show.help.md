# Show the Regression Selection

Run `motif selection regression show --project <fwdata>` to read the project's Regression Selection: the one curated set of words that every Trial measures whole. The MCP tool `motif_selection_regression_show` takes the same arguments and returns the same document. It only reads; it never changes the set.

```text
motif selection regression show --project <fwdata>
motif selection regression show --project <fwdata> --state dormant --json
```

Each word is stored in NFD, as FieldWorks stores it, and is listed in a stable order, by its NFD form. A word is **Active** (every Trial measures it) or **Dormant** (set aside, kept with its record). For each word the answer gives:

- why it was added: who (a person, a lane, a Proposal id or a Trial id), when, and the reason;
- when and why it was set aside, null while it is Active;
- the grammar objects its last analyses used, empty until a Trial records them;
- when its result last changed, null until a Trial records it.

The answer also gives the count of Active and Dormant words, the project's word limit (5,000 unless the project sets another) and the headroom, which is the limit less the Active words. The counts and headroom cover the whole Selection, whichever words `--state` lists.

- `--state active|dormant` lists only the Active or only the Dormant words.
- `--json` returns `{exists, stateFilter, words, activeCount, dormantCount, limit, headroom, note}`.

A project with no Regression Selection is told so, with the command that creates one, and no word is invented.

## Related commands

- [Add Regression words](cmd:selection%20regression%20add) creates the Regression Selection and adds words; [set aside](cmd:selection%20regression%20set-aside), [restore](cmd:selection%20regression%20restore) and [remove](cmd:selection%20regression%20remove) change them.
- [Show the Default Selection](cmd:selection%20show) reads the saved Texts and words an Assessment measures by default.

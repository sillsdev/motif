# Show the Regression Selection

Run `motif selection regression show --project <fwdata>` to read the project's Regression Selection: the one curated set of words that every Trial measures whole. The MCP tool `motif_selection_regression_show` takes the same arguments and returns the same document. It only reads; it never changes the set.

```text
motif selection regression show --project <fwdata>
motif selection regression show --project <fwdata> --state dormant --json
```

Each word is stored in NFD, as FieldWorks stores it, and is listed in a stable order, by its NFD form. A word is **Active** (every Trial measures it) or **Dormant** (set aside, kept with its record). For each word the answer gives:

- why it was added: who (a person, a lane, a Proposal id or a Trial id), when, and the reason;
- when and why it was set aside, null while it is Active;
- whether it was measured: `parsed`, `no-parse` (measured, no analysis, so no objects) or `not-measured`;
- when its analyses last changed, null until a Baseline parse measures it. An identical re-parse leaves it alone, and a Proposal's Trial never changes it: the record follows the project's current grammar.

The answer also gives the count of Active and Dormant words, the project's word limit (5,000 unless the project sets another) and the headroom, which is the limit less the Active words. The counts and headroom cover the whole Selection, whichever words `--state` lists.

- `--state active|dormant` lists only the Active or only the Dormant words.
- `--history [<word>]` adds the edit history, oldest first: each add, set-aside, restore and remove with when, who (a person or a lane and the name), the word and the reason. A word may be given to narrow it; a removed word's history is still there. The MCP argument is `history`, with `word`.
- `--objects` use only when you need what each word's last analyses used; otherwise leave it off. It lists each word's grammar objects, one `kind:guid` per object in ordinal order. The parser names `category`, `morpheme`, `allomorph`, `msa` and `inflection-type`, which are recorded. Motif resolves `entry`, `inflection-class`, `feature`, `slot-declared` and `template-declared` from the MSAs each time a Baseline is published, for every word, Dormant included, and stores them, so this never opens a Baseline; they are declared on the MSA, not filled in this parse, and a word parsed since the last publish lists them after the next. A recorded morpheme, allomorph or MSA that no longer resolves in a publish (or is not a GUID) is kept and listed under the word as `unresolved`, with the publish it first failed at; the objects it derived before stay. The parser does not report the rules that fired or the slot an affix actually filled, per analysis (sillsdev/PanGloss#672), so the answer names `rule-fired` and `slot-filled` in `unavailableKinds` and nothing is guessed. A word the parser did not finish (timed out, capped, skipped) keeps its last record.
- `--json` returns `{exists, stateFilter, words, activeCount, dormantCount, limit, headroom, note, history, unavailableKinds, objectsNote}`; each word carries `parseState` and, with `--objects`, `grammarObjects` and `unresolved`; `history` is null unless asked for.

A project with no Regression Selection is told so, with the command that creates one, and no word is invented.

## Related commands

- [Add Regression words](cmd:selection%20regression%20add) creates the Regression Selection and adds words; [set aside](cmd:selection%20regression%20set-aside), [restore](cmd:selection%20regression%20restore) and [remove](cmd:selection%20regression%20remove) change them.
- [Show the Default Selection](cmd:selection%20show) reads the saved Texts and words an Assessment measures by default.

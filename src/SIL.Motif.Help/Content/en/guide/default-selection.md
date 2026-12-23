# Default Selection

The [Default Selection](term:default-selection) is the set of Texts and added words Motif measures when you run the project without choosing another Selection. Motif saves it with the project. Each [parse](term:parse-all-words) keeps the exact word list it measured, so changing the Default Selection does not rewrite earlier results.

## Choose it

List the project's Texts, then save the ones to measure, any added words, or both:

```powershell
motif texts list --project "C:\FieldWorks\Projects\Koro\Koro.fwdata"
motif selection set-default --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --name "Stories" --texts <textGuid> --add-words "mala,ma"
```

Choose Texts you have interlinearized: Motif compares its parses with the analyses you approved there. Added words are parsed too. `texts list` reads the current Baseline, so [capture one](cmd:baseline%20capture) first. [`setup skip`](cmd:setup%20skip) records that you choose not to set a Default Selection yet.

To replace a saved Selection, read its revision with [`selection show`](cmd:selection%20show) and pass it as `--expected-revision`. The limits on each word are saved with the Selection; see [Parsing limits](guide:settings).

The Default Selection is not a search query that changes behind your back. Motif resolves the chosen material for each run and records what it measured.

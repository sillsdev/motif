# Set stems per word

```sh
motif compose-set-max-roots --project language.fwdata --draft <name> \
  --intent '{"expectedMaxRoots":null,"maxRoots":3}'
```

The parser reads at most two stems in one word unless the project's parser settings say otherwise, so a compound of three or more stems has no analysis. This composer sets that number, FieldWorks' HermitCrab **MaxRoots**, from 1 to 10. It does not touch the XAmple setting of the same name, and every other parser setting is kept.

`expectedMaxRoots` is optional: leave it out to skip the check, give the number the project holds, or give `null` when the project sets none. A value the project no longer holds is refused. Asking for the number the parser already uses (the stored one, or 2 when none is stored) stages nothing, and the response says so with a `compose.nothing-staged` advisory. `query objects` shows the stored number on each compound rule's row as `max-roots`.

This allows longer words; it adds no compound rule. Each rule applies once in a word unless its `maxApps` says more, so a word built by applying one rule twice also needs `compose-edit-compound-rule` with `maxApps`. A higher number lets the parser try more splits of every word, so set only what the language needs. Above 3, parse time grows steeply and the Dry Run warns: try it on a few words first.

The command stages one write in the Draft. It does not change the FieldWorks project. Finish the Draft, inspect its Dry Run, and compare bounded before and after Trials with the same words, long compounds included. Nothing touches the live project until Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operation this command produces.

# Set deletion reapplications

```sh
motif compose-set-del-reapps --project language.fwdata --draft <name> \
  --intent '{"expectedDelReapps":null,"delReapps":2}'
```

HermitCrab allows a deletion rule to apply once by default (`DelReapps=0`). When a deletion rule must reapply to remove multiple matching segments in a single word, this composer sets FieldWorks' HermitCrab **DelReapps** setting (`HC/DelReapps`), from 0 to 10. Every other parser setting is kept unchanged.

`expectedDelReapps` is optional: leave it out to skip the check, give the number the project holds, or give `null` when the project sets none. A value the project no longer holds is refused with `del-reapps.stale`. Values outside 0 to 10 are refused with `del-reapps.invalid-count`. Asking for the number the parser already uses (the stored one, or 0 when none is stored) stages nothing, and the response says so with a `compose.nothing-staged` advisory.

Keep `DelReapps` as small as the language needs, because larger values can slow parsing considerably.

The command stages one write in the Draft. It does not change the FieldWorks project. Finish the Draft, inspect its Dry Run, and compare bounded before and after Trials with the same words. Nothing touches the live project until Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operation this command produces.

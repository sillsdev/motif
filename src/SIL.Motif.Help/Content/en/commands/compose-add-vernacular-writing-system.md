# Add a writing system

```sh
motif compose-add-vernacular-writing-system --project language.fwdata --draft <name> \
  --intent '{"ws":"ta-Latn","name":"Tamil (phonemic)"}'
```

Adds one writing system to the project's vernacular writing systems, as FieldWorks' Writing Systems, Add does, at the end of the list. `ws` is a language tag; `name` is optional and names a writing system the project does not have yet. A tag the project already lists is left where it is.

The command stages one write in the Draft. It does not change the FieldWorks project. Finish the Draft, inspect its Dry Run, and Trial; only a person can Apply, and a Draft that only adds writing systems needs no Correctness Assessment or `--force`. Apply writes the project's writing-system files. Fill the new writing system with `motif forms transduce`, then make it the default with `compose-set-default-vernacular`. The steps in order are in [writing systems](cmd:writing-systems).

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operation this command produces.

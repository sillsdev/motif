# Add an analysis writing system

```sh
motif compose-add-analysis-writing-system --project language.fwdata --draft <name> \
  --intent '{"ws":"en-x-uniq","name":"Unique glosses"}'
```

Adds one writing system to the project's analysis writing systems, as FieldWorks' Writing Systems, Add does, at the end of the list. `ws` is a language tag such as `fr` or `en-x-uniq`; `name` is optional and names a writing system the project does not have yet. A tag the project already lists is left where it is, and giving a different `name` for an existing writing system is refused rather than renaming it. Vernacular writing systems and the default analysis writing system are left unchanged.

The command stages one write in the Draft. It does not change the FieldWorks project. Finish the Draft, inspect its Dry Run, and Apply; an analysis writing system is never read by the parser, so a Draft that only adds one needs no Trial, Correctness Assessment, or `--force`. Author glosses in the new writing system with [compose-edit-gloss](cmd:compose-edit-gloss) or [compose-add-sense](cmd:compose-add-sense) (either in a later step of the same Draft or after Apply).

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on the operation this command produces.

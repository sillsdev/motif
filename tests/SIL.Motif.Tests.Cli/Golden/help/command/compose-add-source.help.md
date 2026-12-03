# Add a Source

Stage a new Source in the project's Motif Sources list. The first one creates the list. The intent gives the id, name and kind (`paratext`, `corpus`, `word-list` or `non-word`) and, for a Paratext Source, the versification and Context, or for any other Source its `path` and optionally `origin` and `licence` (a `filter` is refused with `source.filter-not-applied`, because reads do not apply it yet); nothing is written until a person applies the pending changes.

```sh
motif compose-add-source --project language.fwdata --draft pending --intent '{"id":"WEB","name":"World English Bible","versification":"English","context":"MAT-JHN","kind":"paratext"}'
```

The command refuses an id that is empty, has spaces, is in use or was removed (a removed Source is restored, never re-added), a versification Motif does not know, and a Context that does not read in it. To stage a Source and apply it in one step use `motif source add --apply`.

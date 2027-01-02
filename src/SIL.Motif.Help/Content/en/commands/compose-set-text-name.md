# Rename a Text

Stage a new title and/or abbreviation for an existing Text in a named writing system. The Text keeps its identity, paragraphs, segments, analyses, translations and notes.

```sh
motif compose-set-text-name --project language.fwdata --draft rename --intent '{"text":"text:...","ws":"en","title":"Sample 300","abbreviation":"S300"}'
```

Provide `title`, `abbreviation`, or both. `title` must be non-empty when present; an empty `abbreviation` (`""`) clears the abbreviation in that writing system. Alternatives in other writing systems are unchanged.

A later rename of the same Text in the same writing system replaces an earlier one in the Draft. Renaming a Text is parse-neutral and does not trigger a reparse.

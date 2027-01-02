# Show structure-debt items

`grammar structure-debt` counts and lists the entries and classes behind structure debt in a project's lexicon and morphological data. It reads the saved project (or its matching Baseline), runs no parser, writes nothing and never refuses on debt. It is also the MCP tool `motif_grammar_structure_debt`.

```powershell
motif grammar structure-debt --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

## What it says

`counts` always holds the full project counts, even when the item lists are paged:

- `entries`, `distinctGlosses`, `entriesPerGloss` (entries divided by distinct non-empty glosses, rounded to 3 decimal places) and `sharedGlosses` (glosses carried by two or more distinct entries).
- `oneMemberInflectionClasses`: inflection classes that hold exactly one member entry, counting subclasses.
- `classlessEntries`: entries with a stem not tagged with an inflection class whose part of speech (and ancestors) has no default class and has at least one class-restricted inflectional affix.

Each list is sorted deterministically so the same project produces the same output and can be compared across runs:

- `sharedGlosses`: most entries first, then gloss (`Ordinal`); each row lists its `entries` by headword then canonical id.
- `oneMemberClasses`: category, class name, then canonical class id; each row names the class, its part of speech and its single member entry.
- `classlessEntries`: most restricted affixes first, then headword, then canonical entry id; each row names the entry, its part of speech and the restricted affix count.

The JSON carries the schema `motif.grammar-structure-debt.v1` and stays within 8 KB per page. Longer reports end with `nextCursor` and `nextStep`; `--limit` caps how many items one page holds, never more than fit. If a single shared-gloss row exceeds the read budget, `entries` is shortened and `entriesNotShown` counts the rest. Use `--out <file>` (with `--force` to overwrite) to write the whole unpaged report to a file.

## Related commands

- [Show where a grammar stands](cmd:grammar%20progress) keeps the summary structure-debt counts as measure 10.
- [Check a grammar](cmd:grammar%20check) runs health checks and advisories over the grammar.

# Count the grammar

Run `motif inventory --project <fwdata>` to count what the last captured Baseline's grammar holds, not a Draft or the live project, without scanning the project file. Every count is read from a FieldWorks object collection, the way `grammar check` reads its advisories, from Motif's saved copy of the project. The MCP tool `motif_inventory` takes `project`, `kind`, `limit` and `cursor`. It reads and never writes.

The summary is counts only and stays under 2 KB however large the grammar is:

- `templates`, `partsOfSpeechWithTemplates` and `slots`: affix templates, the parts of speech that own one, and the distinct slots they hold.
- `inflectionClasses` and `oneMemberInflectionClasses`: classes including subclasses, and those with exactly one stem under them.
- `naturalClasses`, `phonologicalRules`, `affixProcesses`, `features` and `featureValues`.
- `adhocProhibitions` and `adhocProhibitionsInGuide`: how many a Grammar Guide section links, directly or through an owner, as `guide check` counts coverage.
- `entries`, `glosses`, `glossesOnManyEntries` and `mostEntriesOnOneGloss`: how many entries share each gloss.
- `listedStemAlternates`, `listedStemAlternatesWithoutEnvironment` and `environmentsWithListedStemAlternates`: stem allomorphs an entry lists as alternate forms, and the environments they name.
- `environments` and `wholeWordEnvironments`: environments that spell a whole word, the same test as the `compose.whole-word-environment` advisory.

`--kind <name>` lists the rows behind one count, 25 rows by default and at most 200 with `--limit`; `--cursor` continues from the previous listing's `nextCursor`. The kinds are `templates` (one row per part of speech with its template count and slots), `inflection-classes` (stems per class, fewest first), `prohibitions` (members and whether a Guide section links it), `glosses` (glosses on more than one entry), `alternates` (listed stem alternates per environment) and `whole-word-environments` (allomorphs that use each). The summary lists each kind with its row total.

The response names the Baseline it counted (`baseline.digest` and `baseline.capturedUtc`); the Baseline is the one `grammar check` reads. With no Baseline the command refuses with `baseline.missing`; an unknown kind refuses with `inventory.unknown-kind`.

`--json` returns `{counts, baseline: {digest, capturedUtc}, kinds: [{name, rows}], listing: {name, total, returned, nextCursor, rows: [{name, group, count, id, note}]}}`; `listing` is absent for the summary.

## Example

```text
motif inventory --project <fwdata>
motif inventory --project <fwdata> --kind prohibitions --limit 50
```

## Related commands

- [Check the grammar](cmd:grammar%20check) reports the advisories whose objects these counts include.

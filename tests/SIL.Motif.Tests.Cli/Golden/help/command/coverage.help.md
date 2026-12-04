# Measure word type coverage

`coverage` answers whether a lane is Done. It reads a lane ledger TSV, its sidecar JSON and the pinned frequency list, joins them by word type, measures each type at the live grammar, and reports where every type stands, what is still Open, and the three Done tests. It writes nothing but the parse index cache it shares with `query corpus forms`. The MCP tool `motif_coverage` takes the same fields in camelCase.

This is not `report --kind coverage`, which is the share of a scope's words the parser analysed, measured from one stored Assessment. `coverage` counts word types against a ledger and asks whether each one is accounted for: parsed and expected, set aside with a disposition, or Open.

## Example

```text
motif coverage --project <fwdata> --ledger ledger.tsv --sidecar ledger.meta.json --frequency accept-dev.tsv --json
```

- `--ledger`, `--sidecar` and `--frequency` are required. `--frequency-format tsv|tsv-header|json` names the list's shape; a `.json` file is read as a word-to-count object and anything else as two tab-separated columns.
- Each type's state is measured from the whole-corpus parse index of the project's grammar, the one `query corpus forms --at baseline` builds and reads: the project's Active corpus Sources as listed, parsed once per grammar content, corpus and PanGloss build. A warm index loads; a cold one is built here (a notice on stderr says so) and written to the cache, even when some words timed out or got no answer: those words are marked in it, and the next call parses just them again and writes the index back. The ledger's `grammar_revision` pin does not matter to the measurement; the ledger and the project's Motif store supply only decisions, the ledger's dispositions and expected readings and the store's word type dispositions.
- A cold build takes minutes (7.5 minutes for a 150,000-type corpus), and the MCP tool reports no progress while it runs. Warm the index first with `query corpus forms --at baseline` (or any earlier `coverage` run), so a client with a short timeout gets a 17-second load; `measured.indexSeconds` says what this call cost.
- A type the live parse accepts is Unverified, or Expected when the ledger names readings for it and the parse still produces each of them (matched without the sense, which a parser cannot choose); a parse that no longer produces one of them makes the type Lost although it parses. A finished search with no analysis is Open, or Lost when the ledger expected readings. A search that stopped at its limit with no analysis is Open (mechanism as the ledger row says) unless a disposition stands. A word the batch never answered is `failed`, apart from Open, because it says nothing about the grammar. A type the index holds no word for keeps the ledger's state and counts as stale; `measured.typesNotParsed` counts them.
- Readings are read against the project, which is opened only when the ledger names readings for a parsed type or `--protected` is given.
- If there is no live parse to measure from, `coverage` refuses and measures nothing: `coverage.no-corpus-source` when the project has no Active corpus or word-list Source (the next step is `motif source add`), `coverage.parse-unavailable` when PanGloss is missing or the batch failed. It never reports the ledger's states as a measurement.
- `--audit-dir` and `--protected` name the frozen audit sample and protected set that the Correct and Stable tests read; without them those tests are unmeasured.
- `--limit N` caps `open.ranked`, 50 by default and at most 200. `--tokens` adds `tokenShare`, the share of eligible tokens carried by Open singletons; it is absent otherwise.

## What it prints

`measured` names the live parse: `grammarRevision` (the digest of the live grammar), `indexBuilt`, `indexSeconds`, `wordsParsed`, `wordsStopped` (stopped at a limit or timeout, counted as Open), `wordsFailed` (never answered, the `failed` state) and `typesNotParsed`. `stamp.ledgerRevision` is the ledger's own pin, not the revision measured; the Accounted, Correct and Stable tests are all held to `measured.grammarRevision`, so an audit sample or protected set made at another revision is unmeasured. `done.verdict` is `fail` when any of `accounted`, `correct` and `stable` fails, `pass` when all pass, and `unmeasured` otherwise; each test lists its `reasons` and `counts`, such as `recurring-open-current`. `byState` gives types and tokens per state, split into `current` (measured from the live parse) and `stale` (carried from the ledger). `open.byMechanism` groups Open types by the ledger row's class, keeping the 20 heaviest by type count; `open.mechanismTotal` counts every mechanism and `open.otherMechanisms` sums the ones cut (absent when none were), and `open.ranked` lists the heaviest recurring Open types. A malformed ledger, sidecar or frequency list is refused with a `coverage.*` code that names the file and a next step and, for a ledger row, its line number. An `--audit-dir` or `--protected` path that does not exist is refused with `coverage.file-unreadable`; leave the flag out to leave that check unmeasured.

## Related commands

- [Read an Assessment report](cmd:report) with `--kind coverage` is the share of words the parser analysed.
- [Give word types a disposition](cmd:wordform%20dispose) records the dispositions this command counts as accounted for.

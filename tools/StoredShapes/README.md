# Stored-record shapes

`tests/SIL.Motif.Tests.Commands/Store/StoredShapes/<Table>.<Column>/` holds one structure-only JSON sample per stored shape,
and `StoredRecordShapeCorpusTests` reads each with the type and options the product reads that column with. A new required
member, or a removed or renamed one, fails until the reader accepts the old shape (the store is never migrated). A Jobs
sample is named `<kind>.<signature>.json`, because each job kind has its own input, progress and result type.

After a lane store switch, add the shapes the new store holds, from a COPY of its `*.motif.db` (never the live store). The tool
needs the words the product defines, which a test dumps from the product's assemblies:

```
MOTIF_DUMP_STORED_SHAPES_ALLOWLIST=/tmp/shape-allow dotnet test tests/SIL.Motif.Tests.Commands \
  --filter "FullyQualifiedName~StoredShapeHygieneTests.TheAllowlistComesFromTheProductsOwnDefinitions"
stile run --class background --name stored-shapes --memory-max 4G -- dotnet tools/StoredShapes/stored-shapes.cs -- \
  --allowed-values /tmp/shape-allow/allowed-values.txt --allowed-keys /tmp/shape-allow/allowed-keys.txt \
  --store <copy.motif.db> [--store <another copy>] --out tests/SIL.Motif.Tests.Commands/Store/StoredShapes
```

`--list` prints each JSON column with its row count and shapes and writes nothing. Delete the copies afterwards.

## What a sample may hold

The tool denies by default, and `StoredShapeHygieneTests` fails on any sample that breaks these rules:

- A string stays only when it is a word the product defines: an enum member name, a string constant or a string literal of
  the product's assemblies (the dumped `allowed-values.txt`, each line with where it is defined).
- Every other string becomes a placeholder: a 22-character entity id, a GUID, a digest, a date or a duration in a fixed
  template that no real value fits. The same string becomes the same placeholder within one sample.
- An object key stays only when it is a property or field name of a product type (the dumped `allowed-keys.txt`); other keys, such as
  dictionary keys, become placeholders.
- Every number becomes 1, -1, 1.5 or -1.5, which keeps only integer or fractional and the sign.
- Booleans and nulls stay. An array keeps at most two elements, the first of each distinct shape before repeats; a report's `flagEvidence` keeps five, because the report validates that count.

The tool checks its own output against the same rules and writes nothing when a value would survive that should not.

A column the test lists in `NoSampleYet` has a reader but no row in any copy so far; the first sample must remove it.

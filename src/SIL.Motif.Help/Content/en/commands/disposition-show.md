# Show a word type's disposition

`disposition show` reports the disposition a corpus word type stands under in the saved FieldWorks project (from Motif's decision Notes and FieldWorks' spelling status), who recorded it, when, and the evidence, then the earlier Notes that no longer stand and how each ended (`replaced` or `cleared`). A type with no disposition answers with none. The MCP tool `motif_disposition_show` takes `form`.

## Example

```text
motif disposition show okay --project <fwdata>
motif disposition show okay --project <fwdata> --json
```

The `scope` in the JSON is always `word-wide`: a disposition covers every occurrence of the type, and none is kept for a single occurrence. Spellings that differ only in Unicode composition are one type.

## Related commands

- [Give word types a disposition](cmd:wordform%20dispose) stages one.
- [List word type dispositions](cmd:disposition%20list) pages through all of them.

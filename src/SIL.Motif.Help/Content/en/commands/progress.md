# Read Progress

`progress` counts approved and misspelled places in saved Texts, or eligible places in an indexed Source. Source approval counts are unavailable, so read a summary or page through Passages. It reads the project and changes nothing.

## Example

```powershell
motif progress --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

## What it prints

Choose Texts with `--texts` or a Source with `--source`. `--detail summary|passages` picks counts or places, and `--cursor` pages through the places, a page holding as many as fit the 8 KB read budget, or exactly `--limit` (from 1 to 200) when given; `total` says how many there are. For a Source it also lists, by book and reason, verse text that reaches no Segment, such as a verse number the versification does not have; those words stay indexed and countable. When a Texts Source index met dangling references while reading the saved project, `warnings` reports a bounded list of those messages (with an omission count when truncated to stay inside the 8 KB read budget). A missing count is never read as zero, and Motif does not turn parse completion into a percentage of approved places.

## Related commands

- [Read a Source passage](cmd:source%20passage) reads one place in a Source.

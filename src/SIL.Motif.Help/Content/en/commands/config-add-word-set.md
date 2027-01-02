# Add review word set

`config add-word-set` turns a plain word list (one word per line) into a validated `motif.review-word-set` JSONL manifest, adds its `[[review-word-set]]` entry to `<project>.motif.toml`, and activates it in `[gate] word-sets` in one step.

## Syntax

```
motif config add-word-set --project <fwdata> --id <id> --name <name> --role <negative|regression|reference> --words <file> --reason <text> --confirmed-by <who> [--ws <tag>] [--out <file>] [--no-activate] [--json]
```

## Notes

- `--reason` and `--confirmed-by` are required and must be non-blank. Never activate old or unreviewed lists unread; record why the words belong in the set and who confirmed them.
- By default the manifest is written to `SharedSettings/<id>.jsonl` beside the project (or `--out <file>` when given). Blank lines and `#` comment lines are skipped; duplicates are collapsed by NFD identity.
- Pass `--no-activate` to write and register the set without adding its id to `[gate] word-sets`.
- If `--ws` is omitted, Motif reads the project's default vernacular writing system from the `.fwdata` file.
- Existing files and already-registered ids are never overwritten (`config.word-set-invalid`).

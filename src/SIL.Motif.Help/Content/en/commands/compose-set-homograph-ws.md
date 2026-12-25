# Set the homograph writing system

`motif compose-set-homograph-ws --draft <name> --project <fwdata> --intent '<closed intent JSON>' [--json]`

Stages one change that sets `LanguageProject.HomographWs` to one of the project's current vernacular writing systems and runs LibLCM's `ResetHomographs` (which clears the cached homograph table and runs `ResetHomographNumbers`) to recompute headword homograph numbers.

## Why this matters

FieldWorks computes each entry's `HomographFormKey` using `LanguageProject.HomographWs`. If `HomographWs` is empty or points to a non-vernacular writing system (such as an analysis writing system), adding a citation form in the vernacular writing system produces a placeholder key (`???`), causing FieldWorks to assign sequential homograph numbers (1, 2, 3, ...) to unrelated entries.

## Intent shape

```json
{ "ws": "<current vernacular language tag>" }
```

The tag must match one of the project's current vernacular writing systems. Any other tag is refused cleanly.

## What the Dry Run shows

Dry Run previews the old and new `HomographWs` value and the entries whose homograph number changes when `ResetHomographNumbers` runs (spurious numbers cleared to 0; genuine homographs numbered 1, 2, ...). Nothing touches the live project until Apply.

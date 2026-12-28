# Create a blank project

Creates a new blank FieldWorks project with one vernacular writing system and one analysis writing system so a grammar can be built from scratch through Proposals. It is an Autonomous-mode command: pass `--autonomous` or set `MOTIF_AUTONOMOUS=1`. It is never exposed as an MCP tool.

## Example

```text
motif project create --into ./projects --name Sample --vernacular qaa --vernacular-name "Sample" --word-forming "'-" --analysis en --json
```

## Where the project is created

`--into` must point to an existing parent folder. The command creates a subfolder named after `--name` inside `--into` and writes `<into>/<name>/<name>.fwdata` there (for the example above, `./projects/Sample/Sample.fwdata`). Motif never overwrites an existing folder or project, and removes the folder it created if creation fails.

`--vernacular` and `--analysis` must be valid, distinct BCP 47 language tags. `--analysis` defaults to `en` when omitted.

## What the new project contains

The new project is intentionally empty: it has no phonemes, parts of speech, features, lexicon entries, or texts yet. It does include an empty phoneme set with FieldWorks' reserved word (`#`) and morpheme (`+`) boundary markers, because the parser cannot compile a grammar without `+`.

The project's active parser is `HC` (HermitCrab), so FieldWorks parses the grammar you build with the same engine Motif uses.

## Word-forming characters (`--word-forming`)

`--word-forming` writes single, visible characters (no whitespace or control characters) into the vernacular writing system's LDML `main` character set, which FieldWorks and Motif's corpus tokenizer both consult before Unicode letter classes.

Ordinary Unicode letters remain word-forming without listing them, so you do not need to pass the whole alphabet. Use `--word-forming` for extra non-letter characters that belong inside words in the orthography, such as an apostrophe or hyphen.

## Next steps

1. Run [Initialize a project](cmd:project%20initialize) if you want Motif's reserved judgment and issue fields in the project.
2. Run [Capture a Baseline](cmd:baseline%20capture) on the new `.fwdata` file so Baseline-backed commands can read it.
3. Run [Add a Source](cmd:source%20add) (or stage your first grammar Proposals) to begin building the lexicon and grammar.

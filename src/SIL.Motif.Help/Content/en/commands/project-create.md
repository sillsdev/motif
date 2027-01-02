# Create a project with an empty grammar

Creates a new FieldWorks project with an empty grammar, with one vernacular writing system and one analysis writing system so a grammar can be built from scratch through Proposals. It is an Autonomous-mode command: pass `--autonomous` or set `MOTIF_AUTONOMOUS=1`. It is never exposed as an MCP tool.

## Example

```text
motif project create --into ./projects --name Sample --vernacular qaa --vernacular-name "Sample" --vernacular-abbreviation smp --word-forming "'-" --analysis en --json
```

## Where the project is created

`--into` must point to an existing parent folder. The command creates a subfolder named after `--name` inside `--into` and writes `<into>/<name>/<name>.fwdata` there (for the example above, `./projects/Sample/Sample.fwdata`). Motif never overwrites an existing folder or project, and removes the folder it created if creation fails.

`--vernacular` and `--analysis` must be valid, distinct BCP 47 language tags. When a 3-letter ISO 639-3 code whose BCP 47 equivalent is a 2-letter tag is passed (such as `sme` for North Sami), Motif resolves it to its BCP 47 tag (`se`), keeps the standard language name (`Northern Sami`) unless `--vernacular-name` overrides it, and sets the vernacular abbreviation to that ISO 639-3 code unless `--vernacular-abbreviation` overrides it. `--analysis` defaults to `en` when omitted.

`--vernacular-abbreviation` sets the abbreviation shown beside the BCP 47 tag in FieldWorks and `motif writing-systems`. When omitted for a tag that is already valid BCP 47 (such as `se`), LibLCM assigns its default abbreviation from the first three letters of the language name.

## What the new project contains

The project has an empty grammar; FieldWorks' own new project has 23 phonemes. There are no phonemes, natural classes, parts of speech, features, lexicon entries or texts. The phoneme set holds only the word (`#`) and morpheme (`+`) boundary markers, because the parser cannot compile a grammar without `+`.

Everything else comes from FieldWorks' new-project template, as in FieldWorks: possibility lists, semantic domains, styles, filters, agents and the linked-files folder. English stays an analysis writing system when `--analysis` names another.

The semantic domains are SIL Global's list, developed by Ron Moe and licensed [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). If you publish the project, keep that notice.

The project's active parser is `HC` (HermitCrab), so FieldWorks parses the grammar you build with the same engine Motif uses.

## Word-forming characters (`--word-forming`)

`--word-forming` writes single, visible characters (no whitespace or control characters) into the vernacular writing system's LDML `main` character set, which FieldWorks and Motif's corpus tokenizer both consult before Unicode letter classes.

Ordinary Unicode letters remain word-forming without listing them, so you do not need to pass the whole alphabet. Use `--word-forming` for extra non-letter characters that belong inside words in the orthography, such as an apostrophe or hyphen.

If `--word-forming` is omitted and the writing-system folder (`MOTIF_WRITING_SYSTEM_REPOSITORY_PATH`) already holds a writing system for the same language tag with word-forming characters, the new project reuses them as FieldWorks does. The command reports this in a notice (`wordFormingNotice` in `--json`). To start with an isolated writing system, point `MOTIF_WRITING_SYSTEM_REPOSITORY_PATH` at an empty folder, or pass `--word-forming` explicitly.

## Next steps

1. Run [Initialize a project](cmd:project%20initialize) if you want Motif's reserved judgment and issue fields in the project. It also adds any FieldWorks list the project lacks altogether, and never changes a list the project has.
2. Run [Capture a Baseline](cmd:baseline%20capture) on the new `.fwdata` file so Baseline-backed commands can read it.
3. Run [Add a Source](cmd:source%20add) (or stage your first grammar Proposals) to begin building the lexicon and grammar.

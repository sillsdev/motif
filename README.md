# Motif

Motif helps you understand and improve a FieldWorks grammar using your own texts. **Motif is a tech demo**: keep a FieldWorks backup and try it on a copy of your project.

## What Motif helps with

- **Grammar Guide** records the story of the grammar and its open questions.
- **Texts** lets you work from Sources and see analyses in context.
- **Words** helps you inspect and work on individual analyses.
- **Progress** shows how much of your text has approved analyses, guesses or no analysis.
- **Proposals** lets you review and compare proposed changes before choosing what to Apply.
- **Claude** can help investigate evidence and draft Proposals; a person makes the decisions.

Diagnostics, including parser trace and grammar warnings, is available behind a switch. Motif works with your saved FieldWorks project; review changes before applying them.

The window has a read-only Corpus viewer (Tools menu) for browsing a project's corpora, documents, wordforms and source contexts; its boundaries are marked interim. The command line queries a corpus at scale with `motif query corpus forms --corpus <words.tsv|folder> forms where <expression>`: it matches morphs and morph sequences, groups and counts forms by cause, parse state, readings or shape with token totals, samples by seed and writes word files, estimates what retiring a morph would lose (`--what-if-retire`), and compares two grammars word by word (`--baseline-grammar`). A Guide block's run line can be a read-only corpus query shown as a table, and a Trial can add the corpus words that share a touched form (`trial --siblings`) and report how they fared. See [getting text into Motif](docs/corpus-ingestion.md) for how corpora arrive. When a word does not parse, the word panel's trace explains why not, and a refused why-not request is reported in plain words (five refusal codes) rather than as a raw error.

Planned, not yet shipped: the window is being redesigned so the Grammar Guide is its centre and the advanced tools sit under Diagnostics, to help a normal user make progress ([ADR 0001](docs/adr/0001-people-work-through-five-things-diagnostics-are-behind-a-switch.md)); LcmCrdt-based storage and a Paratext 10 app are also planned and not yet built.

For the case for the whole effort, see the [pitch](docs/pitch/README.md).

## Get started

Download an invited-test build from [Releases](https://github.com/sillsdev/motif/releases) and follow the [install guide](src/SIL.Motif.Help/Content/en/guide/install.md). Then [open a project](src/SIL.Motif.Help/Content/en/guide/open-a-project.md) and read [what Motif does](src/SIL.Motif.Help/Content/en/guide/what-is-motif.md).

Explore [texts](src/SIL.Motif.Help/Content/en/guide/texts.md), [Proposals](src/SIL.Motif.Help/Content/en/guide/proposals.md) and [building a grammar](src/SIL.Motif.Help/Content/en/guide/building-a-grammar.md). For parser diagnosis, see [parser help](docs/parser-help/README.md); if you need help, start with [when something goes wrong](src/SIL.Motif.Help/Content/en/guide/when-something-goes-wrong.md). The [release notes](docs/release-notes/) describe the available builds.

Paratext integration is the separate motif-Bible direction, described in [ADR 0025](docs/adr/0025-motif-bible-is-an-expanded-interlinearizer-on-fw-lite.md); it is not a promise that every feature is shipped.

## Work with Claude

For a new grammar, begin with the [starter morphology interview](plugin/skills/linguistic-consultant/references/starter-morphology-interview.md). Read about [AI assistants](src/SIL.Motif.Help/Content/en/guide/ai-assistants.md), [working with an AI consultant](src/SIL.Motif.Help/Content/en/guide/learn/working-with-an-ai-consultant.md), the [agent guide](src/SIL.Motif.Help/Content/en/guide/agents/start-here.md), and the [Motif plugin](plugin/).

## Command line and agent surface

The `motif` command line and the MCP tools are one command catalog ([ADR 0018](docs/adr/0018-one-command-catalog-behind-the-cli-window-and-mcp.md)) that assistants reach through one agent API ([ADR 0009](docs/adr/0009-assistants-reach-motif-through-one-agent-api.md)). The [CLI API](docs/cli-api.md) lists the commands. Every call is logged locally ([call log](docs/call-log.md)). In the next release the Grammar Design Records commands become `motif guide ...` and `motif_guide_show`, with no aliases; see the [unreleased notes](docs/release-notes/unreleased.md).

## Contribute

Install the .NET 10 SDK and use the repository gates:

```powershell
./build.ps1
./test.ps1       # Unit and Integration; -All is the merge gate
```

[AGENTS.md](AGENTS.md) covers build prerequisites, testing and contribution rules; [CONTEXT.md](CONTEXT.md) is the binding glossary. Find contracts and references in the [documentation map](docs/README.md), development practice in [development workflow](docs/development-workflow.md), settings in [configuration](docs/configuration.md), and decisions in the [ADR index](docs/adr/README.md). English Help in [Content/en](src/SIL.Motif.Help/Content/en/) is the translation source; translations arrive through Crowdin. The [site](site/) builds from that Help.

## Licence

Motif software is MIT-licensed. Do not commit grammar or FieldWorks project data, including synthetic payloads; [ADR 0002](docs/adr/0002-grammar-data-never-belongs-in-motif.md) states the rule and the named third-party document exception. External evaluation data has [its own terms](https://github.com/sillsdev/motif-test-grammars/blob/v0.3.0/evals/DATA-LICENSES.md).

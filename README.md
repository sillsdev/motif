# Motif

Motif helps you build a FieldWorks grammar from your own texts: it tells you what to work on next, finds the evidence in your corpus, and tests every change before you apply it. **Motif is a tech demo**: keep a FieldWorks backup and try it on a copy of your project.

## How you work in Motif

The **Grammar Guide** is the centre. It holds the story of your grammar: what each rule is for, what you decided and why, and the questions still open. Progress points at what to do next, and each Guide section can carry example words and live queries over your texts. The window is being redone around the Guide (see the table below), so the page you see first may differ from this order.

The **Corpus** is the body of text Motif searches for evidence. It is separate from **Texts**, which are the FieldWorks texts you read and approve analyses in. A corpus can be a word list, a folder of text files or a bundle from a fetching tool, and you query it at scale: find every word with an affix, count the morph sequences a word takes, or see what retiring a morph would lose. See [corpus queries](docs/corpus-queries.md).

A change starts as a **Proposal**. You or an assistant draft it, and a **Trial** runs the changed grammar on a scratch copy of your project. The Trial report shows which words gained or lost a parse, with examples, and a few words you should check by hand. Nothing in the FieldWorks project changes during a Trial.

**Apply** writes a Proposal into your FieldWorks project, and you choose when. To see why a word got its analysis, open Why This Analysis? in the word panel (Diagnostics). To ask why it did not parse as the morphs you expected, run `motif explain --word <word> --expect <morphs>` (command line and agents).

## Get started

Download an invited-test build from [Releases](https://github.com/sillsdev/motif/releases), follow the [install guide](src/SIL.Motif.Help/Content/en/guide/install.md), then [open a copy of your project](src/SIL.Motif.Help/Content/en/guide/open-a-project.md).

Your first 15 minutes:

1. Read the [Grammar Guide](src/SIL.Motif.Help/Content/en/guide/grammar-guide.md) page and open your project's Guide.
2. Run one [corpus query](docs/corpus-queries.md), for example the words that end in an affix you are unsure about.
3. On [Texts](src/SIL.Motif.Help/Content/en/guide/texts.md), turn on View > Diagnostics, select a word, and open its Why This Analysis? fold ([Help](src/SIL.Motif.Help/Content/en/guide/why-this-analysis.md)).
4. [Try a Proposal](src/SIL.Motif.Help/Content/en/guide/proposals.md): open one and read its [Trial review](src/SIL.Motif.Help/Content/en/guide/review-a-proposal.md).

If something goes wrong, start with [when something goes wrong](src/SIL.Motif.Help/Content/en/guide/when-something-goes-wrong.md). The [release notes](docs/release-notes/) describe each build.

## Work with an AI consultant

Motif ships a [plugin](plugin/) for Claude. It gives an assistant the grammar skills, and it reaches Motif through the same command catalog as the command line. For a new grammar, begin with the [starter morphology interview](plugin/skills/linguistic-consultant/references/starter-morphology-interview.md). Then read [working with an AI consultant](src/SIL.Motif.Help/Content/en/guide/learn/working-with-an-ai-consultant.md) and the [agent guide](src/SIL.Motif.Help/Content/en/guide/agents/start-here.md).

An assistant connected through MCP can read evidence, draft Proposals and run Trials. It cannot Apply: Apply is a human-only command and is not an MCP tool. The one exception is Autonomous mode. A developer starts it on the command line with `MOTIF_AUTONOMOUS=1` or `--autonomous`, and there an AI may Apply only when the project's Gate is green (the project must declare a gate in `<project>.motif.toml`; without one, Apply refuses with `apply.gate-undeclared`), with a message, and never with `--force`.

## The command line

The `motif` command line is mature. These examples use made-up forms and are illustrations, not captured output.

```text
motif query words --in corpus:words.tsv --where 'form ~ ".*ing$"' --group parse.state --at file:Testlang.fwdata
  parse.state   types   tokens
  parsed          212     4,310
  none             38       402
```

```text
motif explain --word kibakek --project Testlang.fwdata --expect kib,ak,ek
  candidate kib,ak,ek: rejected at position 1
  kind: environment, object: allomorph ak (grammar.xml id a12)
```

The CLI, the window and the MCP tools are one command catalog ([ADR 0018](docs/adr/0018-one-command-catalog-behind-the-cli-window-and-mcp.md)), and assistants reach it through one agent API ([ADR 0009](docs/adr/0009-assistants-reach-motif-through-one-agent-api.md)). The [CLI API](docs/cli-api.md) lists the commands, and `motif help` is the reference. Every call is logged locally in the [call log](docs/call-log.md).

## What is shipped and what is changing

| Stage | What |
| --- | --- |
| Now | The command line and MCP tools, the plugin, corpus queries and Guide query blocks, Trials of a Proposal's Affected Set, `motif explain`, store backup and upgrade, and the window with its five main pages. |
| Being redone | The window, so the Grammar Guide is its centre and the advanced tools sit under Diagnostics ([ADR 0001](docs/adr/0001-people-work-through-five-things-diagnostics-are-behind-a-switch.md)). |
| Planned | LcmCrdt storage and a Paratext 10 app ([ADR 0026](docs/adr/0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md), [ADR 0025](docs/adr/0025-motif-bible-is-an-expanded-interlinearizer-on-fw-lite.md)). Neither is built. |

## Under the hood

Motif runs [PanGloss](https://github.com/sillsdev/PanGloss), a parser for FieldWorks grammars. PanGloss parses about 50 times as many words per second as HermitCrab 2025 on one core, and about 85 times its best measured multi-core run (Tamil, November 2026). On Cebuano, the HermitCrab builds that load the grammar could not finish a 50-word sample. See the [PanGloss benchmark of 30 November 2026](https://github.com/sillsdev/PanGloss/blob/main/docs/benchmarks/2026-11-30-hc2025-multicore.md). Motif reads your FieldWorks project and writes to it only when you Apply. Its own work (Proposals, Trials, the Guide's queries, the call log) lives in a record store beside the project.

## Documentation

The [Help](src/SIL.Motif.Help/Content/en/guide/what-is-motif.md) explains the window and the command line. The [documentation map](docs/README.md) sorts everything else by reader. The [pitch](docs/pitch/README.md) makes the case for the whole effort, and the [ADRs](docs/adr/README.md) record the decisions in force.

## Contribute

Install the .NET 10 SDK and use the repository gates:

```powershell
./build.ps1
./test.ps1       # a small set picked from your diff by name; CI runs the full suite (-All), the merge gate
```

[AGENTS.md](AGENTS.md) covers build prerequisites, testing and contribution rules; [CONTEXT.md](CONTEXT.md) is the binding glossary. Find contracts and references in the [documentation map](docs/README.md), development practice in [development workflow](docs/development-workflow.md), settings in [configuration](docs/configuration.md), and decisions in the [ADR index](docs/adr/README.md). English Help in [Content/en](src/SIL.Motif.Help/Content/en/) is the translation source; translations arrive through Crowdin. The [site](site/) builds from that Help.

## Licence

Motif software is MIT-licensed. Do not commit grammar or FieldWorks project data, including synthetic payloads; [ADR 0002](docs/adr/0002-grammar-data-never-belongs-in-motif.md) states the rule and the named third-party document exception. External evaluation data has [its own terms](https://github.com/sillsdev/motif-test-grammars/blob/v0.3.0/evals/DATA-LICENSES.md).

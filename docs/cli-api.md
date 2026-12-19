# CLI and command API

This page is a current orientation to Motif's command surface, not a second command specification. Older CLI-only, `net48`/`netstandard2.0`, and `--store` descriptions are superseded; the [current architecture overview](architecture.md) describes today's front ends, process coordination and targets.

## Shared command source

The command catalog in `SIL.Motif.Commands` lists typed requests, responses, handlers, CLI invocation names, and usage lines. The MCP server, the CLI, and the Worker all read the same catalog. See [`CommandCatalog`](../src/SIL.Motif.Commands/Catalog/CommandCatalog.cs) and [`CommandDescriptor`](../src/SIL.Motif.Commands/Catalog/CommandDescriptor.cs) for that source inventory.

Use the built-in Help output for the current command reference:

```text
motif help
motif help <command> --full
motif help --all --json
```

The shared user-facing Guides, including agent Guides, are authored under [`src/SIL.Motif.Help/Content/en/guide/`](../src/SIL.Motif.Help/Content/en/guide/). For current agent guidance, see [Start here](../src/SIL.Motif.Help/Content/en/guide/agents/start-here.md), [Output and exit codes](../src/SIL.Motif.Help/Content/en/guide/agents/output-and-exit-codes.md), and [Work with jobs](../src/SIL.Motif.Help/Content/en/guide/agents/work-with-jobs.md). Command and glossary Help is authored under `src/SIL.Motif.Help/Content/en/` and embedded by `SIL.Motif.Help` with logical resource names beginning `help/`.

Two entry points are not catalogued commands. `motif mcp [--profile <file | shipped name>]` serves the tools to an AI assistant over standard input and output. `motif help mcp --full` explains the MCP server. `motif help` lists Autonomous and Developer verbs with their enablement instructions even while those modes are off; `motif help autonomous` explains the Autonomous audience. Autonomous commands require `MOTIF_AUTONOMOUS=1` or the global `--autonomous` flag (the same switch that makes Apply an Autonomous-mode Apply), and are not MCP tools; an Autonomous verb becomes a tool by moving to Released (`guide list`, `guide check` and `guide decide` did). Developer commands require `MOTIF_DEVELOPER_COMMANDS=1`, which refusals name directly.

`baseline capture --project <fwdata> [--no-background] [--json]` publishes a Baseline from the saved `.fwdata`. By default it queues a Source index refresh and a Parsimony Baseline bundle job and wakes the job runner, so those jobs commit after the command returns. `--no-background` (MCP `no_background`) is the foreground-only mode for workflows admitted under a lock that ends with the command: it queues no job and starts no runner, and builds the Source index in the foreground before returning (Apply builds it once its lease is released), so the index is ready when the command ends. If that build fails the command still succeeds, names the failure (`sourceIndexNote` on capture, the result note on Apply), queues no retry and leaves the index pending (visible in status reads) until a later `baseline capture` or Apply without the switch refreshes it (a runner start does not). `assess`, `dry-run`, `trial` and `apply` take the same switch (MCP `no_background` on `motif_assess`, `motif_dry_run`, `motif_trial`): a Baseline recapture they need runs inline, no Source index or Parsimony job is queued, Apply wakes no runner, and `dry-run` and `trial` require `--wait`. The switch takes no value; `--no-background=false` is refused.

Apply records its receipt before its follow-up stages (Source index queueing, Progress publication, Assessment promotion and cleanup). A stage that meets a locked store waits and retries three times (about 2.6 s of waiting between attempts, on top of the 15 s busy timeout each attempt already allows); one that still fails never turns the Apply into a failure: the result note says the apply succeeded, names the stage, and says what was left undone, and for Source index and Progress names the verb that finishes it (`baseline capture`).

Draft authoring commands, including `label` and `comment`, are Released and assistant-eligible. The Released Apply commands `apply --proposal <id>` and `apply --all-pending` are human-only and unavailable as agent tools, as are `store restore`, `delete --proposal` and the approval verbs; `discard-draft`, `discard-empty-drafts`, `defer`, `undefer` and `supersede` are agent tools that act only on a Draft or Proposal the caller created. `apply --proposal` has an optional `--force` switch that applies the Dry Run bound by `dryrun` and skips Readiness reasons only; it does not bypass project fit checks, and Autonomous mode refuses it.

`store artifacts --root <worker-root> --stores <stores.json> --json` is a CLI-only Developer command for a read-only inventory of `assessment-runs`, `assessment-sources`, and `baselines`. The manifest has `schemaVersion: 1`, a `referenceDomainComplete` declaration, and an explicit `stores` array; each entry names one database path, its project path, and its FieldWorks identity. List every store that may refer to the named worker root before declaring the domain complete. The command does not discover stores from `KnownProjects`, accept globs, start a Worker or parser, or expose an App or MCP route.

For each listed store, inventory acquires the existing `.use.lock` without creating it, copies the database and any existing WAL/SHM sidecars to private scratch, and validates only that snapshot. Hard-linked database, sidecar, or generated-artifact paths are refused; when platform file identity cannot be proved, affected records remain `Unknown`. Assessment BaselineTokens resolve only through exact recorded Baseline tokens; malformed or unmatched tokens leave the Baseline family uncertain. A missing or busy lock, unsupported store, malformed reference shape, or incomplete declared domain leaves affected files `Unknown`. The response reports exact paths, logical bytes, owners, retaining records and reason codes without linguistic payload. `referenceDomainComplete` reports whether the named stores and supported references were understood; `inventoryComplete` reports whether the bounded path walk finished. The total `logicalBytes` is omitted when the reference domain is incomplete or when a link, changing path, or scan limit prevents a complete walk. This inventory-only slice reports no `Eligible` files and has no apply command; it does not authorize deletion.

Example manifest:

```json
{
  "schemaVersion": 1,
  "referenceDomainComplete": true,
  "stores": [
    {
      "databasePath": "/data/project.motif.db",
      "projectPath": "/data/project.fwdata",
      "projectIdentity": "fieldworks-project-identity"
    }
  ]
}
```

## Process and data boundary

Scripts and external integrations call the `motif` executable and read its JSON responses. Those response shapes are defined in `SIL.Motif.Contract`, which has no LibLCM reference; the repository targets `net10.0` only. Non-.NET integrations can read the JSON contract without loading a Motif assembly. The current response types are in [`SIL.Motif.Contract.Responses`](../src/SIL.Motif.Contract/Responses/), and the shared failure envelope and exit-code mapping are defined by [`FailureEnvelope`](../src/SIL.Motif.Contract/Responses/FailureEnvelope.cs).

Under `--json` a call holds its standard output and standard error until it ends, so nothing streams while it runs. Every human line the call raised (a wait, a progress line, a warning, an `error:` explanation, a store upgrade) joins the one JSON object it writes as `notices`, a list of `{kind, text}` with `kind` one of `progress`, `wait`, `warning`, `error`, `info` or `upgrade`; the text carries no `warning:` or `error:` prefix, `kind` says it. A failure carries `notices` in its envelope on standard error, and standard error holds nothing else. When the answer is not one JSON object (an array, id lines, nothing), the notices are appended to the project's `.motif.log`, or to `machine.motif.log` under the runner root when no project is named. An MCP tool result carries the same list as `notices` in its structured content.

The `motif` executable is a framework-dependent apphost, so it finds .NET only through `DOTNET_ROOT`, `/etc/dotnet/install_location_x64` or `/usr/share/dotnet`. A unit started by `systemd-run` inherits none of your shell's environment. Without a runtime the apphost prints `You must install .NET to run this application` with a `DOTNET_ROOT = <not set>` line and exits 131. That text goes to stderr, which `systemd-run` sends to the journal unless you pass `--pipe` (or `--wait --collect` and read `journalctl --user -u <unit>`). Pass the root in:

```bash
systemd-run --user --wait --pipe -E DOTNET_ROOT=$HOME/.dotnet -- /path/to/motif --version
```

An exit code of 131 with that text means the apphost found no runtime; no Motif code has run.

Each `show --json` operation includes `placement` and `storageIdOverride`. An unspecified field is explicitly null. A placement object names the preceding neighbor with `after`, the following neighbor with `before`, or both. Clients comparing authored intent can detect incomplete older records by checking for both top-level fields before comparing them.

Detailed `assess --json` readings carry a `signature` whose `morphemes` array is in parser order. Each morpheme identifies its entry, allomorph, MSA, and applicable inflection type. A resolved sense carries its ID. A parser result that could mean several senses sharing one MSA lists the candidates with `senseStatus: "ambiguous"`. A stored FieldWorks analysis uses its selected sense when available. Feature values name their authored role, full path, and symbolic value IDs. An empty `featureValues` array means the supported feature structures were read and had no values. A null Reading signature means canonical identity is unavailable, for example when a source reference cannot be resolved or a feature structure cannot be represented. The parser's reading positions are in `sourceIndex`, and repeated readings are retained.

New Assessment records freeze this identity from the measured source. Trial `Assessments` persist as `BaseAssessmentId` delta-overlays with content-hashed word payloads and ordered parser analyses when available, while `ReviewReports` store only material cases sparsely without per-report `*.review-readings/` or `*.trial-exports/` sidecars.

Trial review preserves observed Readings in order, including repeated Readings. A Reading with unavailable canonical identity has `identityState: "unavailable"`, `identityDigest: null`, and `signature: null`. If either side contains such a Reading, the canonical comparison stays unknown and the case remains visible under the `review` filter.

FieldWorks integration follows the save-boundary contract: release the project, call `motif apply --all-pending`, inspect the documented response, then reload when required. See the [compatibility target and integration contract](../AGENTS.md#compatibility-targets) rather than relying on older in-process `net48` plans.

## Normative references

- [Current architecture](architecture.md) — actual project-reference graph and ownership boundaries.
- [Semantic change contract](proposal-contract.md) — portable Proposal input and semantic rules.
- [Proposal lifecycle](proposal-lifecycle.md) — workflow and state transitions.
- [Shared Help and agent Guides](../src/SIL.Motif.Help/Content/en/guide/) — product explanations for CLI and MCP readers.

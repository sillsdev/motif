# Documentation map

Find your reader below.

## Testers

Start with [Motif's Help](../src/SIL.Motif.Help/Content/en/guide/what-is-motif.md), shared by the command line, window and documentation site. To harvest evidence from your texts, read [corpus queries](corpus-queries.md); [getting text into Motif](corpus-ingestion.md) explains where a corpus comes from. [Parser help](parser-help/README.md) explains diagnosis and FieldWorks modelling, and the [release notes](release-notes/) describe each build.

## Consultants and agents

The [plugin](../plugin/) guides connected assistants. The [agent guide](../src/SIL.Motif.Help/Content/en/guide/agents/start-here.md) covers [output and exit codes](../src/SIL.Motif.Help/Content/en/guide/agents/output-and-exit-codes.md) and [jobs](../src/SIL.Motif.Help/Content/en/guide/agents/work-with-jobs.md). The [CLI API](cli-api.md) and the [call log](call-log.md), which records every CLI and MCP call, describe the command surface. The [format documents](handoff/) describe the trace and grammar-health files.

## Developers

- Architecture and API: [architecture](architecture.md), [CLI API](cli-api.md), [generic record store](record-store.md), [model surface](api-surface-layer1.md), [affix processes](affix-process-contract.md), [sound authoring](sound-system-authoring.md), [parser surface](api-surface-hc.md), [custom fields](custom-fields.md), [writing systems](writing-system-display-contract.md).
- Proposal and Apply: [Proposal contract](proposal-contract.md), [lifecycle](proposal-lifecycle.md), [conflicts and rebase](conflicts-and-rebase.md), [applied log](applied-log.md), [review report](review-report-contract.md), [allomorph retirement](allomorph-retirement-contract.md), [human judgment](human-judgment-contract.md).
- Parser and grammar: [grammar map](hc-grammar-map.md), [feature coverage](feature-coverage.md), [Parsimony evidence](parsimony-evidence-contract.md), [Try a Word acceptance](try-a-word-acceptance.md), [corpus ingestion](corpus-ingestion.md), [corpus queries](corpus-queries.md).
- Testing and release: [changed-file tests](testing-changed-files.md), [slow tests](testing-slow-run.md), [agent plugin release smoke](agent-plugin-release-smoke.md), [release notes](release-notes/), [configuration](configuration.md), [development workflow](development-workflow.md).
- Window and media: [media boundary](media-boundary-spec.md) and the [window decisions](adr/0028-the-window-is-one-workspace-of-pages-on-a-fixed-grid.md).
- [UX](ux/) decisions, deviations and the FieldWorks token map; [research](research/) notes such as [invalid Trial shapes](research/trial-invalid-shape.md); and [media](media/) assets.

## Decision-makers

The [pitch](pitch/README.md) makes the case for the whole HermitCrab, PanGloss and Motif effort. [ADRs](adr/README.md) hold the decisions in force, and the crosswalk there maps historical numbers to current decisions. [References](references/README.md) combines cited sources and condensed engineering findings in one folder; the prepared Oracle pins those records.

## Stable paths

The `handoff/`, `release-notes/` and `references/` paths are stable integration, release and Oracle paths. Update their consumers when a change is unavoidable.

## Where new material goes

- Change a decision in its existing ADR; git keeps its history. Reserve a new number for a new topic, and do not create supersession chains.
- Track open work in a GitHub issue, not a repository plan or register.
- Put a reusable finding in a condensed file under `references/` with its source and limits.
- Never commit grammar or FieldWorks project data; [ADR 0002](adr/0002-grammar-data-never-belongs-in-motif.md) gives the rule and named exception.

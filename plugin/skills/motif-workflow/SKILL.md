---
name: motif-workflow
description: For grammar-building work, load the `grammar` skill first. Use Motif to inspect a Known project, draft and measure a Proposal, revise it, and Finalize it for a person to Apply (or, in an Autonomous lane with `MOTIF_AUTONOMOUS=1` / `--autonomous`, Apply under a declared `[gate]`). Use for any change to a FieldWorks project; never edit the project another way.
---

# Motif workflow

Use Motif for every project change. A Proposal belongs to one project. In the default Consultant path,
the person owns project persistence and decides whether to Apply after reviewing a Finalized Proposal
in Motif. In an Autonomous lane (`MOTIF_AUTONOMOUS=1` or `--autonomous`), follow [Autonomous](#autonomous)
to run through `apply --autonomous` under a declared `[gate]`. Never edit FieldWorks, SQL, XML or project
files another way.

Use Motif through the MCP tools; for the command line, see Help page `agents/start-here`.

Name the CLI verb first; `motif help <verb>` gives its syntax and `--full` its examples. The MCP tool beside
it is marked **default** (in the default profile) or **full** (reached only with `--profile full`).
Every command takes `--project <p>.fwdata`; there is no current project.

## The path

1. **Find the project.** `motif open <p>.fwdata` (confirms the path and upgrades an older Motif store; ask the person before `--delete-saved-results`), then `motif overview --project <p>.fwdata`.
   [references/find-project.md](references/find-project.md)
2. **Draft.** `motif new --draft <name>`, one `compose-*` verb per change, `motif proposal rationale`.
   [references/draft.md](references/draft.md)
3. **Trial and gate.** `motif dry-run`, `motif trial`, then `motif proposal trial` to read it.
   [references/trial-and-gate.md](references/trial-and-gate.md)
4. **Revise.** `motif remove-operations`, the replacement `compose-*`, then Dry Run and Trial again.
   [references/revise.md](references/revise.md)
5. **Hand to the person.** Set the Black record (`motif proposal black <id> --rung <n> --section <s> --tried <rung>:<why>`, or `--not-applicable <category> --reason <text>`), then `motif finalize --draft <name>`. Never run `motif apply --proposal` yourself in the Consultant path.
   [references/apply.md](references/apply.md)

## Autonomous

Use this entry point when the caller role is an Autonomous lane (`MOTIF_AUTONOMOUS=1` or global
`--autonomous`). It is CLI-only and enforces agent rules: no `--force`, no staging or applying a
person's approvals, mandatory `--guide <section-id>` citations on grammar changes, and mandatory
`--message` on Apply.

1. **Discovery.** `motif help --all --json`, `motif find-composer`, exact canonical IDs (`motif id convert`), and cursor pagination (`--limit` / `--cursor`, following `nextCursor` until absent, or `--out`).
2. **Compose.** `motif new --draft <name>`, `compose-*` or `compose-batch --guide <section-id>` (run `--validate` first), `motif proposal rationale`, and `motif proposal black`.
3. **Revision-bound gate.** Confirm `[gate] word-sets` in `<project>.motif.toml` (`motif config show --json`), then run `motif grammar check --json` and `motif dry-run`.
4. **Reviewed live Trial.** Run `motif trial`, read `motif proposal trial` (or `--out trial.jsonl`), diagnose with `motif query readings` and `motif explain`, and record any intended declarations on the Trial via `--refresh-report`.
5. **Apply (`--autonomous`).** Once the newest Trial's gate is `green`, run `motif apply --proposal <id> --project <p>.fwdata --autonomous --message "<summary>"`.
6. **Live reconciliation.** Check `motif status`, `motif proposals --applied` / `motif show`, recapture Baseline only after an external save or reconciliation alert, and inspect `motif grammar progress --since <proposalId>`.

Full loop, parsing-expert diagnosis pointers, and synthetic grammar-trap checks:
[references/autonomous.md](references/autonomous.md).

## Rules

- Use ids Motif returned (`motif id convert <id>` turns a guid into a canonical id and back). Never infer
  identity from a similar name, form or gloss.
- Check `motif proposals` before drafting; do not add the same slot to two operations in one Proposal.
- State the linguistic change and the evidence it should satisfy before creating a Draft.
- For a new grammar, use the `motif:linguistic-consultant` skill for its starter morphology interview.
- Before lexical Proposals, run the three parallel-corpus stages in `grammar-discovery-loop` (collect with licence checks, review and mark `use` / `reference-only` / `reject`, and use aligned translations on reader/audit sheets; statistics suggest, never decide).
- The same change in two projects is two Proposals: draft, Dry Run, Trial and Finalize each on its own, and
  name the related project in each Rationale.
- A refusal ends with the next call. Run it; do not stage a nearby composer.

## When the tools are missing

If no `motif_*` tools appear, check the MCP connection status. If the server failed to start, read its launch log.
If the client never lists a Motif server, the person must add `motif mcp` to its MCP configuration (the Connect an
assistant Help page has the steps) and restart it. The CLI
works without the MCP server (see Help page `agents/start-here` before using it).

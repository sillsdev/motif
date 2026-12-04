# Permissions

Every command has one `AgentClass` (`src/SIL.Motif.Commands/Catalog/CommandDescriptor.cs`), chosen by what its
effect is, not by who usually runs it. **Who is calling** ([ADR 0009](../../../../docs/adr/0009-assistants-reach-motif-through-one-agent-api.md) D1,
2026-12-04): an agent is MCP, `MOTIF_AUTONOMOUS`, or `--autonomous`; the CLI by default is a person. `MOTIF_AGENT` and
`MOTIF_LANE` grant or withhold no permission. Claude Desktop is registered as MCP only; Claude Code uses MCP and asks the person
before using the CLI (`guide:agents/start-here`).

There are two buckets:

- **Agent:** `Read`, `Draft` and `Evaluate`. They change only Motif's own store or read evidence; nothing
  reaches the FieldWorks project. They are eligible for MCP (`CommandSurfacePolicy.IsAgentEligible`).
- **Person:** `HumanOnly`. Approvals, Apply, store restore, deleting a Proposal and gate policy. Never registered
  as an MCP tool under any profile. `HumanOnlyListTests` pins the exact list (accept-new-set, apply, delete,
  parsimony negative confirm and retract, the pending-change verbs, remove-analysis, source approve, store
  restore). Adding a verb to it is the owner's decision.

An agent that writes through a compose call must not stage a person's approval by any route. A new write path
shows in the PR that the agent check covers it, with a test per route:

1. a typed verb;
2. `compose-batch`;
3. record import (a field such as `approvals` imported from a record).

What main does: the typed approval verbs are `HumanOnly`, so MCP never registers them. A compose batch and a record
import reach `ComposeStepsIntoDraft` (`src/SIL.Motif.Commands/ProposalCommands.Batch.cs`, `ProposalCommands.RecordImport.cs`)
without telling it the caller is an agent, so they can stage an approval that the typed verb refuses. Open PR #1182
(`fix/agents-never-approve`) passes `agent: request.Autonomous` on those routes. Cite main and name #1182 until it lands,
then update this file in the same PR that lands the check.

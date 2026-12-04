# Permissions

Every command has one `AgentClass` (`src/SIL.Motif.Commands/Catalog/CommandDescriptor.cs`), chosen by what its
effect is, not by who usually runs it. There are two buckets:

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

How the routes are guarded (one check, by effect, in `ProposalCommands.AgentApprovalRefusal`, code `compose.approve-person-only`):

- An agent is MCP, `MOTIF_AUTONOMOUS`, or `--autonomous` (`CallerIdentity.IsAgent`). Typed verbs, `compose`, `compose-batch`,
  record import, `put-pending-change`, Duplicate, Reopen and Split all reach the check before anything is saved.
- It refuses by operation kind: `addRefEvaluations`, `removeRefEvaluations`, `scripture/source/approveOccurrence`,
  `scripture/source/clearOccurrence`, a `customField/*` write to `MotifApprovals` (name compared without case), and a
  person's `answer/record`. It never matches an item's Description.
- Every `HumanOnly` verb is also refused to an agent at the CLI, as `agent.human-only`, from the catalog (`ProposalCommands.AgentHumanOnlyRefusal`),
  so a new `HumanOnly` verb needs no extra guard. Apply is the one exception for now; the owner has yet to decide
  whether an agent may apply a person's staged approvals (#1223).

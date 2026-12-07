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

How the routes are guarded (one check, by effect, in `ProposalCommands.AgentApprovalRefusal`, code `compose.approve-person-only`):

- An agent is MCP, `MOTIF_AUTONOMOUS`, or `--autonomous` (`CallerIdentity.IsAgent`). Typed verbs, `compose`, `compose-batch`,
  record import, `put-pending-change`, Duplicate, Reopen and Split all reach the check before anything is saved.
- It refuses by operation kind: `addRefEvaluations`, `removeRefEvaluations`, `scripture/source/approveOccurrence`,
  `scripture/source/clearOccurrence`, a `customField/*` write to `MotifApprovals` (name compared without case), and a
  person's `answer/record`. It never matches an item's Description. It also refuses `analysis/wfiWordform/setSpellingStatus` and
  `.../clearSpellingStatus` under its own code, `compose.spelling-person-only` (#1185): an agent never sets or clears a spelling status.
- Every `HumanOnly` verb is also refused to an agent at the CLI, as `agent.human-only`, from the catalog (`ProposalCommands.AgentHumanOnlyRefusal`),
  so a new `HumanOnly` verb needs no extra guard. Apply is the one named exception: an agent may run it, because a lane
  applies its own gated Proposals (`MOTIF_AUTONOMOUS` or `--autonomous`, with a gate and a `--message`).
- **An agent's Apply refuses a person's staged approvals** (owner, #1223 item 1, 2026-12-05). Apply
  (`apply --proposal` and `apply --all-pending`) refuses an agent a Proposal, or the pending changes, holding any operation of the kinds
  above (`ProposalCommands.AgentApplyPersonApprovalsRefusal`, code `apply.person-approvals-need-person`, before the Trial or gate
  is read). No agent can stage such an operation, so one in a Proposal is a person's, staged and not yet applied; the refusal names
  the Proposal and the kinds and says a person runs `motif apply --proposal <id>`. A Proposal without them, such as a lane's own,
  applies to an agent as before; a person at the CLI is never refused.
- **An agent's grammar change cites the Guide** (owner, #1310, 2026-12-05). Every staging route an agent can reach (typed composers, `compose`,
  `compose-batch`, `import`, `add-set-gloss`, `add-delete-lexeme-form`, `promote-gloss`) refuses an agent that cites no resolving
  Grammar Guide section, as `guide.cite-required` (`ProposalCommands.ResolveGuideCitation`). A new staging verb must call it, or
  `ProposalCommands.CitesGuideSections` and the MCP `guide` argument will not cover it. Agent Apply refuses an uncited agent operation
  (`apply.agent-changes-uncited`).

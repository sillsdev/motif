# Finalize and hand over

1. `motif proposal black <id> --project <p>.fwdata ...` sets the Black record finalize requires, then `motif finalize --project <p>.fwdata --draft <name>` only when the Draft is ready for a person to review.
   It needs a label and a Rationale; refused without one: `motif proposal rationale <proposalId> --project
   <p>.fwdata --file rationale.md`, then finalize again. MCP `motif_finalize_proposal` (default).
2. Tell the person the Proposal label and summarise its Dry Run and Trial evidence.
3. Never Apply. The person reviews and Applies in Motif if they choose. Do not run `motif apply --proposal`, `--force` or
   `--autonomous` on their behalf.
4. A Proposal the person declines stays declined; `motif request ask-again` is theirs to use.
5. Several projects: Finalize each project's Proposal on its own.

# Revise

1. Evidence not acceptable: read the operation's id (`motif show <proposalId> --project <p>.fwdata`) and remove
   it: `motif remove-operations --project <p>.fwdata --draft <name> <operationId>`. MCP
   `motif_remove_operations` (default). Remove before adding the replacement; do not stack a second operation on
   the same slot.
2. Add the replacement with the same `compose-*` verb ([draft.md](draft.md)).
3. Repeat Dry Run, Trial and the report review ([trial-and-gate.md](trial-and-gate.md)).
4. A word that lost a Reading: `motif explain --word <word> --project <p>.fwdata --at <proposalId> --vs baseline`.
5. Update the Rationale (`motif proposal rationale <proposalId> --project <p>.fwdata`) so it matches the revised Proposal.

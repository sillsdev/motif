# Remove Draft operations

Removes explicit operations from a Draft while respecting declared dependencies. Revise and measure the content again before Finalize. Nothing touches the live project until Apply.

The pending changes hold a person's edits and an agent's. An agent removes from them only operations an agent staged: a removal that would take out any other, whether named or forced along as a dependent, is refused with `agent.human-only` and removes nothing. An operation with no recorded author counts as a person's unless the project sets `may-remove-unknown-author = true` under `[agents]` (see [remove-pending-change](cmd:remove-pending-change)); the success then names the ids in `removedUnknownAuthorOperationIds`, and the Proposal's Conversation gets a Motif-written note. A person's edit made over an agent's operation, including one that only takes a member back out, keeps that operation the person's.

For the same reason an agent's `compose` or `set-gloss` into the pending changes is refused with `agent.human-only` when it would undo or overwrite a person's pending edit, or one with no recorded author, even by rewriting text that keeps theirs. Adding an edit beside it, or stating the same value again, is allowed. A person's pending order counts as stated again only by the same moves of that list, so any other order, or a further move in it, is refused.

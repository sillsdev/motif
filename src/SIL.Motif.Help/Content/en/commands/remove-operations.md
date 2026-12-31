# Remove Draft operations

Removes explicit operations from a Draft while respecting declared dependencies. Revise and measure the content again before Finalize. Nothing touches the live project until Apply.

The pending changes hold a person's edits and an agent's. An agent removes from them only operations an agent staged: a removal that would take out any other, whether named or forced along as a dependent, is refused with `agent.human-only` and removes nothing. An operation with no recorded author counts as a person's, and so does an agent's edit made over a person's pending one.

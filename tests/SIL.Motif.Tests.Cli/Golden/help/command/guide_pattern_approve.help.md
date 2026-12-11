# Approve an ambiguity pattern

`guide pattern approve --project <fwdata> <pattern-id> [--draft <name>]` stages one `approved: <by> <time>` line in the pattern's block and moves the block to version 3. The pattern is then in the person tier: `query guide --select id,+patterns` shows `tier: approved`, with who and when in `approved`.

- Only a person approves. The command is never an agent tool, and an agent that runs it with `--autonomous` is refused (`compose.approve-person-only`). An agent proposes with `guide pattern add`, citing a Guide section.
- A pattern counts for the gate and the statistics once it is applied, whoever stated it (an "I don't care" signal). Approval records that a person looked; it never changes what the pattern excuses.
- Only a readable, current pattern that is not retired and not yet approved is approved (`guide-pattern.invalid` otherwise). A stale pattern is reaffirmed first.
- The pattern id comes from `query guide --select id,+patterns` (`guide-pattern.not-found`).

```text
motif guide pattern approve <pattern-id> --project Koro.fwdata
```

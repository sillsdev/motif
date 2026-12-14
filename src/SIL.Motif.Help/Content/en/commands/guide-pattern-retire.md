# Retire an ambiguity pattern

`guide pattern retire --project <fwdata> <pattern-id> [--draft <name>]` stages one `retired: <by> <time>` line in the pattern's block. A retired pattern is kept, reads `retired` in `query guide` and counts for nothing. Nothing is deleted, so Send/Receive merges the mark with every other edit; two clones that each retire it both add a line and the first is kept.

- A pattern's forms never change: an exact set means a changed set is a different pattern. To change what a pattern covers, stage a new one with `guide pattern add`, then retire the old one. A pattern that only went `stale` and still holds is reaffirmed instead (`guide reaffirm`).
- An agent retires only a pattern whose recorded `by` is its own creator, never a `person` pattern or one it cannot read (`guide-pattern.not-yours`). A person may retire any. Both are attribution, not proof of identity. Once a person has approved a pattern (`guide pattern approve`), only a person retires it, whoever wrote it; an agent is refused with `guide-pattern.approved-person-only`, when it stages the retirement and when it applies a Proposal holding one.
- The pattern's section is the call's citation; an agent's call needs that section to exist (`guide.cite-required`).
- The pattern id comes from `query guide --select id,+patterns` (`guide-pattern.not-found`); a pattern that is already retired is refused as `guide-pattern.invalid`.

```text
motif guide pattern retire <pattern-id> --project Koro.fwdata
```

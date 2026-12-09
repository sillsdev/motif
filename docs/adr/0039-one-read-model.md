# 0039. One read model

**Status:** Accepted, 2026-12-02.

## Context

Motif had 26 read paths with 257 flags on the CLI and 23 read tools with 190 arguments on MCP, many of them hand-written
twins of each other. Lanes looked up help 3,616 times in five days and 15% of `lexicon find` calls were user errors.
Issue #1004 holds the inventory, the call counts and the full old-to-new mapping; this ADR records the decision.

## Decisions

### D1. Three reads

Every set read is `motif query <subject>` (MCP `motif_query`). Every parser diagnostic for one word or one morpheme is
`motif explain` (MCP `motif_explain`). `motif proposal trial` (MCP `motif_trial` today; S6 decides the final MCP shape) is the single Trial report.
No other read verb remains.

### D2. Subjects are LibLCM objects

The subjects are `words`, `readings`, `entries`, `forms`, `msas`, `senses`, `objects`, `uses`, one row per
LibLCM object ([ADR 0037](0037-fieldworks-already-has-the-answer.md)). `uses` is `ReferringObjects`; `by = parser|human`
is FieldWorks' agent evaluation. Base-and-affix pairs are not a subject: `query words --pair suffix|prefix` reads them
from the same word source (#1398).

### D3. One grammar state

`--at` takes `baseline`, `<proposalId>`, `draft:<name>`, `trial:<jobId>`, `file:<fwdata>` or `retire:<ids>`; `--vs`
adds a second side. A Proposal with no current Trial copy is read from a scratch build, and the answer says `scratch`.

### D4. One size budget

Every read answers in at most 8 KB on both surfaces. Counts and totals are never cut. Rows past the budget come back
through `--cursor`, or all at once with `--out <file>`, which returns a receipt (path, rows, sha256).
A page always keeps its first row whole, so one word with very many analyses (`query words ... +analyses`) can exceed 8 KB; `--out` returns it complete.

### D5. No aliases

A retired name is deleted in its own slice: no alias, shim or deprecation note
([ADR 0009](0009-assistants-reach-motif-through-one-agent-api.md)). Each slice lands with the rig update.

### D6. A mixed fleet fails loudly

Lanes switch builds at different times, so an old and a new binary must never misread each other.

- A flag whose meaning changes gets a new name, unless both the old and the new binary refuse the other meaning's values.
- Removed names are detectable: CLI verbs through `motif help --all --json` `.entries`, MCP tools through `tools/list`,
  and the build through `motif --version` (source SHA).
- Each slice's LAND gives "removed since <sha>" and a map from old to new names.
- S6 lands in lockstep with the rig.

## Slices

| Slice | What goes |
|---|---|
| S1 | MCP twins `motif_lexicon`, `motif_grammar`, `motif_query_values`, `motif_difference`; `motif_try_word` becomes `motif_trace`, `motif_explain_parse` becomes `motif_parse`; `grammar read` gains `phonological_feature`, `stratum` and `morph_type` |
| S2 | One grammar state; the hypothesis scorers leave `query` |
| S3 | `query` gains the lexicon and grammar subjects; `lexicon find`, `grammar read`, `lexical-entry`, `inventory`, `uses`, `inspect` go |
| S4 | Words and readings; `query corpus forms`, `query pairs` (now `query words --pair`), `group`, `word-context`, `analyses` go |
| S5 | `explain` replaces `trace`, `parse`, `why-not`, `forms explain`, `generate --batch`, `proposal why-lost` |
| S6 | Trial reads join `proposal trial`; after the rig gate design (#921) |

## Consequences

Lanes learn three reads. Every slice is net-negative in tools and arguments, and each ships its removed-names list with
the rig update.

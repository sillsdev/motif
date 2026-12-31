# ADR 0052 — Unified Trial Gate, Delta Check, Capped Evidence, and Motif-Owned Text Deletion Semantics

**Status:** Accepted, 2026-12-29 (owner-confirmed `/grill-with-docs` rulings); D1 completed 2026-12-31 (owner). Covers `#2357`, `#2470` step 5, `#2043` Cases 3 & 5, `#1904`, and `#2653`.

**These are decisions, not a description of today's Motif.** The code follows in slices. Until a slice lands, the older rules are what Motif does.

## Context

After [ADR 0051](0051-each-words-result-is-decided-once.md) established that each word's result is decided once, several edge cases remained open across the Trial report gate and Delta Check (`#2357`, `#2470` step 5), capped/stopped evidence rows (`#2043` Cases 3 & 5), and whether an agent may Apply deletion of a corpus Text Motif itself created (`#1904` / `#2653`).

## Decisions

### D1. Unified Report Gate and Delta Check

This amends [ADR 0021](0021-a-trial-review-report-has-three-levels-and-no-verdict.md) D16 and refines [ADR 0051](0051-each-words-result-is-decided-once.md) D1 to D6 with the owner-confirmed rulings from 2026-12-29:

- **Gold-word reading loss and Delta Check verdict:** Any reading lost from a gold word holds the Trial until declared, even when there is no gain and the lost reading was unapproved. Reading losses on other words stay advisory. The Delta Check loses its verdict once the gate has that hold; it keeps its list of changed readings.
- **Apply and Baseline rules:** A person's Apply uses the same word results and holds in gated projects, overridable with `--force` (recorded in the Receipt). `apply --all-pending` has no Trial, so the gate does not apply to it. Apply stops and changes nothing if it would remove an object the Dry Run did not list. A Trial without a usable Baseline stops with fix instructions.
- **Q1 — Parse identity:** Judge `LexiconBacked` parses only; unsigned parses count as `unmeasured`.
- **Q2 — Merge and sense-change mapping:** Look through `EntryMergeMap` and `PairSenseChanges` when comparing Before vs After readings.
- **Q3 — Unspellable forms:** A real word becoming unspellable counts as `lost`; a never-form failing the phoneme inventory counts as `InventoryRejected` (fine).
- **Q5 — Ambiguity Patterns:** Ambiguity Patterns excuse doubled readings everywhere; a new non-gold double still holds.
- **Q6 — Gold set and after-trial declarations:** "Gold" means frozen + approved words; after-trial `--expect-loss` works everywhere.
- **Q7 — Stopped gold words, stopped never-forms, and accepted negatives:** A stopped gold word or never-form counts as `lost`; an already-accepted negative gaining a reading is reported, not held. (This sharpens [ADR 0051](0051-each-words-result-is-decided-once.md) D3, which previously left stopped words under general unmeasured holds.)
- **Q8 — Stopped Before, finished After:** A gold word stopped Before and finished After stays green (not compared); `--expect-capped` works everywhere.
- **Q5 against Q7 (2026-12-31):** For an accepted never-form Q7 wins: another reading is reported, not held as a new double. A never-form that parses for the first time still holds.
- **Stopped on both sides (2026-12-31):** A word that is neither gold nor a never-form, and that hit a limit both Before and After, holds neither the Trial nor Apply. It is listed as "not compared": there is no known reading to lose.
- **Excusing a stopped gold word (2026-12-31):** `--expect-capped` excuses a work or memory limit. A time limit needs a declared loss, because it depends on how busy the machine is.
- **Q9 — Word identity key:** Key words by `(WritingSystemId, NormalizedWord)` with one consistent case rule.

### D2. Capped and stopped evidence

For `#2043` Cases 3 & 5:

- **Interrupted-batch capped rows (Case 3):** Preserve the real stop reason on interrupted-batch capped rows rather than losing it to a generic batch-interruption state.
- **Partial capped rows (Case 5):** Preserve the memory-limit fact on partial capped rows.
- **Excusal:** Flip `TrialGateEvidence.ExcusesIncomplete` to `true` for these rows so `--expect-capped` can excuse them once their stop reason or memory-limit fact is preserved.

### D3. Three-tier Text ownership and agent deletion

For `#1904` and `#2653`, Text deletion classifies every FieldWorks Text into one of three ownership tiers:

1. **Motif internal storage Texts** (for example, Decisions Texts, recognised by `MotifGenre.Holds` or `MotifGenre.Lost`): protected by `text.delete-motif-written`; never deleted via `texts/text/delete`.
2. **Motif-owned corpus Texts** (stamped with a durable `.fwdata` marker when Motif or an agent creates a corpus Text): an agent may Apply deletion if and only if the Text has zero human-approved words (and zero person `Work` in `TextDeletion.Of`) and is not in a saved Selection.
3. **Person / unmarked Texts** (FLEx-imported or person-added, or carrying no Motif ownership marker): fail-closed, person-only Apply (`apply.text-delete-needs-person`).

## Consequences

- Every surface (report, gate, Delta Check, Apply) agrees on one word result keyed by `(WritingSystemId, NormalizedWord)`, with Q7 turning stopped gold words and never-forms into `lost` while keeping already-accepted negatives gaining a reading reported rather than held.
- Preserving real stop reasons and memory-limit facts lets `--expect-capped` excuse legitimately budget-capped rows without blinding the gate to unmeasured failures.
- Agents can clean up Motif-created corpus Texts that carry no human work or Selection membership, while internal storage Texts remain undeletable and unmarked or person Texts remain fail-closed to human Apply.

---
name: parsimony-review
description: Use when interpreting a Motif Parsimony finding, checking its evidence and recipe, or staging a fix, keep, ask, or defer choice in a Draft Proposal.
---

# Review Motif Parsimony findings

A Parsimony finding is an advisory reason to review one part of a grammar. Keep the finding's
evidence, its limits, and the linguist's decision connected throughout the review. CLI: `motif parsimony`;
the tools below (`motif_run_parsimony_measure`, `motif_dispose_parsimony_finding`) are in the parsimony profile only.

## Read the evidence

1. Run the measure with `motif_run_parsimony_measure`, passing the selected `project`, and read the
   Report it returns. Confirm its Baseline, evidence artifacts, Assessment references, measure, and
   finding identity.
2. Read the recipe for the measure from `motif://parsimony/recipes/<measureId>`. The recipe names
   supported semantic actions, verification criteria, and known limits.
3. For parser findings, run the CLI `motif explain --word <word> --project <fwdata> --show paths` (no tool in the
   parsimony profile explains a word), and confirm that its search completed and its morph identities are available. An
   incomplete, missing, or unattributable case is not proof of an empty result.
4. Keep restrictiveness and parsimony as separate axes. Within the same evidence tier, consider
   restrictiveness before parsimony. Do not combine them into a score.

## Choose a route

- **Fix:** only use an update action named by the recipe and available as a typed semantic composer.
  Start a Draft with `motif_start_proposal`, stage the named operation, then run `motif_dry_run` and
  `motif_trial` when the recipe calls for them. Read the Trial summary and page through its report
  with `motif_proposal_trial`. Check every stated Approved reading, negative, control, and completeness
  condition. Keep the update and its `fix` ruling bound to the finding's evidence. A person
  decides whether to Apply.
- **Keep:** use when the evidence supports the current grammar, such as a productive extension or an
  intentional fallback. Record the specific reason and evidence; do not edit the grammar.
- **Ask:** state one answerable question that would distinguish the supported routes. Include the
  exact evidence and the relevant Approved readings; do not edit the grammar.
- **Defer:** use when attribution, identity, or an update capability is missing, or when a parser case
  stays incomplete after a rerun. Name the missing evidence or action and do not invent a substitute.

An incomplete parser case is missing evidence, not a decision. First rerun the same words with the CLI: `motif explain --word <word> --project <fwdata> --show steps` for one word, or
`motif assess <project> --words <file> --time-limit-ms <ms>` (or `--parser-work-limit <work|unbounded>`) for a longer per-word
limit, which `motif_assess` does not take; defer only if a case is still incomplete.

Stage a decision with `motif_dispose_parsimony_finding`. `ask` requires a question. Run `motif_dry_run` on the Draft
and `motif_trial` when the recipe requires parser checks. Finalize only when the Draft is ready for a
person to review. A pending ruling does not suppress a live finding; it takes effect after a
person Applies the Proposal and Motif later refreshes the project.

## Review near-identical phonological rules

In the late cleanup phase (after the major rules are live), run this named cleanup step. It is advisory and
never blocks (ADR 0022).

1. **List and group:** read all phonological rules with
   `motif_query(from: "objects", project: "<p>.fwdata", where: "class is phonological_rule", select: "+detail")`
   (default profile). Review every group of near-identical phonological rules whose input, output, or context
   differs in one segment or class.
2. **Replace simplest first:** try the simplest replacement first — (a) one rule over a natural class, then
   (b) phonological features, then (c) alpha variables.
3. **Trial and decide:** Trial each replacement. Keep the separate rules if a word loses a reading, a false
   reading appears, or parser work rises beyond the gate's limit, and record why.

Watch for these traps:

- **Listed classes change meaning once features exist:** once any phonological feature is defined, the rule-based
  parser reads a segment-listed natural class as the features its members share, so it can match more segments
  than listed (Black, *Conceptual Introduction to Morphological Parsing in FieldWorks*, section 6.3.2). Check
  every existing listed class, not only merged rules.
- **Characters without features:** give every phoneme features (including hyphens and other marks) or test words
  containing them, because a character with no features matches every feature class.
- **Rule order:** one simultaneous rule may not feed or bleed later rules as separate ordered rules did.
- **Alpha variables on the input:** check parser parity carefully.
- **Similar is not always the same process:** rules that look alike may differ in exclusions or inflection classes.

## Boundaries

- Do not use arbitrary SQL, raw property writes, or a generated LibLCM Mutation Plan as canonical
  input. Use the recipe's semantic composer.
- Do not Apply, even when the linguist says you need not ask again. Stage the Proposal and leave Apply
  to a person; the caller owns project persistence and lifecycle.
- Do not claim that a parser-incomplete case was rejected or that a single successful fixture proves
  whole-grammar equivalence.
- If the recipe lists no update action, explain that limitation and ask or defer. Do not promise an
  unsupported fix.
- If Motif tools are missing, tell the person to connect the Motif MCP server (`motif mcp`). Do not edit the
  project by another route.

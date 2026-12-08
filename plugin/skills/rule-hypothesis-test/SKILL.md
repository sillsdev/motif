---
name: rule-hypothesis-test
description: >-
  Test a grammar rule hypothesis against letter-swap controls on held-out books and return PASS, FAIL or
  UNDECIDED. Use before encoding any new rule, process, feature or tag, before any list of 5 or more
  same-shape objects, and when reviewing a package that claims a rule was tried.
---

# Rule hypothesis test

A rule earns its place when its predictions beat chance on words nobody built it from. Chance is measured: the
same prediction is rerun with other letters, and the rule must clear every one of them. This is step 4 of
`grammar-discovery-loop`. Counts come from `motif_query` with `from: "words"`; the ledger records the result.
Use Motif through the MCP tools; for the command line, see Help page `agents/start-here`.

## Known-language mode

With a reference grammar, replace letter-swap controls with three inputs: a **citation** (grammar, page,
statement), a **paradigm** the rule must generate, and **wrong-environment negatives** (check each against the
corpus first; a negative can be a real word). The paradigm plus other predicted forms total at least 20, or the
verdict is UNDECIDED at best. PASS means every cell is attested or cited, no negative is produced and the Trial
shows 0 attested losses. Record it as in Completion, with the citation in `command`.

## Inputs

- The hypothesis record (`grammar-discovery-loop/references/hypothesis-record.md`).
- **Held-out** and **discovery** word lists (`form<TAB>count`): whole NT books, mined or never read.
- The stems the rule applies to, and the suffixes or contexts it fires in.

## Steps

1. **Predict beyond the targets.** List the forms the rule generates for stems other than the ones that
   suggested it. Done when at least 20 exist, or the shortfall is recorded (UNDECIDED at best).
2. **Count hits for the rule and each control.** A hit is a predicted form attested in held-out and absent from
   discovery. Run the recipe in [references/count-hits.md](references/count-hits.md) once for the rule and once
   for each of 5 control letters (same class as the target, from the language's own letters). A rule that is
   not a one-letter change goes through the same count: 5 controls that change one thing each.
3. **Add the Trial.** On a rig copy: `motif_trial(project: "<p>.fwdata", proposal: "<proposalId>", words_file: "work.tsv")`, then
   `motif_proposal_trial(project: "<p>.fwdata", proposal_id: "<proposalId>")`. Done when attested losses, new
   readings on words that already parsed and work steps are reported; any attested loss is a FAIL until explained.
4. **Read the margin** with [references/reading-results.md](references/reading-results.md) (thresholds,
   chance-match trap, minimum N), then write the verdict.

## Completion

Exactly one verdict, with the numbers that produced it:

- **PASS**: rule hits at least 20 and at least twice the best control, Trial shows 0 attested losses.
- **FAIL**: a control matches or beats the rule, or an attested loss stands. A failed rule attempt is what
  permits a list for that shape.
- **UNDECIDED**: under 20 attested hits unless a control clearly beats the rule, or inside the margin. List the
  5-10 word questions that would decide it (`grammar-discovery-loop` step 5).

Record the verdict before encoding anything: build the `result` object as shown in
[references/count-hits.md](references/count-hits.md), then call
`motif_hypothesis_test(hypothesis_id: "<H-n>", project: "<p>.fwdata", result: {..., "command": "<the queries you ran>"})`.
Refused with a PASS verdict: the ledger needs 20 predicted forms and `trial_attested_losses` of 0; record the
numbers as UNDECIDED or FAIL, or fix the missing field and run it again.

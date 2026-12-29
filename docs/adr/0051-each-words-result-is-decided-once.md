# ADR 0051 — Each word's result is decided once

**Status:** Accepted, 2026-12-28 (issue #2357). The owner decided D3's rule for lost readings and D5 to D8. The rest
applies rules Motif already had.

**These are decisions, not a description of today's Motif.** The code follows in slices. Until a slice lands, the
older rules are what Motif does.

## Context

A Trial's report, its gate, the Delta Check (the separate reading of a Trial's changed readings against declared
expectations) and Apply each judge a word for themselves. They disagree, and a declaration that clears a hold in one
place does not clear it in another.

## Decisions

### D1. One result per word

Every surface reads one result for each writing system and word, with one case rule. A surface may show less of it, but
none judges the word again.

### D2. What counts as evidence

- A guessed root is never a parse. A reading without an identity is not measured.
- A reading carried into a merged entry or a widened sense is the same reading.
- A reading that changes only its feature values is the same reading, and the report lists its word as changed.
- A real word that the changed grammar cannot spell is lost. A never-form (a word that should not parse) that it cannot
  spell is rejected, which is fine.
- The gold words are those of the Trial's frozen gold sets, together with the approved words.
- A gold word whose Baseline search was stopped and whose search now finishes does not hold, and is shown as not compared.

### D3. What holds, and what is only reported

A Gate hold is one reason a gate is not green. A word's result holds the Trial for:

- a **lost word**, which includes a gold word that is also a never-form and stops parsing;
- **any reading lost from a gold word**, even when the word gains nothing and nobody had approved that reading;
- a **new double reading**, on a gold word or any other, unless an Ambiguity Pattern covers it. Patterns count on every
  surface.

Only reported: a lost reading on a word that is not gold, and a replaced reading on a never-form that already parsed,
which holds only when it parses in more ways than before, as a new double reading; the report lists its word as changed.

The gate's other holds, such as for a word that was not measured or a never-form that newly parses, stay as they are.

### D4. One declaration clears a hold everywhere

A declared loss, double reading or expected stop (`--expect-capped`) counts on every surface. A loss may be declared
after the Trial.

### D5. The Delta Check has no verdict

It keeps its list of changed readings. Its verdict goes once the gate holds for a reading lost from a gold word. The check, its
receipt and the `control` word-set role went with it.

### D6. A person's Apply uses the same holds

In a project that declares a gate, a person's Apply uses the same word results and holds as an agent's. It lists what is
held and stops. A person may go on with `--force`; an agent may not. A word that ran out of time is judged as for an
agent. In every project, the Receipt records that an Apply was forced and which reasons it overrode. `apply
--all-pending` has no Trial, so the gate does not apply to it. A Proposal that needs no Trial today still needs none.

### D7. Apply never removes what the Dry Run did not list

If Apply would remove an object that the Dry Run did not list, it stops and changes nothing. `--force` does not
override this; a new Dry Run that lists the removal does.

### D8. A Trial needs a usable Baseline

Without one, a Trial stops on every route, for a person on the command line as for an agent, and says how to fix the
Baseline.

## Alternatives turned down

- **Make the Delta Check's verdict agree with the gate.** Two judges of the same word can drift apart again. Once the gate
  holds for gold-word readings, the second verdict adds nothing.
- **Warn a person instead of stopping.** "Held" would then mean one thing for an agent and another for a person, and a
  warning is easy to pass by.
- **Hold for a lost reading on every word.** Nobody has said that a word outside the gold words has the right readings, and
  dropping a wrong one is often the point of a change. The loss stays a line in the summary.

## Consequences

This amends [ADR 0021](0021-a-trial-review-report-has-three-levels-and-no-verdict.md) D14 to D16,
[ADR 0017](0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md) D4,
[ADR 0020](0020-a-job-produces-assessments-and-scope-decides-comparability.md) D5 and
[ADR 0022](0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md) D6. Some Trials that are green today
will be held. Before the switch, the old and new rules run on copies of real stores, and every word whose result changes
is listed.

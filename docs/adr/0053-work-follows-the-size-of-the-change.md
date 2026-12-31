# 0053. Work follows the size of the change, and better is shown with numbers

**Status:** Accepted, 2026-12-31 (owner asked for it, #2873). Amends [ADR 0050](0050-each-cost-has-one-limit-that-warns.md) D4.

**These are decisions, not a description of today's Motif.** The code follows in the slices of #2873.

## Context

A grammar is built in many small changes to a project with a large word list. When a step works through the whole list for each change, every team waits, every time. Several such faults were found and fixed, but most came back into view only when someone complained: nothing counted the work. ADR 0050 limits what commands cost and warns. It does not say what a step's work may depend on, and it cannot show that a build is better than the last.

## Decisions

### D1. A step's work follows the change

For the same change, a longer word list or a larger lexicon does not add work. For more edits, the work per edit stays the same. This holds for compose, Dry Run, check, Trial, alerts, parsimony, reports and Apply.

Some steps must read everything: the first Baseline, a run over all words that was asked for, and the screen that finds the Affected Set. They read the list once, not once per word or per edit. A step that depends on the whole list for another reason says why where it does so.

### D2. Nothing is done twice for the same inputs

A repeated query or an unchanged Baseline parses nothing, exports nothing and stores nothing. A read command never writes (ADR 0009).

### D3. Each step records its work, not only its time

Each step of a Trial and an Apply records what it did beside how long it took: words parsed and screened, parser processes and queries, and records read and written. A slow run then explains itself. The counters serve the product; none exists only for a test.

### D4. A test holds the work, by counting it at two sizes

The test runs a step on synthetic data at two sizes and compares the counts. It fails when the work grows more than D1 allows. It never fails on seconds, processor time or the exact number of bytes allocated, because these change with the machine.

This amends ADR 0050 D4. Limits in `tools/cost-limits.json` still only warn, and no limit stops a person's command. A test that counts work is a test of behaviour, and it fails like any other.

### D5. A guard is shown to work before it lands

It names a real fault that it would have caught. The pull request puts the old code back, and quotes the failure. The message names the step, both counts, the count allowed and where to look. A fix for speed lands together with its guard.

### D6. Better is shown against the last build

A claim that Motif got faster or smaller rests on the same fixed jobs run on both builds. The results come first: any difference in words, readings or verdict is shown and explained before any speed. Then counted work, then time and peak memory, with the builds taking turns. When the runs differ more than the builds do, the answer is "cannot tell".

### D7. A loosened guard is seen

A pull request that loosens or removes a limit or a counted allowance prints the old and the new number. Raising one needs the owner's yes, linked in the pull request, as in ADR 0050 D3. No check can prove that yes while agents use the owner's account.

## Not chosen

- **CODEOWNERS.** Agents push as an admin, and admins may pass the repository's rule.
- **Fitting a curve through four sizes.** Two sizes, four times apart, already separate steady growth from runaway growth, in less time.
- **Rules against code patterns, such as every `ToList`.** Most uses are harmless, so the warnings would be ignored.

## Consequences

- The guards may add test time only within the limits of ADR 0050; the first set is estimated at 17 seconds in a full run.
- A step that cannot yet meet D1 stays as it is until its slice lands, and is listed in #2873.

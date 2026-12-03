# 0040. A Trial measures the Affected Set

**Status:** Accepted, 2026-12-03. Supersedes [ADR 0021](0021-a-trial-review-report-has-three-levels-and-no-verdict.md) D6 and the word part of [ADR 0020](0020-a-job-produces-assessments-and-scope-decides-comparability.md) "scope". The Trial keeps measuring today's words until the switch slice (D16).

## Context

A Trial measured words the caller chose: declared gold, negative and control lists, a touched-words walk over stored analyses, a random sibling sample and a Regression Selection. Each was a guess at the words a change could reach, and each could miss one. The Affected Set replaces the guesses with a computed set that is a superset by construction. Issue #1033 holds the epic; the design record is the grilling of 2026-12-02.

## Decisions

### D1. Name

The Affected Set replaces the Regression Selection and the Working set. Active word, Dormant word and Loss cover go from CONTEXT.md and the code, with no alias. The Corpus Screen stays as an input. "Coverage" keeps its meaning: words that parse.

### D2. Proven, a superset

Every word whose analyses could differ is in the set, and extra words are allowed. The audit is manual. Running everything stays possible, and nothing more is designed for it.

### D3. Motif owns the set

It is computed from the Proposal's changes. Callers cannot widen or narrow it. It grows only when words are added to the corpus or the grammar changes. The selection flags (`--touched`, `--siblings`, `--corpus-types`, `--words` as selection, the base sample) go. A Trial lists the changed objects and rules, the rule each used, and the words it found.

### D4. No declared word lists

Gold, negative and control lists go. Approved words and misspelled words are properties of words; they go through the same screen as every word, and a Trial checks the expectation of one that is in the set. This replaces D6 of ADR 0021.

### D5. Fail closed

An undecided word, or a feature the screen cannot model, is included. A change kind that cannot be screened gives the whole corpus.

### D6. No cap

A whole-corpus fallback has no cap and no sample. The Trial reports the reason and the cost. Slowness is fixed by making that change kind screenable.

### D7. Universe

The set is drawn from every wordform in the project's Texts and its Corpora ([ADR 0024](0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md)).

### D8. One rule for every change kind

Motif turns the Proposal's operations into marked objects, and the screen answers per word. A change kind Motif cannot mark, or that the screen refuses, gives the whole corpus. Marks come from operations, one rule per operation kind: an operation kind with no rule is unmarkable, and a test walks the generated catalog ([ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md)) so a new kind cannot slip through. An operation with no effect on a parse is inert, carries a reason and sends no query.

### D9. Two marked screens, no stored parses

Each Proposal runs the FST screen twice, marked with the changed objects: with the Baseline grammar and with the after-grammar. A word is affected when either screen says a parse may use a marked object, so lost and gained readings are both covered. There is no reading index and no dependency walk. Marks are read from each side's own grammar; an object one side lacks is marked there with `mayBeAbsent`.

### D10. The marked screen is the engine

PanGloss `screen --query` says which marked objects each word may use. Every mark names a FieldWorks GUID, and a GUID marks every matching object. A GUID of another kind is refused. The default compounding rules are one mark with no id. One refused member refuses its whole query.

### D11. Surface

`query affected --proposal P` gives rows `{form, source, objects[]}` and a per-object summary. The Trial receipt carries `affected {count, digest, fallbacks[]}`. `proposal trial P --scope all|affected` is the only knob; `all` is the manual run-everything.

### D12. Change dispositions replace manifests

A Trial lists every reading change in the set. A reviewer approves some and leaves the rest undecided. The Trial complains loudly about a change to an approved word, a misspelled word that gains a reading, and an unexpected homograph. The up-front manifests go.

### D13. Marking

Motif names the objects each change touches, including the objects it constrains: a deleted ad hoc prohibition marks both its morphs. PanGloss follows references inside its compiled grammar. A mark it cannot follow is a refusal, which gives the whole corpus.

### D14. PanGloss decides readiness

If PanGloss accepts a mark, Motif uses the screen; if it refuses, Motif uses the whole corpus. Motif keeps no allow-list and adds no conformance gate of its own. It tests only the marks it sends for each change kind and that a refusal gives the whole corpus.

### D15. Regressions

In the Affected Set, losing an approved analysis is a regression, and so is a misspelled word that gains a reading.

### D16. Timing

Today's selection stays, with no work on it, until the switch. The switch is one slice that deletes all of today's selection machinery. The marks are computed before it and change nothing a Trial measures.

### D17. Issues

One Affected Set epic. The superseded issues close and #972 folds in.

## Consequences

A Trial no longer takes a word list. The rig and the lane scripts lose every selection flag on the day of the switch, with no alias. A change kind PanGloss does not yet follow costs a whole-corpus Trial until it does.

# 0040. A Trial measures the Affected Set

**Status:** Accepted, 2026-12-03. Supersedes [ADR 0021](0021-a-trial-review-report-has-three-levels-and-no-verdict.md) D6 and the word part of [ADR 0020](0020-a-job-produces-assessments-and-scope-decides-comparability.md) "scope". The Trial keeps measuring today's words until the switch slice (D16).

**Amended 2026-12-03:** Alerts (D12, D15, D21, D27, D32, D33), as built before the switch.

## Context

A Trial measured words the caller chose: declared gold, negative and control lists, a touched-words walk over stored analyses, a random sibling sample and a Regression Selection. Each was a guess at the words a change could reach, and each could miss one. The Affected Set replaces the guesses with a computed set that is a superset by construction. Issue #1033 holds the epic; the design record is the grilling of 2026-12-02.

## Decisions

### D1. Name

The Affected Set replaces the Regression Selection and the Working set. Active word, Dormant word and Loss cover go from CONTEXT.md and the code, with no alias. The Corpus Screen stays as an input. "Coverage" keeps its meaning: words that parse.

### D2. Proven, a superset

Every word whose analyses could differ is in the set, and extra words are allowed. The audit is manual. Running everything stays possible, and even on whole-corpus Trials unchanged ordinary words are discarded in memory and stored as delta-overlay `Assessments` and sparse `ReviewReports` ([ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md)).

### D3. Motif owns the set

It is computed from the Proposal's changes. Callers cannot widen or narrow it. It grows only when words are added to the corpus or the grammar changes. The selection flags (`--touched`, `--siblings`, `--corpus-types`, `--words` as selection, the base sample) go. A Trial lists the changed objects and rules, the rule each used, and the words it found.

### D4. No declared word lists

Gold, negative and control lists go. Approved words and misspelled words are properties of words; they go through the same screen as every word, and a Trial checks the expectation of one that is in the set. This replaces D6 of ADR 0021.

### D5. Fail closed

An undecided word, or a feature the screen cannot model, is included. A change kind that cannot be screened gives the whole corpus.

**Budget contract (amended 2026-12-04, PanGloss screen.md "Budget contract").** A screen `no` guarantees identical analyses, not identical search or work: a rule edit can change work without bound, and the screen does not model work. So the parser's per-word limits are handled on the Baseline's own record of each word's last parse:

1. **Before side.** A word whose last Baseline parse was capped, timed out or out of memory is in the set whatever the screen says, with fallback `budget:baseline-cap`, `budget:baseline-timeout` or `budget:baseline-oom`.
2. **Margin.** A word whose last Baseline parse used at least `BaselineBudget.Margin` of the per-word limits a Trial runs under (parser work or time) is in the set, with fallback `budget:margin`. A screened edit can add rejected tries that push such a word over. The margin is one named constant, 0.75: measured on 2026-12-04 on the swh and tam Baselines, no word used even 10% of a limit, so 75% adds no word and 90% would add none either. Memory has no margin: only a parse that ran out of memory counts. The Affected Set header reports `affected.budget.baselineStopped` and `affected.budget.margin`, the words each rule adds beyond what the screen already put in the set. The fraction is taken against the limits a Trial resolves for the project, not against the limits a saved parse ran under, so a later parse under a higher or no limit cannot hide a word that stops at the Trial's limit; a stop under any limit is a stop, and work at or over the Trial's limit counts as `budget:baseline-cap`. Rows of the current Baseline answer before older ones (an older Baseline's rows still answer for a word the current one never parsed), and a word the stopped-word retry replaced counts as stopped. A lowercase-pass row answers for its own form, and a form's lowercase parse answers for it too, the more conservative winning. The only per-word limits the parser takes are work and time (there is no path limit; `explain --max-paths` is a display bound), and the used fraction is stored per word already (`ParserWork`, elapsed time and the limits a Trial runs under), so no store schema changes.
3. A `maybe`, a refused query and an `undecided` word stay in the set, as above. A word with no saved Baseline parse has no budget evidence and adds nothing: it is not put in the set to be safe, because that would undo the screen. Such a word falls under the out-of-contract rule below, backstopped by the once-per-round full-corpus run.

A budget flip **outside the margin** is out of contract. The budget is an operational limit, not grammar semantics, and the once-per-round full-corpus run is the backstop that catches it.

### D6. No cap

A whole-corpus fallback has no cap and no sample. The Trial reports the reason and the cost. Slowness is fixed by making that change kind screenable.

### D7. Universe

The set is drawn from every wordform in the project's Texts and its Corpora ([ADR 0024](0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md)).

### D8. One rule for every change kind

Motif turns the Proposal's operations into marked objects, and the screen answers per word. A change kind Motif cannot mark, or that the screen refuses, gives the whole corpus. Marks come from operations, one rule per operation kind: an operation kind with no rule is unmarkable, and a test walks the generated catalog ([ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md)) so a new kind cannot slip through. An operation with no effect on a parse is inert, carries a reason and sends no query. An environment edit, and an environment-list edit on an allomorph that stays conditioned, mark the environment id alone (the screen follows it to its owners); every such environment-only mark of a Proposal goes in ONE query, because the screen must judge a query's environments jointly: free fluctuation between a morpheme's allomorphs can change with no witness of any single environment. A new or deleted allomorph, an allomorph that becomes or stops being unconditioned, an infix and a morph type change keep the owning entry's mark.

### D9. Two marked screens, no stored parses

Each Proposal runs the FST screen twice, marked with the changed objects: with the Baseline grammar and with the after-grammar. A word is affected when either screen says a parse may use a marked object, so lost and gained readings are both covered. There is no reading index and no dependency walk. Marks are read from each side's own grammar; an object one side lacks is marked there with `mayBeAbsent`.

### D10. The marked screen is the engine

PanGloss `screen --query` says which marked objects each word may use. Every mark names a FieldWorks GUID, and a GUID marks every matching object. A GUID of another kind is refused. The default compounding rules are one mark with no id. One refused member refuses its whole query.

### D11. Surface

`query affected --proposal P` gives rows `{form, source, objects[]}` and a per-object summary. The Trial receipt carries `affected {count, digest, fallbacks[]}`. `proposal trial P --scope auto|affected|all` is the only knob; `auto`, the default, finds the set only when that costs under half of parsing everything, `affected` always finds it, and `all` is the manual run-everything.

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

A Trial no longer takes a word list. The rig and the lane scripts lose every selection flag on the day of the switch, with no alias. A change kind PanGloss does not yet follow costs a whole-corpus Trial until it does, though storage stays bounded to the delta against the Baseline.

## Amendment 2026-12-03: Alerts on today's Trials

Alerts are classes of a Trial's reading changes, so they work on any set of measured words. A Trial read raises them from the project as it stands, never from the stored report, so an approval made after the Trial changes the next read. Each change has a `changeId`, the sha256 of the word in NFD, its side and its signature, and belongs to a group of changes with one cause.

- **D12, D21.** An approved word that gains another reading raises `unexpected-homograph`. A word whose approved reading is lost raises `approved-lost`; one whose readings change otherwise raises `approved-changed`.
- **D15.** `approved-lost` and `misspelled-gained` are regressions. A word is misspelled when FieldWorks marks its spelling incorrect or the Motif store marks it a misspelling or non-word (once ADR 0024 D16 is built: a decision in a Decisions Text, not the store).
- **D27.** An assistant-approved reading that changes raises `assistant-approved-changed`. The assistant is the "Motif assistant" agent, told apart from a person by its evaluation's agent.
- **D32.** Any other word that keeps its readings and gains one is newly doubled. Newly doubled words raise `newly-doubled` only when their share of the words parsed before the change exceeds the slop, `[alerts] doubled-slop` in the project configuration, 0.01 by default and 0 for none. Until the switch the denominator is the measured words that parsed before; after it, the Affected Set's.
- **D33.** A word that gains a reading matching a human Disapproved analysis raises `disapproved-gained`; the assistant's raises `assistant-disapproved-gained`.
- **Unavailable.** If the live approvals cannot be read, the Alerts block says `unavailable` and names the error. A reader that gates on Alerts treats that as blocking.

The Trial read lists the Alerts first and never cuts them to the output budget.

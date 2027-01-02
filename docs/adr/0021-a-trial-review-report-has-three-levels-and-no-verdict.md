# ADR 0021 — A Trial's review report: three levels, red flags, no verdict

A person can start with a short account of a grammar change and inspect the words behind it. Motif shows
observed concerns and limitations without recommending acceptance or assigning a quality score.

**Status:** Accepted, 2026-11-14. D6 is superseded by [ADR 0040](0040-a-trial-measures-the-affected-set.md) D4. D13 is superseded by [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) D11 (the window is removed). D2 to D5 (the Trial review report) are superseded by ADR 0046 D4 (one `proposal report`); they describe the code until the slice that removes the report lands. D16 is still live; [ADR 0044](0044-an-ambiguity-pattern-is-a-guide-item-with-one-child-item-per-concurrent-form.md) D12 relies on its gate rule.

**Amended 2026-12-28:** [ADR 0051](0051-each-words-result-is-decided-once.md) changes D14 to D16. The code follows in slices; until then the text below is what Motif does.

## Context

A Trial needs a readable record that survives later edits and evidence cleanup. Exact comparisons against
human decisions, bounded saved Differences and exhaustive report lists serve different reading needs.

## Decisions

### D1. One Evidence set shape describes project and Trial measurements

An `EvidenceSet` names its source Baseline token, root Coverage Assessment, replacement reruns, measurements
by kind, grammar check, measured words and project/Trial origin. One resolver supplies it to every command
read; current is resolved centrally. A Trial reuses its source Baseline's Text index and is validated by
Proposal id, intent digest, source token and exact measurement ids, never as current project evidence.
Success and refusal are separate; successful null means no current record.

A Trial record is read from existing Jobs and Assessments: Dry Run, measurement ids, scope, and independent
freshness against today's Baseline and Proposal digest. Freshness is computed, not stored as a state.
The shared latest-Trial rule chooses newest completed/running, otherwise newest stopped; a failed retry
does not hide a good retained result. `TrialStanding` supplies not tried, trying, failed, current or needs
another try with a reason, with one shared wording table. A newest result whose required evidence has been
released is unavailable, never silently replaced with an older result. Retention is ADR 0023.

Try again explicitly queues the Default Selection for a grammar change or the touched words otherwise,
follows the Job and publishes its result. Project grammar checks bind to a Baseline; Trial checks bind also
to Proposal and exact intent digest. Neither reading nor staleness triggers a rerun.

### D2. The report belongs to the measured Trial

CLI `proposal trial` and MCP `motif_trial` (run, read and refresh) drill-downs present frozen Trial, Baseline,
Assessment, warning and Parsimony inputs. Bind intent digest, prerequisites, scope and evidence identities;
a Draft needs no revision. Reads never parse or refresh. An explicit one-word trace can request new
diagnostic work against the recorded candidate, labelled separately from the saved measurement.

### D3. Exactly three disclosure levels share the same counts

- **summary** fits one screen: red flags, then Incomplete when applicable, principal measures with
  denominators, scope, freshness and links.
- **failures** shows Wordforms to review, grouped by observed cause, with before/after evidence and omitted
  counts. A row need not be a failure merely because of the level's name.
- **full** offers complete paged/filterable lists from sparse `ReviewReports` (material cases indexed in SQLite and unchanged ordinary cases hydrated on demand from the retained `Assessments` delta-overlay and shared input catalog while available), exact identities and an explicit
  one-word parse trace while its inputs remain available.

Counts never vary with disclosure level, filters or page size. Missing evidence is not zero. A cause is an
observed outcome unless producer evidence establishes more; trace participation alone does not establish cause.

### D4. Exactly five factual changes are red flags

1. **New word failures:** a formerly parsing word gets no parse, or an Approved word loses a previously
   returned Approved analysis.
2. **Confirmed correct readings lost:** each previously returned confirmed reading lost, whether confirmed
   by an Approved analysis or a project-named reference/control set. Keeping a different reading hides none.
3. **Known non-words now accepted:** a confirmed whole-word negative gains a parse. A Disapproved reading is
   not a whole-word negative.
4. **Parser work more than 20% worse:** strictly more than 20% total parser work, summed over the words that have
   an answer before and after from a search no limit stopped; a spelling counts once. The report gives the two
   sums, their ratio, the words that rose most and a count of every word left out under why, and says whether a
   limit of 1.5 times would have been passed, or that this is not known when words that finished before were
   stopped after. That limit holds nothing here; since 2026-12-28 the gate
   holds on a rise above 1.5 times that no `--expect-work` reason declares (#2137). A grammar that loaded only in part is compared, and the report says
   so. Never milliseconds (amended 2026-12-24, #2104).
5. **New warnings or Parsimony findings:** identify each new warning, measure and finding against its bound
   Baseline evidence. Do not subtract aggregate totals or invent a Parsimony score.

Label overlapping Approved-reading losses rather than adding them as distinct words. Gains and resolved
findings cancel no new losses. Existing failures remain visible. Source-validated assertions retain source
and actor and never become human Opinions. The summary always says **“No red flags means only 'not bad',
never 'good'.”** An unavailable comparison is a named limit, not evidence of no red flags. There are no
configurable extra red flags, verdict, recommendation, PASS/BLOCK result or combined ranking.

### D5. Incomplete is prominent and separate from failure

List Incomplete immediately after flags and again at failures level when required words were unmeasured
or searches stopped at work, time or memory limits. New stops, their count or percent change alone create
no red flag. An unfinished search cannot prove absence, uniqueness or loss. A forbidden parse actually
returned remains a counterexample. Distinguish observed loss, observed presence, unknown absence and
unmeasured input. Run-level memory refusals do not become invented per-word outcomes. Missing warning/
Parsimony comparisons, incompatible work and unavailable expectations remain visible limitations.

### D6. Project-named controls define questions, not acceptance policy (superseded by [ADR 0040](0040-a-trial-measures-the-affected-set.md) D4)

Named sampled-token, paradigm-cell, reference, regression and negative sets are gone; the Affected Set replaces them. Still in force from this decision, whatever evidence a Trial uses: Motif supplies no language-specific oracle or coverage target; membership is separate from human judgement; parsing a reference form alone does not prove its expected reading; candidate Opinion edits cannot improve their own frozen comparison; exact word, writing-system and reading identities are captured where missing; and general comparisons annotate different contexts under ADR 0020.

### D7. The sparse SQLite report index is disposable and separate from a Difference

Discard unchanged ordinary cases in memory before writing, and index only material cases (changed, flagged,
stopped, set-member, source/expectation-annotated, or non-unchanged parser work) sparsely in SQLite without
creating external per-report `*.review-readings/` or `*.trial-exports/` sidecars or an external judgement store.
Unchanged ordinary cases needed for unfiltered full paging or witness rows are hydrated on demand from
delta-overlay `Assessments` and the shared content-addressed `*.review-inputs/` catalog while retained.
The index follows [ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md). Written summaries
and bounded examples survive raw-data release and upgrades; missing detail says unavailable. Cached Trial
data is never migrated—when inputs or older cached tables are absent, rerun the fast Trial instead of rebuilding from legacy sidecars.

### D8. A Difference is one frozen comparison per Proposal, Text and reference

It is a standalone saved result, not an Assessment kind. Before/after Assessment ids are provenance, not
retention roots: all necessary comparison facts are copied by value. The older `Difference` Assessment
remains the Trial summary and is not extended. Initial scope is one completed Trial and one Text; wider
scope needs a new shape/store generation. Several saved Differences remain separate, never an implicit union.

Read default-human Opinions through LibLCM, spelling through SpellingStatus and only explicitly supported
project judgements. Unknown is not Disapproved, Correct spelling is not approval, and a Disapproved reading
does not forbid a whole word. Compare exact ordered morphology under ADR 0020; labels only explain it.
Freeze Text id/title, Baseline token, policy, intent digest, each side's Assessor/parser version and hash,
grammar hash, Selection identity/hash and tokeniser, plus the retained occurrence ledger and per-word
decision witnesses. Both sides use the same captured decisions. Their changes require a new capture.

The human slice captures incorrect versus undecided spelling only, not Correct spelling, Wordform ids or
writing-system bindings. Broader capture needs a deliberate contract change. A token binds only when exactly
one of its forms was measured and exactly one Wordform shares it; ambiguous tokens are unbound, never guessed.
Measured words outside the Text are counted separately, outside the comparison.

### D9. Difference states preserve independent evidence axes

Settled state codes are `approved-unique`, `approved-with-alternatives`, `no-approved-match`, `no-parse`,
`no-approved-expectations` and `conflicting-decisions`. Unsettled states are `incomplete` (capped/timed out),
`unavailable` (refused/invalid/unprojectable evidence) and `not-measured`. For words without human decisions,
change codes `gained`, `lost`, `changed`, `reading-added` and `ambiguity-up` compare checkpoints.
`reading-added` keeps all prior readings and adds another: it remains in `delta.analysis-changed`; `changed`
means a reading was lost or replaced. `delta.*` identifiers are wire codes, not window vocabulary.

Keep expected/matched/missing Approved counts, returned Disapproved identities, observed parse count and
spelling independent. `no-approved-expectations` still carries a zero parse count when appropriate;
`no-parse` as a state requires an Approved expectation. Incomplete searches establish neither absence nor
uniqueness, but returned forbidden parses remain observed counterexamples. Conflicting or missing decisions
are limitations, never clean zero findings.

### D10. Source-validated decisions remain separate from human decisions

The default reference is `human`. Opt-in `source-validated` reads attributed decisions staged by a named
`CmAgent` with `Human = false` from Applied Proposals, never a person's evaluation/spelling status or the
compared Proposal's own staging. Those records use supported semantic Intents and a person's Apply;
importers never bypass factories/operation contracts or guess entries by gloss or lemma.

Every front end labels a source-validated Difference as not a person's. Never merge or rank it against
the human reference. Listed words name evidence tier and agent; this evidence is read from Applied
revisions per page, cached by those revisions per open project, rather than copied into the small summary.
The summary keeps the reference and a fixed-size staged-decision fingerprint. Conflicting agents produce
`conflicting-decisions` regardless of Apply order. Ill-formed/typo evidence marks incorrect only for this
reference, tied to its stored wordform id that expires with detail. Unreadable Applied revisions are named
and omitted with a warning; other evidence still counts.

`--reference` chooses the CLI reference; `motif_difference_produce` takes the same `reference` argument, `human` or
`source-validated`, and defaults to human. Any missing Wordform/Text/Segment authoring family must
first meet the full schema, coverage, lowering, Apply/read-back, rollback, conflict and conformance contract.

### D11. Difference production is explicit and publication is atomic

`difference produce`, with `motif_difference_produce`, shares Commands queries; the Difference is read
through `proposal trial`. Production streams linearly with bounded publication
transactions; no partially produced result is readable. The synchronous slice publishes one complete
transaction without claim fencing; a Job wrapper is a separate scaling step. Finalize does not produce it.
Both Baseline checks refuse `difference.baseline-changed` unless captured decisions belong to the Trial's
Baseline. Repeating the same Trial/Text/Baseline/policy returns its sound saved result without writing;
a new result replaces only the same Text/reference. Decided Proposals create no new result
(`difference.proposal-decided`); deferred or reopened ones can explicitly recompute.

Summaries/matrices precede indexed bounded pages. Reads never reparse or reopen live project data.
Different parser hashes, tokenisers or longer-limit reruns warn without forbidding the comparison;
an absent parser identity is unknown, not a mismatch.

### D12. Difference summaries survive; word detail is bounded and short-lived

The summary holds fixed-size matrices, counts, bindings and limitations for the Proposal's life, within
8 KB even for thousands of words. It contains no word-growing lists. Detail goes in the same transaction
as Applied, Declined, Withdrawn, Superseded or Deferred. A deferred Proposal can make it again. Summary-only
reads return `WordDetailKept = false`, an empty page and no error. Upgrades preserve decided/deferred
summaries, marked without detail, and regenerate undecided results; summaries before readable schema 56
cannot be carried. Current upgrade retention is ADR 0023, including written review summaries.

Count all words but retain rows only for changed/categorised/limited cases. Each before/after cell,
category and limitation keeps its best 100 words: most Text occurrences first, ordinal spelling for ties.
Keep the union across groups; a cell may therefore contain more than 100 stored words. Each retained word
keeps its first 10 places in reading order and its full occurrence count. Hold a word during production
only while a group retains it. `WordsListed` and group/occurrence `Listed` fields expose actual bounds;
absent fields on an older result mean all. All front ends say “counted but not listed” with true counts.
Equal-state chips count without pretending to list unchanged words; categorised ones remain reachable.

Damaged detail preserves the summary with `WordDetailUnreadable = true` and allows explicit regeneration.
Unreadable summaries are individually named by Text/reference/time and omitted from the saved list;
the window's note is `SavedDamaged`. Without an id choose the newest readable one. If none is readable,
`difference.unreadable` names all.

### D13. The window reads the same Difference query (superseded by [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) D11)

The window is removed. The query's own rules stand for the CLI and MCP: saved Differences list at most 50 and count the rest, each naming Text and reference; `text` and `reference` select one or the newest is read; chips send query-owned state, category, limitation and could-be-bad filters; word and place pages stop at 100 each and ask for narrower filters; summary-only chips count without filtering; and no front end reclassifies words.

### D14. Attested and generated gains are reported separately

A gain changes from no parse Before to a parse After. It is attested if sampled in project texts or carrying
an eligible Approved analysis; otherwise it is generated exposure, including paradigm/reference/touched
forms without other evidence. Count each word once across sets. Generated forms cannot inflate attested gains.

Count Proposal-created FieldWorks objects from operations by kind: entries, senses, MSAs, allomorphs,
variants, affix processes, phonological rules, environments, exception features and other list items.
An entry's own senses/MSAs/allomorph are not counted again; an entry targeted by a variant reference counts
as a variant. Count exception features only when created then named by a host operation in the Proposal;
report their host count beside, not in, the total. Object counting needs no parser run.

Freeze `[gain-gate]` mode and `min-attested-per-object` from `<project>.motif.toml`. Modes are off, advisory
(default) and hold; default threshold is 1.5 attested types per added object. Below it is under-threshold;
hold also sets the report's hold field. Added phonological rules or affix processes are exempt as rule-added,
and a Proposal wholly written by a lexicon record import as record-import.
Incomplete cases, no objects or off never produce under-threshold. This is report-only: Apply and Readiness
do not read the hold; an autonomous Apply reads it only through a declared gate (D16). Older reports lacking
`gains` remain readable. A lexicon import is exempt from this gate but never from the no-loss checks
([ADR 0033](0033-lexicon-import-accepts-only-lift-and-lowers-through-composers.md) D5).

**Amendment 2026-12-28 ([ADR 0051](0051-each-words-result-is-decided-once.md) D6):** in a project that declares a gate, a person's Apply also stops on this
hold.

### D15. Review supplies no Apply authority

**Amendment 2026-12-28 ([ADR 0051](0051-each-words-result-is-decided-once.md) D6):** human Apply is no longer separate from the gate. In a project that declares
one, a person's Apply stops on the same holds and may override them with `--force`. Reading a report still grants nothing.

Reading a report grants no permission, approval token or Trial/Apply parity check. MCP never Applies.
Human Apply remains separate; autonomous CLI policy is separate. Motif's tests establish its own behavior;
the review describes grammar evidence. Parsimony's narrowly opted-in autonomous policy is in ADR 0022.

### D16. A declared gate gives autonomous Apply a verdict

**Amendment 2026-12-28 ([ADR 0051](0051-each-words-result-is-decided-once.md)):** the gate also binds a person's Apply, who may override with `--force` (D6); any
reading lost from a gold word holds, confirmed or not (D3); one declaration clears a hold on every surface (D4); and Apply
stops on a removal the Dry Run did not list (D7).

**Amendment 2026-12-29 ([ADR 0052](0052-unified-trial-gate-delta-check-capped-evidence-and-text-ownership.md)):** records the
owner-confirmed Q1–Q9 gate and Delta Check rulings (D1), including stopped gold words and never-forms counting as `lost`
and already-accepted negatives gaining a reading staying reported, plus excusal of capped rows with preserved stop
reasons or memory-limit facts (D2).

The report gives people no verdict (D15). A project may also declare a gate in `<project>.motif.toml`: the named
word sets that must show no attested word lost and be fully measured, the gain-gate mode of D14, and the
`[parsimony] block-on` list of ADR 0022. A Trial then carries one gate verdict, shared by the CLI and MCP:

- **green:** nothing declared was lost and everything declared was measured.
- **loss:** a new word failure or any lost confirmed reading, unless the word is listed in the file passed to
  `--expect-loss` for intended retirements. A `--review-set none` run does not suppress this check.
- **unmeasured:** a word that had an analysis in the Baseline was stopped by a budget or timeout. The word is named.
  A stopped word with no Baseline analysis does not affect the gate. A loss outranks unmeasured, because a known loss
  is definite and actionable.

`trial` exits 0 on green, 10 when completely measured and held only for review or declaration, 2 when not measured or dropped-grammar, and 6 on loss. A new second reading on an attested word is held for
review: the held words are listed, and the gate is not green while any is held. This is separate from the gain
gate's hold in D14.

`apply --autonomous` refuses unless the project declares a gate and the newest Trial's gate, for the current content
and project state, is green. `--force` stays refused in autonomous mode. This amends D15 for autonomous mode only;
a person's Apply, the window and the MCP keep the Readiness checks of
[ADR 0017](0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md) D4, MCP never Applies, and
advisory reports stay advisory. Blocking measures remain opt-in as in ADR 0022 D6.

The autonomous Trial requirement has the same exemption for a Proposal whose every operation adds a vernacular writing
system, on the condition of ADR 0017's add-only rule: the project already has a current vernacular writing system, so
the added one cannot become the first. Any other operation in the Proposal, or an empty vernacular list, keeps the gate.

The same switch (`MOTIF_AUTONOMOUS=1` or `--autonomous`) that opens the Autonomous audience also makes `apply` an Autonomous-mode Apply, which requires a green Gate and `--message`.

## Consequences

Frozen identities prevent candidate edits or live Opinions from improving their own historical comparison.
Bounded saved rows and a sparse SQLite report index make different size promises explicit. A reference form's
parse, an empty flag list, or an incomplete search never becomes evidence of approval.

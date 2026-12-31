# ADR 0022 — Parsimony and grammar warnings advise; blocking is opt-in

Grammar advice shows the statement, examples and uncertainty behind each recommendation. It helps people
choose what to fix or keep; only a narrow, explicitly configured autonomous policy can hold work.

**Status:** Accepted, 2026-11-14; D12 added 2026-11-16 (owner); D5 amended 2026-12-25 (#2097);
D2 amended 2026-12-31 (owner, #2846): Agent Rulings.

## Context

Structure, attested use and parser counterexamples provide different strengths of evidence. Combining them
into a score hides missing evidence, while retaining every intermediate facts file wastes storage.

## Decisions

### D1. Findings declare evidence, axis and a local universe

Evidence tiers are Static (authored/loaded structure), Text-grounded (exact captured occurrences and human
Approved analyses), and Parser-in-the-loop (actual observed/completed cases citing their Assessment).
A parser facts capture alone is not an Assessment. Static evidence identifies a candidate, not an error.

Parsimony favours fewer or less-duplicated statements; restrictiveness favours the narrowest statement
preserving known valid readings and limiting explicitly forbidden ones. Breakage is grammar-health evidence,
not another axis. Order comparable findings by parser-in-the-loop, text-grounded, static, then restrictiveness
before parsimony within a tier. A both-axis finding appears once in the restrictiveness position. No combined
or per-group score makes different denominators comparable.

Each measure names tier, axis, unit, threshold version, scope, finite universe and denominator, preserving
individual identities under group/project rollups. Tokens, Wordforms, readings, lexemes and grammar objects
are separate units. Selection absence means not observed. Disapproval forbids a reading, not a word;
reviewed negatives are human-confirmed forbidden cases. Unattested extension is descriptive without a
finite universe and explicit negative or held-out evidence. All captured Approved analyses remain recipe
safety witnesses even if a detector uses a narrower Selection.

### D2. Human judgements remain durable FieldWorks data

Reviewed negatives and rulings live as revisioned Notebook records under ADR 0003, never canonical
negative/ruling rows in `Project.motif.db` or analysis files. Initialization is deliberate and proven
before product writes. Frozen projections are evidence, not the judgement store. Synthetic probes are not
human judgements; an agent cannot pose as a person, change Opinions, Apply through MCP or grant Readiness.
An agent never writes a Ruling.

**Agent Rulings** (owner, 2026-12-31; decided, not built). An agent may record its own choice as an Agent Ruling, with the
same four values, over the CLI or MCP. The real author is stored; who counts as an agent follows ADR 0009 D1.

- An Agent Ruling of keep or defer moves the finding to a visible, counted group, "set aside by an agent", apart from what
  a person set aside. Without this, agents working alone would meet the same findings in every report.
- A person's Ruling always wins. An agent cannot revise or retract it.
- New relevant evidence brings the finding back, as for a Ruling.
- Motif used to store every choice as an agent's, whoever made it. Those entries count as Agent Rulings; a person whose
  choice is among them makes it again.

Ruling values are fix, keep, ask and defer, attached to exact finding and relevant evidence digest.
Fix records intent without creating/applying a Proposal. Keep may record a reason and suppresses only that
item under that evidence; the Suppressed set remains queryable. Ask neither sends nor answers a question.
Defer keeps it for later. A relevant evidence change reactivates it; unrelated Text changes and publication
times do not. Suppression is derived from captured judgement revisions, never deletion from a frozen Report.

### D3. Findings have stable identity and versioned Recipes

Identity comprises measure, attachment kind, exact item and canonical group identity, with no invented group
GUID. The separate evidence digest covers relevant facts, witnesses, counterexamples, scope, measure/
threshold versions and judgement revisions, excluding labels, timestamps, unrelated Texts and page limits.
Every recommendation names a versioned Recipe or states why a safe update is unavailable. Recipes use only supported semantic operations and state required FieldWorks work, unanswered questions or missing operations.
Findings carry their measured numbers, limitations and referenced object identities directly; the former
named-view query engine (`parsimony view`) and `ParsimonyFrozenViews` cache were removed.

Verification addresses the exact intended item and preserves known valid readings and reviewed negatives
in its declared universe. Incomplete searches prove no absence. Verification produces advice, never an
Opinion change or Apply.

### D4. Grammar and Text are distinct groups

The Grammar group reads frozen grammar facts with no Text, Selection or Assessment requirement. It captures
a Baseline if none exists but never recaptures an existing one merely because it is old. Context views use
`project-approved`: all project wordforms with Approved or Disapproved analyses. A measure needing words
belongs to Text regardless of its catalogued tier. Incomplete facts can still make Grammar abstain.

The Text group reuses a manually chosen saved Parsimony Selection until changed. This is a separate pointer
from the Default Selection; they may name the same stored Selection but neither derives from the other.
Resolve exact words, Text identities and digest at enqueue. Text-tier measures read its Approved analyses;
parser-tier measures reuse a complete Assessment for that Baseline token/Selection digest or submit a real
Assess Job. Explicit `--assessment` overrides. Do not widen the Selection for outside reviewed negatives or
Disapproved readings: report their not-checked counts. No placeholder Assessment is invented.

CLI `parsimony --group grammar|text|all` and MCP `group` share one definition. A named measure outside its
group is refused. With no saved Parsimony Selection, all runs Grammar and gives configuration guidance once
as a note; text alone refuses with the same explanation. Source-validated non-human decisions do not enter
`HumanApprovedAnalyses`, Approved evidence or reviewed negatives. Later presentation would have to label
them separately.

Grammar measures include `P-adhoc-duplicate`, `P-allo-duplicate-form`, `P-statement-unused`,
`R-allo-unconditioned` and `P-allo-alternation-family`. Text-tier measures include `B-adhoc-is-slot-order`,
`B-affix-null-vs-optional`, `B-affix-unslotted`, `R-env-broad`, `R-nc-excess`, `R-slot-blocking` and
`R-tmpl-precedence`; parser-tier measures are `R-word-disapproved-produced` and `R-word-negative-accepted`.
Grouping follows actual input dependencies, not a fixed catalog size. Alternation-family findings set aside
different selection gates/unloaded allomorphs and name those limits. Unconditioned families with unknown
abstract flags, multiple source allomorphs or inconsistent compiled order name their abstention reason.

### D5. Keep Reports, discard grammar facts and evidence bundles

PanGloss `grammar-facts.sqlite` and Motif `evidence.sqlite` are ephemeral derived build inputs, bound
to full Baseline token, model fingerprint, input kind and candidate identity. Candidate evidence never
replaces Baseline evidence.

A waited Parsimony run builds `grammar-facts.sqlite` and `evidence.sqlite` in RAM scratch (falling back
to temporary scratch when RAM is unavailable), checks facts-file integrity and the verifying session's
digest, renders each requested measure into a self-contained Report stored in `Reports`, and discards
both temporary SQLite files when the run finishes. No retained `evidence.sqlite` bundle file or
bundle/claim/lease table rows are kept on disk; the discarded facts and evidence digests, schemas and
filenames are recorded on the Report's inputs as identity without existing-file paths. Unsupported
derived formats are refused or rebuilt, never migrated as authored data.

The former `ParsimonyFrozenViews` view cache, named-view engine, and `evidenceRefs` view references were
removed; findings store their measured values, descriptions, item names and typed `evidenceObjects`
identities directly so Reports stay self-contained once temporary facts and evidence are discarded.

Reuse looks up readable stored `Reports` whose material key, Baseline token, parser digest, model
fingerprint, schema versions, scope, and assessment inputs match every requested measure. It opens no
facts or evidence session and runs no parser. Candidate-before reuse strips ruling projections as a
fresh candidate does. A new measure, missing required field, or pre-change `evidenceRefs` finding
recomputes fresh Reports instead of reusing damaged or unreadable rows. `ReadMsaDescription` orders by
ordinal, writing system, sense GUID.

Facts requests use `--light`. Fixed queries accept complete sections or partial sections whose exact reason
is light for entries, conversion_inventory and source_census; other partial/missing sections stay unavailable.
ADR 0023 governs retained size and release; the ordinary whole-Proposal target is under 10 MB.

The automatic run is not one of these jobs. A Trial that is not a working-set Trial runs the Grammar checks in
process on its candidate and compares them with the summary of its Baseline. That summary is a derived file in the
Baseline's own folder, made by a small job queued after each capture, or else by the first run that needs it, and
removed with the Baseline. Facts are written to RAM;
no bundle, Report or job is written, and only the comparison is kept, in the Trial's result. A check that did not
run is not available, never zero: the review report says Parsimony is unavailable and a `block-on` id holds.
Above 10,000 entries the automatic run checks nothing.

### D6. Ordinary advice does not gate; the autonomous exception is closed and opt-in

Grammar warnings, linguistic preferences and ordinary Parsimony findings advise. Findings, thresholds and
rulings do not grant Readiness or Apply Authorization. Other Report kinds can have the configured
regression policy of ADR 0020. Consultant-mode windows stay advisory.

Only `R-word-disapproved-produced` and `R-word-negative-accepted` are block-capable,
only in autonomous mode and only if listed in `[parsimony] block-on` in `<project>.motif.toml`. Both
need a Trial-measured wrong reading through disable/Trial/bisect/delete evidence; this policy does not add
those callers' integration. Invalid block-on ids are configuration errors naming the line. Freeze the
policy into Trial inputs. A missing table means advisory and no fold.

**Amendment 2026-12-28 ([ADR 0051](0051-each-words-result-is-decided-once.md) D6):** a `block-on` measure is one of the gate's holds, so in a project that
declares it a person's Apply stops on it too, and may override with `--force`. The code follows in slices.

### D7. Five same-shape additions are reported as one group

A variant shape comprises variant type, environments, features and minimal string correspondence, with
vowels replaced by V, initial/medial/final anchor and trailing-hyphen flag. Five or more added objects of one
shape are reported as a plain hint that one rule may cover them. Motif looks nothing up and holds nothing:
`P-variant-same-shape` cannot be named in `block-on`. Shapes beyond this string-correspondence variant
contract are undesigned.

Freeze Baseline lexeme forms named by `createVariantRef` (one lookup per link) in FrozenReviewInputs in the
shared content-addressed `*.review-inputs/` catalog; group operations and publish `summary.ruleAttempts`
without parsing. The key keeps that name until upgrade 98. The same check runs over a compose-batch plan with
`parsimony --rule-attempts --plan`. Apply does not consume that report line.

### D8. Redundancy measures use bounded grammar queries

`P-lexeme-near-duplicate` buckets lexeme forms after Unicode/case folding plus explicitly configured
`[parsimony] fold` from>to rules; there is no built-in language fold, and exact repeats stay with
`P-entry-duplicate`. Reused Reports retain their frozen fold until Baseline refresh.
`P-variant-same-shape` buckets existing variant links/forms/environments at five per shape.
`P-tag-polarity-majority` counts a tag on at least half of at least five stems in a rule/affix category scope.
It is explicitly partial: phonological-context-selected hosts are not detected and no finding is not clean.
These use respectively O(entries), O(variant links) and O(MSAs + rules) work, never pairwise comparison or
another parse. Analysis is required to remain under one second at the declared scale.

`P-tag-implied-by-context` remains declared not-available pending PanGloss carrier/context counts. Motif
does not reimplement compiled-context matching. `P-allo-alternation-family` retains its existing meaning.
Appended group kinds have explicit stable wire names; old reports still read, but old builds need not read
new closed-enum kinds. Optional `ReviewSummary.ruleAttempts` is omitted when absent and old reports read null.

### D9. Weekly Parsimony is an external schedule

`parsimony --measure all --wait --trend <tsv>` appends a trend row per counted class. Help supplies Task
Scheduler/cron examples; Motif installs no scheduled task. Existing same-shape groups inform the review;
opting in changes the treatment of future additions, not historical work retroactively.

### D10. Phonology Example Sets are immutable, cited project evidence

An example set is named/revisioned with stable example ids, underlying form, finite expected surface forms,
exact generation context and optional Citation. Initial generation requires available lexical context;
empty lexicon is unavailable. Database revisions are immutable, and each check embeds exact revision and
executable digest. Name-current pointers do not edit earlier evidence. Citations carry source/optional
locator and affect review metadata, not executable identity; retain the full cited revision. An optional
Proposal association changes no intent. Sets are not Selections or Proposal mutation content. Inputs and
results are bounded database values/references, never durable Motif sidecars or permanent fake roots.

### D11. A Phonology Check produces a real advisory Assessment

An explicit Worker Job measures a captured Baseline or exact candidate Dry Run against the frozen set.
Scope and raw shapes have an explicit examples variant, never fabricated parse words. Freeze
set/context, grammar content, Baseline/Dry Run, candidate Proposal/digest/source token, parser and effective
limits, retaining producer-supplied lexical universe and rule order. Missing identities remain unknown.

For each example, agree requires a completed supported check returning every authored expected form;
disagree requires a completed supported check missing an expectation; unavailable means evidence is not
complete/supported. This tests expected membership, not exhaustive generated-set equality. Normalization
is producer-defined, never linguistic similarity. Completion and expectation observation remain separate;
preserve observed forms even when capped/timed out/cancelled. Missing context, invalid/unsupported shape,
absent producer and limits carry typed reasons/recovery. Unknown counts remain unknown; zero examples cannot
pass. The producer owns generation, completion interpretation and mechanical comparison; exit success or
diagnostic prose cannot establish completion or absence.

Shared submission/admission/claims/cancellation/recovery handle the Job; a durable accepted id is distinct
from worker admission. CLI/MCP catalog commands save/list/read sets, submit checks and page all retained
rows with typed continuations, truthful Help and recovery. No SQL, raw-op grammar surface, new pipe protocol,
transport watchdog or window workflow is introduced. Stored reads never capture a Baseline or run generation.

PhonologyExamples does not satisfy Correctness, Readiness, any configured Apply regression gate or Parsimony
Readiness. A later role would need an owner decision on coverage and unavailable/regression policy. Verification
requires supported positive/negative rule-removal and rule-order cases, empty-lexicon unavailability, retained
bindings, nonpassing capped/zero-example work, complete paging and advisory isolation, using external inputs
or runtime disposable fixtures under ADR 0002 rather than committed language payloads.

### D12. A person can hide a warning for themselves

**Hide This Warning** hides one finding, identified by its rule plus its object, for the person who chose it
and for no one else. Hidden warnings are listed under **Settings › Hidden Warnings**, where each can be
unhidden. The warning count in the health strip shows how many are hidden. Hiding changes only what that
person sees; it never changes the grammar, the finding or any other person's view.

## Consequences

Missing capabilities remain explicit. Stored evidence retains precise identity while large
facts files are disposable. People can revisit suppressed advice, and autonomous drivers can opt into only
the declared hold policy without converting grammar preferences into validity rules.

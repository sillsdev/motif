# Motif

Motif is the semantic vocabulary and tooling for proposing, evaluating, and applying changes to a
FieldWorks language project — its lexicon and, above all, its grammar. It sits between **LibLCM** (which
owns the data and is the only authority on it) and **PanGloss** (which parses with the result).

## The unit of change

**Motif operation**:
The smallest durable unit a Proposal is made of, named for its field and its verb —
`grammar/fsFeatDefn/setAbbreviation`. Named for the musical sense: the smallest recognizable unit that
recurs and is developed across a work. This is the hashed vocabulary a digest is computed over, so it
does not churn ([ADR 0013](docs/adr/0013-the-operation-catalog-is-generated-from-the-liblcm-model.md)).
_Avoid_: command, CRUD+ operation, mutation, edit

**Intent**:
A unit of linguistic purpose an author states, which Lowering turns into the several Motif operations
that realize it — `AuthorLexemeForm`, `AuthorFeatureStructure`. What an agent addresses; the verb
surface may churn beneath a stable operation vocabulary
([ADR 0013](docs/adr/0013-the-operation-catalog-is-generated-from-the-liblcm-model.md)).
_Avoid_: macro, template, high-level operation, composite

**Composer**:
The catalogued command that turns one Intent into Motif operations, together with the linguistic policy that keeps
them consistent, such as reusing an existing analysis rather than adding a duplicate. It is named for the intent a
linguist would recognise (`compose-author-stem-name`), never for a field or a language, and it is the same command
whether a person runs it from the command line or an agent calls it as a tool
([ADR 0009](docs/adr/0009-assistants-reach-motif-through-one-agent-api.md)).
_Avoid_: setter, endpoint, builder, wizard

**Phenomenon**:
A cross-linguistic pattern a grammar must express, such as noun class, infixation, reduplication or stem
alternation. Languages are many and phenomena are few, so the Phenomena are the grammar Subjects an agent finds
Composers by; no Composer is written for one language.
_Avoid_: feature (a FieldWorks term), construction, rule

**Archiphoneme**:
A phoneme that an underlying form carries and a rule changes, so it may never appear in the written language, as a
nasal that is `m`, `n` or `ng` by the sound after it. LibLCM has no flag for it and Motif adds none: it is an
ordinary phoneme, found by the same Composers, and a phoneme that occurs nowhere draws an information finding.
_Avoid_: abstract segment, placeholder phoneme

**Underlying form**:
The represented phonological sequence in a parser form, which may distinguish segments, quantity or stress that
running spelling omits. Ordinary FieldWorks morphology and ordered rules retain those distinctions until final
written realization; a parser form stays nonabstract and its phonemes have nonempty representations.
Citation Form may keep the selected source headword
([ADR 0015](docs/adr/0015-phonology-and-allomorphy-are-authored-as-fieldworks-authors-them.md)).
_Avoid_: hidden phoneme flag, empty grapheme, pre-parser folding

**Subject**:
One entry in the closed list an agent searches to find a Composer: what part of a language project the change is
about. The grammar Subjects are the Phenomena; the others are lexicography and description, such as senses and
definitions, example sentences, a grammar explanation, or texts and their analyses. Each Composer declares the
Subjects it serves, and a new Subject enters the list with its first Composer.
_Avoid_: topic, category, area, tag

**Lowering**:
Turning one Motif operation into the concrete changes that realize it against a particular store.
_Avoid_: compilation, translation, expansion

**Typed operation**:
A named, checked change to one field of one object, such as setting a value, clearing it, or adding or moving a reference.
Every edit, whether it comes from a Record file, a Composer or an agent, is lowered to Typed operations before it reaches a Proposal.
_Avoid_: patch, raw write, setter

**Harmony change type**:
The kind of change Harmony records in a project's change log for one field. Every editable field has one, so that an edit made
through Motif syncs and merges like the same edit made in FieldWorks.
_Avoid_: CRDT op, event type

**Record file**:
One FieldWorks record (a lexical entry, a notebook record, a list item), or part of one, as one text file: its fields in a front
matter, and its main long text as a Markdown body. People and agents edit a Record file and import it, and the differences come back
as a Proposal. Its text form covers rich text, grammar notation and labels; other fields appear in it but change through Typed
operations.
_Avoid_: YAML file, entry file, export

**Rule formula**:
The text form of a rule's structure: what it matches and what it produces, written with phonemes, natural classes, features and
boundaries, for example `[cons] / _ #`, or an affix process's input and output columns. It is how a rule appears in a Record file
and in a diff.
_Avoid_: rule string, rule text, regex

**Proposal**:
A stored, named set of Motif operations that is reviewable as one unit. It owns its attached
Assessments, has a lifecycle, and can be applied to a language project or discarded. A Proposal does
not combine unrelated changes, and belongs to exactly one project: the same change in two projects is
two Proposals, each Applied on its own. The desktop supports several Proposals and comparisons of alternatives; motif-Bible handles one Proposal at a time.
_Avoid_: PR, change set, change group, patch, branch

**Issue** (BI-n):
A planned change or an open question about one project's grammar, kept as a Notebook record in the FieldWorks project and
written by the `issue` verbs ([ADR 0047](docs/adr/0047-issues-and-epics-are-notebook-records-recognised-by-their-own-fields.md)).
An epic is an issue with children. It is separate from a Proposal: it carries no operations and is never applied. An issue is
Open or Closed. A Closed issue is Done, Answered (a question, with its answer) or Dropped (with a reason). A Proposal may
resolve several issues, and an issue may have several Proposals; while Open it shows Draft or Proposed when a linked Proposal
is. An issue has at most one parent, may carry labels, and may link to other issues, Proposals and Guide sections; only a
blocked-by link blocks. It may have a size: the running words it changes, given by hand or counted from saved occurrence
counts; open issues are listed largest first, and no size is not zero. Its number is permanent and never reused, so an expect-file reason may cite it. A Draft or Proposal
carries its own labels and links, kept in the Motif store, and `proposals --label` lists by label. A Request is a question
put to Claude; an issue is not.
_Avoid_: Backlog, Backlog item, ticket, task, Request, hypothesis, Disposition

**Request**:
Something a person asks Claude about by naming it to Claude in Claude Desktop, with an optional note in
the person's own words. A Request targets a Proposal, Comment, Guide section, word, word group or Passage. A Proposal answers a Request; the Request is answered when that Proposal is
finalized, and reopens if the Proposal is withdrawn or superseded before a decision
([ADR 0008](docs/adr/0008-requests-how-a-person-asks-claude-for-a-proposal.md)).
_Avoid_: task, ticket, ask, job, inbox item

**Draft**:
A Proposal that is still being authored: it has an id and a name, and no committed revision yet.
Finalizing does not move it anywhere — it commits the first immutable revision and changes the
Proposal's state. A Draft is therefore a phase of a Proposal's life, never a separate thing kept
somewhere else ([ADR 0023](docs/adr/0023-one-store-beside-each-project-inside-a-byte-budget.md) decision 3).
_Avoid_: working copy, staging area, scratch proposal, uncommitted proposal

**Proposal status**:
Where a Proposal is in its life, in a person's words: **Draft** (still being authored), **Ready** (finalized and
open for review; stored `proposed`), **Deferred** (wanted later, still open), and the closed ones: **Applied**
(final: never reopened or deleted, its Receipts kept), **Declined** (a person said no; stored `rejected`),
**Superseded** (replaced by the Proposal it names) and **Withdrawn** (its author took it back before review).
Lists show open Proposals by default. A declined, superseded or withdrawn Proposal that never applied can be
deleted with its Trials. A reopened Declined or Withdrawn Proposal stays closed until its Draft is Finalized;
discarding the Draft leaves it as it was.
_Avoid_: state, closed-out, archived, cancelled

**Rationale**:
A Proposal's account of what it changes and why, in FieldWorks Markdown, written and revised by people and agents
while the Proposal is open. Finalize requires it, with no checker findings; once Ready, a revision with findings is
refused and the last clean one stays (ADR 0006). It records the Proposal content it was written for, so a reader can see when
later changes have left it out of date. Its earlier versions are kept until the Proposal is decided, then dropped; the
latest stays, frozen. A reply belongs in a **Comment**.
_Avoid_: description (that is Help text), summary, commit message

**Comment**:
A remark attached to a Proposal, shown under its Rationale, in FieldWorks Markdown; its findings never block. A Proposal can have many and they can grow. People can add,
edit and delete any Comment; an agent can only add its own, attributed to it, and cannot change or remove one. Comments
freeze when the Proposal is decided. Vern also records, as a Comment, which choice a person made for a change
that no longer fits. A Comment is a label for readers, not an approval.
_Avoid_: note, review, sign-off, annotation

**Conversation**:
The Comments on a Proposal, where a person and Claude discuss its changes and the decisions still to make.
_Avoid_: chat log, separate discussion record

**Grammar Guide**:
The readable story of a language's grammar, organised into Guide parts and Guide sections. It belongs to the
FieldWorks project and is Motif's grammar sketch. An agent's grammar change cites at least one Grammar Guide section (`--guide`, MCP `guide`; a compose row's `guides` replaces it). Staging refuses an uncited agent change as `guide.cite-required`, and each operation records the cited sections as `guideRefs` provenance. After Send/Receive a project can hold a duplicate Grammar Guide list (FixFwData renames it "Grammar Guide1"). Motif reads both lists and warns, and leaves merging them to a person; it never deletes or merges the duplicate itself, because a duplication mess is better than lost data. A person may cite but need not ([ADR 0044](docs/adr/0044-an-ambiguity-pattern-is-a-guide-item-with-one-child-item-per-concurrent-form.md) D13).
_Avoid_: GDR, Grammar Design Record, ADR

**Guide Sources list**:
The FieldWorks list that holds the sources the Grammar Guide cites. After Send/Receive a project can hold a duplicate (FixFwData renames it "<name>1"). Motif reads both lists and warns, and leaves merging them to a person; it never deletes or merges the duplicate itself, because a duplication mess is better than lost data.
_Avoid_: bibliography list

**Guide part**:
A top-level grouping of the Grammar Guide, such as “Nouns”.
_Avoid_: chapter (a chapter is a scripture Passage)

**Guide section**:
One topic within a Guide part, such as “4.2 Noun plural”, written to the section template. Its judgement calls
live in its Decisions part, never in separate records.
_Avoid_: record, entry

**Guide check**:
Advice about whether the Grammar Guide agrees with the grammar and its examples. Its findings never block a
Proposal or Apply.
_Avoid_: GDR sync check, Guide validation, approval gate

**FieldWorks Markdown**:
The Markdown form of FieldWorks text: a strict profile of Pandoc Markdown, marked by `fwmd: 1` in its front matter,
that people and agents read and edit and that the clipboard carries. FieldWorks still stores the text; the Markdown is
a view of it (ADR 0006, SIL.TextEditing ADR 0028).
_Avoid_: Guide text (for the general format), GDR Markdown, FWMD (in prose), source (for the stored text)

**Guide text**:
The Grammar Guide as FieldWorks Markdown, with sections for How it works, Examples, Grouping commands, Exceptions, Decisions,
Open questions and In the grammar. It uses the same format as other FieldWorks text.
_Avoid_: GDR Markdown, GDR profile, agent Markdown, extended Markdown

**Project path**:
How FieldWorks Markdown names a FieldWorks object in a link: a path in a designed tree of the project, such as
`/lexicon/palit(2)`, always written with the object's GUID. The GUID is the identity; the path is a readable locator that
is refreshed when the object is renamed or moved.
_Avoid_: link kind, object URL, ownership path

**Proposal snapshot**:
A saved copy of the project as it would be after a Proposal, opened in FLEx to look around. It is built from the
Proposal on request and deleted when the Proposal's content changes or it is decided. Edits typed into it are never
applied. Not a **Baseline**.
_Avoid_: preview project, backup, baseline

**Home** (of a project):
Where a project's lexicon and grammar really live: a FieldWorks project (.fwdata), or the full-fidelity
generic LCM record Home for hand analysis under [ADR 0025](docs/adr/0025-motif-bible-is-an-expanded-interlinearizer-on-fw-lite.md).
The latter preserves native identities and fields in a Harmony log; FW Lite models are views. A Proposal
is applied to the Home; bounded hand-analysis annotation commits there directly. The broader architecture
in [ADR 0026](docs/adr/0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md) remains Proposed.
_Avoid_: source (that is the Paratext project), master copy, database, backend

**Build**:
Making what a tool reads, such as the parser's grammar or a FieldWorks project, from a project's Home. A Build
reports problems and never fixes them. It is internal: people see "parser updated" or a problem to fix, not a Build.
_Avoid_: compile, realize, materialize, render, Lowering (which turns one operation into store changes)

**Update baseline**:
Bringing a Proposal up to the project as it stands now, so its changes are checked against the current state. Vern
says **Update to current project**; each change that cannot be carried over then "no longer fits" and offers Use mine,
Use FieldWorks or Fix with chatbot. A person can view both versions and copy from either.
_Avoid_: rebase, refresh, sync, merge

**Finalize**:
To commit a Draft's content as the Proposal's first immutable revision, handing it to a person to review.
Finalizing is not needed to measure a Proposal: a Draft can be Dry Run and Trialled as often as its author
likes.
_Avoid_: finish, submit, commit, publish

**Lexicon import**:
Bringing a lexicon from outside into a project as Drafts, from a LIFT file only. Motif accepts LIFT 0.13 as a clean
superset: standard LIFT wherever LIFT has a place, and a small published set of extensions that each map onto one
FieldWorks field. Other sources are converted to LIFT by tools outside Motif. It is exempt from the gain gate, never
from the no-loss checks ([ADR 0033](docs/adr/0033-lexicon-import-accepts-only-lift-and-lowers-through-composers.md)).
_Avoid_: merge (FieldWorks' LIFT merge is a different thing), JSONL import, dictionary load

**Record file**:
Motif's own edit and bulk format for records (a lexicon entry, a notebook record or a list
item): `motif record export` writes it, a person or agent edits it, and `motif import` plans the edits back as Draft
operations. It lists every value it leaves out, and it is refused whole once the project changes after the export; it
is not an interchange format, and a lexicon from outside still enters as LIFT
([ADR 0033](docs/adr/0033-lexicon-import-accepts-only-lift-and-lowers-through-composers.md) D1).
_Avoid_: export file (Apply's read-back and Trial exports are different), LIFT file, backup

**Attribution**:
The source and licence of imported lexicon data, kept in the project: a short tag `<source>@<revision> <licence>` in
each entry's Bibliography, and one notice in the project's Description. It adds no new FieldWorks field
([ADR 0033](docs/adr/0033-lexicon-import-accepts-only-lift-and-lowers-through-composers.md) D8).
_Avoid_: Citation (review metadata on a Proposal's operations), credit, provenance

**Unknown-author change**:
A pending change whose author Motif cannot tell, for example one staged before authorship was recorded. An agent may remove one only when a person has set `may-remove-unknown-author = true` under `[agents]` in `<project>.motif.toml`; each such removal is noted in the Proposal's Conversation. Agents never edit `[agents]`.
_Avoid_: unattributed change (**Attribution** is the licence tag on imported data), anonymous change

**Citation**:
The source a Motif operation or phonology example was taken from — a section of a published grammar, a
dictionary entry, a corpus passage — recorded as a `source` and an optional `locator` such as a page or
section. It is review metadata:
citing a source, or a different one, never changes what a Proposal does or its intent digest. It names where a
change came from, never who made it ([ADR 0007](docs/adr/0007-a-proposal-has-one-lifecycle-a-conversation-citations-and-one-apply-path.md)).
_Avoid_: author, reference (for a cited source), provenance (the contract field that holds it); the licence tag that travels with imported data is **Attribution**

**Construct**:
One of the ~30 grammar things a Proposal can be about — a stratum, a natural class, an affix template,
a phonological rule. **The unit in which grammar support is staged and delivered**, and hand-authored
because the grouping is linguistic judgement. It used to double as the middle segment of an operation's
name; it no longer does ([ADR 0013](docs/adr/0013-the-operation-catalog-is-generated-from-the-liblcm-model.md)) — that
segment is derived from the declaring class. Construct is now purely about *what work ships together*.
_Avoid_: entity, class, feature

**Rewrite rule**:
A regular phonological rule with an Input and Output of up to eight phoneme or natural-class items each, in order,
with left and right contexts. The two sequences may have different lengths; empty Input means insertion, and empty
Output means deletion. These sequence shapes are proven through FieldWorks' HermitCrab and PanGloss. An Output
segment-list natural class does not choose a member: it applies only the features the members share, so the input segment keeps its own value for every feature the members differ on (an l stays l under {l,w}); this holds for rule Output only. A context item may be optional or repeated, and a context
may name a word or morpheme boundary. A rule can be edited in place, reordered, switched off (disabled) or deleted;
its order is meaning, because a later rule sees the output of the earlier ones. A rule has one or more authored right-hand sides, each with its own Output, contexts, required/excluded rule features
and input categories. They are ordered cases: the first applicable one wins, rather than freely alternating. A multi-member Output
segment-list class does not supply alternatives; author them as alternate forms of the stem. Complete expected-current guards protect outcome
sequence replacement for adding, removing or reordering cases; existing longer sequences read back without truncation. An aligned feature-class Output changes
only its specified features; Output `change` bundles express this explicitly. Alpha variables share a closed feature across Input, Output and contexts through positive or negative
constraints, including single or all-negative references to any declared closed phonological feature with values,
without requiring its use on phonemes. They read back with stored identities so edits preserve sharing; replacing
all Input referrers recreates the constraint when LibLCM collects the old one. A variable confined to repeated
items inside multi-item contexts is refused because FieldWorks' loader cannot discover it; another reference
outside those iterations makes it discoverable. An unrepresentable context
still prevents an editable intent
([ADR 0015](docs/adr/0015-phonology-and-allomorphy-are-authored-as-fieldworks-authors-them.md)).
_Avoid_: sound change (for the stored rule), multi-item rule

**Judgement call**:
A choice the sources leave to the analyst, such as whether an affix, reduplication included, is derivational or
inflectional. Linguistic decisions follow Andy Black's paper and guidance; a judgement call belongs to the person
or agent who makes it, with its rationale in the Guide section's Decisions part. Whatever LibLCM can hold, Motif
allows, and it refuses only an invalid model; Grammar Health and Parsimony advise and never forbid
([ADR 0004](docs/adr/0004-linguistic-decisions-follow-black-and-judgement-calls-are-the-linguists.md)). Changes
to ADRs, `AGENTS.md`, `CLAUDE.md` and this file go straight to `main`, which is how decisions are made visible.
_Avoid_: override, exception, waiver

## Working with texts and grammar

**Diagnostics**:
The views of the grammar's machinery: grammar warnings, Parsimony and parser trace. They are shown
only when a person turns on the Diagnostics switch, which is off by default for each person.
_Avoid_: Polish, Polish stage

**Progress**:
How much of each Passage has approved analyses, guesses or no analysis, shown as counts.
_Avoid_: Matrix, parser score

Retired terms: **Stage of use**, **Grow** and **Polish** are replaced by work through Sources, approving analyses,
the Grammar Guide, Claude and Proposals. **Matrix** is removed; Progress describes work on the texts
([ADR 0001](docs/adr/0001-people-work-through-five-things-diagnostics-are-behind-a-switch.md)).
**Advanced AI mode** and **AI Handoff** are removed: assistant-eligible commands are always available over MCP,
and an assistant reads Motif through its tools ([ADR 0038](docs/adr/0038-advanced-ai-mode-and-the-ai-handoff-are-retired.md)).

**Purpose is not a product term.** Scripture, academic and general audience are design lenses for personas only;
they are never shown to a person or stored.

## Sources and passages

**Source**:
A body of text a person works from, registered once as an item in the project's Sources list in FieldWorks: a Paratext project, a folder of plain-text or JSONL documents, a word list, or a list of non-words. Every Corpus is a Source. The item holds its description, origin, licence and filter, and a stats block Motif refreshes at each Apply. The text itself is read where it is and stays outside the FieldWorks project; only the sentence of a decided word enters it, in the Source's Decisions Text. Judgements about its words belong to the language project ([ADR 0024](docs/adr/0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md)).
_Avoid_: import, corpus copy, home

**Passage**:
One chapter of a scripture Source, which is that Source's Document; for any other Corpus, one Document.

**Segment**:
The unit of text a person reads, approves in and translates by, and the one place an Occurrence sits in. It is the same in every Source and has one ID, which is how a reading is tied to its verse and, later, a verse to its translation. In scripture it is one **normalized verse**: a verse named in Machine's `ScrVers.Original` numbering, whatever versification the Source's own text uses. The ID looks like `MAT 1:2`. A line number means something only with the reference list its file was written against (for the eBible format, its `vref.txt`); it is derived and never stored as an identity. A merged verse keeps the format's `<range>` mark on the lines it covers. In a FieldWorks Text it is the FieldWorks segment, identified by its GUID. In a plain-text or JSONL Document it is a line, identified by its Document's identity and the line number ([ADR 0024](docs/adr/0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md) D19). A Segment is neither a **Passage** (a chapter) nor a Document, and in phonology a *segment* is a sound, which this term does not name.
Segment is the one word for a verse, a FieldWorks segment and a file line; screens and prompts say "verse" to a person. A translation is its own Source, linked to the original by the Segment IDs they share. Scripture inside FieldWorks Texts is not supported. Scripture is not read from FieldWorks Texts; the sentences copied into a Decisions Text are never a Source or a Segment of scripture.
_Avoid_: verse (for the ID), sentence, line (for the identity), utterance, row

**Normalized verse**:
A scripture Segment's ID: book, chapter and verse in `ScrVers.Original`. A verse in another versification is converted to it by SIL.Machine; Motif has no versification table of its own. A verse the list has no place for is reported, never dropped silently.
_Avoid_: standard verse, vref line number, canonical verse

**Context** (in context):
The chapters of a Source the work is about now, written as a range such as `GEN-ROM; 1CO 13-15`.
_Avoid_: scope, selection

**Later**:
Every chapter of the Source that is not in Context.

**Current**:
The one chapter a person is working on. It is kept on their machine and is not shared.

## Evaluating a Proposal

Two different evaluations, deliberately named apart. One asks *does the grammar parse better?*; the
other asks *what would this do to the project?*

**Assessment**:
One immutable measurement of one kind, made by one Assessor under one Assessment scope, returned in raw
form. A parse run is the common kind and PanGloss is the common Assessor, but an Assessment is tied to
neither: a C# HermitCrab or an alignment model asking whether more lexemes align each produce them too.
One invocation of one Assessor yields several — the parses of a subset with each word's parser work and
parse time, correctness against manual analysis, phonology examples. A Trial summary is a measurement like any other. Immutable once written, so it
has no lifecycle of its own — the Job that produced it has the states, and *current* is a pointer the
project holds rather than a state the Assessment carries. Motif stores Assessments and compares them; it
never renders a verdict from one. A Proposal review report presents this evidence at summary, failures and
full levels. Its red flags state observed regressions, not a verdict; their absence means only "not bad",
never "good". Incomplete evidence is labelled Incomplete, not Failed
([ADR 0021](docs/adr/0021-a-trial-review-report-has-three-levels-and-no-verdict.md)).
_Avoid_: parse report, evaluation, score, verdict, PanGloss run

**Assessor**:
What produces an Assessment — PanGloss, a C# HermitCrab, an alignment model. Two Assessments may only be
compared when they share an Assessor, which is what stops an alignment score being subtracted from parse
coverage.
_Avoid_: backend, engine, provider, plugin

**PanGloss invocation**:
One cancellable execution of a supported PanGloss command, answered with an outcome describing what came
back or why nothing did. What an Assessor uses, not what it is.
_Avoid_: process, subprocess, launch, parser run, shell-out

**Assessment scope**:
What a run was told to do: which words or explicit phonology examples, which Assessor, what to collect,
and what limits to apply — a per-word limit defaulting to about a second, or an equivalent cap on attempts.
Declared per
project and embedded in each Assessment by content, so editing the declaration cannot reinterpret a
measurement already taken. A scope is **context, not a gate**: two Assessments compare by joining on the
word, and a differing engine or corpus annotates that comparison rather than forbidding it.
_Avoid_: profile, config, settings, run options

**Assessment kind**:
What one Assessment measured: **Coverage** (each word's parses, with its **Parser work** and **Parse time**),
correctness against approved analyses, or phonology examples. A closed set, because a Report can only say it
was never given what it needs if there is a fixed list of things it could have been given. Motif keeps no
per-rule or per-morpheme cost: that is **Parser diagnosis**, and PanGloss answers it.
_Avoid_: type, category, measure, metric

**Parser work**:
The measure of how much the parser did for a word, a rule or a whole run: every unit of work PanGloss reserved while
parsing, shown as a percent change against the Baseline, for example "about 12% more parser work". "This grammar takes less work to parse the words" means fewer parser work. The
**parser work limit** is the per-word bound on it, 20,000,000 by default. It counts the same quantity, not analysis attempts.
PanGloss's own names (`work_steps`, `--step-cap`) stay where Motif reads or passes them. The speed light is green, yellow or red; its hover may show the parser-step count.
_Avoid_: work steps, steps, step cap, step limit, attempts

**Parse time**:
The wall-clock time the parser took for one word. With **Parser work** it is one of the only two cost numbers Motif keeps per word; being noisy, it is shown and never compared between runs.
_Avoid_: latency, elapsed, duration, timing

**Parser diagnosis**:
Finding out why the parser is slow or misbehaving. PanGloss owns it: Motif's part is to hand over the grammar and the **Proposal** with a short informal report, and it keeps no deeper statistics of its own.
_Avoid_: profiling, perf analysis, timing analysis

**Memory budget**:
How much managed memory a Motif process may use for its own work: 1 GB on top of its first open of each project (by full path). Opening the same project again counts against the budget, so a forgotten copy is caught. Going over it ends the command with a refusal that names the operation; it is never a silent kill.
_Avoid_: memory ceiling (that is PanGloss's limit), heap limit, OOM guard

**Parse completion**:
Whether the parser finished its declared search for a word, independently of how many analyses or
approved matches it found. An interrupted search remains incomplete even when it found every approved
analysis, independently of completion for the other words in the same Assessment.
_Avoid_: first match, success, correctness

**Approved expectation**:
All distinct approved morphologies of a Wordform, with each approving Occurrence retained as evidence.
Every distinct morphology is expected; finding one reading does not cover the others. Choosing one place
assigns nothing elsewhere. Legacy native Approved Opinions remain type-level expectations without invented
Occurrence approvals.
_Avoid_: the approved analysis, any parse

**Candidate**:
An analysis a FieldWorks project holds for a word form that no person has approved or disapproved, whoever
produced it: FieldWorks' parser, its guesser, or nobody. FieldWorks' own name for these is "Analysis
Candidates", and it offers them in texts as guesses, coloured tan. A person sees a candidate as
**Unknown**, the Opinion FieldWorks' User Opinion menu gives it. One of the five things a project
can hold for a word that Motif compares an Assessment against: not present, candidate, approved,
disapproved, or an incorrect spelling. FieldWorks' parser re-judges candidates whenever it runs, and deletes
one it no longer produces unless a text uses it.
_Avoid_: not approved, present, unapproved analysis, no-opinion analysis

**Passed over**:
A Candidate the parser produces for a word form whose approved occurrences all chose a different analysis. It ranks below
Unknown and above Disapproved, and is reviewed first, because it is the main sign that the grammar produces too many
readings. It is computed, never set by a person, so it is not an Opinion.
_Avoid_: rejected, outvoted, other-approved, wrong

**Opinion**:
A judgement by a person or by the Motif assistant on one analysis, in FieldWorks' words: **Approved**, **Disapproved** or **Unknown**. A person's Opinion is recorded by FieldWorks' default user. An **Attestation** is the Motif assistant agent's approving evaluation and is shown and counted apart from a person's Opinion, as FieldWorks keeps the parser's apart. Opinion alone means a person's. Shown with FieldWorks' colours (cyan, red, brown) and always with a letter and glyph too, never by colour alone. A staged change of Opinion is read "now → after Apply", never as an Opinion of its own.
_Avoid_: rejected, grade, verdict, no opinion, status

**Attestation** (to be renamed **Agent Approval**, [ADR 0009](docs/adr/0009-assistants-reach-motif-through-one-agent-api.md) D1):
The Motif assistant's approving evaluation of one analysis that no person has decided, recorded by the Motif assistant agent, a non-human FieldWorks agent kept apart from a person's Opinion as FieldWorks keeps the parser's apart. For a word FieldWorks does not hold, it is kept in the Motif store; once D16 of ADR 0024 is built, its record is a paragraph in the Source's Decisions Text. It is never protected as approved: losing an attested reading is an Alert, not a regression, until a person Promotes it. "Attested" names only this tier; a person's Approved analysis is an **approved** word, never an attested one.
It is about a reading, not a place: the machine's choice at one place is a **Pick**, never an Attestation.
_Avoid_: Assistant Opinion, AI opinion, draft opinion, Approved (on its own, for an agent's)

**Pick**:
The machine's answer at one Occurrence: one reading, or "none of these fits" (a place with no reading, counted on its own and listed in the Guide as a likely missing meaning; a person's own answer wins), made when no person has approved a reading there and no Ambiguity Pattern covers the word. It lives in Motif's own data and can be recomputed, is shown and counted apart from a person's approval, and a person's choice always wins. A Pick marked weak (thin evidence) is reviewed first. It is not an Opinion, an Attestation or an Objection, and it never makes a doubled word accounted for. Decided, not built ([ADR 0048](docs/adr/0048-each-place-gets-one-reading-the-machine-picks-and-dont-care-is-an-explicit-pattern.md)).
_Avoid_: guess (the FieldWorks word for an unapproved Occurrence's shown reading), Attestation, machine approval, auto-approval

**Objection** (to be renamed **Agent Disapproval**, [ADR 0009](docs/adr/0009-assistants-reach-motif-through-one-agent-api.md) D1):
The Motif assistant's disapproving evaluation of one analysis that no person has decided, recorded by the Motif assistant agent. It is the counterpart of an **Attestation**. It is never protected as a person's Disapproved: losing an objected reading is an Alert, not a regression, until a person Promotes it. While it stands, an Ambiguity Pattern cannot excuse the word, unless a person has Approved that reading: a person's Approved overrides an Objection for excusal. The Objection stays on record, and a person can still Promote it to Disapproved.
_Avoid_: Assistant Disapproval, agent rejection, AI veto, flag

**Promote**:
A person adopts Attestations or Objections as their own Opinions (Approved or Disapproved), one at a time or a signature group at a time. Each becomes a person's Opinion in FieldWorks. A corpus word is already in its Source's Decisions Text, where a new paragraph records the person's decision.
_Avoid_: Endorse, accept, ratify

**Approve** (an Occurrence):
FieldWorks' interlinear action, kept for its meaning: choose the analysis one Occurrence has, which also
approves that analysis. It works the same in a Text and in a Corpus. An Occurrence nobody has approved shows
a **guess**. Approving never overrides a Disapproved Opinion; it shows the conflict instead. Hand analysis
is immediate annotation; existing staged analysis actions retain Review and Apply. General Approve elsewhere
is a separate counted action. Ctrl+E instead uses `CurrentChapterOrTextBareEitherCase`: only bare attachments
in the current chapter or containing Text, in either case, preserving existing analysis/gloss attachments.
_Avoid_: place judgement, confirm, accept, reject (at an Occurrence)

**Hand analysis**:
An asserted intended reading of one Occurrence as ordered pieces, with optional lexical links, glosses and
category; recording it approves that Occurrence. `LexiconPolicy` defaults to `AnalysisOnly`; the explicit
`SyncSinglePieceGlossAndCategory` mode synchronizes the one-piece gloss and category within approval.
_Avoid_: Proposal, parser reading

**Piece**:
One ordered position in a hand analysis with a request-local `pieceKey`, optional `variantRef`, typed form
and morph-type markers. Allomorph, sense, grammatical info and inflectional type links are independently
nullable; the piece key is not a native bundle GUID. Marker defaults follow the project's type list and
FieldWorks disambiguation; unknown markers retain their spelling and use the project's stem GUID.
_Avoid_: entry, token

**Set (an analysis)**:
The action that chooses what FieldWorks will hold for one analysis: **Approved**, **Unknown**,
**Disapproved** or **Remove**. Its menu says **Set analysis**; **Opinion** names the value, not the
action. The count of readings beside a word opens the word panel, the one place a reading FieldWorks
does not hold is chosen and approved. Both stage changes for Review and Apply; **Undo** takes back a staged change. The count remains **N changes**.
_Avoid_: Fix, Opinion as the action name

**Read**:
A word the linguist has looked at in Motif. Its opposite is **Unread**. It is kept in the Motif store and never sent to FieldWorks. It clears on its own, by the same fingerprint rules as a pending change: a new PanGloss result for the word, a change to its FieldWorks analyses or opinion, or a change to the sentence it was read in.
_Avoid_: reviewed, checked, seen, approved, needs a look

**Parser agreement**:
Whether the current Assessment still produces what FieldWorks holds for a word, judged by the same-analysis
rule of [ADR 0020](docs/adr/0020-a-job-produces-assessments-and-scope-decides-comparability.md): agreeing (an approved analysis
the parser still builds, or a disapproved one it no longer builds), a conflict, or a suggestion (the parser
builds an analysis FieldWorks lacks). A word whose search did not complete, was skipped or was not assessed
has no agreement either way — an unfinished search never shows that the parser does not produce something.
_Avoid_: match, parse success, coverage, correctness

**Uncertain**:
A staged Opinion change whose sentence changed underneath it: after a Refresh, some word in the same
sentence line of the Text is different. It stays staged but cannot be applied until the linguist looks again
and removes it, staging it again if it is still wanted. Distinct from a change that no longer fits, where the analysis itself moved.
_Avoid_: stale, drifted, invalid, conflict

**Remove analysis**:
Deleting one stored analysis from the FieldWorks project, staged like any other pending change and shown
"now → removed". One analysis may be used by many places in the Texts, so Motif shows them before Apply.
Cancelling any staged change is **Undo**, never Remove.
_Avoid_: undo, discard, reject, clear

**Correctness**:
An Assessment kind measuring whether the parser reproduces the morphology of a word form's approved
analyses, without claiming agreement about sense or word-level category. Its findings are separate from
whether the word's search completed.
_Avoid_: parse success, grammar coverage, first match

**Difference**:
A saved comparison of one Trial's before and after parses for one Text, set against the Approved
expectations in the Baseline the Trial measured ([ADR 0021](docs/adr/0021-a-trial-review-report-has-three-levels-and-no-verdict.md)).
It is a standalone result, not an Assessment kind: it cites the Trial's two Assessments by id and carries
every fact it needs by value, so it does not keep them alive. There is one per Proposal, Text and reference
(a person's decisions or a program's), so several sit side by side, and a new one replaces only the one for the same
Text and reference. A small summary lasts as long as its Proposal; the per-word detail is dropped as soon
as the Proposal is applied, rejected, withdrawn, superseded or deferred, and a deferred Proposal can make it again. The `delta.*` codes on the wire are stable
identifiers, not vocabulary.
_Avoid_: diff, delta, grammar delta, score change, improvement

**Trial summary**:
The older whole-Trial comparison, joined on the word and stored as an Assessment of kind `Difference`.
It stays as it is and is not extended; a Difference is the newer result (read Trial comparisons with
`motif proposal trial` and `motif query readings`).
_Avoid_: Difference, grammar delta

**Dry Run**:
What a Proposal would do, computed by applying it to a throwaway copy of the project and reading the
effects back from the engine — never by predicting them. The live model is not mutated
([ADR 0017](docs/adr/0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md)). A Draft can be Dry Run as well as a revision;
the result is identified by the content it ran against, so editing the Draft afterwards leaves it describing
the earlier content.
_Avoid_: assessment, preview, plan, simulation

**Store budget**:
The housekeeping target for a project's Motif store, 100 MB, with a larger target for the per-user folders of
runs, sources and Baselines ([ADR 0023](docs/adr/0023-one-store-beside-each-project-inside-a-byte-budget.md)); neither
is a guaranteed physical ceiling. A Proposal releases unneeded computed evidence at committed close or after
seven days without Proposal activity even while open, keeping authored content and written summaries with bounded
examples ([ADR 0023](docs/adr/0023-one-store-beside-each-project-inside-a-byte-budget.md)).
Primary Corpus files and metadata have no size cap and are never evicted; stored per-occurrence analysis follows
computed-evidence retention, while its frozen language summary tables remain durable history
([ADR 0024](docs/adr/0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md)).
_Avoid_: quota, disk limit, cache size

**Proposal activity**:
An authored edit or a Dry Run, Trial or Assessment run against a Proposal; viewing or reading stored results
does not count. It determines the seven-day retention of that Proposal's computed evidence, independently of its
status ([ADR 0023](docs/adr/0023-one-store-beside-each-project-inside-a-byte-budget.md)).
_Avoid_: last viewed, last opened, access time

**Baseline**:
A saved, minimal, file-backed copy of a project's grammar and lexicon, from which Motif can make many independent
Dry Run scratches. It holds what a Proposal changes and what the engine needs to reproduce its behaviour, but not the
Evidence it is measured against, and no linked media bytes. A Baseline is replaced explicitly, not merely because time
passed. It may be captured from a project FieldWorks holds open, in which case it is the state as of FieldWorks' last
save ([ADR 0020](docs/adr/0020-a-job-produces-assessments-and-scope-decides-comparability.md)).
_Avoid_: snapshot (a Proposal snapshot is a different thing), backup, session cache, live model

**Evidence**:
The scripture chapters (read from Paratext) and the approved occurrences a Proposal is measured against. It is always current: it follows Paratext edits and
new approvals, and carries a version. A Trial records the Evidence version it ran on; a result from older Evidence is
shown as outdated and is rerun for the changed words only.
_Avoid_: test data, corpus (a Corpus is unapproved material), baseline, evidence set (a different thing: one named body
of measured results)

**Trial**:
One attempt at a Proposal on a throwaway copy of the project, producing both a Dry Run and one or more
Assessments — what it would do, and how well the result parses. Started whenever an author wants to
know, at no cost to the Proposal's state: a Trial freezes nothing, edits continue afterwards, and a
Proposal may have many at different points in its life. What a Trial measured is identified by the
content it ran against, so two Trials either side of an edit are distinguishable and comparable.
A Trial parses the Proposal's Affected Set and a seeded canary from outside it, or every word of the Texts and the corpus:
with `--scope all`, and by default when the project's records do not say that finding the set pays for itself. It freezes which universe it parsed, how many words and why, and never silently parses fewer; a set
Motif cannot compute soundly falls back to the whole corpus and says so.
_Avoid_: run, attempt, test, experiment, evaluation

**Dropped grammar**:
Grammar the parser leaves out with only a warning, so a Trial parses and looks fine while the grammar is weaker
than the Proposal says: an environment it cannot read, an allomorph it cannot segment, an entry with no usable
form. Every Trial checks for it. The Trial is *clean* only when that check ran and found none in what the
Proposal adds or edits; it is not clean when it found some, and also when the check did not run, did not
finish, or could not compare with the Baseline's own check. "Clean" says nothing about the Correctness numbers,
which a Trial reports separately. Apply refuses a Proposal that is not clean, and a person can try again for
one whose check did not finish; `--force` on the command line applies in spite of it. Check findings, which the
parser reports for a rule it keeps as partial or for data that is missing, leave nothing out and do not count. A
finding the Baseline already had is counted but does not make a Trial unclean, except one of the listed drops on an
object the Proposal edits.
_Avoid_: lost grammar, silent drop, dirty Trial

**Ambiguity Pattern**:
A Guide item, owned by the section that explains an ambiguity, that names two or more Concurrent Forms: the alternative
morpheme sequences a word's readings differ by once the shared morphs are stripped. It is an "accept these doublings"
signal from a person or the assistant, not a claim about how the language works, and it never reaches the grammar or
the parser. It is stored in the Grammar Guide with links to the exact analyses, is immutable, and is retired by a mark,
never deleted by Motif
([ADR 0044](docs/adr/0044-an-ambiguity-pattern-is-a-guide-item-with-one-child-item-per-concurrent-form.md)). It also says "we don't care which": counts and alignment treat its alternatives as one item, such as "you (singular or plural)", for one word or a class
([ADR 0048](docs/adr/0048-each-place-gets-one-reading-the-machine-picks-and-dont-care-is-an-explicit-pattern.md)).
_Avoid_: ambiguity rule, ambiguity class, homophony set

**Doubled word**:
A word with two or more readings. Readings equal in everything the parser reports (entry, grammatical info, sense, form, features and the order of the morphs) are one reading wherever Motif counts or compares them. A query also keeps readings apart that differ only in where the morphs sit on the word or which template slot they fill, which a Trial does not record.
_Avoid_: ambiguous word, homograph, duplicate

**Accounted-for** / **Unaccounted** (doubled word):
A doubled word is accounted for when all its readings are approved or attested, or when an applied Ambiguity Pattern covers its variation. A person's Disapproved Opinion on one of its readings stops a pattern excusing it, and so does an Objection on a reading no person has Approved. Any other doubled word is unaccounted. A **Pick** is none of these and never accounts for a doubled word, so a grammar fault such as a duplicate entry stays on the unaccounted list.
_Avoid_: resolved, disputed, contested, explained

**Pattern-only word**:
A word that has one of an Ambiguity Pattern's forms but parses only one way, so the pattern does not double it. It is information, never a warning.
_Avoid_: orphan word, half match

**Concurrent Form**:
One alternative of an Ambiguity Pattern: a child item whose line is the links of its analyses in surface order joined
by `+`, or `(none)` for the alternative that is only the shared morphs.
_Avoid_: reading (a reading is one parse of a word), variant

**Grammar Guide evidence genre**:
The Genre "Motif: Grammar Guide evidence", which marks a Text the assistant built as evidence for a Grammar Guide section. Its words are left out of corpus counts.
_Avoid_: evidence text marker, evidence prefix

**Harvest genre**:
The Genre "Motif: Harvest", which marks a harvested Text. Its words still count in corpus counts.
_Avoid_: harvest marker, harvest prefix

**Evidence set**:
One named body of measured evidence a page or command reads: the Baseline it was measured against, its
root Coverage Assessment, the later re-runs that replace some of its words, its Correctness
measurements, its grammar check, and where it came from, the project or a Trial. The project's
current evidence set and a Trial's have the same shape, so a page cannot tell them apart.
_Avoid_: context, source, data context, snapshot, Evidence (that is the input, not the measured result)

**Looked at**:
A review mark a person puts on one change in a Proposal with Keep, or by stepping past it with Next.
Kept in the Motif store, never in the Proposal; it clears when the change's content or the Trial evidence
it was judged against changes. Nothing records who looked.
_Avoid_: reviewed, accepted, approved, seen

**Keep** and **Undo** (of a change in a Proposal):
Keep marks a change looked at and leaves the Proposal as it is; Undo removes the change and every change
that declared it depended on, which makes a new revision. Neither is Accept or Reject: nothing is
approved, and an undone change is gone rather than refused. Undo exists only before Apply.
_Avoid_: accept, reject, approve, discard

**Preflight**:
The final non-mutating comparison against the live model immediately before Apply. It proves that the
measured evidence still matches the project; it is not the earlier, reusable Dry Run.
It runs per change as well as per Proposal: each change carries the wordform and analysis identities it
touches and the Baseline token it was made against, and a change whose inputs are gone or different fails
and blocks Apply. Apply runs it itself.
_Avoid_: dry run, assessment, validation pass

**Readiness**:
Whether a Proposal has enough evidence to apply. Normally a Trial of its Affected Set covers its current
content and project state and shows no regression; a judgment-only Proposal needs no Correctness when its
current bound Dry Run confirms that its effects are limited to the bounded Notebook judgment writes. Every
Apply passes this evaluation: it needs a bound Dry Run anchor and no Readiness
reasons, unless forced. Readiness is computed from evidence, never granted by a person, and `--force` applies
in spite of it.
_Avoid_: approval, sign-off, review, gate

**Drift**:
The condition where the project has moved since a Dry Run was computed, so the Dry Run no longer
describes what applying the Proposal would do. Applying one Proposal drifts every other Proposal's
evidence that was measured against the earlier state; evidence counts only for the same content and the same
project state. Finalizing unchanged content does not drift it.
A single change drifts too, when FieldWorks has saved since and something it was made against is gone or
different. Vern says such a change "no longer fits".
_Avoid_: staleness, conflict, merge failure

**Apply**:
Writing a Proposal's changes into the FieldWorks project, a person's act or, in Autonomous mode, an agent's act
that needs a green **Gate**, and always one-way: Motif has no unapply. To test before it, a person
has Proposals, Dry Run and Trials ([ADR 0017](docs/adr/0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md),
[ADR 0017](docs/adr/0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md)).
_Avoid_: commit, save, publish, roll back

**Apply Authorization**:
The check every Apply passes: the Readiness evaluation (see **Readiness**).
It refuses another Proposal while the pending-changes Draft holds unapplied changes.
It is not a grant or a credential, and it is not anyone's approval — nothing in Motif authorises an Apply.
_Avoid_: approval, token, permission

**Conflict**:
A loud, derived condition in which the language project's applied history and the Motif store disagree
about a Proposal. It is shown ahead of ordinary workflow states until a person resolves it, but it is not
itself a Proposal lifecycle state.
_Avoid_: drift, merge conflict, failed assessment

**Receipt**:
The record that one Proposal was applied to one project, naming the before and after state. The
durable edge in a project's history. It names whether a person applied the Proposal or an agent did
in Autonomous mode, and carries a short message. A person's message defaults to the Proposal's label, so
they can later recognise what they did; an Autonomous Apply must give one.
_Avoid_: application receipt, success result, audit log

**Parsimony review**:
An advisory Report that offers specific grammar recommendations along two named axes: parsimony and
restrictiveness. Each recommendation states its evidence tier, scope, and limitations; it does not decide
whether a grammar is good or a change may be applied ([ADR 0022](docs/adr/0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md)).
_Avoid_: grammar fitness, grammar score, health check

**Parsimony recommendation**:
A specific Parsimony finding about one grammar object or group, tied to its exact identity, evidence, and
recipe or stated limitation. Its evidence digest is separate from its stable finding identity.
_Avoid_: lint, warning, verdict

**Attested gain**:
A word that newly parses under a Trial and is in the project's texts or carries an Approved analysis. A word
that newly parses only as a generated probe form is a generated gain. The Trial report keeps the two apart and
sets attested gains against the grammar size delta, the objects a Proposal adds by kind; its advisory gain gate
reports when too many objects buy too few attested words ([ADR 0021](docs/adr/0021-a-trial-review-report-has-three-levels-and-no-verdict.md)).
_Avoid_: gained words (unqualified), coverage gain

**Measure**:
One fixed Parsimony check registered in a Motif build, such as repeated ad hoc prohibitions or a reviewed
negative that still parses. It names the axis it serves, the evidence it needs, and its Recipe; the
`parsimony measures` command lists them. A Measure may be defined by a query record shipped in the build. Not the verb "measure" for what an Assessment or a Trial does.
_Avoid_: rule, lint, check (alone), metric

**Query**:
One read-only run of subject, state, where, group, select and page over any grammar state.
_Avoid_: view, search

**Measure group**:
One of the two sets the registered Measures fall into, chosen by what a Measure reads: the Grammar group or the Text
group. `parsimony --group grammar|text|all` runs one or both. A group is not a score
([ADR 0022](docs/adr/0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md)).
_Avoid_: tier (alone), suite, profile

**Grammar group**:
The Measures that read only the grammar and need no Texts, no Selection and no Assessment. A Grammar-group run
captures a Baseline itself when none is current. It may still abstain on incomplete grammar facts.
_Avoid_: static group, automatic group

**Text group**:
The Measures that read Approved analyses of chosen Texts or a parser Assessment of them: the text and parser tiers.
It runs on the Parsimony Selection.
_Avoid_: manual group, evidence group

**Parsimony Selection**:
The saved Selection of Texts a person chose by hand for the Text group, reused by every Text-group run until
changed. It is separate from the Default Selection, though both use the same stored Selections. When it is not
configured, running both groups runs the Grammar group and says once how to configure it.
_Avoid_: Parsimony corpus, test set, Default Selection (a different saved choice)

**Recipe**:
The guidance attached to one Measure: what a finding means, which evidence supports it, what a
person may reasonably fix, keep, ask or defer, and the update a Draft can stage for it. A recommendation
without a Recipe states what information is missing instead.
_Avoid_: fix, autofix, script, playbook

**Kept view**:
A drill-down result a Parsimony finding points to, computed while the grammar facts were still open and stored with
its bundle. The facts are then discarded, so a view no finding points to answers "not kept" and needs the measures run
again ([ADR 0022](docs/adr/0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md)).
_Avoid_: cached view, frozen facts

**Parsimony note**:
An information line in a Parsimony review that is never a recommendation: either a check that could not look
(for example, no Approved words in the Parsimony Selection) or an authored statement that has no effect on parsing.
It never reads as clean and never asks for a decision.
_Avoid_: warning, issue, skipped

**parsimony**:
The axis that favors fewer or less-duplicated grammar statements while preserving the known valid readings.
It is distinct from restrictiveness, which concerns how narrowly a statement licenses forms.
_Avoid_: simplicity score, rule count alone

**restrictiveness**:
The axis that favors the narrowest grammar statement that still accounts for known valid forms and excludes
explicitly forbidden readings. An unattested form is not a negative without a declared universe and suitable
negative evidence.
_Avoid_: over-generation score, missing-text form

**Reviewed negative**:
A human-confirmed forbidden form or reading used as negative evidence. A FieldWorks Disapproved analysis is
a negative for that reading only, not for the whole word.
_Avoid_: rejected word, parser failure, absence

**Ruling**:
A person's durable choice for one Parsimony recommendation: fix, keep, ask, or defer. Ruling alone means a person's; an
agent's is an **Agent Ruling**, and a Ruling always wins over it. It is tied to the
recommendation's exact identity and relevant evidence; new relevant evidence brings the item back for review.
Ruling data belongs to the FieldWorks project as Notebook judgment revisions
([ADR 0003](docs/adr/0003-motif-writes-only-what-fieldworks-can-create.md)).
_Avoid_: approval, Apply authorization, dismissal, disposition (now a word's final state, see **Disposition**)

**Agent Ruling**:
An agent's choice for one Parsimony recommendation, with the same four values as a **Ruling** and less weight. Keep or
defer moves the recommendation to a visible, counted group, "set aside by an agent". It never replaces, revises or
retracts a person's Ruling, and new relevant evidence brings the recommendation back. Decided, not built
([ADR 0022](docs/adr/0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md) D2).
_Avoid_: suggestion, agent disposition, Ruling (on its own, for an agent's)

**Human judgment**:
A durable choice about a Parsimony recommendation, a human-confirmed forbidden example, or a withdrawal of
an earlier choice. Each revision stays with the FieldWorks project; its reason is optional. A changed reason
does not silently change the decision or its evidence.
_Avoid_: annotation row, suppression flag, approval

**Project initialization**:
The deliberate, confirmed preparation of a FieldWorks project for Motif Proposals. It establishes the place
for durable human judgments once, before any are recorded; opening a project or applying a Proposal does
not perform it implicitly.
_Avoid_: automatic setup, migration, field repair

**Suppressed set**:
The always-inspectable Parsimony recommendations kept or deferred under their exact relevant evidence. Those a person set
aside and those an agent set aside are counted and shown apart.
Relevant new evidence returns a recommendation to the active list with its earlier reason.
_Avoid_: deleted findings, dismissed warnings, hidden items

**Proposal report**:
The one report on a **Proposal**, for a person or an agent, as JSON or Markdown: the grammar change, the
latest Trial's words gained, lost and changed, the parser-work line (the total plus a few words before and
after), and open warnings. Motif has no other report: what a Proposal did is read here.
_Avoid_: Trial report, review report, assessment report, diff, comparison

**Check Run**:
A Report cited as evidence on a Proposal, which freezes its inputs and binds it to the state it was
computed against.
_Avoid_: check, test, gate, validation, CI run

**Selection**:
A named set of word forms to be parsed, listed out in full, with a note of where they came from. Not a query
and not a sample — a person may pick fourteen words with nothing in common, and why they matter is theirs.
A word may be typed rather than found: it need not occur anywhere in the language project, and it is parsed
and measured like any other. A list can be exported from an Assessment, but what is kept is the words, so
nothing has to be re-derived. A Trial does not use one: it measures the Affected Set. Its words are stored in NFD, as FieldWorks stores them, so a Trial and an
Assess of one word agree.
_Avoid_: query, sample, filter, scope, subset, test set, corpus descriptor

**Affected Set**:
The words whose analysis a change can alter, which a Trial measures with a canary sample rather than the whole corpus. Some kinds of change cannot be bounded this way, and their Trials measure the whole corpus. For a Proposal, it is the words it could change: every wordform in the project's Texts and Sources whose analyses could differ between the Baseline and the Proposal's grammar. Motif finds it by screening every wordform twice, once with the Baseline grammar and once with the Proposal's grammar, each marked with the objects the Proposal changes. A word is affected when either screen says a parse may use a marked object. A Trial measures exactly these words, plus a small seeded canary sample from outside them; any change in the canary is an Alert. Extra words are allowed and missed words are not; a change Motif cannot bound gives the whole corpus.
_Avoid_: Regression Selection, working set, sample, touched words, siblings, coverage

**Alert**:
A reading change a Trial flags for a decision: a lost or changed human approval, an unexpected homograph, doubling above the slop share, a change in the canary, and the other kinds the Trial lists first. An Alert is answered by an Answer.
_Avoid_: warning, flag, loud alert

**Answer**:
A recorded decision on an Alert: about one reading change, or a signature group of them, that a Trial found in the Affected Set. It is approve, disapprove or misspelled, with who made it (a person or the Motif assistant) and, where required, a rationale. It is an operation in the Proposal, but not part of its `intentDigest`, which covers the Proposal's grammar operations; Answers are excluded and pinned apart by `answersDigest`, so recording one never makes a Trial stale. At Apply it becomes a FieldWorks evaluation or spelling status, or, for a word FieldWorks does not hold, a record in the Motif store. Once D16 of ADR 0024 is built, Apply records it in a Decisions Text, with an evaluation or spelling status where D16 gives one. A change with no Answer is undecided.
_Avoid_: verdict, waiver, manifest row, expectation, disposition (a word type's final state in a Corpus, a different thing)

**Correction**:
An Answer that overturns a person's decision: disapproving a human-approved analysis, approving a reading a person disapproved, overturning a person's misspelling mark (in FieldWorks or the Motif store), or accepting any other regression. Only a person records one. A Correction the Motif assistant asks for is pending until a person records it, and a pending Correction blocks Apply.
_Avoid_: fix, override, revision

**Corpus Screen**:
A check of every wordform in the project's Texts for which may parse. The FST screen answers *may parse*, *cannot
parse* or *undecided*, and never rejects a word that parses; the interim full parse is exact and answers *parses*,
*does not parse* or *undecided*. The marked screen of an Affected Set is this check with the objects a Proposal changes marked. It is never part of coverage and never "covered"
([ADR 0019](docs/adr/0019-every-parser-run-is-one-contained-pangloss-invocation.md) D8). Its denominator, every
wordform in the project's Texts, is the one grammar progress coverage uses.
_Avoid_: coverage, covered, safe, screen result

**Phonology Example Set**:
A named, immutable revision of explicit underlying forms paired with expected surface forms, declared
generation context and optional Citations. Stored in the project database and embedded by exact revision
and executable content in a Phonology Check. It is distinct from a Selection of words to parse; it adds no
permanent lexical entries ([ADR 0022](docs/adr/0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md)).
_Avoid_: word list, corpus, Selection, gold analyses

**Phonology Check**:
An explicit Worker job that measures a frozen Baseline or candidate against a Phonology Example Set
revision and produces a real PhonologyExamples Assessment. Per-example results are agree, disagree or
unavailable, with completion and source binding recorded separately. A missing expectation is a
disagreement only after a supported check finishes. Stored reads never run a check automatically.
_Avoid_: Trial, grammar check, Readiness check

**PhonologyExamples Assessment**:
An immutable advisory Assessment of supplied underlying forms and authored surface expectations under
recorded generation context, grammar, parser and limits. Agreement measures expected-form membership,
not linguistic correctness or exhaustiveness. Missing context, an empty lexicon, zero examples and
incomplete generation cannot pass. It never satisfies Readiness or changes Apply.
_Avoid_: Correctness, verdict, approved analysis, Apply gate

**Default Selection**:
The Selection a project measures when nobody names another: chosen Texts plus any added words, stored in
the Motif store with the project and resolved to an exact word list and digest on every run. It also records
the per-word parser work limit and its time-limit policy. Chosen in the setup dialog once the project's first Baseline
exists, and changed from Configure. Each Assessment keeps the list and resolved limits it used, so changing
the Default Selection never rewrites what an earlier run measured. "The texts" of a project means the Default Selection's Texts
everywhere, in Assess, Trials and queries. A Default Selection with no lists means every Text; Texts excluded from it stay out, and Texts
added later are in. An explicit subset of Texts is named, never called "the texts".
_Avoid_: default corpus, word set, profile, preset
A Trial does not measure it: a Trial measures the Affected Set, and takes its per-word limits from the default Assessment scope.

**Selection time-limit policy**:
Whether a Selection's per-word time limit follows Motif's estimate for its parser work limit or uses an explicit value
chosen by the person. An unbounded parser work limit has no time limit and no explicit override.
_Avoid_: inferred preference, hidden override

**Overview**:
Where a project stands, read from what the last run stored: the project's counts, Text Coverage, accuracy
against the manual analyses, timing and warnings. The `overview` command shows the
same numbers Vern shows, computed once. A projection of stored evidence, never a trigger to rerun. Its Look First rows are
advice that ranks and links; one names the entries with a stem not tagged with an inflection class, and none of
them stops an Apply, a Draft or an edit.
_Avoid_: dashboard, summary, health, status, to-do list

**Refresh**:
The first of two things a person does to bring Motif up to date with the FieldWorks project: Refresh captures a
new Baseline, then Parse all words measures the saved Default Selection against it. Both steps are started by a
person, never on their own. Motif records when each Refresh happened and when the FieldWorks project had last been
saved, so a person can see how far behind it is. Looking again only re-reads what Motif has already
stored.
_Avoid_: reload, sync, auto-refresh, update

**Trace**:
The parser's own account of what it tried on one word: each step's rule, stratum or template, which subrule
or allomorph fired, the word forms in and out, and where a path died. The only thing in the system that
answers *why* a word did not parse. Costlier than
the parse it describes, because the parser stops collapsing equivalent analyses while tracing — so which
words get one is a decision, never a default for all of them. A Trace that ran out of budget is kept and
marked, not discarded.
_Avoid_: log, debug output, explanation, derivation dump

**Hole**:
A combination the grammar licenses that no analysis exercises. Undecided by construction: it means an
over-broad rule, a missing word, or an unreachable combination, and Motif does not guess which.
_Avoid_: gap, miss, failure, uncovered case

## Where state lives

**Canonical data**:
The FieldWorks language project itself: `.fwdata`, its live LibLCM model, or the full-fidelity hand-analysis
Home preserving native GUIDs, classes, owners, fields and references under ADR 0025. LibLCM remains the
authority on model invariants, ownership and validity; FW Lite models are views.
_Avoid_: source of truth, database, backing store

**Live model**:
A loaded, in-memory LibLCM model representing the project as it is right now, against which Dry Runs
may be prepared and Proposals are applied. The Runner is always handed an already-loaded model; the
FieldWorks adapter or the `net10.0` Host owns loading, saving, locking, and disposal.
_Avoid_: cache, session, connection

**Motif store**:
Project workflow records — Proposals, Drafts, jobs, Assessments, Reports, Receipts, Harvests, the Corpus index,
stored corpus analysis and its durable summaries, and the applied index — live in the project's paired sibling
database. Primary Corpus files and their metadata sidecar live under the project folder's `corpora/` directory
([ADR 0024](docs/adr/0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md)). Parsimony Report bindings are stored here,
but reviewed negatives and rulings remain durable data in the FieldWorks project. File-backed
Baselines and disposable parser and grammar-analysis artifacts live separately under the Motif worker root, which defaults on Windows to
`%LOCALAPPDATA%\SIL\Motif` and can be changed with `MOTIF_WORKER_ROOT`. Content digests identify
immutable intent and evidence, but neither storage location is content-addressed. This workflow database has no merge
engine or replication; the full-fidelity hand-analysis Home is a separate canonical store with namespaced
annotation anchors and audit. The Machine store holds what belongs to the installation rather than to a
project. When a person opens a project whose store has an older schema, Motif builds a fresh one and carries everything a person or agent wrote
(Proposals with Drafts, Receipts, their labels and links, word opinions, review marks, selections and more); what
Motif recomputes (Trials, Assessments, Baselines, jobs, caches, indexes) is dropped, after `open` has said so and been
told to (`--delete-saved-results`) when saved results would go. No other command upgrades a store. The old store is moved aside, the last three kept, for `motif store restore`. There are no per-version upgrade steps.

**Corpus analysis**:
What Motif keeps about a linguist's own corpus while a grammar is built: each Occurrence's analysis, bound to its
project, Document and the grammar, parser and packs that produced it, with summaries and history a linguist reads.
It belongs to one project and lives in the Motif store
([ADR 0024](docs/adr/0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md) D10).
_Avoid_: cache, parse cache

**Deployable cache**:
A reusable result keyed by word form and the grammar, pack or parser that produced it, with no project or corpus
behind it, that any app (Vern, Paratext, a web app) can reuse. PanGloss owns every one
([ADR 0049](docs/adr/0049-deployable-tech-lives-in-pangloss-and-grammar-building-lives-in-motif.md) D1); Motif may read
one but never keeps its own.
_Avoid_: corpus analysis, store
_Avoid_: proposal store, change store, database, repository, queue

**Store relocation**:
Pointing a Motif store that was copied or moved with its project at the project's new path, with `store relocate`
([ADR 0023](docs/adr/0023-one-store-beside-each-project-inside-a-byte-budget.md)).
It happens only when the new path holds the same project (same LibLCM project GUID where the store or the old file
gives one), after confirmation and with neither the project nor the store held, and the store records the old path,
the new path and the time. It does not move a Home or any file; it changes which path the store is registered to.
_Avoid_: re-home, rehome, adopt, repair

**Machine store**:
The single database for one logged-in user, holding what belongs to the installation rather than to any
project: the Known projects, and the usage log of the Motif API's own calls. It is deliberately small.
Machine-wide exclusion — PanGloss capacity and the single-runner guarantee — is not kept here but in
named operating-system mutexes, because the kernel releases those when a process dies.
_Avoid_: global store, config, registry, settings, central database

**Known project**:
A language project this installation has been pointed at, recorded in the Machine store when a command
names it. The list is what lets the Motif job runner find work in a project it was not launched with. A
Known project whose file has gone is forgotten rather than reported.
_Avoid_: registered project, workspace, recent project, project list

**Queue order**:
The position a job holds in the single ordered run of work across every Known project. It is stored,
not derived from when a row last changed, so moving a job changes what runs next rather than only what a
list displays ([ADR 0023](docs/adr/0023-one-store-beside-each-project-inside-a-byte-budget.md) decision 6).
_Avoid_: priority, rank, position, sort order

**Motif job runner**:
The one on-demand process for a logged-in Windows user that takes work which must outlive a command —
durable jobs, project queues, Baseline refreshes, and PanGloss orchestration. It claims work from the
paired database; nothing sends it requests, and it answers none. It never owns a FieldWorks user's live
`LcmCache`. Called *the worker* in documents written before 2026-08-26, when it also served a named-pipe
protocol that [ADR 0018](docs/adr/0018-one-command-catalog-behind-the-cli-window-and-mcp.md) withdrew.
_Avoid_: server, service, daemon, project host, worker

**Motif API**:
The typed command catalog every front end calls, and the `motif` executable's `--json` rendering of it. The
CLI is how everything outside Motif's own process reaches the catalog — AI agents, scripts, tests, and a
separate FieldWorks alike — and it stays the complete front end: every catalogued command has a verb. Motif's
own application calls the same catalog in-process, which is Motif calling Motif, not a foreign host loading
Motif's internals; a separate FieldWorks still only ever runs a `motif` verb and reads its JSON. There is no
wire protocol.
_Avoid_: wire protocol, worker protocol, endpoint, RPC

**MCP server**:
The `motif mcp` process through which an AI assistant reaches Motif's typed commands as tools. It is the
Motif API presented as Model Context Protocol tools, not a second API: every tool is a catalogued command,
each tool names its project by Known project name or recorded path, and the server offers
the same operations as the CLI, Apply included; only unattended Autonomous Apply stays
outside it (owner decision, 2026-12-01). It is how Consultant mode works; Autonomous mode usually uses the CLI.
_Avoid_: agent server, AI endpoint, Motif service

**Consultant mode**:
An AI consultant works with a linguist through the MCP server. It may build, Trial, Dry Run and Finalize
Proposals, and queue them Ready, but it never Applies. Nothing reaches the language project without the
linguist knowing.
_Avoid_: supervised mode, MCP mode, linguist mode

**Autonomous mode**:
An AI acting as an autonomous linguist through the CLI, usually started by a developer to take a grammar
from source to working parser. It may Apply. It never forces past Readiness, and it applies only when the
project's **Gate** is green.
_Avoid_: auto mode, unsupervised, API mode, "the API" for the CLI

**Autonomous audience**:
The commands that exist for an Autonomous-mode run, named as one audience in the command catalog and listed in help:
the draft lifecycle of the run's own Drafts, project creation, store upgrade and relocation, and scratch work. A
person declares it explicitly with `MOTIF_AUTONOMOUS=1` or `--autonomous`, apart from the developer-commands switch, which keeps only true developer diagnostics. Every CLI verb is an MCP tool except the owner's explicit list, which `HumanOnlyListTests` pins: approvals (`remove-analysis`, `source approve`, `parsimony negative confirm` and `retract`), Apply and store restore (`apply`, `apply --all-pending`, `apply --proposal`, `store restore`), `delete --proposal`, and edits to the `[gate]` policy (a file, no verb). `remove-pending-change` is not on it: an agent removes a pending change only when an agent staged it, and a change a person staged or whose stager is not recorded is refused naming those changes (owner decision, 2026-12-05). A lane worker does its whole part through MCP and the lead approves, gates and Applies through the CLI. A Draft and a Proposal record who created them; over MCP a caller discards, defers, undefers or supersedes only its own, and another caller's is refused with `proposal.not-yours` naming the creator (owner decisions, 2026-12-01 and 2026-12-02). The Developer surface and the `compose-*` editors opted out with `ExposeAsAgentTool = false` stay off MCP. The same switch also makes `apply` an Autonomous-mode Apply, which requires a green Gate and `--message`.
_Avoid_: developer commands, developer surface, agent commands

**Gate**:
The project's own verdict on a Trial, declared once in its configuration: **green** when nothing below holds it,
**loss** when a measured word lost its analysis or a confirmed reading and nobody declared that loss, and
**unmeasured** when something else holds it. A loss outranks unmeasured. It holds for:

- a lost word or a lost confirmed reading, or a loss that cannot be named;
- evidence that is missing: no words measured, or none in the Texts and corpus; a word with no parse in the Baseline;
  a run limited to some of its words; a run that was interrupted or left a required word unmeasured;
- a word that had an analysis in the Baseline and was stopped by a budget or timeout;
- a canary word that changed or cannot be compared;
- on an approved or gold word, a new competing reading, a possible one whose identity is unknown, or every Baseline
  reading replaced by more readings;
- on any other word, a new double reading;
- an approved or gold word with no reading, unless it is declared to stay so;
- a declared word set that was not fully measured or that the new phoneme inventory rejects entirely, or a never-form
  that newly parses;
- the gain gate or a Parsimony measure that the project has set to hold;
- parser work that rose past its limit with no declared reason.

A declaration excuses only what it names: a word declared to stay open is not excused for a lost reading or a stopped
parse. A project that registers no corpus is refused a Trial. `apply --autonomous` refuses without a green Gate. The Trial
review report itself still gives people no verdict
([ADR 0021](docs/adr/0021-a-trial-review-report-has-three-levels-and-no-verdict.md) D16). What the Gate will hold for, and
whom it stops, is decided in [ADR 0051](docs/adr/0051-each-words-result-is-decided-once.md) and
[ADR 0052](docs/adr/0052-unified-trial-gate-delta-check-capped-evidence-and-text-ownership.md).
_Avoid_: verdict (for people), pass/fail, quality gate, gain gate (a different, advisory check)

**Gate hold**:
One reason a **Gate** is not green. A Trial can have several at once. It is not a **Hold**, which is the verdict on a
change tested with Episodes.
_Avoid_: hold (on its own), blocker, failure, red flag (a report's observed regression)

**Lost word**:
A word that parsed before a change and gets no parse after it.
_Avoid_: lost reading, failed word, regression

**Lost reading**:
A reading a word had before a change and no longer has after it. The word may still parse.
_Avoid_: lost word, lost parse, changed word

**Gold word**:
A word belonging to a Trial's frozen gold word sets or carrying a person's approved analysis. Losing any reading from a
gold word holds the Trial until declared, even with no gain and even when the lost reading was unapproved; losing a
reading from any other word stays advisory. A gold word whose Baseline search stopped and whose search finishes after
the change is not compared and stays green
([ADR 0051](docs/adr/0051-each-words-result-is-decided-once.md),
[ADR 0052](docs/adr/0052-unified-trial-gate-delta-check-capped-evidence-and-text-ownership.md) D1).
_Avoid_: approved word (only part of the set), reference word, control word

**Not measured**:
A word, on one side of a comparison, for which there is no finished answer: it was not parsed, or its search was stopped
before it finished. It shows neither a loss nor that nothing was lost.
_Avoid_: failed, lost, no parse, unchanged

**Excused incomplete**:
A word whose search stopped on a parser budget limit (work or memory), with its real stop reason preserved (including
from an interrupted batch) or its memory-limit fact preserved (including from a partial capped row), and declared
expected-capped via `--expect-capped`, so it does not hold the Trial on any surface.
A time limit is never excused this way, because it depends on how busy the machine is: on a gold word it needs a declared
loss
([ADR 0052](docs/adr/0052-unified-trial-gate-delta-check-capped-evidence-and-text-ownership.md) D2).
_Avoid_: skipped, ignored failure, allowed timeout

**Text**:
FieldWorks' term, kept for FieldWorks' meaning: an interlinearised document **in the language project**.
Never used for a Corpus or a Document, which Motif holds outside the FieldWorks model even when its files
sit in the same project folder. For deletion and agent ownership, Texts fall into three tiers: **Motif internal Text**,
**Motif-owned corpus Text**, and **Person / unmarked Text**
([ADR 0052](docs/adr/0052-unified-trial-gate-delta-check-capped-evidence-and-text-ownership.md) D3).
_Avoid_: using this for corpus material

**Motif internal Text**:
A Text Motif writes as its own permanent project storage, such as a Decisions Text, marked by the "Motif" genre (even if
that genre was later removed). It is left out of corpus counts and can never be deleted through Text deletion.
_Avoid_: corpus text, exhibit, disposable text

**Motif-owned corpus Text**:
A corpus Text created by Motif or an agent and durably marked in the project as Motif-owned. An agent may Apply its
deletion only when it has zero human-approved words, zero person work attached to it, and is not named by a saved
Selection.
_Avoid_: Motif internal Text, unmarked Text

**Person / unmarked Text**:
A Text imported from FieldWorks, added by a person, or carrying no Motif ownership mark. It fails closed: an agent may
propose and Dry Run its deletion, but only a person may Apply it.
_Avoid_: Motif-owned corpus Text

**Corpus**:
A body of running text collected for a project, preserving its Documents, order, repetitions, source
information and any attributed qualification. Its files are primary project assets outside the FieldWorks model,
with no size cap or automatic eviction. A particular segmentation and analysis interpret that material; neither is the Corpus
itself ([ADR 0024](docs/adr/0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md)).
_Avoid_: text, texts, dataset, word list, sample

**Document**:
One unit within a Corpus, made of Segments, preserving running text in order with repetitions. Its boundary scopes
contexts and counts; n-gram models must not run across it. A plain-text document is identified by its path relative to the Source folder; a JSONL document by its id. A rename or changed id keeps approvals marked changed since, and a duplicate JSONL id refuses to load the Source and names the id. It keeps its identity when edited; a content hash
distinguishes the version a measurement or Harvest used. It is never a FieldWorks Text.
_Avoid_: text, article, item, record

**Harvester**:
A named, reusable question over one or more Sources whose answers a person reads in FieldWorks. The question is a regular expression, a Motif query or a PanGloss screen, capped by frequency rank or a seeded sample, and each matching word comes in its sentence. It is an item in the project's Text Harvesters list, so it travels with Send/Receive, and its answers fill its Exhibit. Running it records a Harvest and stages a Draft; a re-run only adds. A Harvester a Guide section links to is never retired automatically ([ADR 0024](docs/adr/0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md)).
_Avoid_: Recipe, corpus group, approval rule, run

**Decisions Text**:
A Source's permanent Motif Text, `Motif · Decisions · <source>` in the Genre "Motif", and the record of every decision about the Source's words, a person's or an agent's. Each decision is one paragraph: the word, in its sentence where one is known, a Text Markup Tag naming the decision, and a note saying who decided, why, and where the word stands in the Source. `motif word-decision import` writes it. No count reads it. Only a person removes a paragraph. It splits into a new Text at 2,000 paragraphs, and it also receives the pinned paragraphs of a retired Exhibit or a dissolved Corrections Text.
_Avoid_: bucket, decisions harvester, archive

**Exhibit**:
A Harvester's Text, `Motif · Exhibit · <harvester>` in the Genre "Motif": a rebuildable view of the words matching its question, each in its sentence. A re-run only adds paragraphs, and notes those whose word no longer matches. A project keeps at most 30 Exhibits and 20,000 Exhibit words unless it sets other limits.
_Avoid_: harvest text, result text, view

**Pinned paragraph**:
A paragraph in an Exhibit or a Corrections Text that a person has worked on. No re-run or retirement removes it; when its Text is retired or dissolved, it moves to its Source's Decisions Text.
_Avoid_: locked, protected, kept

**Harvest**:
One recorded run or other derived use of Corpus Documents: what was used, which definition or manual method
was used, and what it produced or updated. It includes manual extraction, linking an imported Text and uses
such as n-gram training; a Harvester and a destination Text are optional for manual or other kinds. Motif keeps
the provenance record, distinct from disposable computed output.
_Avoid_: Harvester, import (as a synonym), Trial, approval

**Wordform**:
A written word form considered independently of any particular place it occurs. Many Occurrences can share
one Wordform; its spelling alone does not decide its language. In this shared analyzer vocabulary it does
not imply a stored FieldWorks wordform object or a spelling judgment.
_Avoid_: token, Occurrence (for the form)

**Occurrence**:
One instance of a Wordform at a particular span in source material, retaining its original surface and location.
Repeated instances remain distinct. A Corpus Occurrence is bound to a Document version and segmentation;
a FieldWorks Text occurrence uses its saved FieldWorks context. In a Source, it is located by its **Segment** and a word number, such as `MAT 5:3#2` (the anchor still names the verse in the Source's own numbering; D19 gives the Segment from it). Sharing a Wordform assigns no approved reading.
_Avoid_: token, Wordform (for the instance), analysis, word place, Source place

**Disposition**:
A word type's final state in a Corpus: approved, parsed, or decided to need no analysis, such as punctuation, a
numeral or a misspelling. A Corpus is done when every word type in it has a Disposition. Decisions about non-words
live in the Decisions Texts and hold project-wide by word type (NFD form), so one decision covers the type in every Corpus. The word types are counted with the FieldWorks-rule tokeniser, and the Source index
uses the same one. A person's choice on a Parsimony recommendation is a **Ruling**, not a Disposition.
_Avoid_: word state, word ledger, status, Ruling

**Word-forming character**:
A character that belongs inside a word under a writing system's segmentation rules, including Unicode defaults,
configured additions and WordMaker's numeric rule. Being word-forming does not establish a valid word.
_Avoid_: letter only, Latin word character

**Segmentation profile**:
The recorded writing-system rules used to find word boundaries, with the identity and hash of the source
`.ldml` from which they were obtained. It describes segmentation, not the fuller Assessment scope or a
language judgment.
_Avoid_: Tokenization profile, tokenizer guess, language detector, Assessment scope

**Segmentation alternative**:
Another division of the same source span into one or more parts, alongside the primary FieldWorks-rule split.
Each part retains its own analysis and Language candidates. Alternatives remain visible rather than replacing
the primary split or multiplying the count of source Occurrences. A character can be word-forming in one
interpretation and punctuation in another. If any alternative is analyzed, the Occurrence is analyzed;
misses of its other alternatives are ignored for failure, misspelling and no-analysis counts, flags and squiggles
([ADR 0024](docs/adr/0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md)).
_Avoid_: replacement profile, discarded split, correction

**Dictionary pack**:
A data bundle for dictionary and word evidence: Hunspell `.dic`/`.aff` data, a word list and an optional
n-gram profile, with source, version and licence identity. It can support contact-language checking and
suggestions without a grammar. It is distinct from a Language Pack; absence from a limited word list is
not spelling rejection.
_Avoid_: Language Pack, executable plugin, guaranteed lexicon

**N-gram profile**:
A language-specific summary of short-sequence frequencies used as language-detection evidence. It is
optional data in a Dictionary pack, distinct from a Segmentation profile, a grammar or a spelling verdict.
_Avoid_: grammar analysis, exclusive language label

**Language Pack**:
A PanGloss `.pgpack` grammar analysis artifact, also called a PanGloss Language Pack. A contact language
can have one loaded alongside the vernacular grammar. The term means only this grammar artifact;
Dictionary packs supply the separate dictionary resources.
_Avoid_: Dictionary pack, umbrella language-resource bundle, Hunspell pack (as a synonym)

**Language candidate**:
A possible language for an Occurrence or a part of a Segmentation alternative, carrying supporting evidence
and, when applicable, a misspelling flag and spelling suggestions. Evidence can come from Dictionary packs
or Language Packs, including another loaded grammar for a contact language. Several candidates can coexist
with the vernacular parse. A suggested correction is not valid-word evidence for the original spelling.
Candidate alone keeps its FieldWorks analysis meaning.
_Avoid_: exclusive language label, confirmed language, Candidate (alone)

**Corpus bundle**:
The file an outside tool writes when it has fetched text for Motif: a small file describing one Corpus and
naming its Documents, with each one's origin and licence. It names files; it does not contain them.
_Avoid_: import, package, archive, manifest

**Licence capabilities**:
What a licence permits — redistribute, derive, use commercially — as distinct from what it is called. Three
states: yes, no, and nobody established it. The last blocks derived work exactly as "no" does.
_Avoid_: licence (that is the name), permissions, rights, flags

**HC interpretation**:
The rules by which grammar in a language project becomes a HermitCrab grammar — the semantics
FieldWorks' `HCLoader` implements and PanGloss ports. An authority on meaning, not a stored format.
_Avoid_: HC XML, export, projection

## Coverage and generation

> **"Coverage" is ambiguous in this project and must always be qualified.** An unqualified "coverage" is
> never acceptable in prose, a report, or an API name. There are six senses:
>
> | Term | What it measures | Whose |
> | --- | --- | --- |
> | **parse coverage** | What share of a word list parsed. The raw figure | PanGloss |
> | **grammar coverage** | How much of a language the grammar reaches — parse coverage reported over a named Corpus, with provenance | Motif |
> | **Text Coverage** | What share of the Default Selection's words in the project's vernacular writing systems, and of their occurrences in the chosen Texts, parse. Digit-only Wordforms and their Occurrences, and words in other writing systems, are counted separately; words the parser refuses as invalid shape stay in the share. Measured over the project's own Texts; the same share over a Corpus is grammar coverage | Motif |
> | **feature coverage** | Which declared grammar features, and which combinations of them, the analysed words actually exercise. What a Hole is an absence in | Motif |
> | **test coverage** | What the manual analyses assert. Always qualified in prose and API names — this repo has literal unit tests | Motif |
> | **model coverage** | Whether the generator accounts for every field in LibLCM's model. The terms in this section concern this one | Motif |
>
> *Renamed 2026-08-09.* **Feature coverage** was called *grammar coverage* until the two were being used in
> one sentence. The name moved to the measure people reach for it to mean — *how much of the language does
> this grammar handle* — and the feature-combination measure took the name that says what it counts.
> Documents written before that date use the old sense; `docs/feature-coverage.md` is about **feature
> coverage** despite its filename, which is left alone because it is cited by name elsewhere.
>
> **Grammar coverage and feature coverage answer opposite questions** and a grammar can score well on one and
> badly on the other: *how much text can the grammar touch* versus *how much of the grammar does the text
> reach*. That is why both exist.

**Manifest**:
One row per field in LibLCM's model, recording what is in scope and which Construct it belongs to. Those
two are human judgement that exists nowhere else. Verbs and comparison behaviour are **derived** from
LibLCM's own structural declarations and checked against the manifest, not taken from it
([ADR 0013](docs/adr/0013-the-operation-catalog-is-generated-from-the-liblcm-model.md)).
_Avoid_: inventory, schema, spec

**Group**:
The first segment of an operation kind — **`lexical`**`/lexSense/setGloss`. **Derived** from the declaring
class's LibLCM prefix family ([ADR 0013](docs/adr/0013-the-operation-catalog-is-generated-from-the-liblcm-model.md)). Its job is
namespacing and versioning granularity: what changes together when LibLCM changes. **Not** a statement about
who should review something.
_Avoid_: domain, namespace, area

**Domain**:
Which linguistic area a field belongs to for **review purposes** — who should look at a change. Hand-authored,
never hashed, and deliberately allowed to disagree with the kind's `group`: `MoForm.Form` is named
`grammar/moForm/setForm` and reviewed as `lexical`, because a lexeme form is lexicon even though its class is
morphology.
_Avoid_: group, category, class

**Class segment**:
The middle segment of an operation kind — `lexical/`**`lexSense`**`/setGloss`. **Derived**, as the LibLCM
class where the field is declared with its first letter lowercased
([ADR 0013](docs/adr/0013-the-operation-catalog-is-generated-from-the-liblcm-model.md)). Deliberately ugly and never
curated: what a human needs in order to understand an operation lives in its **description**, which nothing
hashes. **Not the same thing as a Construct** — that word means a staging unit and nothing else now.
_Avoid_: construct, name map, mapping table, alias list

**Description**:
The required, never-hashed one-to-three sentences explaining a documented thing — an operation, a command,
a window control, a glossary term. For an operation it is seeded from the labels FieldWorks already shows
linguists. Free to improve at any time, because no digest depends on it. It must not restate its Title and
must record its source ([ADR 0029](docs/adr/0029-help-walkthroughs-and-the-docs-site-come-from-one-source.md)).
_Avoid_: comment, doc, label, summary

**Ordered grammar**:
The grammar whose meaning depends on sequence — phonological rule order encoding feeding and
bleeding, and alpha variables using position as identity. The part that cannot ride on a
last-writer-wins order value.
_Avoid_: sequences, lists, sorted fields

## Help and documentation

**Help text**:
What Motif says about a documented thing, in four lengths written once and shown by the CLI
and the website alike: its code, its Title, its Description and its Help page.
_Avoid_: docs strings, tooltips, localization strings

**Title**:
The short name of a documented thing, at most 30 characters — what a button, a menu or a CLI help list
shows. Translated; the code it belongs to never is. Unrelated to a Proposal's `label` field.
_Avoid_: label, caption, display name, summary

**Help page**:
The full explanation of a documented thing, a paragraph to half a page of plain Markdown, one file per
language. Shipped inside Motif so the CLI shows it offline; the website shows it with its
screenshots and clips.
_Avoid_: article, manual page, docs page

## Evaluating agents

**Episode**:
One agent's work on one task, from a fresh copy of the project to its frozen final state. A comparison runs
many Episodes per task and arm. Inside an Episode the agent may run many Trials of its own Proposal.
_Avoid_: trial, attempt, sample, run

**Arm**:
One side of a comparison: a model at an effort level, an MCP profile, and a version of the shipped skills.
Two arms differ in one thing, and only that thing is being measured.
_Avoid_: variant, config, condition, branch

**Hold**:
The verdict on a change whose evidence does not settle it: it is not shipped, and the record says what
evidence would settle it. Running more Episodes until a change wins is not a way out of Hold.
Not a **Gate hold**, which is one reason a Trial's Gate is not green.
_Avoid_: inconclusive pass, soft accept, neutral

**Oracle**:
A versioned recipe — these reference materials, these models at this effort, these rules — that produces
answer keys and rulings for agent tasks. Every key or ruling is cited with the Oracle version that produced
it. It is the best judgement available, not the truth, and a person checks a sample of each version's
rulings before it is used, after a devil's advocate has tried to break each key. The model under test may
sit on the Oracle; a result says when it did.
_Avoid_: oracle pass, gold model, ground truth

**Judge**:
A fixed pair of big models from different families that decide, each independently, whether a free-text
answer meets each point of its key and breaks none of its prohibitions, quoting the answer for every point
they find. The same pair judges every arm. When they agree, that is the verdict; when they disagree, the
answer is unscored until a person rules. The pair qualifies by agreeing with the Oracle's rulings, and a
result names the Oracle version it was judged against. In the big-tier release check, the other family's
model judges alone and the record marks the verdict "single judge"; a person reviews every failure and
every task whose outcome changed since the previous release check.
_Avoid_: grader, evaluator, scorer

**Agent failure**:
An Episode that ends without a correct result for a reason the agent owns: a wrong or unappliable
answer, an invented identity, or running out of its budget while still working. Scored as a failure.
_Avoid_: infrastructure failure, error

**Cloud failure**:
An Episode cut short because the model service failed or stalled. Retried; never counted against the agent.
_Avoid_: infrastructure failure, timeout, outage

**Harness defect**:
An Episode cut short because Motif, the parser, the grader or the isolation around them failed. Never
counted against the agent, and the task stays out of comparisons until the defect is fixed.
_Avoid_: infrastructure failure, flake

**Agent budget**:
The turns, tool calls and tokens an agent may spend on one task. Time is never part of it, so a slow host
cannot fail an Episode; a separate safety wall kill only stops an Episode that never ends, and hitting it is a
Harness defect.
_Avoid_: wall limit, timeout, time budget

**Price to solve**:
Everything an arm spent on its scored Episodes divided by the number it solved, so failed Episodes count
against it. The headline cost of an arm; average cost per Episode is reported beside it for comparison
with published leaderboards.
_Avoid_: cost per success, cost-of-pass

**Validity**:
The evidence that every task and grader works against the exact product, parser, profiles and task sets an
experiment will run: gold answers pass, empty and tempting wrong answers fail. It is established again
whenever any of those changes, before an agent is run.
_Avoid_: self-check, smoke test, sanity check

## The plugin and its skills

Motif publishes the `motif` plugin: eight skills (a FieldWorks expert, a parsing expert, a linguistic
consultant, a Motif workflow, a Parsimony review, a Grammar router and a grammar discovery loop with its hypothesis test) that an AI assistant installs beside the MCP server. That
is a bounded context of its own with its own vocabulary — plugin, marketplace, skill, corpus, index, crosswalk,
persona, job map — in [plugin/CONTEXT.md](plugin/CONTEXT.md). Inside the plugin, **corpus** means a
documentation source, not the text corpus defined above.

# ADR 0024 — Sources are read in place; scripture stays in Paratext

People work from their existing texts without turning scripture into a second copy inside FieldWorks.
Their judgements travel with the language project; computed annotations can be rebuilt.

**Status:** Accepted, 2026-11-14; D2 to D4 amended, D3 completed and D14 (Approve at an Occurrence) added by the owner, 2026-11-16. Occurrence-first progress and evidence policy in Proposed remains unaccepted.

**Amended 2026-11-17:** Hand-analysis annotation and its full-fidelity Home boundary.

**Amended 2026-12-03:**
- every corpus is a Source in the Sources list, with a stats block (D2, D3);
- Harvesters ask three kinds of question, are capped, and only add (D8);
- FieldWorks holds human decisions, not corpora (D16);
- Motif creates three kinds of Text in the Genre "Motif" (D17);
- pinned paragraphs, budgets and retirement (D18).

**Amended 2026-12-16:** a Segment has one definition and one ID, using Machine's normalized verses (D19).

## Context

Running text must preserve order, repetitions, provenance and location. Scripture, editable corpus files
and curated FieldWorks Texts have different owners; storing an analysis must not silently approve it.

## Decisions

### D1. Sources are read in place through declared input formats

Inputs are Paratext/USFM through SIL.Machine, FieldWorks Texts, plain text and JSONL. For .txt, one file is
one Document and each line a segment; its identity is its path relative to the Source folder. JSONL has
one Document per line with required id/text and optional title/source; its identity is its `id` within the
Source. Duplicate JSONL ids make the Source refuse to load, naming the duplicated id. A .txt rename/move
or a changed JSONL id keeps approvals, marked **changed since**, rather than silently discarding them.
No ELAN, Toolbox or PDF ingestion is added: conversion happens outside Motif.

Scripture stays in Paratext in the Motif/Paratext 10 flow, never copied into `.fwdata` as StText or as a
Motif corpus. FieldWorks' legacy USFM import remains available. Use SIL.Machine's ParatextTextCorpus,
ScriptureRangeParser and project Settings.xml versification; do not duplicate USFM, scripture
range or versification parsing. This dependency outranks the Native AOT goal; a working read-path AOT
spike does not prove whole-product AOT safety. Ordinary corpus segmentation follows D9, not an independent
Latin-only tokenizer. FW Lite plugin scope is [ADR 0025](0025-motif-bible-is-an-expanded-interlinearizer-on-fw-lite.md).

### D2. Source, Passage, Context, Later and Current have distinct grains

Every Corpus is a Source: a whole Paratext project with one versification, a folder of plain-text or JSONL Documents, a word list, or a list of non-words. Each is registered once in the Sources list (D3). Its chapters are its Documents, and it is worked with like any other Corpus; features are
written over Corpus Documents where that is cheap, with Paratext Sources first. A Passage is one scripture
chapter, which is that Source's Document, otherwise one Document. Context is a range string in Machine's grammar
with standard three-letter book ids for scripture; its expansion can be cached. Later is the complement of
Context and is not stored. Current is one chapter/Passage per person, local to that machine and never synced.
Non-scripture Context selection remains Open; Document identity is defined in D1.

### D3. Sources are one FieldWorks list; scripture judgements are one sub-item per Passage and installation

The Sources list holds one item per Source of any kind: `paratext`, `corpus`, `word-list` or `non-word`.
- An item holds the Source's description in FieldWorks Markdown, its origin, licence and filter, and, for a folder, its path relative to the project's corpora folder (D7). Scripture keeps its Context and versification.
- A Source's files are read in place (D1) and never enter the FieldWorks project. A folder outside the project is recorded on each machine, as a Paratext folder is.
- Each item also carries a stats block that Motif rewrites at each Apply:
  - words and tokens;
  - how many parse at the Baseline;
  - how many a person has decided;
  - how many have an assistant-approved parse that nobody has Promoted;
  - its Motif Texts (D17) and their size.
- People edit the description, origin, licence and filter. Motif owns only the stats. Stats can always be recomputed, so when two installations each write them, the later Apply's are kept, and that is harmless.
- The project configuration's corpus line is gone. The Affected Set's universe is every wordform of the project's Texts and its Sources ([ADR 0040](0040-a-trial-measures-the-affected-set.md) D7).

The rest of D3, which covers scripture approvals, is unchanged.

For a .fwdata Home, store Sources in a custom list with Context and versification. The Sources list is Sorted: the
Apply that makes it makes it sorted, and the first Apply that adds an approvals sub-item sorts a list made before
then. FLEx's Lists area then shows the Sources in alphabetical order rather than the order they were added.

Approvals are stored under each Source's own item, one CmPossibility sub-item for each (Source, Passage,
installation) that has approvals. An installation is one user's Motif on one computer. Its identity is a GUID in
`installation-id`, kept in Motif's per-user data folder beside `scripture-local.json` (`<user data>/SIL/Motif/`).
It is made the first time it is needed and is never synced. The file also holds a fingerprint of the computer: a hash
of the host name, the operating-system user and the system's machine id, which is the Windows
`HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid`, the macOS `IOPlatformUUID` or the Linux `/etc/machine-id`.
The operating system sets the machine id when it is installed, so two computers with the same host and user names
still differ. A file whose fingerprint is not this computer's, as when a user profile is copied whole to another
computer, or that has none, is set aside and a new identity is made. Sub-items written under the old identity stay
readable and are never written again. Where no machine id can be read, the fingerprint is the host and user names
only and the file's third line says it is weak; there, two computers with the same names and a copied profile keep
one identity.

The sub-item's GUID is a hash of the Source item's GUID, the Passage (such as `MAT 5`) and the installation. Its
Abbreviation is the Passage, its Name is the Source, the Passage and the start of the installation id, and its
Description says that Motif manages it and can overwrite edits there. FLEx's Lists area shows these sub-items under
each Source; every Motif reader of Sources reads only the list's top-level items. Sub-items are made with
`ICmPossibilityFactory.Create(Guid, ICmPossibility)`. One custom String field on CmPossibility holds that
installation's approvals in that Passage as text, one line per Occurrence. The field is added through LibLCM
`IFwMetaDataCacheManaged.AddCustomField` (a path ADR 0003 allows). Each line gives:

- the location, such as `MAT 5:3#2`;
- the WfiAnalysis GUID, or nothing for a clear;
- what the approval was made against: the verse fingerprint, the word in Unicode NFD (the form FieldWorks keeps a
  wordform in and a saved project gives back; the current word is compared in NFD too) and the morphology signature;
- a stamp, which is new each time the installation writes the line;
- a settle record: the installation and stamp of each other line it overrules.

The WfiWordform field is not used. There is no "rejected" group: the only way to say an analysis is wrong is D4's
word-wide Disapproved Opinion. Per-chapter Progress summaries are recomputable caches.

An installation only ever writes its own sub-items, and two installations never share one, except on a system
without a readable machine id as above. So Send/Receive, which merges objects by GUID, only adds or keeps
whole sub-items and never sees one edited on both sides. The sub-items travel in the Sources list's file, which
every shared copy has once a Source was added and synced, so two people approving do not each create a file. Apply
reads each Passage's sub-items once and writes each changed sub-item once, so a bulk approval costs time in
proportion to the Occurrences and Passages it touches. Approvals at different Occurrences of one Source do not
depend on each other in the Draft, and each effect is linked to the operation at its Occurrence. A test counts the
blobs read and written per chapter; the time for 10,000 approvals is measured in the scheduled slow run
(`docs/testing-slow-run.md`).

Renaming, removing and restoring a Source change only the Source item, so its approvals sub-items stay with it; a
Removed Source keeps them, its progress is not published and new approvals there are refused. Deleting the Source
item outright, as FLEx's Lists area can, deletes its sub-items with it.

Reading unions every installation's sub-items for a Passage. At each Occurrence:

1. A line stands unless some line at that Occurrence names its installation and stamp in a settle record. A name
   counts even when the line holding it is itself overruled, because a stamp is never written twice.
2. If the standing lines give one analysis, the Occurrence is approved with it, counted once however many
   installations gave it. Every standing line is evidence: the Occurrence is Approved when any of them still holds
   against the current text and analysis, and Stale only when none does. Which installation wrote a line never
   decides this.
3. If they give two or more analyses, the Occurrence is a conflict: all are shown and none is counted as approved.
4. If only clears stand, or nothing does, the Occurrence is not approved.

A sub-item whose field cannot be read, or that arrived without the field's definition, may hold the settle records
that decide its Passage. Its Passage is reported as unreadable and nothing in it is counted as approved or as a
conflict; other Passages are read as usual. A sub-item whose Passage cannot be told makes every Passage of its Source
unreadable. Apply starts an installation's own unreadable sub-item again empty and writes every later approval of
the same batch into it.

Approving or clearing an Occurrence writes the installation's own line. Its settle record names every other
installation's line standing there at that moment, plus every name in its previous line. A name is kept even when
this copy of the project does not have the line it names, because that line may still arrive in a later
Send/Receive; dropping the name would let it stand again although nobody approved it after the Clear. Approving
again therefore settles a conflict for every reader alike. A later approval by another installation is a new line
with a new stamp that no settle record names, so if it gives a different analysis the conflict is open again. A
clear that would overrule nothing and carries no names just removes the installation's line.

The custom field is created by the first Apply that needs it, once per project; the Apply confirmation says so in
one sentence ("This Apply also adds the Motif Approvals field to your project"). There is no separate setup step.

FLEx Bridge evidence (flexbridge c51e79b): every unowned CmPossibilityList is written, with all the objects it
owns at any depth, to one file `General/UserDefinedLists/UserList-<list guid>.list`
(`src/LibFLExBridge-ChorusPlugin/Contexts/General/UserDefinedLists/UserDefinedListsBoundedContextService.cs:22-40`).
Objects in it are merged by GUID (`DomainServices/FieldWorksMergeServices.cs:113-120`), and the order of a list's
Possibilities and of an item's SubPossibilities is significant only when the list is not Sorted
(`DomainServices/PossibilityListOrderPolicy.cs:16-29`, used at `FieldWorksMergeServices.cs:230`). Run outside the
test suite, the real Chorus and FLEx Bridge merge kept distinct items added by both sides of a sorted list with no
conflict note, and a list file that both sides created separately lost one side's items. Hosting the sub-items in
the Sources list's file keeps them out of a file created by two people; two people who each add the first Source
before syncing still create the Sources list file twice, which is a separate open issue.

Persistence proof before release is a test that merges two installations' copies object by object against their
common ancestor, as Chorus does. It covers adding sub-items, settling and reopening a conflict, and a line that
arrives after the Clear that overruled it. The real Chorus and FLEx Bridge packages cannot be loaded in the tests
(their icu.net, L10NSharp and SIL.Core versions differ from Motif's pins), so the test is a simulation and not
Send/Receive. Still unverified: a real Send/Receive run and opening the merged project in FLEx. FW Lite uses the
same judgement meaning and anchors through the plugin's log records, without scripture bytes (ADR 0025).

### D4. Word-level judgements are separate from occurrence choice

SpellingStatus records a misspelling without a verse anchor. A human Disapproved WfiAnalysis says the
analysis is wrong wherever it occurs; it is the only way to say so, because an Occurrence has no
per-Occurrence Disapprove. Paratext's spelling
list takes precedence when its API is available. Never invent a text of misspellings. MCP cannot Apply;
agent edits must retain their permitted attribution and Proposal path.

### D5. Anchors and hashes expose source changes

A scripture anchor names book chapter:verse in the Source versification and the one-based word index in
the verse. A word is a run the project's vernacular writing system calls word-forming (Motif's
`WritingSystemWordTokeniser`, FieldWorks' rule), so the index holds the words the corpus denominator counts. Digits,
apostrophes and hyphens count only where the writing system declares them word-forming. The index records the
tokeniser as `fieldworks-word-forming-<rule version>`; an index built with another value, such as the earlier SIL.Machine
`machine-3.9.7-latin-1`, is rebuilt automatically in the background and refuses reads as stale until then.
Verse bridges anchor under their first verse. Existing corpus anchors use c:, the first eight hex digits
of the SHA-256 of the file relative path, then line and word index. The index rule is permanent and golden
tested; tokeniser changes must preserve it or require migration. The switch to the FieldWorks-rule tokeniser is a one-time exception, allowed because no stored word numbers existed yet. D1 defines Document identity; source-change
handling must retain approvals with their **changed since** mark across a renamed path or changed JSONL id.
Agree one anchor format with the interlinearizer team.

Chapter SHA-256 covers Machine's verse references and whitespace-normalized text, excluding notes.
Whitespace-only changes or another chapter's edits do not change it; footnotes are not Evidence here.
On hash change, same verse and surface keep a judgement, moving to the nearest matching index if needed;
otherwise retain it only as suggested or stale. Nothing becomes approved automatically. The every-occurrence
index and suggested/stale/explained statuses and Errors are recomputed locally, never synced. Cross-
versification behavior remains unverified.

A Trial checks approved in-context occurrences; a broken one is an Error. An incomplete search still
cannot prove reading loss, as ADR 0021 requires.

### D6. External acquisition hands Motif a documented bundle

Source-specific fetching/cleaning belongs to an external fetcher, not Motif. No URL polling, source-watch
or automatic upstream replacement is added. A Corpus bundle is small JSON naming Documents, not an archive
containing their bytes. Relative paths resolve against the bundle directory, and missing files fail by
name rather than silently reducing intake. A simple file/URL intake uses replaceable IContentFetcher with
no retry, cache or resumption; resumable acquisition belongs outside this seam. Local hash checks detect
deliberate edits, not upstream news.

Origin records description, location, retrieval information and licence. Per-document Licence capabilities
record may-redistribute, may-derive, may-use-commercially, requires-attribution and their attributed basis,
separately from the licence's verbatim name. A document override replaces the corpus capability set
wholesale, never fills missing fields from a permissive parent. Capabilities are yes/no/unknown; unknown
derivation permission blocks derivation with a different explanation from no. These are recorded claims,
not invented legal conclusions. A corpus qualification is an optional, usually absent, named person's
dated claim that the text is clean and in scope, with that person's reason. Record tokenisation method,
version and handling of punctuation, numerals, mixed script and case with the corpus.

### D7. Corpus files and metadata are primary project assets

Keep corpora under the project directory's corpora subfolders as ordinary editable files plus metadata
sidecar. It records stable Corpus/Document ids, relative paths/order, titles, origin/locators, retrieval,
format/language/writing system, licence/capabilities/basis and supplied extraction attribution; preserve
unknown supplied attributes. Keep separate source-byte and extracted-text hashes where extraction changes
material. A declared format is not a promise of a custom reader. Running text preserves repetition and
Document boundaries; n-grams cannot cross them. Deduplication belongs in a derived Selection.

The paired database indexes identities, paths, hashes, metadata, counts, use links and results, not the
authoritative text. Rebuild its source index without a duplicate of every Document. Stable identity can
acquire a new content hash. Source readers use D1's relative-path or JSONL-id identity; a renamed path
or changed id keeps its prior approvals with the **changed since** mark. Invalidate only changed/dependent
evidence and never relabel history. Missing files or conflicting sidecars are visible. Reads cannot combine
one version's bytes with another's annotations;
a hash is no backup if externally edited historical bytes are gone.

No corpus size cap, automatic eviction or storage-admission quota applies to originals/primary metadata.
An I/O error never authorizes dropping another Document. Disposable analysis copies are distinct. Back up
project, corpus files/sidecar and paired database together; Send/Receive does not carry adjacent files.
Moving current database-held Documents into files must preserve ids/provenance without loss and recover
interrupted file/index publication before old payloads are retired.

### D8. FieldWorks owns Harvester definitions; Motif records Harvests

A Harvester is an item in the native Text Harvesters custom list, with:
- a title;
- an explanation in FieldWorks Markdown;
- one or more Sources;
- a question, which is a regular expression, a Motif query or a PanGloss screen;
- a cap, either the top N by frequency rank or a sample of N with a recorded seed;
- its Exhibit (D17).

Each matching word comes in its sentence. A Harvester is not a Parsimony Recipe or a permanent linguistic classification.

Corpus links are project-scoped external references, not FieldWorks Project paths or native ownership, so copied projects keep readable citations even when the source files are unavailable.

People can edit the list in FieldWorks. Motif and agent edits use semantic Intents in Drafts and atomic Apply with expected-current guards. Opening a project creates no schema, and there is no direct agent writer.

Running a Harvester writes a Harvest record and stages a Draft that adds paragraphs to its Exhibit. It never writes live data itself.
- A re-run only adds: new matches become new paragraphs, and a paragraph whose word no longer matches gets a "no longer matches" note. Nothing is overwritten or deleted.
- Adding paragraphs is not a Correction, so an agent in Autonomous mode may Apply a Harvest.
- A Proposal with pending Corrections comes with a Corrections Text (D17), made by the Proposal and not by a Harvester. A person decides there, and Motif reads those decisions back as the Correction answers. FieldWorks cannot show an after-grammar reading before Apply, so the Text is a context aid: decisions on after-readings are made in the CLI, and decisions in FieldWorks count only for current readings.

A Harvest records:
- the source Documents and their hashes;
- the definition as used, if any;
- the question, cap, seed and filters;
- the analysis and resource identities;
- the time and outcome;
- its output paragraphs.

Manual extraction, manual Text linking, name collection and model training share the record, without inventing a Harvester or destination when there is none. Keep provenance durable, apart from disposable output. Training provenance neither implements training nor grants licence permission. Attach the actual Text, Proposal and Receipt identities after a confirmed Apply, and recover a missed link from the Receipt without duplicating a Text.

### D9. PanGloss supplies writing-system segmentation and language evidence

LibLCM WordMaker is the parity authority for writing-system-configured word boundaries, including numerics.
PanGloss accepts LDML or a JSON Segmentation profile retaining LDML identity/hash; Motif does not maintain
another segmentation implementation. Saved FieldWorks Text segments remain LibLCM's. SIL.Machine is a
segmentation comparison, not the corpus boundary authority. Preserve original spelling/offsets and map
separately to normalized NFD parser keys with declared offset units.

Ingestion must refuse a corpus's declared tokenisation binding when it does not match the tokeniser
used to measure it, rather than silently stamping it with a different identity.

Retain primary split and alternatives for word-forming apostrophes/hyphens, punctuation ambiguity and
partial pack matches, with part relationships and per-part Language candidates. Send all alternatives
to the analyzer. Display primary first, then alternatives all of whose parts analyze, then others; ordering
never changes the occurrence denominator. One character may be both word-forming and punctuation.

An Occurrence is analyzed if any complete alternative accounts for all its parts with valid grammar or
spelling acceptance. Never combine incompatible alternatives. Once one succeeds, other alternatives'
misses produce no failure, misspelling, no-analysis count, badge or regression flag. Keep raw alternatives
inspectable and valid-language/ambiguity observations attributed and deduplicated. Completed relevant checks
with no successful alternative are needed to establish no-analysis; missing work proves no absence.

Dictionary packs hold Hunspell data, word lists and optional short-sequence N-gram profiles. Language Pack
means only a PanGloss pgpack grammar artifact. Several dictionary/grammar resources may supply candidates
for contact languages; vernacular parsing remains visible and takes presentation precedence with also-
language evidence. Dictionary acceptance, detection, correction suggestions and grammar analyses remain
distinct. A correction does not make the original spelling valid; a miss proves neither misspelling nor
non-word. Automatic evidence proposes and people/explicitly chosen filters decide. Packs are installation
resources bound by exact version/provenance/licence per measurement, not per-project copies. Contact-
language checking is standard and requires no gigabyte detector. Catalogue, detector, dictionary container,
Hunspell implementation and distribution/deployment are not selected here.

### D10. Motif stores dependency-layered occurrence analysis; PanGloss is stateless

Save returned source spans, primary/alternative relationships, original/normalized forms, per-part evidence,
suggestions, completion/missing-resource facts and sentence locators. Bind project/Document/hash, profile,
packs, each grammar/parser/Language Pack, analyzer/schema and limits. PanGloss owns no corpus database or
retention policy. Reuse safe form-level work without copying full parse trees per repeated Occurrence.

Source/segmentation depends on Document hash, profile and segmenter plus resources that change alternatives.
Dictionary evidence depends on segmented forms, packs and detector settings. Grammar evidence depends on
forms/parts, grammars/parser and limits. Query projections depend on exact consumed layers and resolved
source membership. Grammar-only changes reuse segmentation/dictionary work; dictionary-only changes rerun
those layers and affected alternatives; source/profile changes invalidate dependent spans. A single coarse
combined key cannot replace dependency-aware reuse.

Keep per-Document/Text and per-Corpus/exact-Selection summary tables by language for Occurrences and distinct
Wordforms, distinguishing grammar analysis, pack acceptance, misspelled-language, ambiguous and no-analysis
counts with limits/unmeasured input. Alternative paths and analysis counts inflate neither denominator.
Language totals can overlap and are not an exclusive partition. Sentence/paragraph computations are on
request. Apply the same any-alternative success rule to Wordform summaries and freeze it with history.

Page stored ambiguous/English-only Wordforms and occurrence contexts, and typed filters over sentence
counts. Queries name which valid/misspelled candidates, resources and completeness rules count. English-only
requires no other valid-language evidence within declared completed checks; unavailable checks prove no
exclusivity. Reads never analyze missing rows implicitly.

### D11. One read-only annotated viewer client shares Motif behavior

CodeMirror 6 in Avalonia NativeWebView and a VS Code read-only custom editor share the client. One Motif
service behind the typed command catalog owns identity/hash validation, range reads, boundaries, annotations,
hover/focus evidence and occurrence queries, with CLI/JSON access and host-specific bridges. It is not a
second API, RPC protocol or runner daemon. Optional LSP is not the sole full-file data path.

Pair annotated source with frequency-ranked Wordforms and contexts. Hover/focus reads saved results;
explicit cancellable analysis creates new ones. No corpus approval state is added. FieldWorks owns Opinions;
SIL.TextEditing remains the sealed rich-text field, not this long-file viewer. Successful alternatives
suppress other misses' squiggles/badges. Use bounded ranges/annotation windows; viewport rendering alone
proves neither file-backed storage nor acceptable 100 MB behavior. Validate opening/memory/scrolling,
global offsets, bidirectionality, keyboard/screen-reader and native/web focus before product completion.
This selects no installer, runtime provisioning or browser/office integration.

### D12. Detail expires, durable summaries and provenance remain

Occurrence detail follows [ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md): committed
close, seven-day Proposal inactivity, current/shared-use protection and recoverable pending cleanup.
Apply releases analysis superseded by its grammar without letting historical citations retain it forever.
Reads/exports are not activity; no last-viewed clock is introduced. Freeze language/Wordform/Occurrence
counts, scope/denominators, identities and limitations before release and preserve those summaries through
upgrades. Archive failure keeps detail for retry. Missing detail says unavailable; totals cannot invent
rows. Explicit recomputation records its actual versions. Primary assets and Harvest provenance are durable.

### D13. Reach and correctness remain different claims

Selections remain explicit resolved NFD word sets, never saved regexes. Measurements additionally freeze
Documents/hashes, occurrence membership/weights/exclusions and segmentation/analysis versions: identical
word digests do not imply equal occurrence-weighted evidence. Contact-language detection does not silently
shrink scope. Preserve digit-only/other-writing-system subtotals, invalid shapes and incomplete states.
Grammar coverage is reach over Corpora; Text Coverage is over chosen FieldWorks Texts.

An unqualified corpus cannot produce an accuracy figure, even with a footnote: state why correctness is
unavailable and reach remains meaningful. Qualification is an attributed claim, not a new approval checkbox
or lifecycle. Filters and dictionary hits establish no curated human expectation. Corpus Statement and a
broader narrative family remain undesigned; neither is introduced. Reports keep ADR 0021's three levels,
factual flags and no verdict. Occurrence-based flags use any-alternative outcomes; confirmed reading loss
requires its own frozen identity/expectation, not merely one failed split.

### D14. Approve at an Occurrence follows FieldWorks

To Approve an Occurrence is to choose its reading, which also approves its analysis. An Occurrence nobody
has approved shows a **guess**. Its actions are Approve and Clear; intake and automatic parser analysis
approve nothing.

A hand analysis immediately chooses one Occurrence and approves its analysis. Unknown becomes Approved;
Disapproved is never silently overridden. A conflict refuses recording until separately resolved. Creating
or approving an analysis never assigns it elsewhere. Existing .fwdata Source approval staging remains
supported; it is not the hand-analysis writer. Those actions still stage a Draft and save through Apply,
including Add from PanGloss plus Approve in one atomic Proposal when only a parser guess exists.

An Occurrence holds at most one settled reading. A new guarded approval replaces that choice; Clear returns
it to a guess without clearing word-wide Opinion or deleting lexical creations. Competing heads remain
visible and uncounted until explicitly settled, as D3 requires. Scripture anchors remain outside exported
LCM data on the hand-analysis Home.

Stale approval is shown and not counted: verse text, word number and analysis must remain unchanged.
Changed context, segmentation or assignment requires explicit reconfirmation; never carry approval to a
nearby equal word. D5's suggestions assist reads only.

Enter approves one place. Approve elsewhere is a separate counted action, bound to the exact enumerated
Occurrences in one explicitly named Corpus or Text. It covers the same Wordform and guessed reading,
skips stale, conflicting or differently approved places, and refuses a changed set or count at commit.
It never silently expands the set or replaces another approved reading.

Ctrl+E uses the distinct `CurrentChapterOrTextBareEitherCase` policy: the explicitly identified current
chapter or containing Text, bare attachments only, in either case form. It leaves every existing analysis
or gloss attachment alone, whether or not its guess agrees. It may reuse the exact-plan, digest and count
checks internally without adding an obligatory confirmation dialog to the keyboard action. General
counted elsewhere retains its separate same-Wordform, same-guessed-reading predicate.

### D16. FieldWorks holds human decisions, not corpora

Corpora stay files that Motif reads. FieldWorks stops working well at about a million words, and more when training an n-gram model. Texts are for a person to analyse language deeply; corpora are for AI.
- The Motif store holds the Baseline readings of every Source word, and the Motif assistant's opinions and marks on words FieldWorks does not hold.
- A word enters FieldWorks only when a person decides about it or Promotes an Attestation. It then goes into its Source's Decisions Text (D17) in the same Apply, in its sentence, with a note pointing back to its place in the Source, and the decision is that analysis's human evaluation.
- Corpora and their stats are visible in FieldWorks through the Sources list (D3). Their words are not.
- Decisions Texts hold only approve and disapprove decisions, in their sentence, or as the bare word when the Source has none (a word list). A misspelled mark never makes a paragraph: it is the wordform's SpellingStatus in FieldWorks, or a Motif-store non-word mark for a corpus-only word, so D4's "never invent a text of misspellings" holds.
- A person's decision on a corpus-only word goes to FieldWorks. The assistant's stays in the Motif store.

### D17. Motif creates three kinds of Text, all in the Genre "Motif"

| Kind | Name | What it holds and how long it lasts |
|---|---|---|
| Decisions Text | `Motif · Decisions · <source>` | Permanent. Holds, in their sentences, the words people decided about that no human Text holds. Only a person removes a paragraph. Holds a person's decisions and a person's rescued work (pinned paragraphs). Splits into a new Text at 2,000 paragraphs. |
| Exhibit | `Motif · Exhibit · <harvester>` | A Harvester's rebuildable view of the words matching its question. |
| Corrections Text | `Motif · Corrections · <proposal>` | Dissolved when its Proposal is applied or discarded. |

A human Text is any Text not in the Genre "Motif". The Genre item is created by the first Apply that needs it.

### D18. Pinned paragraphs, budgets and retirement

**Pinning:**
- A paragraph of an Exhibit or Corrections Text that a person has worked on is pinned, and no re-run removes it. "Worked on" means a person's evaluation of an analysis used in the paragraph, a note or free translation, or a text edit whose hash differs from the Harvest's recorded hash.
- Retiring an Exhibit or dissolving a Corrections Text moves its pinned paragraphs into the Decisions Text of each paragraph's Source.

**Budgets:**
- By default a project keeps at most 30 Exhibits and 20,000 Exhibit words.
- At the limit, a new Harvester is refused, and the refusal names Exhibits that could be retired.

**Retirement:**
- An agent may retire an Exhibit with no pinned paragraph and no Grammar Guide link once it has been untouched for 30 days (configurable). Anything else needs a person.
- A Harvester linked from the Grammar Guide is pinned against retirement.
- The Sources stats show each Source's Motif Text count and size.

### D19. A Segment has one definition and one ID

Owner decision, 2026-12-16: scripture uses SIL.Machine's USFM handling and the eBible text format (one line per
normalized verse), and handles versification. Motif has no USFM or versification parser of its own. Machine
facts below were tested against the pinned SIL.Machine 3.9.7 (see "What was tested"). Examples use references
only, never language data (ADR 0002).

**What is not built yet.** Built: the ID function and the unplaced report (`NormalizedVerses`), wired into the Paratext Source index. Not built:
the token-offset mapping, the retirement of the word-list splitter,
translations, whole-Bible extracts and alignment. Translations and whole-Bible extracts are out of scope until
the rig's tools are ready; no storage for a translation is added. A translation will be its own Source, linked to
the others by the Segment IDs they share (owner 2026-12-16); how homophones, frequency and alignment choose among
segmentations needs more design.

**Scripture ID.** A Segment is one normalized verse: `BOOK c:v` in Machine's `ScrVers.Original`, with Machine's
three-letter book id, such as `MAT 1:2`. It has no part letter and no versification name. Machine's reference list
(`ScriptureTextCorpus.CreateVersificationRefCorpus()`, 41,899 verses at 3.9.7) says which Segments exist.

**Line numbers.** A line number means something only together with the reference list its file was written
against; for the eBible format that list is its `vref.txt`. Machine's list and `vref.txt` both hold 41,899 verses
at 3.9.7, so a length check passes, yet they differ in the Greek Esther section: `vref.txt` has ESG 8:40, 8:41
and 10:14 that Machine's list lacks, and Machine's list has ESG 4:6, 9:5 and 9:30 that `vref.txt` lacks. The
extra and missing verses sit in different places, so every line between them shifts: lines 31,848 (`vref.txt`
ESG 4:7, Machine ESG 4:6) to 32,025 (ESG 10:14 against ESG 10:13) differ, 154 of the 178 lines in that span
(counted by comparing the two lists line by line). Rules:
- Motif reads and writes the format against the list the file names, `vref.txt` for eBible, matching by
  reference, and never uses an index into Machine's list for a file.
- A verse in one list and not the other is reported, as having no line or as having no Segment.
- A file whose line count does not match its list is refused.
- A line number is derived for display and never stored as an identity.

**Conversion.** Machine converts: `VerseRef.ChangeVersificationWithSegments(ScrVers.Original)`, then the part
letter is dropped. A Paratext Source uses the versification of its Settings.xml, with the project's `custom.vrs`
when it has one (Machine loads it; tested). A plain USFM folder has no Settings.xml, so its versification is
declared on the Source and never detected. Motif never carries its own table.

**Merged verses and `<range>`.** A bridge such as `\v 1-2` is one text on its first verse; each later verse of the
bridge is a Segment with no text and no words, and its line in the eBible format is `<range>`. Word anchors stay
under the first verse (D5). `NormalizedVerses.Read` returns each later verse as a Segment with empty text whose
`MergedInto` names the Segment that holds the text, including when the later verse converts to another chapter
(English GEN 31:54-55 puts GEN 31:55 on `GEN 32:1`); it is not left looking like a verse the text lacks (tested). Machine reads the ranges (`IsInRange`, `IsRangeStart` on each verse row, used as given). Pairing two Sources uses Machine's `AlignRows` with default options. Motif then does only what Machine does not: merge neighbouring rows that repeat a reference on one side (verse parts, one-to-many mappings), and report verses that only one Source has, because the default drops them silently. `NormalizedVerses.Read` stays for placing one Source's verses: it joins the source verses that convert to one Segment and names the holder of a range's text (`MergedInto`). The pairing is not built; it comes with alignment.

**Two source verses, one normalized verse.** Their texts join in source order with one space into the one
Segment (tested). Each word keeps its own anchor (D5), so the anchor is looked up, never renumbered.

**One source verse, two normalized verses.** Never seen going from a text's numbering to `Original`: for every
included verse of the English, Vulgate, Septuagint, Russian Orthodox and Russian Protestant versifications the
conversion gave one verse, so the ID function returns one Segment or a reason, never a list. Machine's
`ExtractScripture` can write one source text on two lines, but only because it converts the other way, from
`Original` to the text's numbering. Known limit: when a custom table gives a source verse a range on the `Original`
side, Machine's conversion still returns its first verse (tested), so the later verses of the range hold no text of
their own and count as merged verses, like `<range>`, but are not named, since Machine does not expose them.

**Verse parts such as 3a.** Machine keeps the part through conversion but the reference list has none, so `3a`
and `3b` give one Segment `MAT 1:3` holding both texts joined by a space (tested). Anchors keep the part's verse
as written (D5).

**Outside the list: reported, never silently dropped.** Tested at 3.9.7 with default reading: an intro
paragraph and a section heading produce no verse row at all, and `ScriptureRef.IsVerse` is false for verse 0 and
for any row with a path. A book outside Machine's list (front matter `FRT`, an extra book `XXA`) is read as rows
but `ExtractScripture` drops it, and `ParatextPassages.Read` still skips non-canonical books and verse numbers
below 1 without a word. The rig's `tools/parallel-bible/src/Extract.cs` already lists verses the extract
dropped. Rule: the ID function (`NormalizedVerses.Read`) reports each source verse with text that reaches no
Segment, with a reason (`no-verse-number`, `book-not-listed`, `verse-not-listed`), as a structured report grouped
by book and reason with a count and the first few references and the full list on request; nothing is dropped
without a line in it. Text outside verses (headings, intro, notes) stays outside the Segment model and is not
Evidence (D5). The Paratext Source index stores the report beside the identity it keeps for unreadable and orphaned approvals. A person reads it with `motif progress --source <id>` and an agent with `motif_progress` (scope kind `source`), as `unplacedText` groups of book, reason, verse count, characters and first references; the full list per verse is not returned yet. The index's word places and anchors are unchanged by it. The Corpus Source index, which reads USFM files itself, is not wired.

Source verses whose `Original` verse is not in Machine's list, counted over every included verse of each versification
at 3.9.7 (`AllIncludedVerses`, converted forward): English 400, Vulgate 762, Septuagint 16, Russian Orthodox 152,
Russian Protestant 0. Most are outside the 66 books, in the deuterocanon and additions that `Original` numbers
elsewhere (English: `DAG` 359 and `LAO` 20, with 1ES 14 and single verses of TOB, WIS, SIR, BAR, LJE and S3Y). In the
66 books: English 1 (`2CO 13:14`; `Original` has 13 verses and SIL.Scripture's English table has 14 with no
mapping, its own comment says "sometimes 2CO 13 has 14 verses e.g. KJV"), Vulgate 88 (`EST` verses of the additions,
which `Original` holds as `ESG`), Septuagint 15 (`1KI` 14, `EZR` 1), Russian Orthodox 8 (`JOS` 3, `PSA` 1, `PRO` 2,
`DAN` 2), Russian Protestant 0. An ordinary English project hits one verse, 2CO 13:14, and is told so. 2CO 13:14 exists in English numbering and not in `Original`, so every Bible with that verse has text that reaches no Segment, and the eBible files made with `ExtractScripture` have dropped it (engwebp, tam2017 and tamtcv each go from 2CO 13:13 straight to GAL 1:1).

**An existing approval anchor.** An anchor stays `BOOK c:v#n` in the text's own numbering (D5). Its Segment is
derived: convert the verse with the Source's versification as above. An anchor that reaches no Segment is
"unplaced": the approval is kept, marked changed since, and reported (D1), never discarded.

**FieldWorks.** A FieldWorks Text's Segment is its FieldWorks segment, identified by the segment GUID; an
Occurrence is `<segment GUID>#<occurrence index>`, as the Texts index builds it today. Its line number, the
verse column of the index, is derived from paragraph order and is not an identity. A FieldWorks Text that holds
scripture is still a FieldWorks Text with GUID Segments, and today it gets no normalized verse: Motif does not
read scripture from FieldWorks (D1). Scripture inside FieldWorks Texts is ruled out and not supported (owner 2026-12-16). Scripture is
tied to a verse through its Paratext Source.

**Plain-text and JSONL corpora.** A plain-text Segment is a line, identified by the Document (its relative path)
and its one-based line number; a JSONL Segment is a line of the Document's `text`, identified by the Document id
and a one-based line number (D1). These IDs are weaker than a verse: inserting a line renumbers later ones, and
the changed-since rule (D1, D5) carries the approvals. An eBible-format `.txt`, whose line is a normalized
verse, becomes a scripture Segment only if its Source declares the format and the reference list; that is not
built, and until then it is read as plain text.

**One rule for splitting words.** The only splitter is the FieldWorks one, `WritingSystemWordTokeniser`, with
positions (D5, D9). `CorpusWordList.Tokenize` (letters and combining marks, an apostrophe or hyphen between
letters stays inside the word, optional case folding) is a second rule that today reads `*.txt` folders in
`CorpusWordList.FromFolder`, so one text can give different words by route. Chosen rule: it is deleted with its
tests, and a word list is read with the declared writing system's tokeniser; a corpus with no declared writing
system refuses to load, naming the missing declaration. Case folding and NFC merging in `CorpusWordList.FromCounts`
stay, since they are about merging forms and not about splitting. This is not built; it follows the ID function
as its own slice, and that slice first lists the existing word lists and rig tools that have no declared writing
system, since those are what the refusal would stop.

**Token offsets and morph spans.** At a place (Segment and word number) a reader needs the original token, with
its original case and normalization, its offsets, and a way to put a reading's morph spans onto it. Rules:
- Token offsets refer to the Segment text exactly as Motif holds it: the verse text from Machine with runs of
  whitespace collapsed to one space and the ends trimmed (what `ParatextPassages` keeps today), or the line for
  other Sources. They are not offsets into the USFM or the file.
- The unit is UTF-16 code units, end exclusive, to match the morph spans of #1765. (`IWordSpanTokeniser`
  already gives UTF-16 offsets beside UTF-8 ones; UTF-8 offsets stay a storage detail.)
- A reading's morph spans count positions in the token's NFD, lower-case surface (#1765). Their lengths can
  differ from the original's: a composed character is one unit in the original and two or more in NFD, and lower
  casing can change length.
- Motif maps them in one function, `original span = Map(original token, spans in the NFD lower-case surface)`.
  No caller does its own arithmetic, so no two callers can disagree.
- A mapped boundary can fall inside a composed character of the original (a boundary between a base letter and
  its accent in NFD, where the original has one precomposed unit). Rule: the original is never split inside a
  character. A span start snaps back to the start of that character and a span end snaps forward to its end, and
  the mapped span carries a flag `inside-composed-character` so the caller can show the boundary as approximate.
  This snapping is the chosen rule; the issue did not settle it.
- Not built. The offsets exist today only as part of the span tokeniser's output and the stored `ByteOffset` and
  `ByteLength` of plain-text places.

**What was tested.** In a scratch program and in `NormalizedVerseTests` on SIL.Machine 3.9.7 (USFM read with
`UsfmMemoryText`, a project folder with Settings.xml and `custom.vrs` read with `ParatextTextCorpus`, custom tables
loaded with `Versification.Table.Implementation.Load`): bridges, `3a`/`3b`, English and Vulgate psalm numbering,
English chapter overflow (GEN 31:55 gives GEN 32:1), many-to-one tables, verse 0 rows, books and verses outside the
list, the reference list against a `vref.txt`-shaped list, and every included verse of five standard
versifications. Not tested: `includeAllText` and `includeMarkers`. Note for readers of Machine's API: the
`ChangeVersificationWithSegments` method returns a new reference and leaves its receiver unchanged, while
`ChangeVersification` changes its receiver; the first scratch counts used it as the second and were wrong.

## Proposed

### D15. Occurrence approval would be the ground truth

Occurrence approvals would drive derived per-analysis FieldWorks approvals on Build; legacy export would
turn each human-approved AnalysesRS slot into an approved occurrence. Paratext approvals would use the
chapter/Passage records of D3, not an authoritative WfiWordform String. Passed over would be computed for a parser Candidate when all approved occurrences
chose another reading: below Unknown and above Disapproved, first for review, built as no opinion.

Progress for the book would show approval and grammar explanation by Occurrence. The internal rungs would
be word gloss, morphemes, lexical links, allomorph/MSA links and parser-explained; translators would not see
that ladder. Word-gloss agreement would be weak evidence. Proposals would be ranked by how many Occurrences
they lift to explained; this proposed prioritization would not constitute a linguistic quality verdict. Re-anchor on
opening a book and before Build; same verse/surface keeps approval, changed surface becomes suggested from
approved-elsewhere or explicitly marked parser guess, unplaceable becomes stale. Suggested/stale counts are
not approved; no automatic approval. Live Paratext events would follow later. Always-current versioned
Evidence is separately proposed in ADR 0020.

## Open

- Non-scripture Context selection and how text edits, line changes and segmentation affect anchors.
  D1 settles relative-path/JSONL-id identity, rename/id-change approval retention and duplicate-id refusal;
  it does not select a rename-detection mechanism or a new segmentation/anchor contract.
- The interlinearizer team's common analysis/anchor shape and the remaining merge/versification proof.
  Large-team occurrence sync needs its own scaling proof; no 700,000-object link log is authorized here.

## Consequences

Source originals, applied judgements, provenance, summaries and disposable annotations have distinct
lifetimes. Source edits can make historical replay unavailable without invalidating the recorded old
measurement. Corpus files and scripture stay outside the FieldWorks Text model. A word enters FieldWorks only through a person's decision (the Decisions Text) or as a bounded, rebuildable Exhibit.

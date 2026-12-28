# ADR 0024 — Sources are read in place; scripture stays in Paratext

People work from their existing texts without turning scripture into a second copy inside FieldWorks.
Their judgements travel with the language project; computed annotations can be rebuilt.

**Status:** Accepted, 2026-11-14; D2 to D4 amended, D3 completed and D14 (Approve at an Occurrence) added by the owner, 2026-11-16. Occurrence-first progress and evidence policy in Proposed remains unaccepted.

**Amended:** 2026-11-17 hand-analysis annotation (D14); 2026-12-03 every corpus is a Source with a stats block (D2, D3), Harvesters (D8), decisions only in FieldWorks (D16), three kinds of Text (D17), pinning and budgets (D18); 2026-12-16 one Segment definition and ID (D19); 2026-12-28 every word decision goes into the project, an agent's too (D1, D4, D16, D17).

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
Motif corpus. The one exception is the sentence of a decided word in a Decisions Text (D16, D17). FieldWorks' legacy USFM import remains available. Use SIL.Machine's ParatextTextCorpus,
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
- Each item also carries a stats block that Motif rewrites at each Apply: words and tokens; how many parse at the Baseline; how many a person has decided; how many have an assistant-approved parse nobody has Promoted; its Motif Texts (D17) and their size. People edit the rest; Motif owns only the stats. Stats can always be recomputed, so when two installations write them the later Apply's are kept.
- The project configuration's corpus line is gone. The Affected Set's universe is every wordform of the project's Texts and its Sources ([ADR 0040](0040-a-trial-measures-the-affected-set.md) D7).

A .fwdata Home stores Sources in a custom list with Context and versification. The Sources list is Sorted: the Apply that makes it makes it sorted, and the first Apply that adds an approvals sub-item sorts a list made before then, so FLEx's Lists area shows the Sources alphabetically rather than in the order added.

**Approvals.** Approvals sit under each Source's own item, one CmPossibility sub-item for each (Source, Passage, installation) that has approvals. An installation is one user's Motif on one computer: a GUID in `installation-id` in Motif's per-user data folder, made when first needed and never synced. The file also holds a fingerprint of the computer (a hash of host name, OS user and machine id: Windows `MachineGuid`, macOS `IOPlatformUUID`, Linux `/etc/machine-id`). A file whose fingerprint is not this computer's, or that has none (a profile copied whole), is set aside and a new identity made; sub-items under the old identity stay readable and are never written again. Where no machine id can be read the fingerprint is weak, flagged on the file's third line, and a copied profile keeps one identity.

The sub-item's GUID is a hash of the Source item's GUID, the Passage (such as `MAT 5`) and the installation; its Abbreviation is the Passage and its Name is the Source, the Passage and the start of the installation id, and its Description says that Motif manages it and can overwrite edits there. FLEx's Lists area shows these sub-items under each Source. Every Motif reader of Sources reads only the list's top-level items. One custom String field on CmPossibility, added through LibLCM `IFwMetaDataCacheManaged.AddCustomField` (a path ADR 0003 allows) by the first Apply that needs it, holds that installation's approvals in that Passage, one line per Occurrence. The Apply confirmation says so in one sentence ("This Apply also adds the Motif Approvals field to your project"); there is no setup step. Each line gives:

- the location, such as `MAT 5:3#2`;
- the WfiAnalysis GUID, or nothing for a clear;
- what the approval was made against: the verse fingerprint, the word in Unicode NFD and the morphology signature;
- a stamp, new each time the installation writes the line;
- a settle record: the installation and stamp of each other line it overrules.

The WfiWordform field is not used. There is no "rejected" group: the only way to say an analysis is wrong is D4's word-wide Disapproved Opinion. Per-chapter Progress summaries are recomputable caches.

An installation writes only its own sub-items, and two installations never share one (except where no machine id can be read, above), so Send/Receive, which merges by GUID, only adds or keeps whole sub-items and never sees one edited on both sides. The sub-items travel in the Sources list's file, so two people approving do not each create a file. Apply reads each Passage's sub-items once and writes each changed one once, so a bulk approval costs time in proportion to the Occurrences and Passages it touches; approvals at different Occurrences of one Source do not depend on each other in the Draft, and each effect is linked to the operation at its Occurrence; a test counts the blobs read and written per chapter, and the time for 10,000 approvals is measured in the scheduled slow run (`docs/testing-slow-run.md`). Renaming, removing and restoring a Source change only its item, so the sub-items stay with it; a Removed Source keeps them, its progress is not published and new approvals there are refused. Deleting the item outright, as FLEx's Lists area can, deletes its sub-items.

Reading unions every installation's sub-items for a Passage. At each Occurrence:

1. A line stands unless some line at that Occurrence names its installation and stamp in a settle record (even when the naming line is itself overruled, because a stamp is never written twice).
2. If the standing lines give one analysis, the Occurrence is approved with it, counted once. It is Approved when any standing line still holds against the current text and analysis, and Stale only when none does. Which installation wrote a line never decides this.
3. If they give two or more analyses, it is a conflict: all are shown and none counted as approved.
4. If only clears stand, or nothing does, it is not approved.

A sub-item whose field cannot be read, or that arrived without the field's definition, may hold the settle records that decide its Passage: that Passage is reported unreadable and nothing in it is counted; other Passages read as usual. A sub-item whose Passage cannot be told makes every Passage of its Source unreadable. Apply starts an installation's own unreadable sub-item again empty and writes every later approval of the same batch into it.

Approving or clearing an Occurrence writes the installation's own line. Its settle record names every other installation's line standing there at that moment, plus every name in its previous line. A name is kept even when this copy lacks the line it names, because that line may still arrive in a later Send/Receive; dropping it would let the line stand again after a Clear. Approving again therefore settles a conflict for every reader alike. A later approval by another installation is a new line with a new stamp that no settle record names, so a different analysis reopens the conflict. A clear that overrules nothing just removes the installation's line.

FLEx Bridge evidence (flexbridge c51e79b): every unowned CmPossibilityList is written, with all its objects at any depth, to one file `General/UserDefinedLists/UserList-<list guid>.list`; objects merge by GUID, and order matters only when the list is not Sorted. Run outside the test suite, the real Chorus and FLEx Bridge merge kept distinct items added by both sides of a sorted list with no conflict note, and a list file both sides created separately lost one side's items. Hosting the sub-items in the Sources list's file keeps them out of a file created by two people; two people who each add the first Source before syncing still create the Sources list file twice, a separate open issue.

Persistence proof before release is a test that merges two installations' copies object by object against their common ancestor, as Chorus does: adding sub-items, settling and reopening a conflict, and a line arriving after the Clear that overruled it. The real Chorus and FLEx Bridge packages cannot be loaded in tests (their icu.net, L10NSharp and SIL.Core versions differ from Motif's pins), so it is a simulation. Still unverified: a real Send/Receive run and opening the merged project in FLEx. FW Lite uses the same judgement meaning and anchors through the plugin's log records, without scripture bytes (ADR 0025).

### D4. Word-level judgements are separate from occurrence choice

SpellingStatus records a misspelling without a verse anchor. A human Disapproved WfiAnalysis says the
analysis is wrong wherever it occurs; it is the only way to say so, because an Occurrence has no
per-Occurrence Disapprove. Paratext's spelling
list takes precedence when its API is available. A misspelling never enters a Text that is counted: its only
paragraph is the bare word in a Decisions Text (D17), which no count reads. MCP cannot Apply;
agent edits must retain their permitted attribution and Proposal path.

### D5. Anchors and hashes expose source changes

A scripture anchor names book chapter:verse in the Source versification and the one-based word index in the verse. A word is a run the project's vernacular writing system calls word-forming (Motif's `WritingSystemWordTokeniser`, FieldWorks' rule), so the index holds the words the corpus denominator counts; digits, apostrophes and hyphens count only where the writing system declares them word-forming. The index records the tokeniser as `fieldworks-word-forming-<rule version>`; an index built with another value is rebuilt in the background and refuses reads as stale until then. Verse bridges anchor under their first verse. Corpus anchors use `c:`, the first eight hex digits of the SHA-256 of the file's relative path, then line and word index. The index rule is permanent and golden tested; a tokeniser change must preserve it or migrate (the switch to the FieldWorks-rule tokeniser was a one-time exception, since no stored word numbers existed). Agree one anchor format with the interlinearizer team.

Chapter SHA-256 covers Machine's verse references and whitespace-normalized text, excluding notes (footnotes are not Evidence here), so whitespace-only changes or another chapter's edits do not change it. On hash change, the same verse and surface keep a judgement (moving to the nearest matching index if needed); otherwise it is kept only as suggested or stale. Nothing becomes approved automatically. The every-occurrence index and the suggested/stale/explained statuses and Errors are recomputed locally, never synced. Cross-versification behaviour is unverified. A Trial checks approved in-context occurrences; a broken one is an Error. An incomplete search cannot prove reading loss (ADR 0021 D5).

### D6. External acquisition hands Motif a documented bundle

Source-specific fetching and cleaning belong to an external fetcher. No URL polling, source-watch or automatic upstream replacement is added. A Corpus bundle is small JSON naming Documents, not their bytes; relative paths resolve against the bundle directory, and missing files fail by name. A file/URL intake uses a replaceable `IContentFetcher` with no retry, cache or resumption; resumable acquisition belongs outside this seam. Local hash checks detect deliberate edits, not upstream news.

Origin records description, location, retrieval information and licence. Per-document Licence capabilities (may-redistribute, may-derive, may-use-commercially, requires-attribution, with their attributed basis) are recorded separately from the licence's verbatim name; a document override replaces the corpus set wholesale, never filling missing fields from a permissive parent. Capabilities are yes, no or unknown, and unknown derivation permission blocks derivation with a different explanation from no. They are recorded claims, not legal conclusions. A corpus qualification is an optional named person's dated claim, with a reason, that the text is clean and in scope. Record tokenisation method, version and handling of punctuation, numerals, mixed script and case with the corpus.

### D7. Corpus files and metadata are primary project assets

Corpora live under the project directory's corpora subfolders as ordinary editable files plus a metadata sidecar with stable Corpus and Document ids, relative paths and order, titles, origin, retrieval, format, language and writing system, licence and basis, and supplied extraction attribution (unknown supplied attributes are preserved). Source-byte and extracted-text hashes are kept separately where extraction changes material. A declared format is not a promise of a custom reader. Stable identity can acquire a new content hash. Running text preserves repetition and Document boundaries; n-grams cannot cross them; deduplication belongs in a derived Selection.

The paired database indexes identities, paths, hashes, metadata, counts, use links and results, not the authoritative text, and its source index rebuilds without a copy of every Document. A renamed path or changed JSONL id keeps prior approvals with the **changed since** mark (D1). Invalidate only changed or dependent evidence and never relabel history. Missing files or conflicting sidecars are visible, and reads cannot combine one version's bytes with another's annotations; a hash is no backup if externally edited historical bytes are gone.

No corpus size cap, automatic eviction or storage quota applies to originals or primary metadata, and an I/O error never authorizes dropping another Document. Disposable analysis copies are distinct from originals. Back up project, corpus files, sidecar and paired database together; Send/Receive does not carry adjacent files. Moving database-held Documents into files must preserve ids and provenance without loss and recover interrupted file/index publication before old payloads are retired.

### D8. FieldWorks owns Harvester definitions; Motif records Harvests

A Harvester is an item in the native Text Harvesters custom list, with a title, an explanation in FieldWorks Markdown, one or more Sources, a question (a regular expression, a Motif query or a PanGloss screen), a cap (the top N by frequency rank, or a sample of N with a recorded seed) and its Exhibit (D17). Each matching word comes in its sentence. A Harvester is not a Parsimony Recipe or a permanent linguistic classification. Corpus links are project-scoped external references, so copied projects keep readable citations when the source files are unavailable.

People can edit the list in FieldWorks. Motif and agent edits use semantic Intents in Drafts and atomic Apply with expected-current guards. Opening a project creates no schema, and there is no direct agent writer.

Running a Harvester writes a Harvest record and stages a Draft that adds paragraphs to its Exhibit; it never writes live data itself.
- A re-run only adds: new matches become new paragraphs, and a paragraph whose word no longer matches gets a "no longer matches" note. Nothing is overwritten or deleted.
- Adding paragraphs is not a Correction, so an agent in Autonomous mode may Apply a Harvest.
- A Proposal with pending Corrections comes with a Corrections Text (D17), made by the Proposal. A person decides there, and Motif reads those decisions back as the Correction answers. FieldWorks cannot show an after-grammar reading before Apply, so the Text is a context aid: decisions on after-readings are made in the CLI, and decisions in FieldWorks count only for current readings.

A Harvest records the source Documents and their hashes, the definition as used, the question, cap, seed and filters, the analysis and resource identities, the time and outcome, and its output paragraphs. Manual extraction, manual Text linking, name collection and model training share the record, without inventing a Harvester or destination when there is none. Provenance is durable, apart from disposable output. Training provenance grants no licence permission. After a confirmed Apply, attach the actual Text, Proposal and Receipt identities, and recover a missed link from the Receipt without duplicating a Text.

### D9. PanGloss supplies writing-system segmentation and language evidence

LibLCM WordMaker is the parity authority for writing-system-configured word boundaries, including numerics. PanGloss accepts LDML or a JSON Segmentation profile retaining LDML identity and hash; Motif maintains no other segmentation implementation (see ADR 0049). Saved FieldWorks Text segments remain LibLCM's. SIL.Machine is a segmentation comparison, not the corpus boundary authority. Preserve original spelling and offsets, and map separately to normalized NFD parser keys with declared offset units. Ingestion refuses a corpus's declared tokenisation binding when it does not match the tokeniser used to measure it.

Retain the primary split and alternatives for word-forming apostrophes and hyphens, punctuation ambiguity and partial pack matches, with part relationships and per-part Language candidates, and send all alternatives to the analyzer. Display primary first, then alternatives all of whose parts analyze, then others; ordering never changes the occurrence denominator. One character may be both word-forming and punctuation. Raw alternatives stay inspectable, and valid-language and ambiguity observations are attributed and deduplicated. An Occurrence is analyzed if any complete alternative accounts for all its parts with valid grammar or spelling acceptance; incompatible alternatives are never combined. Once one succeeds, other alternatives' misses produce no failure, misspelling, no-analysis count, badge or regression flag. No-analysis needs completed relevant checks with no successful alternative; missing work proves no absence.

Dictionary packs hold Hunspell data, word lists and optional N-gram profiles. Language Pack means only a PanGloss pgpack grammar artifact. Several resources may supply candidates for contact languages; vernacular parsing stays visible and takes presentation precedence. Dictionary acceptance, detection, correction suggestions and grammar analyses stay distinct: a correction does not make the original spelling valid, and a miss proves neither misspelling nor non-word. Automatic evidence proposes; people and explicitly chosen filters decide. Packs are installation resources bound by exact version, provenance and licence per measurement, not per-project copies. Contact-language checking is standard and requires no gigabyte detector. Catalogue, detector, dictionary container, Hunspell implementation and distribution are not selected here.

### D10. Motif stores corpus-bound occurrence analysis for grammar building; PanGloss keeps every deployable cache

Save returned source spans, primary and alternative relationships, original and normalized forms, per-part evidence, suggestions, completion and missing-resource facts and sentence locators, bound to project, Document hash, profile, packs, each grammar, parser and Language Pack, analyzer, schema and limits. PanGloss owns no corpus database or retention policy for a linguist's corpus. Every deployable cache, the form-level parse, segmentation and dictionary results any app reuses without a project, is PanGloss's ([ADR 0049](0049-deployable-tech-lives-in-pangloss-and-grammar-building-lives-in-motif.md) D1). Reuse that form-level work without copying full parse trees per repeated Occurrence.

Layers depend as follows: segmentation on Document hash, profile and segmenter; dictionary evidence on segmented forms, packs and detector settings; grammar evidence on forms, grammars, parser and limits; query projections on the exact layers consumed and the resolved source membership. Grammar-only changes reuse segmentation and dictionary work; dictionary-only changes rerun those layers; source or profile changes invalidate dependent spans. One coarse combined key cannot replace this.

Keep per-Document/Text and per-Corpus/exact-Selection summary tables by language for Occurrences and distinct Wordforms, distinguishing grammar analysis, pack acceptance, misspelled-language, ambiguous and no-analysis counts with limits. Alternative paths and analysis counts inflate neither denominator; language totals can overlap. Sentence and paragraph computations are on request, and the any-alternative rule applies to Wordform summaries and is frozen with history. Stored ambiguous and English-only Wordforms and occurrence contexts are paged, with typed filters over sentence counts; Queries name which valid and misspelled candidates, resources and completeness rules count. English-only requires no other valid-language evidence within declared completed checks, and unavailable checks prove no exclusivity. Reads never analyze missing rows implicitly.

### D11. One read-only annotated viewer client shares Motif behavior

CodeMirror 6 in Avalonia NativeWebView (the window is removed, [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) D11, so only the VS Code half stands) and a VS Code read-only custom editor share the client. One Motif service behind the typed command catalog owns identity and hash validation, range reads, boundaries, annotations, hover and focus evidence and occurrence queries, with CLI/JSON access and host-specific bridges. It is not a second API, RPC protocol or runner daemon; optional LSP is not the sole full-file data path. Annotated source pairs with frequency-ranked Wordforms and contexts. Hover and focus read saved results; explicit cancellable analysis creates new ones. No corpus approval state is added. FieldWorks owns Opinions; SIL.TextEditing stays the sealed rich-text field. Successful alternatives suppress other misses' squiggles and badges. Use bounded ranges and annotation windows; validate opening, memory, scrolling, global offsets, bidirectionality, keyboard, screen-reader and native/web focus before product completion; viewport rendering alone proves neither file-backed storage nor acceptable 100 MB behavior. This selects no installer, runtime provisioning or browser/office integration.

### D12. Detail expires, durable summaries and provenance remain

Occurrence detail follows [ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md): committed close, seven-day Proposal inactivity, current/shared-use protection and recoverable pending cleanup. Apply releases analysis superseded by its grammar without letting historical citations retain it forever. Reads and exports are not activity; there is no last-viewed clock. Freeze language, Wordform and Occurrence counts, scope, denominators, identities and limitations before release and preserve those summaries through upgrades. Archive failure keeps detail for retry. Missing detail says unavailable, totals cannot invent rows, and an explicit recomputation records its actual versions. Primary assets and Harvest provenance are durable.

### D13. Reach and correctness remain different claims

Selections are explicit resolved NFD word sets, never saved regexes. Measurements also freeze Documents and hashes, occurrence membership, weights, exclusions and segmentation and analysis versions: identical word digests do not imply equal occurrence-weighted evidence. Contact-language detection does not silently shrink scope. Digit-only and other-writing-system subtotals, invalid shapes and incomplete states stay visible. Grammar coverage is reach over Corpora; Text Coverage is over chosen FieldWorks Texts.

An unqualified corpus cannot produce an accuracy figure, even with a footnote: state why correctness is unavailable while reach stays meaningful. Qualification is an attributed claim, not an approval checkbox or lifecycle. Filters and dictionary hits establish no curated human expectation. Corpus Statement and a broader narrative family stay undesigned. Reports keep ADR 0021's three levels, factual flags and no verdict; occurrence-based flags use any-alternative outcomes, and confirmed reading loss needs its own frozen identity and expectation, not one failed split.

### D14. Approve at an Occurrence follows FieldWorks

To Approve an Occurrence is to choose its reading, which also approves its analysis. An Occurrence nobody has approved shows a **guess**. Its actions are Approve and Clear; intake and automatic parser analysis approve nothing.

A hand analysis chooses one Occurrence and approves its analysis immediately. Unknown becomes Approved; Disapproved is never silently overridden; a conflict refuses recording until separately resolved. Creating or approving an analysis never assigns it elsewhere. Existing .fwdata Source approval staging remains supported; it is not the hand-analysis writer. Those actions stage a Draft and save through Apply, including Add from PanGloss plus Approve in one atomic Proposal when only a parser guess exists.

An Occurrence holds at most one settled reading. A new guarded approval replaces it; Clear returns it to a guess without clearing the word-wide Opinion or deleting lexical creations. Competing heads stay visible and uncounted until settled (D3). Scripture anchors stay outside exported LCM data on the hand-analysis Home. A stale approval is shown and not counted: verse text, word number and analysis must remain unchanged, changed context, segmentation or assignment needs explicit reconfirmation, and approval never carries to a nearby equal word. D5's suggestions assist reads only.

Enter approves one place. Approve elsewhere is a separate counted action bound to the exact enumerated Occurrences in one explicitly named Corpus or Text, for the same Wordform and guessed reading; it skips stale, conflicting or differently approved places, refuses a changed set or count at commit, and never silently expands the set or replaces another approved reading. Ctrl+E uses the distinct `CurrentChapterOrTextBareEitherCase` policy: the explicitly identified current chapter or containing Text, bare attachments only, in either case form, leaving every existing analysis or gloss attachment alone, whether or not its guess agrees. It may reuse the exact-plan, digest and count checks internally without an obligatory confirmation dialog. General counted elsewhere keeps its separate same-Wordform, same-guessed-reading predicate.

### D16. FieldWorks holds every word decision, not corpora

Owner decision, 2026-12-28: every decision about a word goes into the FieldWorks project, whoever made it, marked as a person's or an agent's. The project document is self-contained, and the Motif store keeps only what can be rebuilt. Until then only a person's decisions went in, so projects worked on by agents held almost no evidence. **Not built** (epic #2502): today the Motif store still holds the decisions on words FieldWorks does not hold.

Corpora stay files that Motif reads. FieldWorks stops working well at about a million words. A corpus and its stats are visible in FieldWorks through the Sources list (D3); its undecided words appear only in those counts and as neighbours in a decided word's sentence.

Each decision is a paragraph in a Decisions Text (D17). Besides it:

| Decision | A person's | An agent's |
|---|---|---|
| A reading is right or wrong | the default user's evaluation | the Motif assistant agent's evaluation |
| Misspelled, with the intended form | the wordform's SpellingStatus | nothing more: SpellingStatus records no author, so an agent never sets it |
| Set aside: foreign word, abbreviation, numeral or non-word | nothing more | nothing more |

- A name or a loanword is a valid word and must parse. "Name" and "loan" are labels on its stem and set nothing aside. A stored disposition of either kind is not carried over; its word needs a stem.
- A reading that only parses is not approved. "Doubtful", "duplicate" and a question about senses are not decisions.
- A word may have several right readings, each its own decision. For one word and one reading, or one word and its spelling or set-aside kind, the newest decision counts, and a person's always counts before an agent's. Differences between a person and an agent are reported.
- A held-out text is never a Source of decisions.
- **An agent never chooses the reading of a word in a Text** (D14 is for people). When FieldWorks files a changed parse of a word, it gives every analysis or gloss chosen in a Text the default user's approval (`ParseFiler.SetUnsuccessfulParseEvals`). An agent's choice would become a person's.
- **An agent's evaluation can disappear without anybody deciding so.** When FieldWorks files a changed parse, it deletes an analysis that its parser did not return and that the default user has neither approved nor disapproved. Its utility "Remove parser analyses" removes every non-human evaluation, then every analysis left with none. For an agent's decision the paragraph is therefore the record: Motif reports a lost evaluation and can stage it again.
- **A person's Opinion in FieldWorks counts before the paragraph.** Neither place removes one, so a missing one is a person's change, and Motif never stages it again.

Not chosen for set-aside words: an annotation on the wordform (we found no view in FieldWorks that shows it, and merging duplicate wordforms loses it), a word set (holds no reason and no decider), a custom field on the wordform (FieldWorks' dialog cannot create one), an analysis with only a category (claims that the word is analysed).

### D17. Motif creates three kinds of Text, all in the Genre "Motif"

| Kind | Name | What it holds and how long it lasts |
|---|---|---|
| Decisions Text | `Motif · Decisions · <source>` | Permanent. One paragraph for each decision about a word of the Source, and a person's rescued work (pinned paragraphs). Only a person removes a paragraph; a changed or withdrawn decision is a new paragraph. Splits into a new Text at 2,000 paragraphs. |
| Exhibit | `Motif · Exhibit · <harvester>` | A Harvester's rebuildable view of the words matching its question. |
| Corrections Text | `Motif · Corrections · <proposal>` | Dissolved when its Proposal is applied or discarded. |

A paragraph of a Decisions Text has three parts:
- **The words.** For a right or wrong reading, the sentence from the Source, or the bare word when no sentence is known. For a misspelled or set-aside word, the bare word. The segment holds wordforms only, never an analysis or gloss, whoever decided.
- **A Text Markup Tag on the decided word**, from a "Motif" group in the project's own Text Markup Tags list: right reading, wrong reading, misspelled, foreign word, abbreviation, numeral, non-word, withdrawn. FieldWorks shows tags in its Tagging view, and its Concordance searches them.
- **A note** in a fixed form that Motif reads back: the decided word, who decided (a person or an agent) and when, the full reading (allomorph, MSA and inflection type of each morph) or the intended form, the reason, the place in the Source, and whether the decider read this sentence or Motif picked it.

Rules:
- Motif picks a sentence by itself only when the current grammar gives the word exactly one parse.
- The note is authoritative. A tag points at a word's position, which FieldWorks can shift when it parses the paragraph again, so Motif checks the tag against the note.
- The other words of a sentence become wordforms without a decision, as in any FieldWorks Text.
- Several Texts of the same Source, from a split or from two installations, are read as one.
- A decision that belongs to no Source goes into `Motif · Decisions · project`.
- A word that stands in a human Text gets its paragraph too, because an agent's decision has no other lasting record.
- A public copy leaves out the sentences whose licence forbids republishing and keeps the bare word.
- **No count reads a Text in the Genre "Motif":** no frequency, coverage, default Selection or held-out check. Its words are counted in their Source. A human Text is any Text not in this Genre. The Genre item is created by the first Apply that needs it, with a fixed ID, and the ID alone says that a Text is Motif's: renaming or translating the Genre changes nothing, and another Genre named "Motif" is a human one.

**Not measured yet:** what many thousand paragraphs do to Trial and Apply time and to FieldWorks itself. A trial on a copy of a small project comes before any lane loads its decisions.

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

Owner decision, 2026-12-16: scripture uses SIL.Machine's USFM handling and the eBible text format (one line per normalized verse), and handles versification. Motif has no USFM or versification parser of its own. Machine facts below were tested against the pinned SIL.Machine 3.9.7 (`NormalizedVerseTests`). Examples use references only, never language data (ADR 0002).

**Built:** the ID function and the unplaced report (`NormalizedVerses`), wired into the Paratext Source index. **Not built:** the token-offset mapping, the retirement of the word-list splitter, translations, whole-Bible extracts and alignment. Translations and extracts are out of scope until the rig's tools are ready, and no storage for a translation is added. A translation will be its own Source, linked to the others by the Segment IDs they share (owner 2026-12-16); how homophones, frequency and alignment choose among segmentations needs more design.

**Scripture ID.** A Segment is one normalized verse: `BOOK c:v` in Machine's `ScrVers.Original`, with Machine's three-letter book id, such as `MAT 1:2`. It has no part letter and no versification name. Machine's reference list (`ScriptureTextCorpus.CreateVersificationRefCorpus()`, 41,899 verses) says which Segments exist.

**Line numbers.** A line number means something only with the reference list its file was written against; for the eBible format that is its `vref.txt`. Machine's list and `vref.txt` both hold 41,899 verses, yet differ in the Greek Esther section, so 154 of the 178 lines between ESG 4:7 and ESG 10:14 differ. Rules:
- Motif reads and writes the format against the list the file names, matching by reference, and never indexes into Machine's list for a file.
- A verse in one list and not the other is reported, as having no line or no Segment.
- A file whose line count does not match its list is refused.
- A line number is derived for display and never stored as an identity.

**Conversion.** Machine converts: `VerseRef.ChangeVersificationWithSegments(ScrVers.Original)`, then the part letter is dropped. A Paratext Source uses the versification of its Settings.xml, with the project's `custom.vrs` when it has one. A plain USFM folder has no Settings.xml, so its versification is declared on the Source, never detected. Motif carries no table of its own.

**Merged verses and `<range>`.** A bridge such as `\v 1-2` is one text on its first verse; each later verse is a Segment with no text and no words (`<range>` in the eBible format). Word anchors stay under the first verse (D5). `NormalizedVerses.Read` returns each later verse as an empty Segment whose `MergedInto` names the Segment holding the text, even when the later verse converts to another chapter (English GEN 31:55 lands on `GEN 32:1`). Pairing two Sources will use Machine's `AlignRows` with default options; Motif adds only the merge of neighbouring rows that repeat a reference on one side and a report of verses only one Source has. The pairing is not built; it comes with alignment.

**Two source verses, one normalized verse.** Their texts join in source order with one space. Each word keeps its own anchor (D5), looked up and never renumbered. **One source verse, two normalized verses** was never seen converting to `Original` for the English, Vulgate, Septuagint and Russian versifications, so the ID function returns one Segment or a reason, never a list. Known limit: when a custom table gives a source verse a range on the `Original` side, Machine still returns only its first verse, so the later verses hold no text and count as merged verses but are not named. **Verse parts such as 3a** give one Segment `MAT 1:3` holding both texts joined by a space; anchors keep the part's verse as written.

**Outside the list: reported, never silently dropped.** An intro paragraph or section heading yields no verse row; a book outside Machine's list (`FRT`, `XXA`) is read but dropped by `ExtractScripture`; `ParatextPassages.Read` skips non-canonical books and verse numbers below 1. Rule: `NormalizedVerses.Read` reports each source verse with text that reaches no Segment, with a reason (`no-verse-number`, `book-not-listed`, `verse-not-listed`), as a structured report grouped by book and reason with a count and the first few references; nothing is dropped without a line in it. Text outside verses stays outside the Segment model and is not Evidence (D5). The Paratext Source index stores the report beside the identity it keeps for unreadable and orphaned approvals; `motif progress --source <id>` and `motif_progress` (scope kind `source`) show it as `unplacedText` groups of book, reason, verse count, characters and first references (the full list per verse is not returned yet). The Corpus Source index, which reads USFM files itself, is not wired.

Source verses with no `Original` verse, counted over every included verse at 3.9.7: English 400, Vulgate 762, Septuagint 16, Russian Orthodox 152, Russian Protestant 0, mostly outside the 66 books. Inside them, English has one, `2CO 13:14` (SIL.Scripture's English table has 14 verses where `Original` has 13), so an ordinary English project is told of that one verse. The eBible files made with `ExtractScripture` have dropped it too.

**An existing approval anchor.** An anchor stays `BOOK c:v#n` in the text's own numbering (D5). Its Segment is derived by converting the verse with the Source's versification. An anchor that reaches no Segment is "unplaced": the approval is kept, marked changed since, and reported (D1), never discarded.

**FieldWorks.** A FieldWorks Text's Segment is its FieldWorks segment, identified by the segment GUID; an Occurrence is `<segment GUID>#<occurrence index>`. Its line number is derived from paragraph order, never an identity. Scripture inside FieldWorks Texts is ruled out (owner 2026-12-16); scripture is tied to a verse through its Paratext Source, and Motif does not read scripture from FieldWorks (D1). Scripture is not read from FieldWorks Texts; the sentences copied into a Decisions Text are never a Source or a Segment of scripture.

**Plain-text and JSONL corpora.** A plain-text Segment is a line, identified by the Document (relative path) and its one-based line number; a JSONL Segment is a line of the Document's `text`, identified by the Document id and a one-based line number (D1). These IDs are weaker than a verse: inserting a line renumbers later ones, and the changed-since rule (D1, D5) carries the approvals. An eBible-format `.txt` becomes a scripture Segment only if its Source declares the format and the reference list; that is not built, and until then it is read as plain text.

**One rule for splitting words.** The only splitter is the FieldWorks one, `WritingSystemWordTokeniser`, with positions (D5, D9). `CorpusWordList.Tokenize` is a second rule that today reads `*.txt` folders in `CorpusWordList.FromFolder`, so one text can give different words by route. Chosen rule: it is deleted with its tests, and a word list is read with the declared writing system's tokeniser; a corpus with no declared writing system refuses to load, naming the missing declaration. Case folding and NFC merging in `CorpusWordList.FromCounts` stay, since they merge forms and do not split. Not built; it follows the ID function as its own slice, which first lists the existing word lists and rig tools with no declared writing system.

**Token offsets and morph spans.** At a place (Segment and word number) a reader needs the original token, its offsets, and a way to put a reading's morph spans onto it:
- Token offsets refer to the Segment text as Motif holds it (the verse text from Machine with whitespace runs collapsed to one space and the ends trimmed, or the line for other Sources), not to the USFM or the file.
- The unit is UTF-16 code units, end exclusive, to match the morph spans of #1765 (UTF-8 offsets stay a storage detail).
- A reading's morph spans count positions in the token's NFD, lower-case surface, whose lengths can differ from the original's.
- Motif maps them in one function, `original span = Map(original token, spans in the NFD lower-case surface)`; no caller does its own arithmetic.
- The original is never split inside a character: a span start snaps back to the start of that character and an end snaps forward to its end, and the mapped span carries a flag `inside-composed-character` so the caller can show the boundary as approximate. This snapping is the chosen rule; the issue did not settle it.
- Not built. The offsets exist today only in the span tokeniser's output and the stored `ByteOffset` and `ByteLength` of plain-text places.

## Proposed

### D15. Occurrence approval would be the ground truth

Occurrence approvals would drive derived per-analysis FieldWorks approvals on Build; legacy export would turn each human-approved AnalysesRS slot into an approved occurrence. Paratext approvals would use the Passage records of D3. A parser Candidate would read Passed over when all approved occurrences chose another reading (below Unknown, above Disapproved). Book progress would show approval and grammar explanation by Occurrence, with Proposals ranked by how many Occurrences they lift to explained (not a quality verdict). Re-anchoring would happen on opening a book and before Build; suggested and stale counts are never approved, and nothing approves automatically. Live Paratext events would follow later. Always-current versioned Evidence is separately proposed in ADR 0020.

## Open

- Non-scripture Context selection and how text edits, line changes and segmentation affect anchors.
  D1 settles relative-path/JSONL-id identity, rename/id-change approval retention and duplicate-id refusal;
  it does not select a rename-detection mechanism or a new segmentation/anchor contract.
- The interlinearizer team's common analysis/anchor shape and the remaining merge/versification proof.
  Large-team occurrence sync needs its own scaling proof; no 700,000-object link log is authorized here.

## Consequences

Source originals, applied judgements, provenance, summaries and disposable annotations have distinct
lifetimes. Source edits can make historical replay unavailable without invalidating the recorded old
measurement. Corpus files and scripture stay outside the FieldWorks Text model. A word enters FieldWorks only through a decision, a person's or an agent's, in the sentence the Decisions Text shows it in, or as part of a bounded, rebuildable Exhibit.

# 0044. An ambiguity pattern is a Guide item with one child item per concurrent form

**Status:** Accepted, 2026-12-09. First slice of issue #1455; the decisions are the owner's on #1275 (2026-12-09), and the mechanism mirrors ADR 0041 D2.

A doubled word is accepted mainly through an approved ambiguity pattern: the difference between its readings once the shared morphs are stripped, such as `X + -ttt.1SG.POSS | X + -tt.GEN + -t.PL`, matched by morpheme identity so a new word that reduces to the pattern is covered. This ADR fixes where a pattern is kept and what may write it. Matching a word to a pattern (it needs the signature of #1453), the gate, coverage, staleness, Apply refusal and person approval are later slices.

## Context

FieldWorks has no native class for an ambiguity pattern. A possibility item cannot reference an analysis; `MoMorphAdhocProhib` has the shape but means exclusion, and the HermitCrab loader compiles it to exclude rules; a lexical reference expects entries and senses and lives in the lexicon. The survey is in #1455. FieldWorks is the source of truth for linguistic data (ADR 0003, ADR 0005), so the pattern is kept in the project, not in Motif's store.

## Decisions

### D1. Option A: Guide items with links to the analyses; option D is upstream

A pattern is stored as items of the Grammar Guide with hyperlinks to the exact analyses (option A). FieldWorks stores, shows, edits and deletes them; Motif alone reads, validates and enforces them. A native LibLCM class (option D) is proposed as sillsdev/liblcm#428; if it ships, each pattern converts once, by a one-time conversion that reads the items below and writes the class. Nothing here is a compatibility layer for it.

### D2. A pattern item is owned by its section; each form is a child item

A pattern item is owned by the Guide section that explains the ambiguity (a `CmCustomItem` when the section is one, otherwise a `CmPossibility`). It is recognised by structure, as an evidence item is (ADR 0041 D2), with one difference: it is owned by another item and its Discussion opens with the fenced `motif-pattern` block, whatever its name. A person who renames it in FieldWorks does not turn it into a section; a pattern whose name no longer starts `Ambiguity: ` reads `unreadable` with the reason `name-prefix-lost`, and it and its forms never show as sections in `guide list`, `guide show`, the link index or the sync check.

The block is one paragraph per line: `version: 1`, `by`, `class` (`agent` or `person`), `at` (UTC), the optional narrowing `pos`, `inflclass` and `slot`, each the label of one object carrying the `silfw://` link FieldWorks stores, `stamp`, `morphemes`, any `retired` lines, and the closing fence. Narrowing is by category, inflection class or slot only; there are no wildcards on the differing morphemes. The parser is strict: an unknown or repeated key reads `unreadable`. A new optional key bumps `version`, because an older reader fails safe by reading `unreadable`; a pattern staged before it stays at its own version. Empty paragraphs (FieldWorks adds one when a person presses Enter at the end) are skipped.

Each concurrent form is a child item of the pattern item, named with the form's display text (`-tt (GEN) + -t (PL)`), whose Discussion is one paragraph: `silfw://` links to the analyses in surface order, joined by ` + `. A child item of a pattern item is a form; no other mark is needed. Analyses are matched by identity (the guid in the link), never by spelling.

The alternative that is only the shared morphs (X against X + -Ø.NomAg, the shape #1468's `ReadingAmbiguity.Nothing` gives) is the form whose line is exactly `(none)`, with no links. A pattern holds at most one. The matching slice (#1467) reads such a form as the empty morpheme sequence.

A pattern is what differs once shared morphs are stripped, so staging refuses a morph that is in every form; such a pattern could never match a signature that already strips it.

### D3. Two hashes, both tagged, are recorded when the pattern is staged

`stamp: c1:<hex>` is the hash of the owning section's claim parts: the text under its How it works, Exceptions and Decisions headings, folded (`GuideClaimStamp`). A part runs to the next heading of the same or a higher level (the level parse of the sync check), so text under a sub-heading belongs to it. The fold keeps letters, digits and the Mn, Mc and Me combining marks, walks by rune so characters outside the BMP count, lower-cases, and uses NFC; a Tamil vowel sign therefore changes the hash. The value is the first 16 hex digits of the SHA-256 of that text.

`morphemes: c1:<hex>` is the hash of every linked analysis's category, inflection classes, slots, features (by feature and value guid, not by name) and the glosses of the senses that use it (`GuideMorphemeStamp`), computed at staging. Glosses are normalised (NFC, trimmed, internal whitespace collapsed, case kept) and only the writing systems listed on the block's `glossws:` line, those the glosses were in at staging, are hashed, so a whitespace-only edit or a gloss added in a new writing system does not change it and a content change in a stamped one does. A current pattern is one whose section stamp and morpheme stamp both match; the staleness slice compares them, and #1458 needs the morpheme half to exist from the first pattern. The `c1` tag names the algorithm: a changed algorithm gets `c2`, so old stamps are told apart and no pattern reads stale by that alone.

### D4. The state is read on every read: ok, stale, dangling, retired, unreadable

A read parses the block and every form line and checks every link. `dangling`: a link does not resolve (a deleted analysis shows as a broken link in FieldWorks too), or resolves to the wrong class (a form must link morphological analyses, `pos` a category, `inflclass` an inflection class, `slot` an affix slot). `unreadable`: a malformed block (an unknown line, a missing key, a bad time, an unknown version, an untagged hash, no closing fence), a form line that is not links joined by `+` or `(none)`, more than one `(none)` form, a lost name prefix, or fewer than two forms. `retired`: a readable pattern with a `retired` line. `stale`: every link resolves but the section's claim stamp or the morphemes stamp no longer matches the current Guide section or linked analyses (compared only when both carry the same algorithm tag, per D3). The precedence, which this paragraph alone defines, is unreadable, then retired, then dangling, then stale, then ok: each state is shown only when no earlier one applies. A stale pattern keeps its loss protection and loses its waiver and coverage credit; its problem lines say `stale-claim` or `stale-morphemes`, and the remedy is `guide reaffirm` when it still holds, or to retire it and stage a new one when what it covers changed (D5, D9). A block with no stamp line is `unreadable`; there is no unstamped state. A dangling, retired or unreadable pattern counts for nothing, and every non-ok pattern is reported, never silently shrunk; Motif never guesses a repair.

A pattern with one form is no ambiguity, so it reads `unreadable`. This is "A or B, I am choosing A": the alternative was to read it `ok` and cover nothing; a state that says why is cheaper than a pattern that looks valid and does nothing.

### D5. A pattern is immutable; it is retired by a mark in its block, never deleted

Matching is by exact set: a pattern covers the words whose differing alternatives are exactly its forms. Removing a form from {A, B, C} does not shrink coverage; it makes a different pattern that covers words nobody approved. So Motif has no verb that changes a pattern's forms, and a form is never rewritten, added or deleted. The generated name (`Ambiguity: A | B | C`) therefore stays correct. To change what a pattern covers, stage a new one and retire the old one.

`guide/pattern/create` makes a pattern with all its forms in one operation. `guide/pattern/retire` inserts one `retired: <by> <time>` line before the closing fence, in place: the item keeps its guid and nothing is deleted, so Send/Receive merges the mark with every other edit (see D8). Two clones that each retire the same pattern both add a line; the first is kept. Motif never deletes or recreates a pattern; a person may still delete one in FieldWorks.

An agent may retire only a pattern whose recorded `by` is its own creator, and never a `person` pattern or one it cannot read (`guide-pattern.not-yours`), as ADR 0041 D5 limits `wordform expect clear`. A person may retire any. Both are attribution, not proof of identity.

### D6. Every other operation refuses them

Only the two kinds above may create or change a pattern item or a form. Every other operation that resolves a target refuses a pattern item, a form or anything they own, with "is a Guide ambiguity pattern": `text/setParagraphs`, name and abbreviation writes, unused-object deletes, custom-field writes, `guide/section/*` and the creates' parent. A `text/setParagraphs` that opens a `motif-pattern` block on any other item is refused, and any write that leaves an owned item reading as a pattern is rolled back (`EvidenceWriteGuard.Verify`), so a pattern cannot be forged by a paragraph write, a removal that makes the fence first, or a rename. Typed verbs, `compose` and `compose-batch` lower to those operations, so one guard covers every route; the tests aim each route at the pattern and at a form through `OperationEffectCapture.Apply`, which is where `Verify` runs. The Guide readers skip patterns and their forms as sections, and section lookup never returns one.

### D7. Reading is `query guide`; staging is Draft-class

There is no list or show verb (#1275 D8). `query guide` gains `pattern-count`, `pattern` (the ids), `pattern-state` (filter with `has stale` or `has dangling`) and the `patterns` preset: each pattern with its forms, narrowing, stamps, retirement, state and problems. The preset pages by pattern inside the row: it shows patterns until about 5 KB of cells, then ends the list with `{omitted, next}`, where `next` is the call for the patterns left (`--where 'id is <section> and pattern has <ids>'`, which limits `+patterns` to those ids). A section with any number of patterns never reaches `guide.row-over-budget`. It reads the current Baseline's Guide, so a pattern staged in a Draft shows after Apply and a new Baseline.

`guide pattern add` and `guide pattern retire` are Draft-class: an agent may stage them and a person applies them. An agent must cite a section: add names it; retire cites the pattern's owning section, which exists by construction. A section that does not resolve is refused as `guide.cite-required`. The recorded `class` and `by` come from the caller identity, never an argument. A pattern approves no word. Both operations are Guide-section prose for Apply readiness (`ProseOnlyProposalReadiness`) and inert for the parse (`MarkRules`). Add accepts the forms as `msa+msa` or as the `entry/msa` tokens the ambiguity read prints, so discovery to staging is one copy.

The two verbs are new, and no existing verb folds them in: `wordform expect` takes words and its evidence is per word, while a pattern is per morpheme sequence and stored beside the section, so it follows `guide source add` (a Guide-owned item, staged under `guide`).

### D8. The two-clone merge, argued from FieldWorks merge-by-guid

Send/Receive merges items by guid. Two clones that stage patterns under one section each add a different pattern item (random guids), and both stay. Forms are written once and never touched again, so no merge involves them. A retirement edits the pattern's Discussion by adding one paragraph: two retirements of different patterns are separate items and both hold; two retirements of one pattern add two lines and the parser keeps the first; a retirement against a concurrent hand edit of another paragraph of the same Discussion merges as ordinary paragraph edits. A person's delete of a pattern in FieldWorks on one clone against a retirement on another is an edit-versus-remove; the edit stands (the rule ADR 0041 D2 accepts), so the pattern comes back retired, which counts for nothing, and the retirement path stays reliable. The test `TwoRetirementsOfDifferentPatternsBothStandAndNothingIsDeleted` stages two retirements, applies them, and shows both patterns kept, retired and with their forms and guids unchanged; it does not exercise a two-clone merge, which is argued here and still wanted as a run on two real clones, as ADR 0041 notes for evidence.

An unused-object delete of an analysis a pattern links goes through without a warning, because the link is a string, not a reference; the pattern then reads `dangling`. The Apply rule (D9) refuses a Proposal that does it, unless the pattern is retired in the same Proposal.

### D9. Apply refuses a Proposal that breaks a pattern; one scoped reaffirm covers the stale ones

Source: the #1275 design v2 section 4 and the owner's Q33 = C of 2026-12-09 (#1459).

Staleness never lands through a Proposal. Just before Apply commits, the patterns of the project as the Proposal leaves it are read again and compared with the live project as it was. A pattern that now reads `stale`, `dangling` or `unreadable` and did not read so before blocks Apply (`apply.stale-links`, the count per section, nothing written, no `--force`). Staleness already in the project does not block an unrelated Proposal. The design names stale and says dangling and unreadable "count for nothing and block Apply, as stale does"; this ADR reads that as: a Proposal may not newly break any of the three.

`guide reaffirm --reason "<one line>" [--section <GDR-n>]` is the one scoped command. It stages one `guide/pattern/reaffirm` operation per stale pattern, read from the Draft's own after-state: without `--section`, the patterns the Draft makes stale; with it, every stale pattern of that section, which clears staleness from outside Motif through its own Proposal. The reason is required, one line of at most 200 characters. Agents and persons may both reaffirm (D5 of the review workflow); it is Draft-class, so an agent stages it and a person applies. It rewrites the `stamp` and `morphemes` lines, sets `version: 2` and adds `reaffirmed: <by> <time> <reason>` before the closing fence; a new optional key bumps the version (D2), so an older reader reads the pattern `unreadable` rather than guess. The pattern is not otherwise edited: its forms and its `by` stay. A dangling or unreadable pattern is not reaffirmed, because a restamp does not repair a link; the refusal says to retire it, which makes it read `retired` and so unblocks Apply, and to stage a new pattern if it should still cover words. The stamps in the operation are the ones the staging step read; Apply recomputes them from the real after-state, so a Draft edited after the reaffirm reads stale again and is refused until it is reaffirmed again. The Trial report counts the reaffirmations and shows each reason.

## Consequences

- The Guide gains two more kinds of child item that other tools treat as ordinary items under their section; Motif's own readers hide them.
- A pattern read against a Draft is not possible: the read is the Baseline's.
- Two patterns with the same forms (two clones, or staged twice on one clone) both read `ok`; the matching slice defines what a word covered twice means.
- The matching slice reads `Morphemes` of each form in `GdrPatternReader` (empty for `(none)`) and compares against #1453's signature.

# 0049. Deployable tech lives in PanGloss; grammar building lives in Motif

**Status:** Accepted, 2026-12-21 (owner). PanGloss states the same rule in `docs/adr/0027-deployable-tech-lives-in-pangloss.md` in sillsdev/PanGloss (landed 1bfcf288a). ADR 0046's parser-diagnosis rule is one case of this boundary.

## Context

PanGloss now does full spelling correction. The owner wants the technology a deployed app needs to sit in
PanGloss, and the technology for building a grammar to sit in Motif. PanGloss's own ADR 0024 (text intake, normalization and prefiltering) puts text intake, normalization and prefiltering in one pipeline there. Motif has started to grow overlapping
pieces (normalization beyond Unicode form, non-word detection), which would give an app two answers.

## Decisions

### D1. PanGloss owns everything a deployed app needs

- text intake and its normalization policy;
- tokenizing and segmentation;
- script, language and non-word classification (`classify`, `pangloss-text-policy`);
- parsing;
- spell checking and suggestions;
- run-time statistical or phonetic text tools (for example phonetic distance and loanword matching, PanGloss#1530);
- caches;
- the user-word format.

Every app (Vern, Paratext, a web app) gets these by calling PanGloss. One implementation means one answer.

### D2. Motif owns building grammars

- Proposals, Trials and Assessments;
- the Guide;
- the FieldWorks project and the Motif store;
- corpus reports that a linguist reads while building a grammar, for example stem-allomorph grouping over
  stored readings (#1903).

### D3. Motif calls PanGloss and never re-implements deployable behaviour

When Motif needs deployable behaviour, it calls PanGloss. The one exception is Unicode NFD for Motif's own
stored keys and digests, which matches FieldWorks ([ADR 0037](0037-fieldworks-already-has-the-answer.md)).
Anything beyond the Unicode form comes from PanGloss intake. #1882 is narrowed to this exception, and #1843
becomes "use PanGloss `classify`".

### D4. The test for a new feature

Would Vern, Paratext or a web app need it? Then it goes in PanGloss. Is it needed only while authoring a
grammar? Then it goes in Motif.

### D5. Transitional: Motif's word splitter stays until #1782

Motif's `WritingSystemWordTokeniser` ([ADR 0024](0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md) D5, D19) stays as Motif's word splitter until #1782 moves splitting to the PanGloss `serve` operation `segment` (mode `words`). Until then it is not a defect under this ADR; D3 applies once PanGloss offers the call.

## Consequences

- A feature that fails D4 in Motif is moved to PanGloss, not kept in both.
- [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) D2 and D3 (parser diagnosis
  belongs to PanGloss; explaining a failed parse stays in Motif) are the same line drawn for one case. A
  word-level explanation a linguist reads while building a grammar is grammar building; timing and process
  are PanGloss's.
- Motif code that does intake, tokenizing or classification other than NFD is a defect to file against this ADR, except the transitional splitter of D5.

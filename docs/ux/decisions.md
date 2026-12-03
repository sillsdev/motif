# Window decisions

These decisions preserve the current window choices and record the work that belongs with Proposals.

- The window has five pages (Progress, Texts, Words, Grammar Guide, Proposals), and an optional Show/Hide Diagnostics switch.
  The pages that came before them (Overview, Analyze Texts, Lists, Review Changes, Timing) are gone, and
  nothing in Help, walkthroughs or the pictures names them.
- Check These Changes, in a Proposal's document, checks for a lost approved reading on words shared by the two
  Assessments and compares parse coverage over those shared words. When the word sets are equal, a new failing word
  that dilutes parse coverage is a regression. When they share no words, the window says the check could not compare.
- A Proposal's before-and-after evidence lives in its own document on Proposals, beside its Rationale and Comments.
- The Grammar Guide is the centre of the window (owner direction, 2026-11-30). The advanced tools will be under
  Diagnostics: Proposals, Trial reports, Parsimony and Speed by Rule. Why not moves out of Diagnostics into Try a Word
  (see the 2026-11-30 Try a Word entry below). The aim is to help a normal user make
  progress. Diagnostics stays a per-user switch, off by default (ADR 0001 D2).
- The redone window is a target design, not shipped behaviour. The page list above describes the window as built
  today until the redone window lands; the pitch describes the target and says so.
- Try a Word returns as a panel in the redone window (owner decision, 2026-11-30). It uses the FieldWorks name and is
  reachable from any word: Texts, Guide examples, corpus query rows and its own type-a-word box. It has five sections,
  all outside Diagnostics: Analyses (with Open in FieldWorks); Why this? (the rules on the best path); Why not... (type
  the expected morphs and get the first blocking constraint, built on `explain --expect`); In a Trial (Baseline against a
  Proposal for this word, built on `explain --at` and `explain --vs baseline`); and In the corpus (token count, similar
  forms and a link to a query). Diagnostics adds only a strip: Full trace, Parser work and Copy trace. Today's
  "Why This Analysis?" fold in the Texts word panel, visible only with Diagnostics on, becomes this panel. CLI
  naming: `motif explain` answers every word and morpheme question (`--show steps` is the full trace, `--expect` gives why a
  word did not parse as given morphs, `--at <proposal> --vs baseline` gives the Trial view, `--load` reads a saved trace), and MCP
  has `motif_explain`. A `try-word` verb is not planned. This is a target design, not shipped
  behaviour.

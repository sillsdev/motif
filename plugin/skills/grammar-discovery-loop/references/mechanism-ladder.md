# Mechanism ladder (Andy Black)

Fix an incorrect parse with the tightest principled mechanism that works. Climb only when the lower rung fails
its test. Every hypothesis and decide record names the rung used and the rungs tried, with the result of
each; the Proposal's Black record (`motif_proposal_black`) carries the same, and finalize refuses without it. Guidance and its sources: [black-guidance.md](black-guidance.md).

1. Categories and co-occurrence (what attaches to what).
2. Phonological variation: a phonological rule over natural classes, or allomorph environments. Black offers
   two ways to encode a sound-conditioned shape: give the underlying form plus a rule, or list the surface
   allomorphs and condition each by environment (3.1, lines 2892-2907). Both sit here; try the rule first when
   one natural-class statement covers the alternation (consonant gradation, vowel harmony, sandhi), the
   environments when the alternation is a few listed forms. Rules apply in order from underlying to surface
   form (6.1, lines 4296-4299). Environments use slash and underscore notation, ORed per allomorph; allomorph
   order is disjunctive; unique natural-class abbreviations. Put the context on the allomorph or rule, because
   narrowing a rule's left context alone can leave over-generation untouched (10-N1).
3. Inflection classes and features, when the variation is lexical rather than phonological; stem names when
   conditioned by inflection features.
4. Exception features (productivity restrictions, stem ProdRestrict): "not true features", used where a
   combination is simply incorrect. Tag the fewest objects among what FieldWorks can express: use the feature
   where the rule or allomorph can require or exclude it. An affix restriction is positive only (the stem must
   carry the feature), so where the majority must carry the tag, record that as a FieldWorks limitation in the
   hypothesis record and the Guide and invent no negative mechanism.
5. Separate templates or entries, including a separate clitic entry (one clitic per orthographic word may carry
   the clitic type; others are proclitic or enclitic in order).
6. Ad hoc co-occurrence rules, tightest first: adjacent before or after, then somewhere, then anywhere.
   Last resort; a group of them hints at a missing principled mechanism.

**Faithful before fast.** Choose the analysis that represents the language, even when the parser does more work.
Report a correct rule that is slow to PanGloss; do not narrow it, list its words or drop it. Speed may decide only:

- between analyses the evidence cannot separate (Black: a full reduplication that could be prefix or suffix, P:3303-3304);
- against a null allomorph that is not the best analysis (P:4078-4080);
- in a parser limit or rule context the language already meets: MaxNulls at the most a legitimate word can have
  (P:4123-4126), DelReapps small (P:4817-4819), a context that is always there (P:5173-5174).

A word the parser no longer finishes is a lost word, not a slow one: treat it as a regression.

**Explicit exceptions.** Anything else the grammar represents differently from the language, for speed or because
FieldWorks or the parser cannot express it, is recorded in the Guide section's **Decisions** and the Proposal's
Rationale, in five parts: *The language does* ... *The grammar represents it as* ... *Because* ... (the limit, with
its issue, or the Black section) *Words affected* ... *Ends when* ... An exception nobody wrote down is a mistake to fix.

**Cost check.** Weigh the knock-on cost of a template or derivation-versus-inflection call before making it: name the
later entries, slots and templates it forces.

Black sets no numeric cap and no decision rule between rule and list (the rule-first advice above is Motif's), and says nothing on nonword testing;
the loop's controls and size delta fill that gap.
Constructs a real FieldWorks project cannot create are out of scope.

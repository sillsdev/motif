# Steps 6-8: encode, record, sweep

## 6. Encode default-first

When most evidenced members follow the rule, the rule is the default. Tag the minority by the encoding that tags
the fewest objects among those FieldWorks can express: a stem exception feature (ProdRestrict) where the rule or
allomorph can require or exclude it. Tag stems in one call from a query:
`motif_compose_batch` with one `compose-tag-stems-by-query` intent (`query`, `exceptionFeature`, `gate`). FieldWorks affix
restrictions take only positive requirements; where that forces the majority to carry the tag, record it in the
hypothesis record and the Guide as a FieldWorks limitation and invent no negative mechanism. Start permissive and
restrict on speaker-rejected forms. A list is allowed only when a FAIL is on record for that shape, or the fact
is lexical (TAKESMU case in [hypothesis-record.md](hypothesis-record.md)). Done when the encoding follows the
verdict, the count of tagged objects is stated against the alternatives, and any limitation is recorded.

## 7. Guide and record

Follow [guide-sync.md](guide-sync.md): every rule or affix process the Proposal touches has its Guide section changed
in the same Proposal (`motif_guide_edit(project: "<p>.fwdata", id: "<section-id>", markdown: "<section>", draft: "<d>")`), with live examples. Read
[black-guidance.md](black-guidance.md) first. Put the record and its verdict in the Proposal's Rationale
(`motif_set_rationale`, full). The Guide and the Rationale name the rung chosen, the rungs tried and why a lower rung did not do.

**Spelling calls.** A form the grammar should parse in more than one spelling: a variant entry with a Variant
Type (*corona*/*korona*: Spelling Variant), an allomorph or a phonological rule when the variation is regular
(*muigizaji*, mu- beside mw-), or Dialectal or Free Variant for dialect and register. Every attested word the lane
deliberately does not parse (*nitakuitika* for *nitakuitikia*) gets a misspelling Disposition with the standard form as intended:
`motif_wordform_dispose(forms: ["<form>"], project: "<p>.fwdata", category: "misspelling", intended: "<standard>", evidence: "<text>")`.
An agent never sets or clears FieldWorks SpellingStatus (`motif_decide_analysis` with a `wordform` and `misspelled` is refused as
`compose.spelling-person-only`); if a person's mark looks wrong, say so in the Guide and ask them. Record the call in
the Guide section "Spelling variants and non-standard forms". A word that is not the language's (a name, loan,
number) is `motif_wordform_dispose(forms: ["<form>"], project: "<p>.fwdata", category: "loan", evidence: "<text>")`, not a spelling call.

## 8. Sweep weekly

Disable, Trial, bisect, delete over alternates, variants, one-host features and tags that a rule context already
implies. Done when removed objects, identical parses and newly opened hypotheses are reported.

### Review near-identical phonological rules

Run this named cleanup step in the late cleanup phase, after the major rules are live. It is advisory and never
blocks (ADR 0022).

1. **List and group:** read all phonological rules with
   `motif_query(from: "objects", project: "<p>.fwdata", where: "class is phonological_rule", select: "+detail")`.
   Group every set of near-identical rules whose input, output, or context differs in one segment or class.
2. **Replace simplest first:** try one replacement at a time, in order:
   - (a) one rule over a natural class,
   - (b) phonological features,
   - (c) alpha variables.
3. **Trial and decide:** Trial each replacement with `motif_trial`. Keep the separate rules if a word loses a
   reading, a false reading appears, or parser work rises beyond the gate's limit, and record why.

Watch for these traps before keeping a merged rule:

- **Listed classes change meaning once features exist:** once any phonological feature is defined, the rule-based
  parser reads a segment-listed natural class as the features its members share, so it can match more segments
  than listed (Black, *Conceptual Introduction to Morphological Parsing in FieldWorks*, section 6.3.2). Check
  every existing listed class, not only the merged rules.
- **Characters without features:** give every phoneme features (including hyphens and other marks) or test words
  containing them, because a character with no features matches every feature class.
- **Rule order:** one simultaneous rule may not feed or bleed later rules as separate ordered rules did.
- **Alpha variables on the input:** check parser parity carefully.
- **Similar is not always the same process:** rules that look alike may differ in exclusions or inflection classes.

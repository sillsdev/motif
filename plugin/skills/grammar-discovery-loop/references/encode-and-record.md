# Steps 6-8: encode, record, sweep

## 6. Encode default-first

When most evidenced members follow the rule, the rule is the default. Tag the minority by the encoding that tags
the fewest objects among those FieldWorks can express: a stem exception feature (ProdRestrict) where the rule or
allomorph can require or exclude it. Tag stems in one call from a query:
`motif compose-tag-stems-by-query --draft <d> --project <p>.fwdata --intent '<json>'`. FieldWorks affix
restrictions take only positive requirements; where that forces the majority to carry the tag, record it in the
hypothesis record and the Guide as a FieldWorks limitation and invent no negative mechanism. Start permissive and
restrict on speaker-rejected forms. A list is allowed only when a FAIL is on record for that shape, or the fact
is lexical (TAKESMU case in [hypothesis-record.md](hypothesis-record.md)). Done when the encoding follows the
verdict, the count of tagged objects is stated against the alternatives, and any limitation is recorded.

## 7. Guide and ledger

Follow [gdr-sync.md](gdr-sync.md): every rule or affix process the Proposal touches has its Guide section changed
in the same Proposal (`motif guide edit --project <p>.fwdata <GDR-n> --from-file section.md --draft <d>`), with live examples. Read
[black-guidance.md](black-guidance.md) first. Then `motif hypothesis link <H-n> --project <p>.fwdata --proposal <id> --guide <GDR-n>
--guide-section <text>` and `motif hypothesis decide <H-n> --project <p>.fwdata --status passed|failed --decision <text>`. The Guide
and the decision name the rung chosen, the rungs tried and why a lower rung did not do.

**Spelling calls.** A form the grammar should parse in more than one spelling: a variant entry with a Variant
Type (*corona*/*korona*: Spelling Variant), an allomorph or a phonological rule when the variation is regular
(*muigizaji*, mu- beside mw-), or Dialectal or Free Variant for dialect and register. Every attested word the lane
deliberately does not parse (*nitakuitika* for *nitakuitikia*) gets SpellingStatus incorrect, the standard form
as `intendedForm` and a note: `motif compose-edit-analysis-decision --draft <d> --project <p>.fwdata --intent
'{"decision":"misspelled",...}'`, plus `motif guide decide --project <p>.fwdata <GDR-n> --choosing <A> --over <B> --because <why>` in
the Guide section "Spelling variants and non-standard forms". A word that is not the language's (a name, loan,
number) is `motif wordform dispose <form> --project <p>.fwdata --as loan --evidence <text>`, not a spelling call.

## 8. Sweep weekly

Disable, Trial, bisect, delete over alternates, variants, one-host features and tags that a rule context already
implies. Done when removed objects, identical parses and newly opened hypotheses are reported.

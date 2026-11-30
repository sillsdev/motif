---
name: grammar-discovery-loop
description: >-
  Method for building a grammar from a New Testament and speakers, with no reference grammar: mine patterns,
  widen a neighbouring rule, state a testable hypothesis, test against letter-swap controls, ask speakers
  word questions, encode default-first, and record the hypothesis and its Grammar Guide section. Load for any
  grammar-building package, any batch of same-shape entries, variants or tags, and any rule or affix change.
---

# Grammar discovery loop

The `grammar` skill routes here first. Wording below is advisory: these are the steps you should follow.

The unit of work is a **hypothesis**: a rule plus the forms it predicts. A package is the mechanical result of
an accepted hypothesis, never a list of unparsed words. Lists are the cheapest thing to pass a gate and
the thing that grows a grammar without understanding it; the loop forces the broader rule to be tried first.

**Known-language mode.** When a reference grammar exists, cite it in the hypothesis record and test with
`rule-hypothesis-test` known-language inputs (citation, paradigm, wrong-environment negatives) in place of
letter-swap controls. The other steps are unchanged.

**Roles.** The person who answers questions is a speaker, who sees words and parses only. Linguists read
the Grammar Guide and comment on the Proposals that change them (the Guide takes no comments). Rule edits happen behind the scenes; the Guide is the reviewable record.

**Sources.** The default is no dictionary or reference grammar. The evidence is the New Testament (split into a
discovery set, a held-out set nobody mines, and a small dev set), the live grammar, and speakers.

Before writing a script, find the question in [references/question-command-table.md](references/question-command-table.md).

## Steps

0. **Orthography and segments (abugidas and other scripts with combining signs).** Settle the segment inventory
   and one normalisation form before any lexicon import. Done when each vowel sign and conjunct is a named
   segment and a query in that form returns the same count in NFC and NFD. Until motif#556 lands, normalise the pattern
   yourself and compare `guide show` output with the corpus (`uconv -x nfc` or Python `unicodedata`).
1. **Mine** the discovery set, not failures. Cluster the words the grammar does not parse yet (unparsed and Open types); that is where the next rule comes from. Recurring partials and paradigm tables, affix candidates ranked by
   distinct stems, alternation candidates from near-pairs (stem plus affix expected, surface differs by one
   edit at the boundary). Output: a pattern ledger ranked by token mass. No grammar edit. Done when each
   candidate has a pattern (not a word list), its stems, and its token mass. Never open held-out books.
2. **Neighbour check.** Run `motif hypothesis neighbours --project <fwdata> --change <x>:<y> [--environment …] [--host-class …] [--slot …]`
   and query the live rules for the same change, environment, host class or slot. `hasPassed` means a passed rule
   stands: widen or merge it. `hasFailedAttempt` means a rule attempt is on record, which permits a list. Done when the result is written down: a neighbour exists (the `neighbour` field is the id of the hypothesis widened or merged, `H-3`),
   or `none-found`. Free text is refused, and `none-found` is refused when the exact shape is already in the ledger.
3. **State the hypothesis** using [references/hypothesis-record.md](references/hypothesis-record.md): the
   broadest statement that fits, the mechanism, at least 20 predicted forms beyond the ones that suggested it,
   the falsifier, expected exceptions. Pick the mechanism with the ladder in
   [references/mechanism-ladder.md](references/mechanism-ladder.md). For a word that attaches to a whole word
   rather than to a stem, try the clitic rung (Attaches To Categories) before per-category slots. Record the
   rung used and the rungs tried.
4. **Test.** Run `rule-hypothesis-test`: held-out hit rate against 5 letter-swap controls, plus a Trial on a
   rig copy. Done when it returns PASS, FAIL or UNDECIDED with numbers. With a reference grammar, use the known-language
   inputs described above.
5. **Ask speakers** only what the corpus cannot settle, as word judgements: "Is *X* a word? Does it mean *Y*?",
   minimal pairs ("*A* or *B*, which do you say?"), "these six behave alike; does *Z* belong?". Batches of 5-10, chosen by the
   answer's power to change the rule's scope or polarity, each carrying a private predicted answer. Questions
   never contain the words feature, class, MSA, rule, allomorph, slot or cap. Store answers as approved
   analyses and `reviewed-negative` judgments. Ask before encoding when an answer could flip polarity.
6. **Encode default-first.** When most evidenced members follow the rule, the rule is the default. Tag the
   minority by the encoding that tags the fewest objects among those FieldWorks can express: a stem exception
   feature (ProdRestrict) where the rule or allomorph can require or exclude it. FieldWorks affix restrictions
   take only positive requirements; where that forces the majority to carry the tag, record it in the
   hypothesis record and the Guide as a FieldWorks limitation and invent no negative mechanism.
   Start permissive and restrict on speaker-rejected forms. A list is allowed only when a FAIL is on record
   for that shape, or the fact is lexical (TAKESMU case in
   [references/hypothesis-record.md](references/hypothesis-record.md)). Done when the encoding follows the
   verdict, the count of tagged objects is stated against the alternatives, and any FieldWorks limitation is
   recorded.
7. **Update the Guide in the same Proposal** and record. Follow
   [references/gdr-sync.md](references/gdr-sync.md): every rule or affix process this Proposal touches has its
   Guide section changed in the Proposal itself, with live examples. Read
   [references/black-guidance.md](references/black-guidance.md) before writing the section. Then append the
   hypothesis, tests, verdict and size delta to the ledger (`hypothesis add`, `test`, `link`, `decide`). Done when the
   Proposal carries the rule change, its Guide change and the ledger row together, Black's guidance was consulted, and the Guide and the `decide` record name the
   mechanism rung chosen, the rungs tried, and why a lower rung did not do.
   **Spelling calls.** A form the grammar should parse in more than one spelling: a variant entry with a Variant
   Type (*corona*/*korona*: Spelling Variant), an allomorph or a phonological rule when the variation is regular
   (*muigizaji*, mu- beside mw-), or Dialectal or Free Variant for dialect and register. Every attested word the lane
   deliberately does not parse (*nitakuitika* for *nitakuitikia*; a typo such as *yatakusanika* for *yatakusanyika*)
   gets SpellingStatus incorrect, the standard form as `intendedForm` and a note
   (`compose-edit-analysis-decision` with `{"decision":"misspelled",...}`), plus a `guide decide` line in the Guide section
   "Spelling variants and non-standard forms". See [references/gdr-sync.md](references/gdr-sync.md). A word that is
   not the language's (a name, loan, number) is a `wordform dispose`, not a spelling call.
8. **Sweep weekly**: disable, Trial, bisect, delete over alternates, variants, one-host features and tags that
   a rule context already implies. Done when removed objects, identical parses and newly opened hypotheses are
   reported.

## Hard rules

- A batch of 5 or more same-shape objects needs a recorded rule attempt (its `rule-hypothesis-test` result and
  why it failed) before the batch.
- Gains are attested held-out types. Generated forms are reported as overgeneration exposure, never as gains.
- Names and loans from the aligned source NT are lexicon, reported apart from grammar progress.
- Size delta (objects added per attested held-out type gained) is reported for every package.
- The reviewer's first question is "what broader rule was tried, and was a neighbour merged?"

## Completion

A hypothesis is finished when its ledger row has a verdict (`motif hypothesis decide`; the ledger is in the Motif store), its encoding follows the verdict (rule for PASS;
list only after FAIL or for a lexical fact; speaker questions queued for UNDECIDED), and its Guide matches the
rules as Trial left them. A brief for a hypothesis-first package uses
[references/brief-template.md](references/brief-template.md).

---
name: grammar-discovery-loop
description: >-
  Method for building a grammar from a New Testament and speakers, with no reference grammar: mine patterns,
  widen a neighbouring rule, state a testable hypothesis, test against letter-swap controls, ask speakers
  word questions, encode default-first, and record the hypothesis and its Grammar Guide section. Load for any
  grammar-building package, any batch of same-shape entries, variants or tags, and any rule or affix change.
---

# Grammar discovery loop

The `grammar` skill routes here first. Follow the steps in order.
Use Motif through the MCP tools; for the command line, see Help page `agents/start-here`.
The unit of work is a **hypothesis**: a rule plus the forms it predicts. A package is the mechanical result of
an accepted hypothesis, never a list of unparsed words. The broader rule is tried before any list.

**Questions about the corpus or grammar:** read [references/question-command-table.md](references/question-command-table.md)
before writing a script. No Python in lanes; a question the table lacks goes to a `motif-query` issue.

**Known-language mode.** With a reference grammar, cite it in the record and test with the known-language inputs
in `rule-hypothesis-test`. A speaker sees words and parses only; linguists read the Grammar Guide. The evidence is
the New Testament (discovery, held-out, dev), the live grammar and speakers.

## Start with the issues

Every Proposal is tracked by an issue in the project, and `finalize` refuses a Proposal with no Black record. Issue text is public if the project file is published. Before step 0:
1. **Take the largest issue, not the first listed:** `motif_issue_list(project: "<p>.fwdata", open: true)` (full), compare sizes, then `motif_issue_show(item_id: "<BI-n>")` (full) for each one this Proposal resolves. Finalize files one when none is linked.
2. **Write the rung record in the Proposal's Rationale,** with the Black section it rests on.
3. **Link the Draft:** `motif_proposal_link(proposal_id: "<proposal id>", resolves: "<BI-n>")` (full).
4. **Before finalize, set the Black record:** `motif_proposal_black(proposal_id: "<proposal id>", rung: <n>, section: "<Black section>", tried: ["<lower rung>:<why it failed>", ...])`.
   Every lower rung needs a line. A change that is not a mechanism choice states an exemption instead:
   `not_applicable: bug-fix | cleanup | lexicon | senses | glosses | guide | word-decision` with a `reason`. `word-decision` is for a Draft holding only what `word-decision import` staged. `bug-fix` also names the applied Proposal it corrects (`corrects`) and may not create a rule, template, slot, class or feature.
   Finalize checks the exemption against the operations: lexicon, senses, glosses and guide may not edit a rule, template,
   slot, allomorph, alternate form, prohibition, inflection class, stem name or exception feature; cleanup may only remove or merge.
   Finalize files an issue when none is linked, and copies the record onto the issue. It cannot while FieldWorks has the project open; follow `trackingProblem` then.

## Parallel corpus stages

Before mining or drafting lexical Proposals, run three early parallel-corpus stages:

1. **Collect parallel sources** ("setup corpus"): check OPUS, BibleNLP/ebible, and other open online sources.
   Verify each licence before keeping any file: no NC/ND terms, and check outgoing licence compatibility.
2. **Review sources**: sample each source and assess dialect, spelling and normalization (apostrophe codepoints,
   extended-Latin diacritics, combining marks), versification or line-alignment offsets (for example Psalm
   superscriptions), translation style, and UI/MT noise. Mark each source `use`, `reference-only`, or `reject`.
3. **Use parallel sources**: include aligned translations on every reader/audit sheet, and run parallel gloss,
   sense, and transliteration checks before lexical Proposals. Statistics suggest; they never decide.

## Steps

Each step names its MCP tool; the tool's description gives the arguments. Project tools take `project: "<p>.fwdata"`.
Tools marked **full** are reached only with `--profile full`; the rest are in the default profile.
0. **Orthography and phonetics first** (segments, IPA symbols, features). For scripts with combining signs,
   settle one segment inventory and one normal form before any import; queries compose to NFC, so one pattern
   gives one count. Done when each vowel sign is a named segment. Before morphology, record each phoneme's
   IPA symbol (`BasicIPASymbol`) and phonological features where known. The parser ignores `BasicIPASymbol`
   (so filling it in changes no parse), while PanGloss's speller uses IPA symbols for sound-neighbour
   suggestions.
   [references/mine-and-neighbour.md](references/mine-and-neighbour.md)
1. **Mine** the discovery set: `motif_query(from: "words", in: "file:<words.tsv>", pair: "suffix", examples: 5)`, and cluster the unparsed
   words. Output: a pattern ledger ranked by token mass. No grammar edit. Never open held-out books.
   [references/mine-and-neighbour.md](references/mine-and-neighbour.md)
2. **Neighbour check:** read the Guide section and the live rules for the same change, environment, host class and slot,
   and the issues that name it. A rule that stands is widened or merged. Write down the neighbour or `none-found`.
   [references/mine-and-neighbour.md](references/mine-and-neighbour.md)
3. **State the hypothesis:** write the record: the broadest statement, the mechanism, at least 20 predicted forms, the falsifier.
   Keep it as a comment on the issue (`motif_issue_comment`, full) until the Proposal's Rationale holds it.
   [references/hypothesis-record.md](references/hypothesis-record.md), [references/mechanism-ladder.md](references/mechanism-ladder.md)
4. **Test:** run `rule-hypothesis-test`; it returns PASS, FAIL or UNDECIDED with numbers. Add them to the record.
5. **Ask speakers** only what the corpus cannot settle, in batches of 5-10 word judgements; add each answer to the
   record. [references/ask-speakers.md](references/ask-speakers.md)
6. **Encode default-first**: the rule is the default, the minority is tagged by the encoding that tags the
   fewest objects. A list only after a FAIL on record or for a lexical fact.
   [references/encode-and-record.md](references/encode-and-record.md)
7. **Update the Guide in the same Proposal** (`motif_guide_edit`, full), and put the record and its verdict in the Proposal's
   Rationale (`motif_set_rationale`, full).
   Read [references/guide-sync.md](references/guide-sync.md) and [references/black-guidance.md](references/black-guidance.md) first.
   Spelling calls (variants, rejected non-standard forms) go in the Guide section "Spelling variants and non-standard forms"; its rejected list is `motif_query(from: "wordforms", where: "spelling-status=incorrect")`.
8. **Sweep weekly**: disable, Trial, bisect, delete what a rule context already implies. In the late cleanup
   phase (after the major rules are live), **review near-identical phonological rules**: list phonological
   rules with `motif_query(from: "objects", project: "<p>.fwdata", where: "class is phonological_rule", select: "+detail")`,
   group those whose input, output, or context differs in one segment or class, and try replacing them
   simplest first (natural class, then phonological features, then alpha variables). Trial each replacement;
   keep the separate rules if a word loses a reading, a false reading appears, or parser work rises beyond the
   gate's limit, and record why (advisory, never blocking; ADR 0022). Traps and full steps:
   [references/encode-and-record.md](references/encode-and-record.md)

## Hard rules

- A reading counts as right only when its senses and affix meanings are right, not when the word merely parses.
  How to check one: [references/check-meaning.md](references/check-meaning.md).
- Represent the language faithfully before making the parser fast. The few cases where speed may decide, and how to
  record an explicit exception, are in [references/mechanism-ladder.md](references/mechanism-ladder.md).
- Before a batch of 5 or more same-shape objects, try the rule and record the attempt; `motif_parsimony_rule_attempts` (full) lists such groups.
- Gains are attested held-out types. Generated forms are overgeneration exposure, never gains.
- Names and loans are lexicon, reported apart. Report the size delta for every package.

## Completion

Finished means: a recorded verdict, an encoding that follows it (rule for PASS; list
after FAIL or for a lexical fact; questions queued for UNDECIDED), a real meaning on every entry, sense and affix
added or changed (or an open issue that names the gap), and a Guide that matches the rules as Trial
left them. Briefs use [references/brief-template.md](references/brief-template.md).

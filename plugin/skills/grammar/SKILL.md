---
name: grammar
description: >-
  Start here for any work on a language's grammar in FieldWorks through Motif: starting a grammar, adding
  entries or variants, fixing parses, adding an affix, rule or tag. Routes to the skill for each step (discovery
  loop, hypothesis test, Proposal, Apply) and says why a rule should come before a list of forms.
---

# Grammar

Use Motif through the MCP tools; for the command line, see Help page `agents/start-here`.

Grammar work is a loop of rules, not a pile of forms. A grammar that grows by listing the words that failed to
parse passes its gate and teaches the parser nothing: the next word of the same shape fails again. The default
path is to write the rule, test the hypothesis, check parsimony, and only then encode.

## The default path

0. **Parallel corpus.** Before mining or proposing lexicon entries, run the three early parallel-corpus stages in
   `grammar-discovery-loop`:
   - **Collect parallel sources** ("setup corpus"): check OPUS, BibleNLP/ebible, and other open online sources;
     verify licences before keeping files (no NC/ND; check outgoing compatibility).
   - **Review sources**: sample dialect, spelling/normalization, versification/line-alignment offsets,
     translation style, and UI/MT noise; mark each source `use`, `reference-only`, or `reject`.
   - **Use parallel sources**: put aligned translations on every reader/audit sheet and run parallel
     gloss/sense/transliteration checks before lexical Proposals (statistics suggest, never decide).
1. **Discover.** Load `grammar-discovery-loop`. You should mine patterns, check for a neighbouring rule, and
   state a hypothesis (a rule plus the forms it predicts) before you touch the grammar.
2. **Test.** Load `rule-hypothesis-test`. You should get PASS, FAIL or UNDECIDED, with numbers, before you encode
   the rule.
3. **Propose.** Load `motif-workflow`. Draft the rule change and its Grammar Guide section in the same Proposal,
   Dry Run, Trial and Finalize it. Check parsimony with `parsimony-review` before you Finalize.
4. **Apply.** A person Applies. You stop at Finalize.

## Largest first, small fixes together

When you choose the work, do the change that helps the most running words first, and put small fixes together in one
Proposal. When a person asked for something, do that. Every Proposal
costs about the same Trial, reading and Apply, whether it helps ten words or ten thousand. The issue list is not in
size order: count each issue's running words from saved readings, keep the number as a `size:<n>` label, and compare.
This is guidance: a small fix may go alone when there is a reason, such as a wrong form that is already published.

## A reading is right only when its meaning is right

The value of a grammar is what it says about each word: the stem, its sense, and what each affix means. A word that
parses with an empty, placeholder or wrong gloss is covered but not yet right. So with every Proposal:

- **Give each new entry, sense and affix a real meaning** from a published source, aligned text or a speaker. A gloss
  that only repeats the form (`-lI` glossed "LI", `TAM.me`) says nothing; names are the exception.
- **Keep senses apart.** A word with two meanings has two senses, and two unrelated words with one spelling are two
  entries, even when neither changes what parses. Check every sense of an entry, not only the first.
- **Gloss affixes the same way throughout,** with Leipzig labels where one fits (`PL`, `PST`, `1SG`), and explain
  your own labels in the Guide.
- **Size meaning work like any other,** by the running words whose reading has the missing or wrong meaning.
- **Report coverage and meaning side by side.** Count meanings filled in apart from wrong ones corrected.

People reading the text need this, and so do tools that learn from it: a model that chooses among readings, or checks
glosses, can only be as good as the senses it is given. Such a model suggests; a source or a speaker decides.
`grammar-discovery-loop` says how to check a meaning.

## Faithful before fast

Represent the language as it is, even when the parser does more work. Do not narrow, list or drop a correct rule to
save parser work; report the slow case to PanGloss. If the grammar must represent something differently from the
language, say so explicitly in the Guide section's **Decisions**. `grammar-discovery-loop` has the few cases where
speed may decide and the wording of an exception (its mechanism ladder).

## Where the next rule comes from

Group the words the grammar does not parse yet: the unparsed and Open types. Those clusters show the next
pattern worth a rule. Words that already parse are the place to check a rule for overgeneration, not to mine.

## When progress stalls

Stop before starting another Proposal or Trial if you see any of these signals:

- Two or more recent Trials failed, needed splits or retries, or moved only a handful of words while substantial corpus words remain unparsed.
- The largest open item is small while many corpus words remain unread.
- A quality or meaning check failed and the same kind of error keeps returning.
- Work is drifting into one-off lists or isolated small Proposals.

When any signal trips, pause and ask the person in plain language:

> "I seem to be making poor progress: [one plain-language sentence on what happened]. Can I pause and do a review and troubleshooting pass to figure out what's slowing us down and replan how to finish?"

Load [references/unstuck.md](references/unstuck.md) only after the person says yes, or when they ask why progress is slow or how to get unstuck.

## Pick the skill by the request

| The request | Start with |
|---|---|
| Start a grammar, or add a batch of entries | `grammar-discovery-loop` |
| Add variants, allomorphs or tags | `grammar-discovery-loop` (a rule that implies them removes the need) |
| Fix a wrong, missing or ambiguous parse | `fieldworks-parsing-expert` to diagnose, then `grammar-discovery-loop` if the cause is a missing rule |
| Add or change an affix, rule, process or feature | `grammar-discovery-loop`, then `rule-hypothesis-test` |
| Is this rule real? | `rule-hypothesis-test` |
| Change the project | `motif-workflow` |
| Does the grammar need simplifying? | `parsimony-review` |
| A linguistic judgement or a question for speakers | `linguistic-consultant` |
| Where something lives in FLEx | `fieldworks-expert` |
| Progress is slow, stalled, or looping | [references/unstuck.md](references/unstuck.md) |

## Anti-pattern: listing forms

Entering the unparsed words one by one, as entries, variants, allomorphs or tags, is the anti-pattern. It is
the cheapest thing to pass a gate, and it grows the grammar without understanding it. Before you add a batch of five or more same-shape
objects, you should have a recorded attempt at the broader rule, with its `rule-hypothesis-test` result and why
it failed. A list is the right answer after a FAIL for that shape, or for a lexical fact.

Guidance here is advisory. The reviewer's check is the Proposal's parsimony delta: did the objects per attested
word get worse? A Proposal that makes it worse should say why. Refusal is kept for unambiguous cheats, such as
editing audit items.

Ask of every package: what broader rule was tried, and was a neighbour widened or merged?

## Guide tools

The Guide check is `motif_guide_check` and the Guide's decide verb is `motif_guide_decide`; both are in the full profile and need no switch. `motif_guide_show` with no `id` lists the sections.

## Writing a Guide section

A Guide section is read by a field linguist who knows FLEx and has not seen your session. Write for that person.

- Use full sentences with articles. Say "the plural suffix attaches to the noun stem", not "pl suffix on N stem".
- Use FieldWorks terms: inflectional template, slot, affix allomorph, environment, natural class, stem name,
  inflection class, exception feature, compound rule, ad hoc rule.
- Keep process out of the grammar. Leave out commit shas, build or version numbers, and words from the work
  process (gate, lane, Trial cost, pinned build). Do not describe the tool chain or the scripts you ran.
- Use a short id (such as q31 or c11) only after the Guide's glossary defines it, and spell it out at first use.
- Say what the grammar does and why. A reader should learn the rule, the words it covers and the exceptions.

Before and after:

- Before: "Native Guide write status: unavailable in pinned Motif a16a7887."
  After: "This section was written by hand, because the Motif version in use could not yet write Guide sections."
  (Better still, leave it out: how the section was written is not grammar.)
- Before: "the gate refused the slot while they stayed"
  After: "The locative-enclitic slot cannot be added while these two affixes still sit in the earlier slot."
- Before: "GDR-8/GDR-9 (q32), on hold"
  After: "The object-prefix section and the relative-suffix section are open questions for the speakers
  (see the question list at the end of this part)."

When the text is drafted, run the humanizer pass over it. It removes stock phrases, filler and forced contrasts,
and keeps the wording plain.
